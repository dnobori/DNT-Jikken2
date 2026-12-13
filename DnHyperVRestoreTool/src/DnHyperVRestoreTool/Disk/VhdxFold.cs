// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Disk/VhdxFold.cs
// 目的: 差分 VHDX の「統合 (折りたたみ)」(v1.03)。復元先にコピー済みの差分 VHDX (統合先) に、その子の層 (統合先の子から葉の順) の
//       データを直接書き込み、統合先 + 子の層を 1 個の差分 VHDX にする (親は統合先の親のまま)。
//       チェックポイントの再現で、現在の状態のディスクの差分チェーンから「どのチェックポイントからも参照されない中間のディスク」
//       (wbadmin のバックアップ時の一時的な回復チェックポイントのディスク等) を取り除くために使う (VmBackup.CurrentDiskFold)。
// 仕様・方針:
//   - 書き込む対象は本ツールが新規に作成したコピー先ファイルだけ (元データには一切書き込まない)。ログは使わずに直接書き込み、
//     最後に Flush(true) する (書きかけで中断した場合は、呼び出し側がファイルを削除する)。
//   - 子の層の各ペイロードブロックの BAT 状態ごとに、MS-VHDX 2.5.1.1 の意味を保って統合先へ書き込む:
//       NOT_PRESENT (親を参照)                  → 何もしない (下の層の内容がそのまま見える)。
//       ZERO / UNMAPPED / UNDEFINED (0。親を参照しない) → 統合先のブロック全体を覆う場合は同じ状態にする (FileOffsetMB は 0。
//                                                 層のファイル内の位置は統合先では意味を持たないため)。一部だけの場合は 0 をデータとして書く。
//       FULLY_PRESENT                           → ブロック全体のデータを書く。
//       PARTIALLY_PRESENT                       → セクタビットマップが 1 のセクタのデータだけを書く。
//     統合先のブロックへの書き込み:
//       FULLY_PRESENT     → その位置に上書きする。
//       PARTIALLY_PRESENT → その位置に上書きし、書いたセクタのビットを 1 にする (ブロック全体を書いた場合は FULLY_PRESENT にする)。
//       NOT_PRESENT       → ファイル末尾 (1MB 境界) に新しいブロックを確保して書く。ブロック全体なら FULLY_PRESENT、一部なら
//                           PARTIALLY_PRESENT とし、そのブロックの範囲のビットをいったん 0 にしてから書いたセクタだけ 1 にする
//                           (以前の古いビットを残さない)。チャンクのセクタビットマップブロックが無ければ 1MB 確保する (SB_BLOCK_PRESENT)。
//       ZERO / UNMAPPED / UNDEFINED → 0 で埋めた新しいブロックを確保して書き、FULLY_PRESENT にする (書かない部分は 0 = 元と同じ)。
//   - 内容が変わった場合は DataWriteGuid を新しくする (統合後のファイルを親とする差分ディスクは無い)。FileWriteGuid も新しくする。
//   - 書き込み後に開き直し、仮想ディスクの全範囲について「親を参照するか否か」と内容が、元の層の重ね合わせ
//     (葉 → … → 統合先) と一致することを検証する (一致しなければ例外 = その VM はエラー)。
//   - 子の層にデータが 1 ブロックも無い場合 (wbadmin の回復チェックポイントの葉では通常この場合) は何も書き込まない
//     (統合先の単純なコピーと同じ。DataWriteGuid も変えない)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-13 02:06 JST (初版) / 2026-12-13 03:15 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 差分 VHDX の統合 (折りたたみ) の結果。
    /// </summary>
    internal sealed class VhdxFoldResult
    {
        /// <summary>子の層に統合するブロックが無かった (統合先の単純なコピーと同じ)。</summary>
        public bool LayersEmpty;
        /// <summary>新たに確保したペイロードブロック数。</summary>
        public long BlocksAllocated;
        /// <summary>新たに確保したセクタビットマップブロック数。</summary>
        public long BitmapsAllocated;
        /// <summary>状態 (ZERO 等) だけを引き継いだブロック数。</summary>
        public long BlocksStateOnly;
        /// <summary>書き込んだデータ量 (バイト)。</summary>
        public long BytesWritten;
    }

    /// <summary>
    /// 差分 VHDX の統合 (折りたたみ)。
    /// </summary>
    internal static class VhdxFold
    {
        private const int BufferSize = 4 * 1024 * 1024;

        /// <summary>層に、親を参照しないブロック (NOT_PRESENT 以外の状態) が 1 つでもあるか。</summary>
        public static bool HasAnyBlock(VhdxImage img)
        {
            for (long b = 0; b < img.PayloadBlockCount; b++)
            {
                if ((int)(img.GetPayloadEntry(b) & 7) != VhdxConst.PayloadNotPresent) return true;
            }
            return false;
        }

        /// <summary>
        /// コピー済みの統合先 (dstPath, 内容は target と同じ) に、子の層 (target の子から葉の順) を書き込む。
        /// </summary>
        /// <param name="dstPath">復元先にコピー済みの統合先 (本ツールが作成したファイル)</param>
        /// <param name="target">統合先の元 (読み取り専用。ログ再生済みオーバーレイを持つ)</param>
        /// <param name="layers">子の層 (target の子から葉の順。読み取り専用)</param>
        /// <returns>結果</returns>
        public static VhdxFoldResult Apply(string dstPath, VhdxImage target, IList<VhdxImage> layers)
        {
            var result = new VhdxFoldResult();
            bool any = false;
            foreach (VhdxImage l in layers)
            {
                if (!l.IsDifferencing)
                    throw new InvalidDataException(Lang.T("統合する層が差分 VHDX ではありません: ", "A layer to fold is not a differencing VHDX: ") + l.Name);
                if (l.VirtualSize != target.VirtualSize || l.LogicalSectorSize != target.LogicalSectorSize)
                    throw new InvalidDataException(Lang.T("統合する層と統合先で仮想サイズまたは論理セクタサイズが異なります: ", "Virtual size or logical sector size differs between the layer and the fold target: ") + l.Name);
                if (HasAnyBlock(l)) any = true;
            }
            if (!target.IsDifferencing)
                throw new InvalidDataException(Lang.T("統合先が差分 VHDX ではありません: ", "The fold target is not a differencing VHDX: ") + target.Name);
            if (!any)
            {
                result.LayersEmpty = true;
                return result;
            }
            using (var fs = new FileStream(dstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 16))
            {
                var p = new Patcher(fs, target, result);
                foreach (VhdxImage l in layers) p.ApplyLayer(l);
                fs.Flush(true);
            }
            UpdateHeaders(dstPath);
            return result;
        }

        /// <summary>
        /// 統合後のファイルの内容が、元の層の重ね合わせ (葉 → … → 統合先) と一致することを検証する。
        /// 全範囲について「親を参照するか否か」が一致し、親を参照しない部分の内容が一致すること。
        /// </summary>
        public static void Verify(string dstPath, VhdxImage target, IList<VhdxImage> layers)
        {
            var progress = ProgressReporter.Current;
            var leafFirst = new List<IVirtualDiskImage>();
            for (int i = layers.Count - 1; i >= 0; i--) leafFirst.Add(layers[i]);
            leafFirst.Add(target);
            using (var dst = new VhdxImage(new FileRandomAccess(dstPath)))
            {
                string err = null;
                if (dst.HadPendingLog) err = "log still pending";
                else if (!dst.IsDifferencing) err = "HasParent";
                else if (dst.VirtualSize != target.VirtualSize) err = "VirtualSize";
                else if (dst.BlockSize != target.BlockSize) err = "BlockSize";
                else if (dst.LogicalSectorSize != target.LogicalSectorSize) err = "LogicalSectorSize";
                else if (dst.PhysicalSectorSize != target.PhysicalSectorSize) err = "PhysicalSectorSize";
                else if (dst.VirtualDiskId != target.VirtualDiskId) err = "Page83Data";
                else if (dst.ParentIdentityGuid != target.ParentIdentityGuid) err = "parent_linkage";
                if (err != null)
                    throw new IOException(Lang.T("統合後の検証に失敗しました (", "Verification after folding failed (") + err + "): " + dstPath);
                long size = dst.VirtualSize;
                byte[] a = new byte[BufferSize], b = new byte[BufferSize];
                long off = 0;
                long dataBytes = 0;
                while (off < size)
                {
                    long max = Math.Min(BufferSize, size - off);
                    RunKind ks;
                    IVirtualDiskImage simg;
                    long sfo;
                    long ns = CompositeRun(leafFirst, off, max, out ks, out simg, out sfo);
                    RunKind kd;
                    long dfo;
                    long nd = dst.GetRun(off, ns, out kd, out dfo);
                    long n = Math.Min(ns, nd);
                    if (n <= 0) throw new InvalidDataException("run length 0 at " + off);
                    bool sp = ks == RunKind.Parent, dp = kd == RunKind.Parent;
                    if (sp != dp)
                        throw new IOException(string.Format(Lang.T("統合後の検証に失敗しました (仮想オフセット {0} で親の参照の有無が一致しません): {1}", "Verification after folding failed (parent reference differs at virtual offset {0}): {1}"), off, dstPath));
                    if (!sp)
                    {
                        int cnt = (int)n;
                        if (ks == RunKind.Data) simg.ReadFileData(sfo, a, 0, cnt); else Array.Clear(a, 0, cnt);
                        if (kd == RunKind.Data) dst.ReadFileData(dfo, b, 0, cnt); else Array.Clear(b, 0, cnt);
                        for (int i = 0; i < cnt; i++)
                        {
                            if (a[i] != b[i])
                                throw new IOException(string.Format(Lang.T("統合後の検証に失敗しました (仮想オフセット {0} の内容が一致しません): {1}", "Verification after folding failed (content differs at virtual offset {0}): {1}"), off + i, dstPath));
                        }
                        dataBytes += cnt;
                    }
                    off += n;
                    progress.MaybePrint(false);
                }
                Log.Detail(string.Format(Lang.T("  統合の検証 OK (親を参照しない範囲 {0}): {1}", "  Fold verified (range not referring to the parent: {0}): {1}"), ProgressReporter.FormatSize(dataBytes), dstPath));
            }
        }

        /// <summary>
        /// 層の重ね合わせ (葉が先頭) の off からの連続した範囲の種類を返す。範囲の長さは max 以下。
        /// </summary>
        private static long CompositeRun(List<IVirtualDiskImage> leafFirst, long off, long max, out RunKind kind, out IVirtualDiskImage img, out long fileOffset)
        {
            long limit = max;
            for (int i = 0; i < leafFirst.Count; i++)
            {
                RunKind k;
                long fo;
                long n = leafFirst[i].GetRun(off, limit, out k, out fo);
                if (n < limit) limit = n;
                if (k != RunKind.Parent)
                {
                    kind = k;
                    img = leafFirst[i];
                    fileOffset = fo;
                    return limit;
                }
            }
            kind = RunKind.Parent;
            img = null;
            fileOffset = 0;
            return limit;
        }

        /// <summary>ヘッダを 2 つとも更新する (DataWriteGuid と FileWriteGuid を新しくする。ログ無し)。</summary>
        private static void UpdateHeaders(string dstPath)
        {
            ulong seq;
            long current;
            uint logLength;
            long logOffset;
            using (var img = new VhdxImage(new FileRandomAccess(dstPath)))
            {
                seq = img.Header.SequenceNumber;
                current = img.Header.FileOffset;
                logLength = img.Header.LogLength;
                logOffset = (long)img.Header.LogOffset;
            }
            Guid fileWrite = Guid.NewGuid();
            Guid dataWrite = Guid.NewGuid();
            byte[] h1 = VhdxWriter.BuildHeader(seq + 1, fileWrite, dataWrite, Guid.Empty, logLength, logOffset);
            byte[] h2 = VhdxWriter.BuildHeader(seq + 2, fileWrite, dataWrite, Guid.Empty, logLength, logOffset);
            // 現在の (シーケンス番号が大きい) ヘッダでない方から書く
            long first = current == VhdxConst.HeaderOffset1 ? VhdxConst.HeaderOffset2 : VhdxConst.HeaderOffset1;
            long second = first == VhdxConst.HeaderOffset1 ? VhdxConst.HeaderOffset2 : VhdxConst.HeaderOffset1;
            using (var fs = new FileStream(dstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 16))
            {
                fs.Position = first;
                fs.Write(h1, 0, h1.Length);
                fs.Flush(true);
                fs.Position = second;
                fs.Write(h2, 0, h2.Length);
                fs.Flush(true);
            }
        }

        /// <summary>
        /// コピー先の差分 VHDX への直接書き込み (BAT・セクタビットマップの更新とブロックの確保)。
        /// </summary>
        private sealed class Patcher
        {
            private readonly FileStream fs;
            private readonly VhdxFoldResult result;
            private readonly long batOffset;
            private readonly long batEntries;
            private readonly int blockSize;
            private readonly int sectorSize;
            private readonly long chunkRatio;
            private readonly long virtualSize;
            private long nextFree;
            private readonly Dictionary<long, ulong> entries = new Dictionary<long, ulong>();
            private readonly byte[] e8 = new byte[8];
            private readonly byte[] buf = new byte[BufferSize];
            private readonly byte[] zero = new byte[BufferSize];

            public Patcher(FileStream fs, VhdxImage layout, VhdxFoldResult result)
            {
                this.fs = fs;
                this.result = result;
                batOffset = layout.BatOffset;
                batEntries = layout.BatLength / 8;
                blockSize = layout.BlockSize;
                sectorSize = layout.LogicalSectorSize;
                chunkRatio = layout.ChunkRatio;
                virtualSize = layout.VirtualSize;
                if (blockSize % sectorSize != 0 || (blockSize / sectorSize) % 8 != 0)
                    throw new InvalidDataException("unexpected VHDX block/sector size: " + layout.Name);
                nextFree = BinaryUtil.RoundUp(fs.Length, VhdxConst.OneMb);
            }

            private static ulong Entry(long fileOffset, int state)
            {
                return ((ulong)(fileOffset / VhdxConst.OneMb) << 20) | (uint)state;
            }

            private static long OffsetOf(ulong entry)
            {
                return (long)(entry >> 20) * VhdxConst.OneMb;
            }

            private ulong GetEntry(long index)
            {
                ulong e;
                if (entries.TryGetValue(index, out e)) return e;
                if (index < 0 || index >= batEntries) throw new InvalidDataException("BAT index out of range: " + index);
                fs.Position = batOffset + index * 8;
                ReadFully(e8, 0, 8);
                e = BinaryUtil.U64(e8, 0);
                entries[index] = e;
                return e;
            }

            private void SetEntry(long index, ulong e)
            {
                if (index < 0 || index >= batEntries) throw new InvalidDataException("BAT index out of range: " + index);
                entries[index] = e;
                BinaryUtil.PutU64(e8, 0, e);
                fs.Position = batOffset + index * 8;
                fs.Write(e8, 0, 8);
            }

            private void ReadFully(byte[] b, int o, int n)
            {
                while (n > 0)
                {
                    int r = fs.Read(b, o, n);
                    if (r <= 0) throw new EndOfStreamException();
                    o += r;
                    n -= r;
                }
            }

            /// <summary>ファイル末尾 (1MB 境界) に領域を確保する (内容は 0)。</summary>
            private long Allocate(long size)
            {
                long pos = nextFree;
                nextFree += size;
                if (fs.Length < nextFree) fs.SetLength(nextFree);
                return pos;
            }

            /// <summary>チャンクのセクタビットマップブロックの位置 (無ければ確保する)。</summary>
            private long BitmapOffset(long chunk)
            {
                long idx = chunk * (chunkRatio + 1) + chunkRatio;
                ulong e = GetEntry(idx);
                if ((int)(e & 7) == VhdxConst.SectorBitmapPresent) return OffsetOf(e);
                long pos = Allocate(VhdxConst.OneMb);
                SetEntry(idx, Entry(pos, VhdxConst.SectorBitmapPresent));
                result.BitmapsAllocated++;
                return pos;
            }

            /// <summary>
            /// ブロック内の範囲 [inBlock, inBlock + n) のセクタのビットを 1 にする。clearBlock = true ならブロック全体のビットを先に 0 にする。
            /// </summary>
            private void SetBits(long block, long inBlock, long n, bool clearBlock)
            {
                if (inBlock % sectorSize != 0 || n % sectorSize != 0)
                    throw new InvalidDataException("unaligned write in a partially present block");
                long sectorsPerBlock = blockSize / sectorSize;
                long firstSector = block * sectorsPerBlock;
                long chunk = firstSector >> 23;
                long bitBase = firstSector - (chunk << 23);
                long bm = BitmapOffset(chunk);
                int byteLen = (int)(sectorsPerBlock >> 3);
                var bits = new byte[byteLen];
                fs.Position = bm + (bitBase >> 3);
                ReadFully(bits, 0, byteLen);
                if (clearBlock) Array.Clear(bits, 0, byteLen);
                long s0 = inBlock / sectorSize, s1 = (inBlock + n) / sectorSize;
                for (long s = s0; s < s1; s++) bits[s >> 3] |= (byte)(1 << (int)(s & 7));
                fs.Position = bm + (bitBase >> 3);
                fs.Write(bits, 0, byteLen);
            }

            /// <summary>統合先のブロック内の範囲にデータを書く (ブロックの状態に応じて確保・状態の更新を行う)。</summary>
            private void WriteInBlock(long block, long inBlock, byte[] data, int off, int n)
            {
                long idx = block + block / chunkRatio;
                ulong e = GetEntry(idx);
                int st = (int)(e & 7);
                long validLen = Math.Min(blockSize, virtualSize - block * blockSize);
                bool whole = inBlock == 0 && n == validLen;
                long pos;
                switch (st)
                {
                    case VhdxConst.PayloadFullyPresent:
                        pos = OffsetOf(e);
                        break;
                    case VhdxConst.PayloadPartiallyPresent:
                        pos = OffsetOf(e);
                        if (whole) SetEntry(idx, Entry(pos, VhdxConst.PayloadFullyPresent));
                        else SetBits(block, inBlock, n, false);
                        break;
                    case VhdxConst.PayloadNotPresent:
                        pos = Allocate(blockSize);
                        result.BlocksAllocated++;
                        if (whole) SetEntry(idx, Entry(pos, VhdxConst.PayloadFullyPresent));
                        else
                        {
                            SetBits(block, inBlock, n, true);
                            SetEntry(idx, Entry(pos, VhdxConst.PayloadPartiallyPresent));
                        }
                        break;
                    case VhdxConst.PayloadZero:
                    case VhdxConst.PayloadUnmapped:
                    case VhdxConst.PayloadUndefined:
                        // 親を参照しない 0 のブロック: 0 で埋めた新しいブロックに書く (書かない部分は 0 のまま)
                        pos = Allocate(blockSize);
                        result.BlocksAllocated++;
                        SetEntry(idx, Entry(pos, VhdxConst.PayloadFullyPresent));
                        break;
                    default:
                        throw new InvalidDataException(Lang.T("不正な BAT 状態です: ", "Invalid BAT state: ") + st);
                }
                fs.Position = pos + inBlock;
                fs.Write(data, off, n);
                result.BytesWritten += n;
            }

            /// <summary>仮想ディスク上の範囲にデータを書く (統合先のブロック単位に分割)。</summary>
            private void WriteRange(long vOffset, byte[] data, int off, int n)
            {
                while (n > 0)
                {
                    long block = vOffset / blockSize;
                    long inBlock = vOffset - block * blockSize;
                    int m = (int)Math.Min(n, blockSize - inBlock);
                    WriteInBlock(block, inBlock, data, off, m);
                    vOffset += m;
                    off += m;
                    n -= m;
                }
            }

            /// <summary>仮想ディスク上の範囲を「親を参照しない 0」にする (統合先のブロック全体を覆う部分は状態だけを設定)。</summary>
            private void ZeroRange(long vOffset, long length, int state)
            {
                long end = vOffset + length;
                while (vOffset < end)
                {
                    long block = vOffset / blockSize;
                    long inBlock = vOffset - block * blockSize;
                    long validLen = Math.Min(blockSize, virtualSize - block * blockSize);
                    long m = Math.Min(end - vOffset, validLen - inBlock);
                    if (inBlock == 0 && m == validLen)
                    {
                        SetEntry(block + block / chunkRatio, (uint)state);
                        result.BlocksStateOnly++;
                    }
                    else
                    {
                        long p = vOffset, r = m;
                        while (r > 0)
                        {
                            int c = (int)Math.Min(r, zero.Length);
                            WriteRange(p, zero, 0, c);
                            p += c;
                            r -= c;
                        }
                    }
                    vOffset += m;
                }
            }

            /// <summary>層 1 つ分を統合先へ書き込む。</summary>
            public void ApplyLayer(VhdxImage layer)
            {
                var progress = ProgressReporter.Current;
                long lbs = layer.BlockSize;
                for (long b = 0; b < layer.PayloadBlockCount; b++)
                {
                    ulong e = layer.GetPayloadEntry(b);
                    int st = (int)(e & 7);
                    if (st == VhdxConst.PayloadNotPresent) continue;
                    long vStart = b * lbs;
                    long vLen = Math.Min(lbs, virtualSize - vStart);
                    if (vLen <= 0) continue;
                    if (st == VhdxConst.PayloadZero || st == VhdxConst.PayloadUnmapped || st == VhdxConst.PayloadUndefined)
                    {
                        ZeroRange(vStart, vLen, st);
                        continue;
                    }
                    // FULLY_PRESENT / PARTIALLY_PRESENT: データのある範囲 (セクタビットマップが 1 の範囲) だけを書く
                    long off = vStart, end = vStart + vLen;
                    while (off < end)
                    {
                        RunKind k;
                        long fo;
                        long n = layer.GetRun(off, Math.Min(end - off, BufferSize), out k, out fo);
                        if (n <= 0) throw new InvalidDataException("run length 0 at " + off + ": " + layer.Name);
                        if (n > end - off) n = end - off;
                        if (k == RunKind.Data)
                        {
                            layer.ReadFileData(fo, buf, 0, (int)n);
                            WriteRange(off, buf, 0, (int)n);
                            progress.Add(n);
                        }
                        else if (k == RunKind.Zero)
                        {
                            ZeroRange(off, n, VhdxConst.PayloadZero);
                        }
                        off += n;
                        progress.MaybePrint(false);
                    }
                }
            }
        }
    }
}
