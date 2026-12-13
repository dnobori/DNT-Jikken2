// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Disk/VhdImage.cs
// 目的: 旧形式 VHD / AVHD (固定・可変・差分) を読み取り専用で解析し、仮想ディスクの内容を読めるようにする。
// 仕様・方針:
//   - Microsoft Virtual Hard Disk Image Format Specification に準拠 (ビッグエンディアン)。
//   - フッタ (末尾 512 バイト) を検証し、可変/差分は動的ヘッダと BAT、ブロック先頭のセクタビットマップを使う。
//   - 差分ディスクの親は親ロケータ (W2ru=相対, W2ku=絶対) と ParentUnicodeName から候補を作る。
//   - 親子の同一性は子の ParentUniqueId と親の UniqueId で照合する。
// 注意: VHD の論理セクタは常に 512 バイト。セクタビットマップは MSB が先頭セクタ。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:43 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// VHD の親ロケータエントリ。
    /// </summary>
    internal sealed class VhdParentLocator
    {
        /// <summary>プラットフォームコード (例 "W2ru")。</summary>
        public string PlatformCode;
        /// <summary>データ領域の大きさ (ファイル上の値そのまま)。</summary>
        public uint PlatformDataSpace;
        /// <summary>データ長 (バイト)。</summary>
        public uint PlatformDataLength;
        /// <summary>データのファイル内位置。</summary>
        public long PlatformDataOffset;
        /// <summary>動的ヘッダ内でのこのエントリの位置 (0..7)。</summary>
        public int Index;
        /// <summary>デコードした値。</summary>
        public string Value;
    }

    /// <summary>
    /// VHD イメージの読み取り。
    /// </summary>
    internal sealed class VhdImage : IVirtualDiskImage
    {
        private readonly IRandomAccess file;
        private uint[] bat;
        private readonly Dictionary<long, byte[]> bitmapCache = new Dictionary<long, byte[]>();
        private readonly LinkedList<long> bitmapLru = new LinkedList<long>();
        private int bitmapBytes;
        private long allocatedEstimate = -1;

        /// <summary>フッタの生データ (512 バイト)。</summary>
        public byte[] Footer { get; private set; }

        /// <summary>フッタの位置。</summary>
        public long FooterOffset { get; private set; }

        /// <summary>動的ヘッダの生データ (1024 バイト, 固定なら null)。</summary>
        public byte[] DynamicHeader { get; private set; }

        /// <summary>動的ヘッダの位置。</summary>
        public long DynamicHeaderOffset { get; private set; }

        /// <summary>ディスク種別 (2=固定, 3=可変, 4=差分)。</summary>
        public uint DiskType { get; private set; }

        /// <summary>親のタイムスタンプ (2000/1/1 からの秒)。</summary>
        public uint ParentTimeStamp { get; private set; }

        /// <summary>このディスクのタイムスタンプ。</summary>
        public uint TimeStamp { get; private set; }

        /// <summary>親の Unicode 名。</summary>
        public string ParentUnicodeName { get; private set; }

        /// <summary>親ロケータ一覧。</summary>
        public List<VhdParentLocator> ParentLocators { get; private set; }

        /// <summary>
        /// VHD を開いて解析する。
        /// </summary>
        /// <param name="ra">ファイルの中身 (所有権を移す)</param>
        public VhdImage(IRandomAccess ra)
        {
            file = ra;
            Name = ra.Name;
            try { Parse(); }
            catch { ra.Dispose(); throw; }
        }

        private void Parse()
        {
            if (file.Length < 512) throw new InvalidDataException("VHD too small: " + Name);
            byte[] f = file.ReadBytes(file.Length - 512, 512);
            FooterOffset = file.Length - 512;
            if (Encoding.ASCII.GetString(f, 0, 8) != "conectix")
            {
                // 511 バイトフッタ (古い Virtual PC) の場合
                if (Encoding.ASCII.GetString(f, 1, 8) == "conectix")
                {
                    byte[] f2 = new byte[512];
                    Buffer.BlockCopy(f, 1, f2, 0, 511);
                    f = f2;
                    FooterOffset = file.Length - 511;
                }
                else
                {
                    // 末尾が壊れている場合は先頭のフッタコピー (可変/差分のみ存在) を使う
                    byte[] head = file.ReadBytes(0, 512);
                    if (Encoding.ASCII.GetString(head, 0, 8) != "conectix")
                        throw new InvalidDataException(Lang.T("VHD フッタが見つかりません: ", "VHD footer not found: ") + Name);
                    f = head;
                    Log.Warn(Lang.T("VHD 末尾のフッタが壊れているため先頭のコピーを使います: ", "VHD footer at end is corrupt; using the copy at offset 0: ") + Name);
                }
            }
            if (!VerifyChecksum(f, 0, 512, 64))
                Log.Warn(Lang.T("VHD フッタのチェックサムが一致しません: ", "VHD footer checksum mismatch: ") + Name);
            Footer = f;
            long dataOffset = (long)BinaryUtil.BeU64(f, 16);
            TimeStamp = BinaryUtil.BeU32(f, 24);
            VirtualSize = (long)BinaryUtil.BeU64(f, 48);
            DiskType = BinaryUtil.BeU32(f, 60);
            IdentityGuid = BinaryUtil.ReadGuid(f, 68);
            ParentLocators = new List<VhdParentLocator>();
            ParentUnicodeName = "";
            if (DiskType == 2)
            {
                BlockSize = 2 * 1024 * 1024;
                if (VirtualSize > file.Length - 512 + 1)
                    throw new InvalidDataException(Lang.T("固定 VHD のサイズが不足しています: ", "Fixed VHD is truncated: ") + Name);
                return;
            }
            if (DiskType != 3 && DiskType != 4)
                throw new InvalidDataException(Lang.T("未対応の VHD 種別です: ", "Unsupported VHD type: ") + DiskType + " " + Name);
            DynamicHeaderOffset = dataOffset;
            byte[] dh = file.ReadBytes(dataOffset, 1024);
            if (Encoding.ASCII.GetString(dh, 0, 8) != "cxsparse")
                throw new InvalidDataException(Lang.T("VHD 動的ヘッダが壊れています: ", "VHD dynamic header is corrupt: ") + Name);
            if (!VerifyChecksum(dh, 0, 1024, 36))
                Log.Warn(Lang.T("VHD 動的ヘッダのチェックサムが一致しません: ", "VHD dynamic header checksum mismatch: ") + Name);
            DynamicHeader = dh;
            long tableOffset = (long)BinaryUtil.BeU64(dh, 16);
            uint maxEntries = BinaryUtil.BeU32(dh, 28);
            BlockSize = (int)BinaryUtil.BeU32(dh, 32);
            if (BlockSize < 512 || (BlockSize & 511) != 0) throw new InvalidDataException("VHD block size invalid: " + Name);
            ParentIdentityGuid = BinaryUtil.ReadGuid(dh, 40);
            ParentTimeStamp = BinaryUtil.BeU32(dh, 56);
            // ParentUnicodeName は UTF-16 ビッグエンディアン
            ParentUnicodeName = Encoding.BigEndianUnicode.GetString(dh, 64, 512).TrimEnd('\0');
            for (int i = 0; i < 8; i++)
            {
                int o = 576 + i * 24;
                uint code = BinaryUtil.BeU32(dh, o);
                if (code == 0) continue;
                var pl = new VhdParentLocator
                {
                    PlatformCode = Encoding.ASCII.GetString(dh, o, 4),
                    PlatformDataSpace = BinaryUtil.BeU32(dh, o + 4),
                    PlatformDataLength = BinaryUtil.BeU32(dh, o + 8),
                    PlatformDataOffset = (long)BinaryUtil.BeU64(dh, o + 16),
                    Index = i,
                };
                if (pl.PlatformDataLength > 0 && pl.PlatformDataLength < 65536 && pl.PlatformDataOffset + pl.PlatformDataLength <= file.Length)
                {
                    byte[] d = file.ReadBytes(pl.PlatformDataOffset, (int)pl.PlatformDataLength);
                    if (pl.PlatformCode == "W2ru" || pl.PlatformCode == "W2ku") pl.Value = Encoding.Unicode.GetString(d).TrimEnd('\0');
                    else if (pl.PlatformCode == "Wi2r" || pl.PlatformCode == "Wi2k") pl.Value = Encoding.Default.GetString(d).TrimEnd('\0');
                    else pl.Value = null;
                }
                ParentLocators.Add(pl);
            }
            int sectorsPerBlock = BlockSize / 512;
            bitmapBytes = (int)BinaryUtil.RoundUp((sectorsPerBlock + 7) / 8, 512);
            bat = new uint[maxEntries];
            byte[] batBytes = new byte[(int)Math.Min((long)maxEntries * 4, int.MaxValue)];
            file.ReadZeroPadded(tableOffset, batBytes, 0, batBytes.Length);
            for (int i = 0; i < maxEntries; i++) bat[i] = BinaryUtil.BeU32(batBytes, i * 4);
            if ((long)maxEntries * BlockSize < VirtualSize)
                throw new InvalidDataException("VHD BAT too small: " + Name);
            IsDifferencing = DiskType == 4;
        }

        /// <summary>VHD のチェックサム (1 の補数の和) を検証する。</summary>
        public static bool VerifyChecksum(byte[] b, int o, int len, int checksumOffset)
        {
            return ComputeChecksum(b, o, len, checksumOffset) == BinaryUtil.BeU32(b, o + checksumOffset);
        }

        /// <summary>VHD のチェックサムを計算する。</summary>
        public static uint ComputeChecksum(byte[] b, int o, int len, int checksumOffset)
        {
            uint sum = 0;
            for (int i = 0; i < len; i++)
            {
                if (i >= checksumOffset && i < checksumOffset + 4) continue;
                sum += b[o + i];
            }
            return ~sum;
        }

        private byte[] GetBitmap(long blockIndex)
        {
            byte[] bm;
            if (bitmapCache.TryGetValue(blockIndex, out bm)) return bm;
            bm = file.ReadBytes((long)bat[blockIndex] * 512, bitmapBytes);
            bitmapCache[blockIndex] = bm;
            bitmapLru.AddFirst(blockIndex);
            if (bitmapLru.Count > 64)
            {
                long old = bitmapLru.Last.Value;
                bitmapLru.RemoveLast();
                bitmapCache.Remove(old);
            }
            return bm;
        }

        /// <summary>BAT エントリ (セクタ番号, 未割り当ては 0xFFFFFFFF)。</summary>
        public uint GetBatEntry(long blockIndex) { return bat[blockIndex]; }

        /// <summary>BAT のエントリ数。</summary>
        public int BatEntryCount { get { return bat == null ? 0 : bat.Length; } }

        /// <summary>セクタビットマップのバイト数。</summary>
        public int BitmapBytes { get { return bitmapBytes; } }

        // ===================== IVirtualDiskImage =====================

        /// <inheritdoc/>
        public string Name { get; private set; }

        /// <inheritdoc/>
        public VirtualDiskFormat Format { get { return VirtualDiskFormat.Vhd; } }

        /// <inheritdoc/>
        public string FormatDescription
        {
            get
            {
                string t = DiskType == 2 ? Lang.T("固定", "fixed") : DiskType == 3 ? Lang.T("可変", "dynamic") : Lang.T("差分", "differencing");
                return "VHD (" + t + ")";
            }
        }

        /// <inheritdoc/>
        public long VirtualSize { get; private set; }

        /// <inheritdoc/>
        public int LogicalSectorSize { get { return 512; } }

        /// <inheritdoc/>
        public int PhysicalSectorSize { get { return 512; } }

        /// <inheritdoc/>
        public int BlockSize { get; private set; }

        /// <inheritdoc/>
        public bool IsDifferencing { get; private set; }

        /// <inheritdoc/>
        public bool IsFixed { get { return DiskType == 2; } }

        /// <inheritdoc/>
        public Guid IdentityGuid { get; private set; }

        /// <inheritdoc/>
        public Guid ParentIdentityGuid { get; private set; }

        /// <inheritdoc/>
        public Guid VirtualDiskId { get { return IdentityGuid; } }

        /// <inheritdoc/>
        public IList<string> ParentPathCandidates
        {
            get
            {
                var list = new List<string>();
                foreach (string code in new[] { "W2ru", "W2ku", "Wi2r", "Wi2k" })
                {
                    foreach (var pl in ParentLocators)
                    {
                        if (pl.PlatformCode == code && !string.IsNullOrEmpty(pl.Value)) list.Add(pl.Value);
                    }
                }
                if (!string.IsNullOrEmpty(ParentUnicodeName)) list.Add(ParentUnicodeName);
                return list;
            }
        }

        /// <inheritdoc/>
        public bool HadPendingLog { get { return false; } }

        /// <inheritdoc/>
        public long FileLength { get { return file.Length; } }

        /// <inheritdoc/>
        public IRandomAccess RawFile { get { return file; } }

        /// <inheritdoc/>
        public long AllocatedBytesEstimate
        {
            get
            {
                if (allocatedEstimate < 0)
                {
                    if (IsFixed) allocatedEstimate = VirtualSize;
                    else
                    {
                        long n = 0;
                        foreach (uint e in bat) if (e != 0xFFFFFFFFu) n++;
                        allocatedEstimate = n * BlockSize;
                    }
                }
                return allocatedEstimate;
            }
        }

        /// <inheritdoc/>
        public long GetRun(long offset, long maxLength, out RunKind kind, out long fileOffset)
        {
            fileOffset = 0;
            if (IsFixed)
            {
                kind = RunKind.Data;
                fileOffset = offset;
                return Math.Min(maxLength, VirtualSize - offset);
            }
            long blockIndex = offset / BlockSize;
            long inBlock = offset - blockIndex * BlockSize;
            long maxInBlock = Math.Min(Math.Min(maxLength, BlockSize - inBlock), VirtualSize - offset);
            uint e = bat[blockIndex];
            if (e == 0xFFFFFFFFu)
            {
                kind = IsDifferencing ? RunKind.Parent : RunKind.Zero;
                return maxInBlock;
            }
            if (!IsDifferencing)
            {
                // 可変 (非差分): 割り当て済みブロックはビットマップに関係なくブロック全体を有効データとして読む
                // (書き込み時にビットマップを更新しない実装もあるため, qemu と同じ扱い)
                kind = RunKind.Data;
                fileOffset = (long)e * 512 + bitmapBytes + inBlock;
                return maxInBlock;
            }
            byte[] bm = GetBitmap(blockIndex);
            long sector = inBlock / 512;
            long sectorsAvail = Math.Max(1, maxInBlock / 512);
            Func<long, bool> bit = s => (bm[s >> 3] & (0x80 >> (int)(s & 7))) != 0;
            bool first = bit(sector);
            long n = 1;
            while (n < sectorsAvail && bit(sector + n) == first) n++;
            long startInSector = inBlock - sector * 512;
            if (first)
            {
                kind = RunKind.Data;
                fileOffset = (long)e * 512 + bitmapBytes + inBlock;
            }
            else
            {
                // 差分: ビット 0 のセクタは親参照
                kind = RunKind.Parent;
            }
            return n * 512 - startInSector;
        }

        /// <inheritdoc/>
        public void ReadFileData(long fileOffset, byte[] buffer, int bufferOffset, int count)
        {
            file.ReadZeroPadded(fileOffset, buffer, bufferOffset, count);
        }

        /// <inheritdoc/>
        public void Dispose() { file.Dispose(); }
    }
}
