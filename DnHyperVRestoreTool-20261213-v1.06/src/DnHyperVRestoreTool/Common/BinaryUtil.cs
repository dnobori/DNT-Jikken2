// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Common/BinaryUtil.cs
// 目的: リトルエンディアン整数・GUID の読み書き、CRC32C (Castagnoli) 計算などのバイナリ補助関数を提供する。
// 仕様・方針:
//   - VHDX/VHD/NTFS/VMCX など全ての形式解析で共通に使う低レベル関数のみを置く。
//   - VHDX のヘッダ・リージョンテーブル・ログのチェックサムは CRC32C (多項式 0x82F63B78, 反転入出力)。
//   - .NET Framework 4.5 でも動作するよう、Span 等の新しい API は使わない。
// 注意: VHD (旧形式) はビッグエンディアンなので BE 版の関数も用意している。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:36 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// バイナリデータ操作の補助関数群。
    /// </summary>
    internal static class BinaryUtil
    {
        /// <summary>リトルエンディアン 16bit 符号なし整数を読む。</summary>
        public static ushort U16(byte[] b, int o) { return (ushort)(b[o] | (b[o + 1] << 8)); }

        /// <summary>リトルエンディアン 32bit 符号なし整数を読む。</summary>
        public static uint U32(byte[] b, int o)
        {
            return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        }

        /// <summary>リトルエンディアン 32bit 符号付き整数を読む。</summary>
        public static int I32(byte[] b, int o) { return (int)U32(b, o); }

        /// <summary>リトルエンディアン 64bit 符号なし整数を読む。</summary>
        public static ulong U64(byte[] b, int o) { return (ulong)U32(b, o) | ((ulong)U32(b, o + 4) << 32); }

        /// <summary>リトルエンディアン 64bit 符号付き整数を読む。</summary>
        public static long I64(byte[] b, int o) { return (long)U64(b, o); }

        /// <summary>ビッグエンディアン 16bit 符号なし整数を読む (VHD 用)。</summary>
        public static ushort BeU16(byte[] b, int o) { return (ushort)((b[o] << 8) | b[o + 1]); }

        /// <summary>ビッグエンディアン 32bit 符号なし整数を読む (VHD 用)。</summary>
        public static uint BeU32(byte[] b, int o)
        {
            return (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
        }

        /// <summary>ビッグエンディアン 64bit 符号なし整数を読む (VHD 用)。</summary>
        public static ulong BeU64(byte[] b, int o) { return ((ulong)BeU32(b, o) << 32) | BeU32(b, o + 4); }

        /// <summary>リトルエンディアン 16bit を書く。</summary>
        public static void PutU16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }

        /// <summary>リトルエンディアン 32bit を書く。</summary>
        public static void PutU32(byte[] b, int o, uint v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
        }

        /// <summary>リトルエンディアン 64bit を書く。</summary>
        public static void PutU64(byte[] b, int o, ulong v) { PutU32(b, o, (uint)v); PutU32(b, o + 4, (uint)(v >> 32)); }

        /// <summary>ビッグエンディアン 32bit を書く (VHD 用)。</summary>
        public static void PutBeU32(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
        }

        /// <summary>ビッグエンディアン 64bit を書く (VHD 用)。</summary>
        public static void PutBeU64(byte[] b, int o, ulong v) { PutBeU32(b, o, (uint)(v >> 32)); PutBeU32(b, o + 4, (uint)v); }

        /// <summary>
        /// Windows 形式 (先頭 3 フィールドがリトルエンディアン) の 16 バイトから GUID を作る。
        /// </summary>
        public static Guid ReadGuid(byte[] b, int o)
        {
            byte[] t = new byte[16];
            Buffer.BlockCopy(b, o, t, 0, 16);
            return new Guid(t);
        }

        /// <summary>GUID を Windows 形式 16 バイトで書き込む。</summary>
        public static void PutGuid(byte[] b, int o, Guid g)
        {
            byte[] t = g.ToByteArray();
            Buffer.BlockCopy(t, 0, b, o, 16);
        }

        /// <summary>
        /// ビッグエンディアン (RFC 4122 バイト順) の 16 バイトから GUID を作る (VHD の UniqueId 用)。
        /// </summary>
        public static Guid ReadGuidBigEndian(byte[] b, int o)
        {
            byte[] t = new byte[16];
            t[0] = b[o + 3]; t[1] = b[o + 2]; t[2] = b[o + 1]; t[3] = b[o];
            t[4] = b[o + 5]; t[5] = b[o + 4];
            t[6] = b[o + 7]; t[7] = b[o + 6];
            Buffer.BlockCopy(b, o + 8, t, 8, 8);
            return new Guid(t);
        }

        /// <summary>配列の指定範囲が全て 0 か判定する。</summary>
        public static bool IsAllZero(byte[] b, int o, int count)
        {
            int end = o + count;
            int i = o;
            // 8 バイト単位で高速に判定する
            while (i + 8 <= end)
            {
                if (BitConverter.ToInt64(b, i) != 0) return false;
                i += 8;
            }
            while (i < end)
            {
                if (b[i] != 0) return false;
                i++;
            }
            return true;
        }

        /// <summary>配列同士の範囲比較。</summary>
        public static bool BytesEqual(byte[] a, int ao, byte[] b, int bo, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (a[ao + i] != b[bo + i]) return false;
            }
            return true;
        }

        /// <summary>UTF-16LE の NUL 終端文字列を読む (maxBytes 以内)。</summary>
        public static string ReadUtf16Z(byte[] b, int o, int maxBytes)
        {
            int len = 0;
            while (len + 1 < maxBytes && o + len + 1 < b.Length && (b[o + len] != 0 || b[o + len + 1] != 0)) len += 2;
            return Encoding.Unicode.GetString(b, o, len);
        }

        /// <summary>バイト列を 16 進文字列にする (ログ用)。</summary>
        public static string ToHex(byte[] b, int o, int count)
        {
            var sb = new StringBuilder(count * 2);
            for (int i = 0; i < count; i++) sb.Append(b[o + i].ToString("x2"));
            return sb.ToString();
        }

        /// <summary>a を b の倍数に切り上げる。</summary>
        public static long RoundUp(long a, long b) { return (a + b - 1) / b * b; }

        /// <summary>FILETIME (100ns 単位, 1601 年起点 UTC) を DateTime(UTC) に変換する。不正値は null。</summary>
        public static DateTime? FileTimeToUtc(long fileTime)
        {
            if (fileTime <= 0) return null;
            try { return DateTime.FromFileTimeUtc(fileTime); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
    }

    /// <summary>
    /// CRC32C (Castagnoli) 計算。VHDX のチェックサムおよびファイル内容の検証ハッシュに使う。
    /// slicing-by-8 で高速化している。
    /// </summary>
    internal sealed class Crc32C
    {
        private static readonly uint[] Table = BuildTable();
        private uint state = 0xFFFFFFFFu;

        private static uint[] BuildTable()
        {
            // 8 個の 256 エントリ表 (slicing-by-8)
            var t = new uint[8 * 256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x82F63B78u : c >> 1;
                t[i] = c;
            }
            for (int s = 1; s < 8; s++)
            {
                for (int i = 0; i < 256; i++)
                {
                    uint prev = t[(s - 1) * 256 + i];
                    t[s * 256 + i] = (prev >> 8) ^ t[prev & 0xFF];
                }
            }
            return t;
        }

        /// <summary>データを追加する。</summary>
        public void Update(byte[] b, int o, int count)
        {
            uint c = state;
            int i = o;
            int end = o + count;
            uint[] t = Table;
            while (i + 8 <= end)
            {
                uint lo = c ^ (uint)(b[i] | (b[i + 1] << 8) | (b[i + 2] << 16) | (b[i + 3] << 24));
                uint hi = (uint)(b[i + 4] | (b[i + 5] << 8) | (b[i + 6] << 16) | (b[i + 7] << 24));
                c = t[7 * 256 + (lo & 0xFF)] ^ t[6 * 256 + ((lo >> 8) & 0xFF)] ^
                    t[5 * 256 + ((lo >> 16) & 0xFF)] ^ t[4 * 256 + (lo >> 24)] ^
                    t[3 * 256 + (hi & 0xFF)] ^ t[2 * 256 + ((hi >> 8) & 0xFF)] ^
                    t[1 * 256 + ((hi >> 16) & 0xFF)] ^ t[hi >> 24];
                i += 8;
            }
            while (i < end)
            {
                c = (c >> 8) ^ t[(c ^ b[i]) & 0xFF];
                i++;
            }
            state = c;
        }

        /// <summary>現在の CRC 値。</summary>
        public uint Value { get { return state ^ 0xFFFFFFFFu; } }

        /// <summary>一括計算。</summary>
        public static uint Compute(byte[] b, int o, int count)
        {
            var c = new Crc32C();
            c.Update(b, o, count);
            return c.Value;
        }

        /// <summary>
        /// 指定位置の 4 バイトを 0 とみなして CRC32C を計算する (VHDX の各構造体のチェックサム検証用)。
        /// </summary>
        public static uint ComputeWithZeroedField(byte[] b, int o, int count, int fieldOffset)
        {
            byte[] tmp = new byte[count];
            Buffer.BlockCopy(b, o, tmp, 0, count);
            tmp[fieldOffset] = 0; tmp[fieldOffset + 1] = 0; tmp[fieldOffset + 2] = 0; tmp[fieldOffset + 3] = 0;
            return Compute(tmp, 0, count);
        }
    }
}
