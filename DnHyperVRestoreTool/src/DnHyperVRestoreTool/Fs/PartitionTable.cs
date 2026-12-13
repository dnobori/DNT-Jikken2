// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Fs/PartitionTable.cs
// 目的: 仮想ディスク内のパーティション (MBR / GPT / パーティション無し) を判別して一覧化する。
// 仕様・方針:
//   - 論理セクタ 512 / 4096 の両方に対応 (GPT ヘッダは LBA1 = セクタサイズ位置)。
//   - 保護 MBR (0xEE) なら GPT を読む。MBR の拡張パーティション (EBR チェーン) も辿る。
//   - 先頭が NTFS ブートセクタならパーティション無し (ディスク全体が 1 ボリューム) とみなす。
// 注意: 読み取り専用。壊れた表は例外にせず、読めた範囲で返す。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:45 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// パーティション情報。
    /// </summary>
    internal sealed class PartitionInfo
    {
        /// <summary>番号 (1 起点)。</summary>
        public int Index;
        /// <summary>ディスク先頭からの位置 (バイト)。</summary>
        public long Offset;
        /// <summary>長さ (バイト)。</summary>
        public long Length;
        /// <summary>方式 ("GPT" / "MBR" / "NONE")。</summary>
        public string Scheme;
        /// <summary>GPT の種別 GUID。</summary>
        public Guid TypeGuid;
        /// <summary>MBR の種別。</summary>
        public byte MbrType;
        /// <summary>GPT の名前。</summary>
        public string Name;

        /// <summary>表示用の説明。</summary>
        public override string ToString()
        {
            string t = Scheme == "GPT" ? TypeGuid.ToString() + (string.IsNullOrEmpty(Name) ? "" : " '" + Name + "'") :
                       Scheme == "MBR" ? "0x" + MbrType.ToString("X2") : "-";
            return Scheme + "#" + Index + " @" + Offset + " len=" + Length + " " + t;
        }
    }

    /// <summary>
    /// パーティションテーブルの解析。
    /// </summary>
    internal static class PartitionTable
    {
        /// <summary>GPT: Microsoft 基本データ。</summary>
        public static readonly Guid GptBasicData = new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
        /// <summary>GPT: Microsoft 予約。</summary>
        public static readonly Guid GptMsReserved = new Guid("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");

        /// <summary>
        /// パーティション一覧を取得する。
        /// </summary>
        /// <param name="disk">ディスク全体</param>
        /// <param name="logicalSectorSize">論理セクタサイズ (分かっていれば)</param>
        /// <returns>一覧 (パーティション無しの場合はディスク全体を 1 個として返す)</returns>
        public static List<PartitionInfo> Read(IRandomAccess disk, int logicalSectorSize)
        {
            var result = new List<PartitionInfo>();
            if (disk.Length < 1024) return result;
            byte[] s0 = disk.ReadBytes(0, 512);
            // 先頭がボリュームのブートセクタならパーティション無し
            string oem = Encoding.ASCII.GetString(s0, 3, 8);
            if (oem == "NTFS    " || oem.StartsWith("MSDOS") || oem.StartsWith("EXFAT"))
            {
                result.Add(new PartitionInfo { Index = 1, Offset = 0, Length = disk.Length, Scheme = "NONE" });
                return result;
            }
            if (s0[510] != 0x55 || s0[511] != 0xAA) return result;
            bool protective = false;
            for (int i = 0; i < 4; i++)
            {
                if (s0[446 + i * 16 + 4] == 0xEE) protective = true;
            }
            if (protective)
            {
                // GPT: セクタサイズは候補を順に試す
                var sizes = new List<int>();
                if (logicalSectorSize == 512 || logicalSectorSize == 4096) sizes.Add(logicalSectorSize);
                if (!sizes.Contains(512)) sizes.Add(512);
                if (!sizes.Contains(4096)) sizes.Add(4096);
                foreach (int ss in sizes)
                {
                    if (TryReadGpt(disk, ss, result)) return result;
                }
                return result;
            }
            ReadMbr(disk, s0, logicalSectorSize == 4096 ? 4096 : 512, result);
            return result;
        }

        private static bool TryReadGpt(IRandomAccess disk, int ss, List<PartitionInfo> result)
        {
            if (disk.Length < ss * 3) return false;
            byte[] h = disk.ReadBytes(ss, 512);
            if (Encoding.ASCII.GetString(h, 0, 8) != "EFI PART") return false;
            long entriesLba = BinaryUtil.I64(h, 72);
            uint count = BinaryUtil.U32(h, 80);
            uint entrySize = BinaryUtil.U32(h, 84);
            if (entrySize < 128 || entrySize > 4096 || count > 4096) return false;
            byte[] entries = new byte[count * entrySize];
            disk.ReadZeroPadded(entriesLba * ss, entries, 0, entries.Length);
            int idx = 0;
            for (int i = 0; i < count; i++)
            {
                int o = (int)(i * entrySize);
                Guid type = BinaryUtil.ReadGuid(entries, o);
                if (type == Guid.Empty) continue;
                long first = BinaryUtil.I64(entries, o + 32);
                long last = BinaryUtil.I64(entries, o + 40);
                if (first <= 0 || last < first) continue;
                idx++;
                result.Add(new PartitionInfo
                {
                    Index = idx,
                    Offset = first * ss,
                    Length = (last - first + 1) * ss,
                    Scheme = "GPT",
                    TypeGuid = type,
                    Name = BinaryUtil.ReadUtf16Z(entries, o + 56, 72),
                });
            }
            return true;
        }

        private static void ReadMbr(IRandomAccess disk, byte[] s0, int ss, List<PartitionInfo> result)
        {
            int idx = 0;
            for (int i = 0; i < 4; i++)
            {
                int o = 446 + i * 16;
                byte type = s0[o + 4];
                long start = BinaryUtil.U32(s0, o + 8);
                long len = BinaryUtil.U32(s0, o + 12);
                if (type == 0 || len == 0) continue;
                if (type == 0x05 || type == 0x0F || type == 0x85)
                {
                    ReadEbrChain(disk, start, ss, result, ref idx);
                    continue;
                }
                idx++;
                result.Add(new PartitionInfo { Index = idx, Offset = start * ss, Length = len * ss, Scheme = "MBR", MbrType = type });
            }
        }

        private static void ReadEbrChain(IRandomAccess disk, long extStart, int ss, List<PartitionInfo> result, ref int idx)
        {
            long ebr = extStart;
            for (int guard = 0; guard < 128; guard++)
            {
                if (ebr * ss + 512 > disk.Length) return;
                byte[] b = disk.ReadBytes(ebr * ss, 512);
                if (b[510] != 0x55 || b[511] != 0xAA) return;
                byte type = b[446 + 4];
                long start = BinaryUtil.U32(b, 446 + 8);
                long len = BinaryUtil.U32(b, 446 + 12);
                if (type != 0 && len != 0)
                {
                    idx++;
                    result.Add(new PartitionInfo { Index = idx, Offset = (ebr + start) * ss, Length = len * ss, Scheme = "MBR", MbrType = type });
                }
                byte ntype = b[446 + 16 + 4];
                long nstart = BinaryUtil.U32(b, 446 + 16 + 8);
                if (ntype == 0 || nstart == 0) return;
                ebr = extStart + nstart;
            }
        }

        /// <summary>
        /// 指定パーティションの先頭が NTFS ブートセクタか判定する。
        /// </summary>
        public static bool IsNtfs(IRandomAccess disk, PartitionInfo p)
        {
            if (p.Length < 4096) return false;
            byte[] b = new byte[512];
            disk.ReadZeroPadded(p.Offset, b, 0, 512);
            return Encoding.ASCII.GetString(b, 3, 8) == "NTFS    ";
        }
    }
}
