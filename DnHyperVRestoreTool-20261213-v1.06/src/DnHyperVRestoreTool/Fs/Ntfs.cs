// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Fs/Ntfs.cs
// 目的: NTFS ボリュームを OS のマウント無しで読み取り専用で解析し、ディレクトリ一覧とファイル読み取りを提供する。
// 仕様・方針:
//   - ブートセクタ → $MFT (レコード 0) のランリスト → 各 MFT レコード (fixup 適用) を読む。
//   - 断片化の激しい大きなファイル (数 GB の VHDX) のための $ATTRIBUTE_LIST と複数エクステントの $DATA に対応。
//   - スパース (疎) ラン、初期化済みサイズ超過部分 (0 扱い)、LZNT1 圧縮属性に対応。暗号化 (EFS) は未対応 (エラー)。
//   - ディレクトリは $I30 インデックス ($INDEX_ROOT / $INDEX_ALLOCATION) を B+ 木として辿る。
//     インデックスが壊れている場合は MFT 全走査で親子関係を作る代替手段に切り替える。
//   - WSB のイメージ内ボリュームでは対象外ファイルのブロックが含まれないため、読めないデータは 0 になる点に注意。
// 注意: 書き込み機能は持たない。名前比較は大文字小文字を区別しない (Windows と同様)。
//   - v1.06: インデックスからの一覧の失敗 (MFT 全走査への切り替え) と、MFT レコードの読み取りの失敗を ScanIssues に記録する (従来は記録なし)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:48 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// NTFS のラン (連続領域)。
    /// </summary>
    internal sealed class NtfsRun
    {
        /// <summary>開始 VCN。</summary>
        public long Vcn;
        /// <summary>LCN (-1 はスパース)。</summary>
        public long Lcn;
        /// <summary>クラスタ数。</summary>
        public long Length;
    }

    /// <summary>
    /// NTFS の属性。
    /// </summary>
    internal sealed class NtfsAttribute
    {
        public uint Type;
        public string Name = "";
        public bool NonResident;
        public ushort Flags;
        public ushort Id;
        public byte[] ResidentValue;
        public long StartVcn;
        public long LastVcn;
        public int CompressionUnit;
        public long AllocatedSize;
        public long DataSize;
        public long InitializedSize;
        public List<NtfsRun> Runs = new List<NtfsRun>();
        public bool IsCompressed { get { return (Flags & 0x0001) != 0; } }
        public bool IsEncrypted { get { return (Flags & 0x4000) != 0; } }
    }

    /// <summary>
    /// ディレクトリエントリ。
    /// </summary>
    internal sealed class NtfsDirEntry
    {
        /// <summary>名前。</summary>
        public string Name;
        /// <summary>MFT レコード番号。</summary>
        public long RecordNumber;
        /// <summary>ディレクトリなら true。</summary>
        public bool IsDirectory;
        /// <summary>サイズ (インデックス上の値。概算)。</summary>
        public long Size;
        /// <summary>更新日時 (UTC)。</summary>
        public DateTime? ModifiedUtc;
    }

    /// <summary>
    /// NTFS ボリューム。
    /// </summary>
    internal sealed class NtfsVolume : IDisposable
    {
        private const uint AttrAttributeList = 0x20;
        private const uint AttrFileName = 0x30;
        private const uint AttrData = 0x80;
        private const uint AttrIndexRoot = 0x90;
        private const uint AttrIndexAllocation = 0xA0;
        private const long RootRecord = 5;

        private readonly IRandomAccess volume;
        private readonly bool ownsVolume;
        private List<NtfsRun> mftRuns;
        private long mftDataSize;
        private readonly Dictionary<long, List<NtfsDirEntry>> dirCache = new Dictionary<long, List<NtfsDirEntry>>();
        private Dictionary<long, List<NtfsDirEntry>> scannedTree;

        /// <summary>セクタサイズ。</summary>
        public int BytesPerSector { get; private set; }
        /// <summary>クラスタサイズ。</summary>
        public int ClusterSize { get; private set; }
        /// <summary>MFT レコードサイズ。</summary>
        public int MftRecordSize { get; private set; }
        /// <summary>インデックスレコードサイズ。</summary>
        public int IndexRecordSize { get; private set; }
        /// <summary>ボリュームの全クラスタ数。</summary>
        public long TotalClusters { get; private set; }
        /// <summary>表示名。</summary>
        public string Name { get; private set; }

        /// <summary>
        /// ボリュームを開く。
        /// </summary>
        /// <param name="vol">ボリュームの中身 (パーティション)</param>
        /// <param name="name">表示名</param>
        /// <param name="owns">Dispose 時に vol も閉じるか</param>
        public NtfsVolume(IRandomAccess vol, string name, bool owns)
        {
            volume = vol; ownsVolume = owns; Name = name;
            byte[] bs = vol.ReadBytes(0, 512);
            if (Encoding.ASCII.GetString(bs, 3, 8) != "NTFS    ")
                throw new InvalidDataException(Lang.T("NTFS ではありません: ", "Not an NTFS volume: ") + name);
            BytesPerSector = BinaryUtil.U16(bs, 11);
            int spc = bs[13];
            if (spc > 0x80) spc = 1 << (256 - spc);
            ClusterSize = BytesPerSector * spc;
            if (BytesPerSector < 256 || ClusterSize <= 0 || ClusterSize > 2 * 1024 * 1024)
                throw new InvalidDataException("NTFS boot sector invalid: " + name);
            TotalClusters = BinaryUtil.I64(bs, 40) / spc;
            long mftLcn = BinaryUtil.I64(bs, 48);
            MftRecordSize = SizeFromClustersField((sbyte)bs[64]);
            IndexRecordSize = SizeFromClustersField((sbyte)bs[68]);
            if (MftRecordSize < 256 || MftRecordSize > 65536) throw new InvalidDataException("NTFS MFT record size invalid: " + name);

            // $MFT 自身のレコード 0 を読んで $DATA のランリストを得る
            mftRuns = new List<NtfsRun> { new NtfsRun { Vcn = 0, Lcn = mftLcn, Length = Math.Max(1, (MftRecordSize * 16L + ClusterSize - 1) / ClusterSize) } };
            mftDataSize = MftRecordSize * 16L;
            byte[] rec0 = ReadMftRecordRaw(0);
            if (rec0 == null) throw new InvalidDataException(Lang.T("$MFT レコードが読めません: ", "Cannot read the $MFT record: ") + name);
            List<NtfsAttribute> attrs = ParseAttributes(rec0, 0);
            NtfsAttribute data0 = attrs.Find(a => a.Type == AttrData && a.Name.Length == 0 && a.StartVcn == 0);
            if (data0 == null || !data0.NonResident) throw new InvalidDataException("$MFT $DATA not found: " + name);
            mftRuns = new List<NtfsRun>(data0.Runs);
            mftDataSize = data0.DataSize;
            // $MFT が属性リストを持つ (極度の断片化) 場合は他のエクステントも追加する
            NtfsAttribute al = attrs.Find(a => a.Type == AttrAttributeList);
            if (al != null)
            {
                List<NtfsAttribute> all = GetAttributes(0);
                NtfsAttribute merged = MergeDataExtents(all, "");
                if (merged != null) { mftRuns = merged.Runs; mftDataSize = merged.DataSize; }
            }
        }

        private int SizeFromClustersField(sbyte v)
        {
            if (v < 0) return 1 << (-v);
            return v * ClusterSize;
        }

        // ===================== MFT レコード =====================

        /// <summary>MFT レコード数。</summary>
        public long MftRecordCount { get { return mftDataSize / MftRecordSize; } }

        /// <summary>
        /// MFT レコードを読み fixup を適用する。使用中でない/壊れている場合は null。
        /// </summary>
        public byte[] ReadMftRecordRaw(long number)
        {
            long pos = number * MftRecordSize;
            if (pos + MftRecordSize > mftDataSize) return null;
            byte[] b = new byte[MftRecordSize];
            ReadRuns(mftRuns, pos, b, 0, MftRecordSize, long.MaxValue);
            if (Encoding.ASCII.GetString(b, 0, 4) != "FILE") return null;
            if (!ApplyFixup(b, MftRecordSize)) return null;
            ushort flags = BinaryUtil.U16(b, 22);
            if ((flags & 1) == 0) return null; // 未使用
            return b;
        }

        private static bool ApplyFixup(byte[] b, int size)
        {
            int usaOffset = BinaryUtil.U16(b, 4);
            int usaCount = BinaryUtil.U16(b, 6);
            if (usaCount < 2 || usaOffset + usaCount * 2 > size) return false;
            int stride = size / (usaCount - 1);
            ushort usn = BinaryUtil.U16(b, usaOffset);
            for (int i = 1; i < usaCount; i++)
            {
                int end = i * stride - 2;
                if (end + 2 > size) return false;
                if (BinaryUtil.U16(b, end) != usn) return false;
                b[end] = b[usaOffset + i * 2];
                b[end + 1] = b[usaOffset + i * 2 + 1];
            }
            return true;
        }

        /// <summary>レコード内の属性を解析する。</summary>
        private List<NtfsAttribute> ParseAttributes(byte[] rec, long recordNumber)
        {
            var list = new List<NtfsAttribute>();
            int p = BinaryUtil.U16(rec, 20);
            int used = (int)Math.Min(BinaryUtil.U32(rec, 24), (uint)rec.Length);
            while (p + 16 <= used)
            {
                uint type = BinaryUtil.U32(rec, p);
                if (type == 0xFFFFFFFF) break;
                int len = (int)BinaryUtil.U32(rec, p + 4);
                if (len < 16 || p + len > rec.Length) break;
                var a = new NtfsAttribute
                {
                    Type = type,
                    NonResident = rec[p + 8] != 0,
                    Flags = BinaryUtil.U16(rec, p + 12),
                    Id = BinaryUtil.U16(rec, p + 14),
                };
                int nameLen = rec[p + 9];
                int nameOff = BinaryUtil.U16(rec, p + 10);
                if (nameLen > 0 && p + nameOff + nameLen * 2 <= rec.Length) a.Name = Encoding.Unicode.GetString(rec, p + nameOff, nameLen * 2);
                if (!a.NonResident)
                {
                    int vlen = (int)BinaryUtil.U32(rec, p + 16);
                    int voff = BinaryUtil.U16(rec, p + 20);
                    if (voff + vlen > len) vlen = Math.Max(0, len - voff);
                    a.ResidentValue = new byte[vlen];
                    Buffer.BlockCopy(rec, p + voff, a.ResidentValue, 0, vlen);
                    a.DataSize = vlen; a.InitializedSize = vlen; a.AllocatedSize = vlen;
                }
                else
                {
                    a.StartVcn = BinaryUtil.I64(rec, p + 16);
                    a.LastVcn = BinaryUtil.I64(rec, p + 24);
                    int runOff = BinaryUtil.U16(rec, p + 32);
                    a.CompressionUnit = BinaryUtil.U16(rec, p + 34);
                    a.AllocatedSize = BinaryUtil.I64(rec, p + 40);
                    a.DataSize = BinaryUtil.I64(rec, p + 48);
                    a.InitializedSize = BinaryUtil.I64(rec, p + 56);
                    a.Runs = DecodeRuns(rec, p + runOff, p + len, a.StartVcn);
                }
                list.Add(a);
                p += len;
            }
            return list;
        }

        /// <summary>ランリストをデコードする (VCN は絶対値)。</summary>
        private static List<NtfsRun> DecodeRuns(byte[] b, int p, int end, long startVcn)
        {
            var runs = new List<NtfsRun>();
            long vcn = startVcn;
            long lcn = 0;
            while (p < end && b[p] != 0)
            {
                int h = b[p++];
                int lenSize = h & 0xF;
                int offSize = h >> 4;
                if (lenSize == 0 || lenSize > 8 || offSize > 8 || p + lenSize + offSize > end) break;
                long length = 0;
                for (int i = 0; i < lenSize; i++) length |= (long)b[p + i] << (8 * i);
                p += lenSize;
                if (offSize == 0)
                {
                    runs.Add(new NtfsRun { Vcn = vcn, Lcn = -1, Length = length });
                }
                else
                {
                    long delta = 0;
                    for (int i = 0; i < offSize; i++) delta |= (long)b[p + i] << (8 * i);
                    // 符号拡張
                    if ((b[p + offSize - 1] & 0x80) != 0 && offSize < 8) delta |= -1L << (8 * offSize);
                    p += offSize;
                    lcn += delta;
                    runs.Add(new NtfsRun { Vcn = vcn, Lcn = lcn, Length = length });
                }
                vcn += length;
            }
            return runs;
        }

        /// <summary>
        /// ファイルの全属性を取得する ($ATTRIBUTE_LIST がある場合は拡張レコードの属性も含める)。
        /// </summary>
        public List<NtfsAttribute> GetAttributes(long recordNumber)
        {
            byte[] rec = ReadMftRecordRaw(recordNumber);
            if (rec == null) return null;
            List<NtfsAttribute> attrs = ParseAttributes(rec, recordNumber);
            NtfsAttribute al = attrs.Find(a => a.Type == AttrAttributeList);
            if (al == null) return attrs;
            byte[] alv = ReadAttributeValue(al);
            var others = new List<long>();
            int p = 0;
            while (p + 26 <= alv.Length)
            {
                int len = BinaryUtil.U16(alv, p + 4);
                if (len < 26) break;
                long reference = (long)(BinaryUtil.U64(alv, p + 16) & 0x0000FFFFFFFFFFFFUL);
                if (reference != recordNumber && !others.Contains(reference)) others.Add(reference);
                p += len;
            }
            foreach (long r in others)
            {
                byte[] ext = ReadMftRecordRaw(r);
                if (ext == null) continue;
                // 拡張レコードは基底レコード番号を持つ。別ファイルのレコードは除外する
                long baseRef = (long)(BinaryUtil.U64(ext, 32) & 0x0000FFFFFFFFFFFFUL);
                if (baseRef != recordNumber) continue;
                attrs.AddRange(ParseAttributes(ext, r));
            }
            return attrs;
        }

        /// <summary>
        /// 同じ種類・名前の $DATA の複数エクステントを 1 つにまとめる。
        /// </summary>
        private static NtfsAttribute MergeDataExtents(List<NtfsAttribute> attrs, string name)
        {
            var parts = attrs.FindAll(a => a.Type == AttrData && string.Equals(a.Name, name, StringComparison.Ordinal));
            if (parts.Count == 0) return null;
            if (parts.Count == 1) return parts[0];
            parts.Sort((x, y) => x.StartVcn.CompareTo(y.StartVcn));
            NtfsAttribute first = parts[0];
            if (!first.NonResident) return first;
            var merged = new NtfsAttribute
            {
                Type = first.Type, Name = first.Name, NonResident = true, Flags = first.Flags, Id = first.Id,
                StartVcn = 0, LastVcn = parts[parts.Count - 1].LastVcn, CompressionUnit = first.CompressionUnit,
                AllocatedSize = first.AllocatedSize, DataSize = first.DataSize, InitializedSize = first.InitializedSize,
            };
            foreach (var part in parts) merged.Runs.AddRange(part.Runs);
            return merged;
        }

        /// <summary>属性の値全体を読む (小さな属性用)。</summary>
        private byte[] ReadAttributeValue(NtfsAttribute a)
        {
            if (!a.NonResident) return a.ResidentValue;
            if (a.DataSize > 256L * 1024 * 1024) throw new InvalidDataException("NTFS attribute too large");
            byte[] b = new byte[a.DataSize];
            using (var s = new NtfsDataStream(this, a, "attr"))
            {
                s.ReadExactly(0, b, 0, b.Length);
            }
            return b;
        }

        /// <summary>
        /// ランリストに従って読む (スパースと初期化済みサイズ超過は 0)。
        /// </summary>
        internal void ReadRuns(List<NtfsRun> runs, long position, byte[] buffer, int offset, int count, long initializedSize)
        {
            while (count > 0)
            {
                long vcn = position / ClusterSize;
                int inCluster = (int)(position % ClusterSize);
                NtfsRun run = FindRun(runs, vcn);
                long runRemain;
                if (run == null)
                {
                    // ランに含まれない (属性の範囲外) は 0
                    runRemain = ClusterSize - inCluster;
                    int z = (int)Math.Min(count, runRemain);
                    Array.Clear(buffer, offset, z);
                    position += z; offset += z; count -= z;
                    continue;
                }
                runRemain = (run.Vcn + run.Length - vcn) * ClusterSize - inCluster;
                int n = (int)Math.Min(count, runRemain);
                if (run.Lcn < 0 || position >= initializedSize)
                {
                    Array.Clear(buffer, offset, n);
                }
                else
                {
                    int valid = (int)Math.Min(n, initializedSize - position);
                    long volPos = (run.Lcn + (vcn - run.Vcn)) * ClusterSize + inCluster;
                    volume.ReadZeroPadded(volPos, buffer, offset, valid);
                    if (valid < n) Array.Clear(buffer, offset + valid, n - valid);
                }
                position += n; offset += n; count -= n;
            }
        }

        internal static NtfsRun FindRun(List<NtfsRun> runs, long vcn)
        {
            int lo = 0, hi = runs.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                NtfsRun r = runs[mid];
                if (vcn < r.Vcn) hi = mid - 1;
                else if (vcn >= r.Vcn + r.Length) lo = mid + 1;
                else return r;
            }
            return null;
        }

        // ===================== ファイル =====================

        /// <summary>
        /// ファイルの無名 $DATA を読み取り用に開く。
        /// </summary>
        public IRandomAccess OpenFile(long recordNumber, string displayName)
        {
            List<NtfsAttribute> attrs = GetAttributes(recordNumber);
            if (attrs == null) throw new FileNotFoundException(Lang.T("MFT レコードが読めません: ", "Cannot read MFT record: ") + recordNumber + " " + displayName);
            NtfsAttribute data = MergeDataExtents(attrs, "");
            if (data == null) throw new InvalidDataException(Lang.T("データ属性がありません: ", "No data attribute: ") + displayName);
            if (data.IsEncrypted) throw new NotSupportedException(Lang.T("暗号化 (EFS) ファイルは読めません: ", "Encrypted (EFS) files are not supported: ") + displayName);
            return new NtfsDataStream(this, data, displayName);
        }

        /// <summary>
        /// ファイルの作成日時 ($STANDARD_INFORMATION) を得る。Hyper-V の稼働中の構成 (エクスポートされていないもの) には
        /// チェックポイントの作成日時が記録されないため、その代わりに構成ファイルの作成日時を用いる。
        /// </summary>
        /// <param name="recordNumber">MFT レコード番号</param>
        /// <returns>作成日時 (UTC)。得られない場合は null</returns>
        public DateTime? GetCreationTimeUtc(long recordNumber)
        {
            // $STANDARD_INFORMATION (0x10, 常駐) の先頭 8 バイトが作成日時 (FILETIME, UTC)
            foreach (NtfsAttribute a in GetAttributes(recordNumber))
            {
                if (a.Type != 0x10 || a.ResidentValue == null || a.ResidentValue.Length < 8) continue;
                long ft = BinaryUtil.I64(a.ResidentValue, 0);
                if (ft <= 0) return null;
                return BinaryUtil.FileTimeToUtc(ft);
            }
            return null;
        }

        /// <summary>ファイルのサイズ ($DATA の実サイズ) を得る。</summary>
        public long GetFileSize(long recordNumber)
        {
            List<NtfsAttribute> attrs = GetAttributes(recordNumber);
            if (attrs == null) return 0;
            NtfsAttribute data = MergeDataExtents(attrs, "");
            return data == null ? 0 : data.DataSize;
        }

        // ===================== ディレクトリ =====================

        /// <summary>
        /// ディレクトリの一覧を得る (キャッシュ付き)。
        /// </summary>
        public List<NtfsDirEntry> ListDirectory(long recordNumber)
        {
            List<NtfsDirEntry> list;
            if (dirCache.TryGetValue(recordNumber, out list)) return list;
            try
            {
                list = ReadIndex(recordNumber);
            }
            catch (Exception ex)
            {
                Log.Detail(Lang.T("NTFS インデックスが読めないため MFT 走査に切り替えます: ", "NTFS index unreadable; falling back to MFT scan: ") + Name + " #" + recordNumber + " " + ex.Message);
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("仮想ディスク内の NTFS のディレクトリのインデックスを読めません (MFT の全走査で代替しました): ", "Cannot read a directory index of NTFS inside a virtual disk (substituted by a full MFT scan): ") + Name + " #" + recordNumber + " (" + ex.Message + ")", null, null);
                list = ListByScan(recordNumber);
            }
            dirCache[recordNumber] = list;
            return list;
        }

        private List<NtfsDirEntry> ReadIndex(long recordNumber)
        {
            List<NtfsAttribute> attrs = GetAttributes(recordNumber);
            if (attrs == null) throw new InvalidDataException("record unreadable");
            NtfsAttribute root = attrs.Find(a => a.Type == AttrIndexRoot && a.Name == "$I30");
            if (root == null) throw new InvalidDataException("no $I30 root");
            NtfsAttribute alloc = MergeIndexAllocation(attrs);
            var result = new List<NtfsDirEntry>();
            var seen = new HashSet<long>();
            byte[] rv = root.ResidentValue;
            int nodeStart = 16;
            int entriesOffset = (int)BinaryUtil.U32(rv, nodeStart);
            int totalSize = (int)BinaryUtil.U32(rv, nodeStart + 4);
            WalkIndexNode(rv, nodeStart + entriesOffset, Math.Min(rv.Length, nodeStart + totalSize), alloc, result, seen, 0);
            return result;
        }

        private static NtfsAttribute MergeIndexAllocation(List<NtfsAttribute> attrs)
        {
            var parts = attrs.FindAll(a => a.Type == AttrIndexAllocation && a.Name == "$I30");
            if (parts.Count == 0) return null;
            parts.Sort((x, y) => x.StartVcn.CompareTo(y.StartVcn));
            NtfsAttribute m = parts[0];
            if (parts.Count == 1) return m;
            var merged = new NtfsAttribute
            {
                Type = m.Type, Name = m.Name, NonResident = true, Flags = m.Flags,
                AllocatedSize = m.AllocatedSize, DataSize = m.DataSize, InitializedSize = m.InitializedSize,
            };
            foreach (var p in parts) merged.Runs.AddRange(p.Runs);
            return merged;
        }

        private void WalkIndexNode(byte[] buf, int p, int end, NtfsAttribute alloc, List<NtfsDirEntry> result, HashSet<long> seen, int depth)
        {
            if (depth > 64) throw new InvalidDataException("index too deep");
            while (p + 16 <= end)
            {
                int len = BinaryUtil.U16(buf, p + 8);
                int keyLen = BinaryUtil.U16(buf, p + 10);
                int flags = BinaryUtil.U16(buf, p + 12);
                if (len < 16 || p + len > buf.Length) throw new InvalidDataException("bad index entry");
                if ((flags & 1) != 0)
                {
                    long subVcn = BinaryUtil.I64(buf, p + len - 8);
                    if (alloc != null && seen.Add(subVcn)) WalkIndexBlock(alloc, subVcn, result, seen, depth + 1);
                }
                if ((flags & 2) != 0) break;
                if (keyLen >= 66)
                {
                    int k = p + 16;
                    int nameLen = buf[k + 64];
                    int ns = buf[k + 65];
                    if (ns != 2 && k + 66 + nameLen * 2 <= buf.Length)
                    {
                        string name = Encoding.Unicode.GetString(buf, k + 66, nameLen * 2);
                        if (name != ".")
                        {
                            long fileRef = (long)(BinaryUtil.U64(buf, p) & 0x0000FFFFFFFFFFFFUL);
                            uint fnFlags = BinaryUtil.U32(buf, k + 56);
                            result.Add(new NtfsDirEntry
                            {
                                Name = name,
                                RecordNumber = fileRef,
                                IsDirectory = (fnFlags & 0x10000000) != 0,
                                Size = BinaryUtil.I64(buf, k + 48),
                                ModifiedUtc = BinaryUtil.FileTimeToUtc(BinaryUtil.I64(buf, k + 16)),
                            });
                        }
                    }
                }
                p += len;
            }
        }

        private void WalkIndexBlock(NtfsAttribute alloc, long vcn, List<NtfsDirEntry> result, HashSet<long> seen, int depth)
        {
            int unit = IndexRecordSize >= ClusterSize ? ClusterSize : 512;
            long pos = vcn * unit;
            byte[] b = new byte[IndexRecordSize];
            ReadRuns(alloc.Runs, pos, b, 0, b.Length, alloc.InitializedSize);
            if (Encoding.ASCII.GetString(b, 0, 4) != "INDX") throw new InvalidDataException("bad INDX signature");
            if (!ApplyFixup(b, IndexRecordSize)) throw new InvalidDataException("bad INDX fixup");
            int nodeStart = 24;
            int entriesOffset = (int)BinaryUtil.U32(b, nodeStart);
            int totalSize = (int)BinaryUtil.U32(b, nodeStart + 4);
            WalkIndexNode(b, nodeStart + entriesOffset, Math.Min(b.Length, nodeStart + totalSize), alloc, result, seen, depth);
        }

        /// <summary>MFT 全走査による代替のディレクトリ一覧。</summary>
        private List<NtfsDirEntry> ListByScan(long dirRecord)
        {
            if (scannedTree == null)
            {
                scannedTree = new Dictionary<long, List<NtfsDirEntry>>();
                long n = MftRecordCount;
                for (long r = 0; r < n; r++)
                {
                    byte[] rec;
                    try { rec = ReadMftRecordRaw(r); }
                    catch (Exception ex)
                    {
                        ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("仮想ディスク内の NTFS の MFT レコードを読めません: ", "Cannot read an MFT record of NTFS inside a virtual disk: ") + Name + " (" + ex.Message + ")", null, null);
                        continue;
                    }
                    if (rec == null) continue;
                    long baseRef = (long)(BinaryUtil.U64(rec, 32) & 0x0000FFFFFFFFFFFFUL);
                    if (baseRef != 0) continue; // 拡張レコード
                    bool isDir = (BinaryUtil.U16(rec, 22) & 2) != 0;
                    foreach (NtfsAttribute a in ParseAttributes(rec, r))
                    {
                        if (a.Type != AttrFileName || a.ResidentValue == null || a.ResidentValue.Length < 66) continue;
                        byte[] v = a.ResidentValue;
                        int ns = v[65];
                        if (ns == 2) continue;
                        int nameLen = v[64];
                        if (66 + nameLen * 2 > v.Length) continue;
                        long parent = (long)(BinaryUtil.U64(v, 0) & 0x0000FFFFFFFFFFFFUL);
                        string name = Encoding.Unicode.GetString(v, 66, nameLen * 2);
                        if (r == RootRecord && parent == RootRecord) continue;
                        List<NtfsDirEntry> children;
                        if (!scannedTree.TryGetValue(parent, out children)) { children = new List<NtfsDirEntry>(); scannedTree[parent] = children; }
                        children.Add(new NtfsDirEntry { Name = name, RecordNumber = r, IsDirectory = isDir, Size = BinaryUtil.I64(v, 48), ModifiedUtc = BinaryUtil.FileTimeToUtc(BinaryUtil.I64(v, 16)) });
                    }
                }
            }
            List<NtfsDirEntry> list;
            return scannedTree.TryGetValue(dirRecord, out list) ? list : new List<NtfsDirEntry>();
        }

        /// <summary>ルートディレクトリのエントリ。</summary>
        public NtfsDirEntry Root
        {
            get { return new NtfsDirEntry { Name = "", RecordNumber = RootRecord, IsDirectory = true }; }
        }

        /// <summary>
        /// パス (例 "\HV\VHD\a.vhdx", "/" 区切りも可) を検索する。見つからなければ null。
        /// </summary>
        public NtfsDirEntry Lookup(string path)
        {
            NtfsDirEntry cur = Root;
            string[] parts = (path ?? "").Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                if (!cur.IsDirectory) return null;
                NtfsDirEntry next = null;
                foreach (NtfsDirEntry e in ListDirectory(cur.RecordNumber))
                {
                    if (string.Equals(e.Name, part, StringComparison.OrdinalIgnoreCase)) { next = e; break; }
                }
                if (next == null) return null;
                cur = next;
            }
            return cur;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (ownsVolume) volume.Dispose();
        }

        internal IRandomAccess VolumeAccess { get { return volume; } }
    }

    /// <summary>
    /// NTFS 属性 ($DATA) の内容を IRandomAccess として読む。
    /// </summary>
    internal sealed class NtfsDataStream : IRandomAccess
    {
        private readonly NtfsVolume vol;
        private readonly NtfsAttribute attr;
        private long cachedUnit = -1;
        private byte[] cachedUnitData;

        /// <summary>属性からストリームを作る。</summary>
        public NtfsDataStream(NtfsVolume volume, NtfsAttribute attribute, string name)
        {
            vol = volume; attr = attribute; Name = name;
        }

        /// <inheritdoc/>
        public long Length { get { return attr.DataSize; } }

        /// <inheritdoc/>
        public string Name { get; private set; }

        /// <inheritdoc/>
        public int ReadAt(long position, byte[] buffer, int offset, int count)
        {
            if (position >= attr.DataSize) return 0;
            int n = (int)Math.Min(count, attr.DataSize - position);
            if (!attr.NonResident)
            {
                Buffer.BlockCopy(attr.ResidentValue, (int)position, buffer, offset, n);
                return n;
            }
            if (attr.IsCompressed && attr.CompressionUnit > 0)
            {
                ReadCompressed(position, buffer, offset, n);
                return n;
            }
            vol.ReadRuns(attr.Runs, position, buffer, offset, n, attr.InitializedSize);
            return n;
        }

        /// <summary>圧縮属性の読み取り (圧縮単位ごとに LZNT1 展開)。</summary>
        private void ReadCompressed(long position, byte[] buffer, int offset, int count)
        {
            int cuClusters = 1 << attr.CompressionUnit;
            int cuSize = cuClusters * vol.ClusterSize;
            while (count > 0)
            {
                long unit = position / cuSize;
                int inUnit = (int)(position % cuSize);
                int n = Math.Min(count, cuSize - inUnit);
                byte[] data = GetUnit(unit, cuClusters, cuSize);
                if (data == null) Array.Clear(buffer, offset, n);
                else Buffer.BlockCopy(data, inUnit, buffer, offset, n);
                position += n; offset += n; count -= n;
            }
        }

        private byte[] GetUnit(long unit, int cuClusters, int cuSize)
        {
            if (unit == cachedUnit) return cachedUnitData;
            long vcnStart = unit * cuClusters;
            int allocated = 0;
            for (long v = vcnStart; v < vcnStart + cuClusters; v++)
            {
                NtfsRun r = NtfsVolume.FindRun(attr.Runs, v);
                if (r != null && r.Lcn >= 0) allocated++;
            }
            byte[] result;
            if (allocated == 0) result = null;
            else
            {
                byte[] raw = new byte[allocated * vol.ClusterSize];
                // 割り当て済みクラスタは単位の先頭から連続している
                vol.ReadRuns(attr.Runs, vcnStart * vol.ClusterSize, raw, 0, raw.Length, long.MaxValue);
                if (allocated == cuClusters) result = raw;
                else
                {
                    result = new byte[cuSize];
                    Lznt1.Decompress(raw, raw.Length, result, cuSize);
                }
            }
            cachedUnit = unit;
            cachedUnitData = result;
            return result;
        }

        /// <inheritdoc/>
        public void Dispose() { }
    }

    /// <summary>
    /// LZNT1 展開 (NTFS 圧縮)。
    /// </summary>
    internal static class Lznt1
    {
        /// <summary>
        /// 展開する。出力が足りない部分は 0 のまま。
        /// </summary>
        /// <param name="src">圧縮データ</param>
        /// <param name="srcLen">圧縮データ長</param>
        /// <param name="dst">出力先</param>
        /// <param name="dstLen">出力長</param>
        /// <returns>展開したバイト数</returns>
        public static int Decompress(byte[] src, int srcLen, byte[] dst, int dstLen)
        {
            int sp = 0, dp = 0;
            while (sp + 2 <= srcLen && dp < dstLen)
            {
                int h = BinaryUtil.U16(src, sp);
                sp += 2;
                if (h == 0) break;
                int chunkLen = (h & 0x0FFF) + 1;
                bool compressed = (h & 0x8000) != 0;
                int chunkEnd = Math.Min(srcLen, sp + chunkLen);
                int chunkStart = dp;
                if (!compressed)
                {
                    int n = Math.Min(chunkEnd - sp, dstLen - dp);
                    Buffer.BlockCopy(src, sp, dst, dp, n);
                    dp += n; sp = chunkEnd;
                    continue;
                }
                while (sp < chunkEnd && dp < dstLen)
                {
                    int flags = src[sp++];
                    for (int bit = 0; bit < 8 && sp < chunkEnd && dp < dstLen; bit++)
                    {
                        if ((flags & (1 << bit)) == 0)
                        {
                            dst[dp++] = src[sp++];
                        }
                        else
                        {
                            if (sp + 2 > chunkEnd) { sp = chunkEnd; break; }
                            int token = BinaryUtil.U16(src, sp);
                            sp += 2;
                            int lg = 0;
                            for (int i = dp - chunkStart - 1; i >= 0x10; i >>= 1) lg++;
                            int length = (token & (0xFFF >> lg)) + 3;
                            int disp = (token >> (12 - lg)) + 1;
                            int from = dp - disp;
                            if (from < chunkStart) throw new InvalidDataException("LZNT1 invalid displacement");
                            for (int k = 0; k < length && dp < dstLen; k++) dst[dp++] = dst[from + k];
                        }
                    }
                }
                // 圧縮チャンクは 4096 バイト単位。短い場合 (末尾以外) は残りを 0 とする
                if (sp < srcLen && dp - chunkStart < 4096) dp = Math.Min(dstLen, chunkStart + 4096);
            }
            return dp;
        }
    }
}
