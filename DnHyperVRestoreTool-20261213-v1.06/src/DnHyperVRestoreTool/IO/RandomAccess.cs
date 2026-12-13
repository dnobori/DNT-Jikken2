// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: IO/RandomAccess.cs
// 目的: 「任意位置から読める読み取り専用データ源」の共通インターフェースと基本実装を提供する。
// 仕様・方針:
//   - 実ファイル、ファイルの一部区間 (パーティション)、NTFS 内のファイル、仮想ディスクの中身などを
//     全て IRandomAccess として扱い、VHDX-NTFS-VHDX のような入れ子構造を OS のマウント無しで読む。
//   - 元データ (src_dir) は読み取り専用で開く (FileAccess.Read)。書き込み API は持たせない。
// 注意: ReadAt は EOF 以外では要求バイト数を全て読む (不足時は 0 埋めしない)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:38 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.IO;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 読み取り専用のランダムアクセスデータ源。
    /// </summary>
    internal interface IRandomAccess : IDisposable
    {
        /// <summary>データ長 (バイト)。</summary>
        long Length { get; }

        /// <summary>表示用の名前。</summary>
        string Name { get; }

        /// <summary>
        /// 指定位置から読み込む。
        /// </summary>
        /// <param name="position">読み込み開始位置</param>
        /// <param name="buffer">格納先</param>
        /// <param name="offset">格納先の開始位置</param>
        /// <param name="count">読み込むバイト数</param>
        /// <returns>実際に読み込んだバイト数 (EOF の場合のみ count 未満)</returns>
        int ReadAt(long position, byte[] buffer, int offset, int count);
    }

    /// <summary>
    /// IRandomAccess の補助メソッド。
    /// </summary>
    internal static class RandomAccessExtensions
    {
        /// <summary>指定バイト数を必ず読む。不足すれば例外。</summary>
        public static void ReadExactly(this IRandomAccess ra, long position, byte[] buffer, int offset, int count)
        {
            int n = ra.ReadAt(position, buffer, offset, count);
            if (n != count)
            {
                throw new IOException(Lang.T("データの読み込みが途中で終わりました: ", "Unexpected end of data: ") +
                    ra.Name + " @" + position + " (" + n + "/" + count + ")");
            }
        }

        /// <summary>指定位置からバイト配列を読む。</summary>
        public static byte[] ReadBytes(this IRandomAccess ra, long position, int count)
        {
            byte[] b = new byte[count];
            ra.ReadExactly(position, b, 0, count);
            return b;
        }

        /// <summary>EOF を超える部分は 0 で埋めて読む。</summary>
        public static void ReadZeroPadded(this IRandomAccess ra, long position, byte[] buffer, int offset, int count)
        {
            int n = 0;
            if (position < ra.Length) n = ra.ReadAt(position, buffer, offset, (int)Math.Min(count, ra.Length - position));
            if (n < count) Array.Clear(buffer, offset + n, count - n);
        }
    }

    /// <summary>
    /// 実ファイルを読み取り専用で開いた IRandomAccess。
    /// </summary>
    internal sealed class FileRandomAccess : IRandomAccess
    {
        private readonly FileStream stream;
        private readonly object sync = new object();

        /// <summary>ファイルを読み取り専用で開く。</summary>
        /// <param name="path">ファイルパス</param>
        public FileRandomAccess(string path)
        {
            // 元データ保護のため必ず FileAccess.Read で開く
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.None);
            Name = path;
        }

        /// <inheritdoc/>
        public long Length { get { return stream.Length; } }

        /// <inheritdoc/>
        public string Name { get; private set; }

        /// <inheritdoc/>
        public int ReadAt(long position, byte[] buffer, int offset, int count)
        {
            lock (sync)
            {
                if (position >= stream.Length) return 0;
                stream.Position = position;
                int total = 0;
                while (total < count)
                {
                    int n = stream.Read(buffer, offset + total, count - total);
                    if (n <= 0) break;
                    total += n;
                }
                return total;
            }
        }

        /// <inheritdoc/>
        public void Dispose() { stream.Dispose(); }
    }

    /// <summary>
    /// 別の IRandomAccess の一部区間 (パーティション等) を表す。
    /// </summary>
    internal sealed class SubRangeRandomAccess : IRandomAccess
    {
        private readonly IRandomAccess inner;
        private readonly long start;
        private readonly long length;
        private readonly bool ownsInner;

        /// <summary>区間を作る。</summary>
        /// <param name="inner">元データ</param>
        /// <param name="start">開始位置</param>
        /// <param name="length">長さ</param>
        /// <param name="name">表示名</param>
        /// <param name="ownsInner">Dispose 時に元データも閉じるか</param>
        public SubRangeRandomAccess(IRandomAccess inner, long start, long length, string name, bool ownsInner)
        {
            this.inner = inner; this.start = start; this.length = length; this.ownsInner = ownsInner;
            Name = name;
        }

        /// <inheritdoc/>
        public long Length { get { return length; } }

        /// <inheritdoc/>
        public string Name { get; private set; }

        /// <inheritdoc/>
        public int ReadAt(long position, byte[] buffer, int offset, int count)
        {
            if (position >= length) return 0;
            int n = (int)Math.Min(count, length - position);
            return inner.ReadAt(start + position, buffer, offset, n);
        }

        /// <inheritdoc/>
        public void Dispose() { if (ownsInner) inner.Dispose(); }
    }

    /// <summary>
    /// メモリ上のバイト配列を IRandomAccess として扱う。
    /// </summary>
    internal sealed class MemoryRandomAccess : IRandomAccess
    {
        private readonly byte[] data;

        /// <summary>バイト配列から作る。</summary>
        public MemoryRandomAccess(byte[] data, string name) { this.data = data; Name = name; }

        /// <inheritdoc/>
        public long Length { get { return data.Length; } }

        /// <inheritdoc/>
        public string Name { get; private set; }

        /// <inheritdoc/>
        public int ReadAt(long position, byte[] buffer, int offset, int count)
        {
            if (position >= data.Length) return 0;
            int n = (int)Math.Min(count, data.Length - position);
            Buffer.BlockCopy(data, (int)position, buffer, offset, n);
            return n;
        }

        /// <inheritdoc/>
        public void Dispose() { }
    }
}
