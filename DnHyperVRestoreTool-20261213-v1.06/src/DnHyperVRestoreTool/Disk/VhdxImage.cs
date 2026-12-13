// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Disk/VhdxImage.cs
// 目的: VHDX / AVHDX ファイルを読み取り専用で解析し、仮想ディスクの内容を読めるようにする (MS-VHDX 準拠)。
// 仕様・方針:
//   - ヘッダ (64KB/128KB) は CRC32C を検証し、シーケンス番号の大きい有効な方を使う。
//   - リージョンテーブル (192KB/256KB) から BAT とメタデータ領域を得る。未知の必須リージョン/メタデータはエラー。
//   - ログ (LogGuid が 0 以外) がある場合は、元ファイルに書かずにメモリ上のオーバーレイとして再生 (replay) する。
//     ※ WSB のバックアップ内の avhdx は実際にログ未適用の状態で格納されている。
//   - BAT は 64KB 単位でキャッシュしながら必要分だけ読む (64TB の巨大ディスクでもメモリを使い過ぎない)。
//   - 差分ディスクの部分ブロック (PARTIALLY_PRESENT) はセクタビットマップでセクタ単位に親参照を判定する。
//   - 親ロケータ (parent_linkage, relative_path, volume_path, absolute_win32_path 等) を読む。
// 注意: 本クラスはファイルへ一切書き込まない。コピー先の修正は VhdxFileEditor が行う。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:42 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// VHDX 形式の定数。
    /// </summary>
    internal static class VhdxConst
    {
        public const long HeaderOffset1 = 64 * 1024;
        public const long HeaderOffset2 = 128 * 1024;
        public const long RegionTableOffset1 = 192 * 1024;
        public const long RegionTableOffset2 = 256 * 1024;
        public const int HeaderSize = 4096;
        public const int RegionTableSize = 64 * 1024;
        public const long OneMb = 1024 * 1024;

        public static readonly Guid BatRegion = new Guid("2DC27766-F623-4200-9D64-115E9BFD4A08");
        public static readonly Guid MetadataRegion = new Guid("8B7CA206-4790-4B9A-B8FE-575F050F886E");

        public static readonly Guid FileParameters = new Guid("CAA16737-FA36-4D43-B3B6-33F0AA44E76B");
        public static readonly Guid VirtualDiskSize = new Guid("2FA54224-CD1B-4876-B211-5DBED83BF4B8");
        public static readonly Guid Page83Data = new Guid("BECA12AB-B2E6-4523-93EF-C309E000C746");
        public static readonly Guid LogicalSectorSize = new Guid("8141BF1D-A96F-4709-BA47-F233A8FAAB5F");
        public static readonly Guid PhysicalSectorSize = new Guid("CDA348C7-445D-4471-9CC9-E9885251C556");
        public static readonly Guid ParentLocator = new Guid("A8D35F2D-B30B-454D-ABF7-D3D84834AB0C");
        public static readonly Guid ParentLocatorType = new Guid("B04AEFB7-D19E-4A81-B789-25B8E9445913");

        // BAT エントリの状態
        public const int PayloadNotPresent = 0;
        public const int PayloadUndefined = 1;
        public const int PayloadZero = 2;
        public const int PayloadUnmapped = 3;
        public const int PayloadFullyPresent = 6;
        public const int PayloadPartiallyPresent = 7;
        public const int SectorBitmapPresent = 6;

        public const uint SigHead = 0x64616568; // "head"
        public const uint SigRegi = 0x69676572; // "regi"
        public const uint SigLoge = 0x65676F6C; // "loge"
        public const uint SigZero = 0x6F72657A; // "zero"
        public const uint SigDesc = 0x63736564; // "desc"
        public const uint SigData = 0x61746164; // "data"
    }

    /// <summary>
    /// VHDX ヘッダの内容。
    /// </summary>
    internal sealed class VhdxHeader
    {
        public long FileOffset;
        public ulong SequenceNumber;
        public Guid FileWriteGuid;
        public Guid DataWriteGuid;
        public Guid LogGuid;
        public ushort LogVersion;
        public ushort Version;
        public uint LogLength;
        public ulong LogOffset;
        public byte[] Raw;
    }

    /// <summary>
    /// メタデータテーブルのエントリ。
    /// </summary>
    internal sealed class VhdxMetadataEntry
    {
        public Guid ItemId;
        public uint Offset;
        public uint Length;
        public uint Flags;
        public bool IsUser { get { return (Flags & 1) != 0; } }
        public bool IsVirtualDisk { get { return (Flags & 2) != 0; } }
        public bool IsRequired { get { return (Flags & 4) != 0; } }
    }

    /// <summary>
    /// VHDX イメージの読み取り。
    /// </summary>
    internal sealed class VhdxImage : IVirtualDiskImage
    {
        private readonly IRandomAccess file;
        private readonly Dictionary<long, ulong[]> batPageCache = new Dictionary<long, ulong[]>();
        private readonly LinkedList<long> batPageLru = new LinkedList<long>();
        private const int BatPageEntries = 8192; // 64KB
        private const int MaxBatPages = 256;
        private readonly Dictionary<long, byte[]> bitmapCache = new Dictionary<long, byte[]>();
        private readonly LinkedList<long> bitmapLru = new LinkedList<long>();
        private const int MaxBitmaps = 8;
        private long allocatedEstimate = -1;

        // ログ再生のオーバーレイ (4KB ページ単位)
        private readonly Dictionary<long, byte[]> overlayPages = new Dictionary<long, byte[]>();
        private readonly List<long[]> overlayZeroRanges = new List<long[]>();
        private long overlayMin = long.MaxValue, overlayMax = long.MinValue;
        private long effectiveFileLength;

        /// <summary>有効なヘッダ。</summary>
        public VhdxHeader Header { get; private set; }

        /// <summary>BAT 領域の位置。</summary>
        public long BatOffset { get; private set; }

        /// <summary>BAT 領域の長さ。</summary>
        public long BatLength { get; private set; }

        /// <summary>メタデータ領域の位置。</summary>
        public long MetadataOffset { get; private set; }

        /// <summary>メタデータ領域の長さ。</summary>
        public long MetadataLength { get; private set; }

        /// <summary>メタデータテーブルのエントリ一覧。</summary>
        public List<VhdxMetadataEntry> MetadataEntries { get; private set; }

        /// <summary>親ロケータのキーと値 (出現順)。</summary>
        public List<KeyValuePair<string, string>> ParentLocatorEntries { get; private set; }

        /// <summary>作成プログラム名 (ファイル識別子)。</summary>
        public string Creator { get; private set; }

        /// <summary>LeaveBlocksAllocated フラグ (固定サイズ VHDX)。</summary>
        public bool LeaveBlocksAllocated { get; private set; }

        /// <summary>チャンク比 (セクタビットマップ 1 個が担当するペイロードブロック数)。</summary>
        public long ChunkRatio { get; private set; }

        /// <summary>ペイロードブロック数。</summary>
        public long PayloadBlockCount { get; private set; }

        /// <summary>ログ再生で書き換えられる 4KB ページ (コピー先へ適用するため公開)。</summary>
        public IDictionary<long, byte[]> LogOverlayPages { get { return overlayPages; } }

        /// <summary>ログ再生でゼロ化される範囲 [開始, 終了)。</summary>
        public IList<long[]> LogZeroRanges { get { return overlayZeroRanges; } }

        /// <summary>ログ再生後のファイル長。</summary>
        public long EffectiveFileLength { get { return effectiveFileLength; } }

        /// <summary>ログ再生したエントリ数。</summary>
        public int ReplayedLogEntries { get; private set; }

        /// <summary>
        /// VHDX を開いて解析する。
        /// </summary>
        /// <param name="ra">ファイルの中身 (所有権を移す)</param>
        public VhdxImage(IRandomAccess ra)
        {
            file = ra;
            Name = ra.Name;
            try
            {
                Parse();
            }
            catch
            {
                ra.Dispose();
                throw;
            }
        }

        private void Parse()
        {
            effectiveFileLength = file.Length;
            byte[] ident = file.ReadBytes(0, 520);
            if (Encoding.ASCII.GetString(ident, 0, 8) != "vhdxfile")
                throw new InvalidDataException(Lang.T("VHDX の識別子がありません: ", "Not a VHDX file: ") + Name);
            Creator = BinaryUtil.ReadUtf16Z(ident, 8, 512);

            VhdxHeader h1 = ReadHeader(VhdxConst.HeaderOffset1);
            VhdxHeader h2 = ReadHeader(VhdxConst.HeaderOffset2);
            if (h1 == null && h2 == null)
                throw new InvalidDataException(Lang.T("VHDX ヘッダが 2 つとも壊れています: ", "Both VHDX headers are corrupt: ") + Name);
            if (h1 == null) Header = h2;
            else if (h2 == null) Header = h1;
            else Header = h1.SequenceNumber >= h2.SequenceNumber ? h1 : h2;
            if (Header.Version != 1)
                throw new InvalidDataException(Lang.T("未対応の VHDX バージョンです: ", "Unsupported VHDX version: ") + Header.Version + " " + Name);

            // ログ再生 (リージョンテーブル等もログで更新されうるので最初に行う)
            if (Header.LogGuid != Guid.Empty)
            {
                HadPendingLog = true;
                ReplayLog();
            }

            ReadRegionTable();
            ReadMetadata();

            // チャンク比とペイロードブロック数
            ChunkRatio = (long)((1L << 23) * LogicalSectorSize) / BlockSize;
            PayloadBlockCount = (VirtualSize + BlockSize - 1) / BlockSize;
            long needEntries;
            if (IsDifferencing)
            {
                long sbCount = (PayloadBlockCount + ChunkRatio - 1) / ChunkRatio;
                needEntries = sbCount * (ChunkRatio + 1);
            }
            else
            {
                needEntries = PayloadBlockCount + (PayloadBlockCount - 1) / ChunkRatio;
            }
            if (needEntries * 8 > BatLength + 8 * ChunkRatio)
                throw new InvalidDataException(Lang.T("BAT 領域が小さすぎます: ", "BAT region is too small: ") + Name);
        }

        private VhdxHeader ReadHeader(long offset)
        {
            byte[] b = new byte[VhdxConst.HeaderSize];
            ReadRaw(offset, b, 0, b.Length);
            if (BinaryUtil.U32(b, 0) != VhdxConst.SigHead) return null;
            uint crc = BinaryUtil.U32(b, 4);
            if (Crc32C.ComputeWithZeroedField(b, 0, b.Length, 4) != crc) return null;
            var h = new VhdxHeader();
            h.FileOffset = offset;
            h.SequenceNumber = BinaryUtil.U64(b, 8);
            h.FileWriteGuid = BinaryUtil.ReadGuid(b, 16);
            h.DataWriteGuid = BinaryUtil.ReadGuid(b, 32);
            h.LogGuid = BinaryUtil.ReadGuid(b, 48);
            h.LogVersion = BinaryUtil.U16(b, 64);
            h.Version = BinaryUtil.U16(b, 66);
            h.LogLength = BinaryUtil.U32(b, 68);
            h.LogOffset = BinaryUtil.U64(b, 72);
            h.Raw = b;
            return h;
        }

        private void ReadRegionTable()
        {
            byte[] rt = null;
            foreach (long off in new[] { VhdxConst.RegionTableOffset1, VhdxConst.RegionTableOffset2 })
            {
                byte[] b = new byte[VhdxConst.RegionTableSize];
                ReadRaw(off, b, 0, b.Length);
                if (BinaryUtil.U32(b, 0) != VhdxConst.SigRegi) continue;
                if (Crc32C.ComputeWithZeroedField(b, 0, b.Length, 4) != BinaryUtil.U32(b, 4)) continue;
                rt = b;
                break;
            }
            if (rt == null) throw new InvalidDataException(Lang.T("VHDX リージョンテーブルが壊れています: ", "VHDX region table is corrupt: ") + Name);
            uint count = BinaryUtil.U32(rt, 8);
            if (count > 2047) throw new InvalidDataException("VHDX region count invalid: " + Name);
            bool hasBat = false, hasMeta = false;
            for (int i = 0; i < count; i++)
            {
                int o = 16 + i * 32;
                Guid g = BinaryUtil.ReadGuid(rt, o);
                long fo = (long)BinaryUtil.U64(rt, o + 16);
                long len = BinaryUtil.U32(rt, o + 24);
                bool required = (BinaryUtil.U32(rt, o + 28) & 1) != 0;
                if (g == VhdxConst.BatRegion) { BatOffset = fo; BatLength = len; hasBat = true; }
                else if (g == VhdxConst.MetadataRegion) { MetadataOffset = fo; MetadataLength = len; hasMeta = true; }
                else if (required)
                    throw new InvalidDataException(Lang.T("未知の必須リージョンがあります: ", "Unknown required region: ") + g + " " + Name);
            }
            if (!hasBat || !hasMeta) throw new InvalidDataException("VHDX BAT/metadata region missing: " + Name);
        }

        private void ReadMetadata()
        {
            byte[] tbl = new byte[64 * 1024];
            ReadRaw(MetadataOffset, tbl, 0, tbl.Length);
            if (Encoding.ASCII.GetString(tbl, 0, 8) != "metadata")
                throw new InvalidDataException(Lang.T("VHDX メタデータ表が壊れています: ", "VHDX metadata table is corrupt: ") + Name);
            int count = BinaryUtil.U16(tbl, 10);
            if (count > 2047) throw new InvalidDataException("VHDX metadata count invalid: " + Name);
            MetadataEntries = new List<VhdxMetadataEntry>();
            bool hasFp = false, hasSize = false, hasLss = false;
            ParentLocatorEntries = new List<KeyValuePair<string, string>>();
            PhysicalSectorSize = 512;
            for (int i = 0; i < count; i++)
            {
                int o = 32 + i * 32;
                var e = new VhdxMetadataEntry
                {
                    ItemId = BinaryUtil.ReadGuid(tbl, o),
                    Offset = BinaryUtil.U32(tbl, o + 16),
                    Length = BinaryUtil.U32(tbl, o + 20),
                    Flags = BinaryUtil.U32(tbl, o + 24),
                };
                MetadataEntries.Add(e);
                if (e.Length > MetadataLength || e.Offset > MetadataLength - e.Length)
                    throw new InvalidDataException("VHDX metadata item out of range: " + Name);
                byte[] item = new byte[e.Length];
                if (e.Length > 0) ReadRaw(MetadataOffset + e.Offset, item, 0, item.Length);
                if (e.ItemId == VhdxConst.FileParameters)
                {
                    BlockSize = (int)BinaryUtil.U32(item, 0);
                    uint flags = BinaryUtil.U32(item, 4);
                    LeaveBlocksAllocated = (flags & 1) != 0;
                    IsDifferencing = (flags & 2) != 0;
                    hasFp = true;
                }
                else if (e.ItemId == VhdxConst.VirtualDiskSize) { VirtualSize = (long)BinaryUtil.U64(item, 0); hasSize = true; }
                else if (e.ItemId == VhdxConst.Page83Data) { VirtualDiskId = BinaryUtil.ReadGuid(item, 0); }
                else if (e.ItemId == VhdxConst.LogicalSectorSize) { LogicalSectorSize = (int)BinaryUtil.U32(item, 0); hasLss = true; }
                else if (e.ItemId == VhdxConst.PhysicalSectorSize) { PhysicalSectorSize = (int)BinaryUtil.U32(item, 0); }
                else if (e.ItemId == VhdxConst.ParentLocator) { ParseParentLocator(item); }
                else if (e.IsRequired)
                {
                    throw new InvalidDataException(Lang.T("未知の必須メタデータがあります: ", "Unknown required metadata item: ") + e.ItemId + " " + Name);
                }
            }
            if (!hasFp || !hasSize || !hasLss)
                throw new InvalidDataException(Lang.T("VHDX の必須メタデータが不足しています: ", "Required VHDX metadata missing: ") + Name);
            if (BlockSize < 1024 * 1024 || BlockSize > 256 * 1024 * 1024 || (BlockSize & (BlockSize - 1)) != 0)
                throw new InvalidDataException("VHDX block size invalid: " + BlockSize + " " + Name);
            if (LogicalSectorSize != 512 && LogicalSectorSize != 4096)
                throw new InvalidDataException("VHDX logical sector size invalid: " + LogicalSectorSize + " " + Name);
            if (IsDifferencing && ParentLocatorEntries.Count == 0)
                throw new InvalidDataException(Lang.T("差分 VHDX に親ロケータがありません: ", "Differencing VHDX has no parent locator: ") + Name);
        }

        private void ParseParentLocator(byte[] item)
        {
            if (item.Length < 20) return;
            Guid type = BinaryUtil.ReadGuid(item, 0);
            int count = BinaryUtil.U16(item, 18);
            if (type != VhdxConst.ParentLocatorType)
                throw new InvalidDataException(Lang.T("未対応の親ロケータ形式: ", "Unsupported parent locator type: ") + type + " " + Name);
            for (int i = 0; i < count; i++)
            {
                int o = 20 + i * 12;
                if (o + 12 > item.Length) break;
                int ko = (int)BinaryUtil.U32(item, o);
                int vo = (int)BinaryUtil.U32(item, o + 4);
                int kl = BinaryUtil.U16(item, o + 8);
                int vl = BinaryUtil.U16(item, o + 10);
                if (ko < 0 || vo < 0 || ko + kl > item.Length || vo + vl > item.Length) continue;
                string k = Encoding.Unicode.GetString(item, ko, kl);
                string v = Encoding.Unicode.GetString(item, vo, vl);
                ParentLocatorEntries.Add(new KeyValuePair<string, string>(k, v));
            }
        }

        /// <summary>親ロケータの値を取得する (無ければ null)。</summary>
        public string GetParentLocatorValue(string key)
        {
            foreach (var kv in ParentLocatorEntries)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            }
            return null;
        }

        // ===================== ログ再生 =====================

        private sealed class LogEntry
        {
            public long Position;
            public uint Length;
            public uint Tail;
            public ulong Sequence;
            public byte[] Raw;
            public ulong FlushedFileOffset;
            public ulong LastFileOffset;
        }

        private LogEntry TryReadLogEntry(long logOffset, long logLength, long pos)
        {
            byte[] hdr = new byte[64];
            ReadRawFromFile(logOffset + pos, hdr, 0, 64);
            if (BinaryUtil.U32(hdr, 0) != VhdxConst.SigLoge) return null;
            uint length = BinaryUtil.U32(hdr, 8);
            if (length < 4096 || length % 4096 != 0 || length > logLength) return null;
            byte[] raw = new byte[length];
            // 循環バッファの末尾をまたぐ場合に対応
            long first = Math.Min(length, logLength - pos);
            ReadRawFromFile(logOffset + pos, raw, 0, (int)first);
            if (first < length) ReadRawFromFile(logOffset, raw, (int)first, (int)(length - first));
            if (Crc32C.ComputeWithZeroedField(raw, 0, raw.Length, 4) != BinaryUtil.U32(raw, 4)) return null;
            Guid logGuid = BinaryUtil.ReadGuid(raw, 32);
            if (logGuid != Header.LogGuid) return null;
            var e = new LogEntry
            {
                Position = pos,
                Length = length,
                Tail = BinaryUtil.U32(raw, 12),
                Sequence = BinaryUtil.U64(raw, 16),
                Raw = raw,
                FlushedFileOffset = BinaryUtil.U64(raw, 48),
                LastFileOffset = BinaryUtil.U64(raw, 56),
            };
            uint descCount = BinaryUtil.U32(raw, 24);
            long descBytes = BinaryUtil.RoundUp(64 + 32L * descCount, 4096);
            if (descBytes > length) return null;
            // 記述子とデータセクタのシーケンス番号を検証
            int dataIndex = 0;
            for (int i = 0; i < descCount; i++)
            {
                int d = 64 + i * 32;
                uint sig = BinaryUtil.U32(raw, d);
                if (sig == VhdxConst.SigZero)
                {
                    if (BinaryUtil.U64(raw, d + 24) != e.Sequence) return null;
                }
                else if (sig == VhdxConst.SigDesc)
                {
                    if (BinaryUtil.U64(raw, d + 24) != e.Sequence) return null;
                    long so = descBytes + dataIndex * 4096L;
                    if (so + 4096 > length) return null;
                    if (BinaryUtil.U32(raw, (int)so) != VhdxConst.SigData) return null;
                    ulong seqHigh = BinaryUtil.U32(raw, (int)so + 4);
                    ulong seqLow = BinaryUtil.U32(raw, (int)so + 4092);
                    if (((seqHigh << 32) | seqLow) != e.Sequence) return null;
                    dataIndex++;
                }
                else return null;
            }
            return e;
        }

        /// <summary>
        /// ログを検索し、最新の有効なシーケンスをオーバーレイとして再生する。
        /// </summary>
        private void ReplayLog()
        {
            if (Header.LogVersion != 0)
                throw new InvalidDataException(Lang.T("未対応の VHDX ログ形式です: ", "Unsupported VHDX log version: ") + Name);
            long logOffset = (long)Header.LogOffset;
            long logLength = Header.LogLength;
            if (logLength <= 0 || logOffset + logLength > file.Length)
                throw new InvalidDataException(Lang.T("VHDX ログ領域が不正です: ", "Invalid VHDX log region: ") + Name);

            List<LogEntry> best = null;
            ulong bestSeq = 0;
            for (long pos = 0; pos < logLength; pos += 4096)
            {
                LogEntry e = TryReadLogEntry(logOffset, logLength, pos);
                if (e == null) continue;
                var seq = new List<LogEntry> { e };
                LogEntry cur = e;
                while (seq.Count <= logLength / 4096)
                {
                    long next = (cur.Position + cur.Length) % logLength;
                    LogEntry n = TryReadLogEntry(logOffset, logLength, next);
                    if (n == null || n.Sequence != cur.Sequence + 1) break;
                    seq.Add(n);
                    cur = n;
                }
                // 先頭 (Tail) がこの連続列内にある場合のみ有効なシーケンス
                int tailIdx = seq.FindIndex(x => x.Position == cur.Tail);
                if (tailIdx < 0) continue;
                if (best == null || cur.Sequence > bestSeq)
                {
                    best = seq.GetRange(tailIdx, seq.Count - tailIdx);
                    bestSeq = cur.Sequence;
                }
            }
            if (best == null)
            {
                // 有効なログエントリが無い: 仕様上は破損扱いだが、未書き込みのまま LogGuid だけ設定された状態と
                // 区別できないため、警告の上で「再生すべき内容無し」として続行する
                Log.Warn(Lang.T("VHDX ヘッダにログ ID があるのに有効なログエントリがありません (ログ無しとして続行): ",
                    "VHDX header has a log GUID but no valid log entries (continuing as if the log were empty): ") + Name);
                return;
            }
            LogEntry headEntry = best[best.Count - 1];
            if ((long)headEntry.FlushedFileOffset > file.Length)
                throw new InvalidDataException(Lang.T("VHDX ファイルが切り詰められています (FlushedFileOffset 不足): ", "VHDX file is truncated (FlushedFileOffset): ") + Name);
            foreach (LogEntry e in best) ApplyLogEntry(e);
            effectiveFileLength = Math.Max(file.Length, (long)headEntry.LastFileOffset);
            ReplayedLogEntries = best.Count;
        }

        private void ApplyLogEntry(LogEntry e)
        {
            byte[] raw = e.Raw;
            uint descCount = BinaryUtil.U32(raw, 24);
            long descBytes = BinaryUtil.RoundUp(64 + 32L * descCount, 4096);
            int dataIndex = 0;
            for (int i = 0; i < descCount; i++)
            {
                int d = 64 + i * 32;
                uint sig = BinaryUtil.U32(raw, d);
                if (sig == VhdxConst.SigZero)
                {
                    long zlen = (long)BinaryUtil.U64(raw, d + 8);
                    long fo = (long)BinaryUtil.U64(raw, d + 16);
                    // 既存のページを消してゼロ範囲として登録
                    var remove = new List<long>();
                    foreach (long k in overlayPages.Keys) if (k >= fo && k < fo + zlen) remove.Add(k);
                    foreach (long k in remove) overlayPages.Remove(k);
                    overlayZeroRanges.Add(new[] { fo, fo + zlen });
                    overlayMin = Math.Min(overlayMin, fo); overlayMax = Math.Max(overlayMax, fo + zlen);
                }
                else
                {
                    long so = descBytes + dataIndex * 4096L;
                    long fo = (long)BinaryUtil.U64(raw, d + 16);
                    byte[] page = new byte[4096];
                    // 先頭 8 バイト = LeadingBytes, 中央 4084 バイト = データセクタ, 末尾 4 バイト = TrailingBytes
                    Buffer.BlockCopy(raw, d + 8, page, 0, 8);
                    Buffer.BlockCopy(raw, (int)so + 8, page, 8, 4084);
                    Buffer.BlockCopy(raw, d + 4, page, 4092, 4);
                    overlayPages[fo] = page;
                    overlayMin = Math.Min(overlayMin, fo); overlayMax = Math.Max(overlayMax, fo + 4096);
                    dataIndex++;
                }
            }
        }

        // ===================== 低レベル読み込み =====================

        /// <summary>ファイルを直接読む (ログ適用前, EOF 超過は 0)。</summary>
        private void ReadRawFromFile(long position, byte[] buffer, int offset, int count)
        {
            file.ReadZeroPadded(position, buffer, offset, count);
        }

        /// <summary>ログ再生のオーバーレイを考慮してファイルを読む。</summary>
        public void ReadRaw(long position, byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            if (overlayMin == long.MaxValue || position + count <= overlayMin || position >= overlayMax)
            {
                ReadRawFromFile(position, buffer, offset, count);
                return;
            }
            // オーバーレイと重なる場合は 4KB ページ単位で処理する
            long pos = position;
            int done = 0;
            while (done < count)
            {
                long page = pos & ~4095L;
                int inPage = (int)(pos - page);
                int n = Math.Min(4096 - inPage, count - done);
                byte[] p;
                if (overlayPages.TryGetValue(page, out p))
                {
                    Buffer.BlockCopy(p, inPage, buffer, offset + done, n);
                }
                else if (IsInZeroRange(page))
                {
                    Array.Clear(buffer, offset + done, n);
                }
                else
                {
                    ReadRawFromFile(pos, buffer, offset + done, n);
                }
                pos += n; done += n;
            }
        }

        private bool IsInZeroRange(long page)
        {
            foreach (long[] r in overlayZeroRanges)
            {
                if (page >= r[0] && page < r[1]) return true;
            }
            return false;
        }

        // ===================== BAT =====================

        /// <summary>BAT エントリを読む (キャッシュ付き)。</summary>
        public ulong GetBatEntry(long index)
        {
            long page = index / BatPageEntries;
            ulong[] entries;
            if (!batPageCache.TryGetValue(page, out entries))
            {
                byte[] b = new byte[BatPageEntries * 8];
                long pos = BatOffset + page * BatPageEntries * 8L;
                int len = (int)Math.Min(b.Length, Math.Max(0, BatOffset + BatLength - pos));
                if (len > 0) ReadRaw(pos, b, 0, len);
                entries = new ulong[BatPageEntries];
                for (int i = 0; i < BatPageEntries; i++) entries[i] = BinaryUtil.U64(b, i * 8);
                batPageCache[page] = entries;
                batPageLru.AddFirst(page);
                if (batPageLru.Count > MaxBatPages)
                {
                    long old = batPageLru.Last.Value;
                    batPageLru.RemoveLast();
                    batPageCache.Remove(old);
                }
            }
            return entries[index % BatPageEntries];
        }

        /// <summary>ペイロードブロックの BAT エントリ。</summary>
        public ulong GetPayloadEntry(long blockIndex)
        {
            return GetBatEntry(blockIndex + blockIndex / ChunkRatio);
        }

        /// <summary>チャンクのセクタビットマップ BAT エントリ。</summary>
        public ulong GetSectorBitmapEntry(long chunkIndex)
        {
            return GetBatEntry(chunkIndex * (ChunkRatio + 1) + ChunkRatio);
        }

        private byte[] GetSectorBitmap(long chunkIndex)
        {
            byte[] bm;
            if (bitmapCache.TryGetValue(chunkIndex, out bm)) return bm;
            ulong e = GetSectorBitmapEntry(chunkIndex);
            int state = (int)(e & 7);
            if (state == VhdxConst.SectorBitmapPresent)
            {
                bm = new byte[VhdxConst.OneMb];
                ReadRaw((long)(e >> 20) * VhdxConst.OneMb, bm, 0, bm.Length);
            }
            else
            {
                bm = null; // ビットマップ無し = 全セクタ親参照
            }
            bitmapCache[chunkIndex] = bm;
            bitmapLru.AddFirst(chunkIndex);
            if (bitmapLru.Count > MaxBitmaps)
            {
                long old = bitmapLru.Last.Value;
                bitmapLru.RemoveLast();
                bitmapCache.Remove(old);
            }
            return bm;
        }

        // ===================== IVirtualDiskImage =====================

        /// <inheritdoc/>
        public string Name { get; private set; }

        /// <inheritdoc/>
        public VirtualDiskFormat Format { get { return VirtualDiskFormat.Vhdx; } }

        /// <inheritdoc/>
        public string FormatDescription
        {
            get
            {
                string t = IsDifferencing ? Lang.T("差分", "differencing") : (LeaveBlocksAllocated ? Lang.T("固定", "fixed") : Lang.T("可変", "dynamic"));
                return "VHDX (" + t + ")";
            }
        }

        /// <inheritdoc/>
        public long VirtualSize { get; private set; }

        /// <inheritdoc/>
        public int LogicalSectorSize { get; private set; }

        /// <inheritdoc/>
        public int PhysicalSectorSize { get; private set; }

        /// <inheritdoc/>
        public int BlockSize { get; private set; }

        /// <inheritdoc/>
        public bool IsDifferencing { get; private set; }

        /// <inheritdoc/>
        public bool IsFixed { get { return LeaveBlocksAllocated && !IsDifferencing; } }

        /// <inheritdoc/>
        public Guid IdentityGuid { get { return Header.DataWriteGuid; } }

        /// <inheritdoc/>
        public Guid ParentIdentityGuid
        {
            get
            {
                string v = GetParentLocatorValue("parent_linkage");
                Guid g;
                if (v != null && Guid.TryParse(v, out g)) return g;
                return Guid.Empty;
            }
        }

        /// <summary>parent_linkage2 (存在すれば)。</summary>
        public Guid ParentIdentityGuid2
        {
            get
            {
                string v = GetParentLocatorValue("parent_linkage2");
                Guid g;
                if (v != null && Guid.TryParse(v, out g)) return g;
                return Guid.Empty;
            }
        }

        /// <inheritdoc/>
        public Guid VirtualDiskId { get; private set; }

        /// <inheritdoc/>
        public IList<string> ParentPathCandidates
        {
            get
            {
                var list = new List<string>();
                foreach (string k in new[] { "relative_path", "absolute_win32_path", "volume_path" })
                {
                    string v = GetParentLocatorValue(k);
                    if (!string.IsNullOrEmpty(v)) list.Add(v);
                }
                return list;
            }
        }

        /// <inheritdoc/>
        public bool HadPendingLog { get; private set; }

        /// <inheritdoc/>
        public long FileLength { get { return file.Length; } }

        /// <inheritdoc/>
        public IRandomAccess RawFile { get { return file; } }

        /// <inheritdoc/>
        public long AllocatedBytesEstimate
        {
            get
            {
                if (allocatedEstimate < 0 && BatLength > 16L * 1024 * 1024)
                {
                    // BAT が巨大 (仮想サイズが非常に大きい等) な場合は全体を読まず、ファイルサイズから
                    // ヘッダ・ログ・メタデータ・BAT 領域を引いた値を割り当て量の見積りとする (解析を高速にするため)
                    long overhead = BatLength + MetadataLength + (long)Header.LogLength + 1024L * 1024;
                    allocatedEstimate = Math.Max(0, Math.Min(VirtualSize, FileLength - overhead));
                }
                if (allocatedEstimate < 0)
                {
                    long n = 0;
                    for (long b = 0; b < PayloadBlockCount; b++)
                    {
                        int s = (int)(GetPayloadEntry(b) & 7);
                        if (s == VhdxConst.PayloadFullyPresent || s == VhdxConst.PayloadPartiallyPresent) n++;
                    }
                    allocatedEstimate = n * BlockSize;
                }
                return allocatedEstimate;
            }
        }

        /// <summary>
        /// BAT 状態から読み取り時の種類を決める (MS-VHDX 2.5.1.1)。
        /// </summary>
        private RunKind KindForState(int state)
        {
            switch (state)
            {
                case VhdxConst.PayloadNotPresent:
                    // 差分: 親を参照 (SHOULD be inspected) / 非差分: 内容不定 → 0 を返す
                    return IsDifferencing ? RunKind.Parent : RunKind.Zero;
                case VhdxConst.PayloadUndefined:
                case VhdxConst.PayloadUnmapped:
                case VhdxConst.PayloadZero:
                    // 全形式共通: 親は参照しない。UNDEFINED/UNMAPPED は 0 または以前の内容でよく、ZERO は 0 必須。
                    // (MS-VHDX 2.5.1.1, Microsoft openvmm の実装と同じ扱い)
                    return RunKind.Zero;
                case VhdxConst.PayloadFullyPresent:
                    return RunKind.Data;
                default:
                    throw new InvalidDataException(Lang.T("不正な BAT 状態です: ", "Invalid BAT state: ") + state + " " + Name);
            }
        }

        /// <inheritdoc/>
        public long GetRun(long offset, long maxLength, out RunKind kind, out long fileOffset)
        {
            fileOffset = 0;
            long blockIndex = offset / BlockSize;
            long inBlock = offset - blockIndex * BlockSize;
            long maxInBlock = Math.Min(maxLength, BlockSize - inBlock);
            maxInBlock = Math.Min(maxInBlock, VirtualSize - offset);
            if (maxInBlock <= 0) { kind = RunKind.Zero; return Math.Max(1, maxLength); }
            ulong entry = GetPayloadEntry(blockIndex);
            int state = (int)(entry & 7);
            long blockFileOffset = (long)(entry >> 20) * VhdxConst.OneMb;
            if (state == VhdxConst.PayloadPartiallyPresent)
            {
                if (!IsDifferencing)
                    throw new InvalidDataException(Lang.T("非差分 VHDX に部分ブロックがあります: ", "Partially present block in non-differencing VHDX: ") + Name);
                // セクタビットマップで判定
                long sector = offset / LogicalSectorSize;
                long chunk = sector >> 23;
                byte[] bm = GetSectorBitmap(chunk);
                long bit = sector - (chunk << 23);
                long sectorsAvail = maxInBlock / LogicalSectorSize;
                if (sectorsAvail <= 0) sectorsAvail = 1;
                if (bm == null)
                {
                    kind = RunKind.Parent;
                    return sectorsAvail * LogicalSectorSize;
                }
                bool first = (bm[bit >> 3] & (1 << (int)(bit & 7))) != 0;
                long n = 1;
                while (n < sectorsAvail)
                {
                    long b2 = bit + n;
                    bool v = (bm[b2 >> 3] & (1 << (int)(b2 & 7))) != 0;
                    if (v != first) break;
                    n++;
                }
                kind = first ? RunKind.Data : RunKind.Parent;
                if (first) fileOffset = blockFileOffset + inBlock;
                // セクタ境界に合わない開始位置の端数を考慮
                long startInSector = offset - sector * LogicalSectorSize;
                return n * LogicalSectorSize - startInSector;
            }
            kind = KindForState(state);
            if (kind == RunKind.Data) fileOffset = blockFileOffset + inBlock;
            return maxInBlock;
        }

        /// <inheritdoc/>
        public void ReadFileData(long fileOffset, byte[] buffer, int bufferOffset, int count)
        {
            ReadRaw(fileOffset, buffer, bufferOffset, count);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            file.Dispose();
        }
    }
}
