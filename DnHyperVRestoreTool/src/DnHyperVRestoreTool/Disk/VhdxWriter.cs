// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Disk/VhdxWriter.cs
// 目的: 新しい「容量可変 (dynamic) VHDX」をストリーミングで作成する (差分チェーンの統合出力用)。
// 仕様・方針:
//   - レイアウト: 0-1MB ヘッダ領域 (識別子, ヘッダ x2, リージョンテーブル x2) / 1MB ログ (空) / 2MB メタデータ / 3MB～ BAT / その後ペイロード。
//   - ブロックは番号の昇順に書き込む前提で、BAT は 1MB 単位でバッファしながら書き出す (64TB でもメモリ一定)。
//   - 全て 0 のブロックは書かずに未割り当て (NOT_PRESENT) とし、出力サイズを最小化する。
//   - 論理/物理セクタサイズと仮想ディスク ID (Page83Data) は元ディスクの値を引き継ぐ。
//   - 最後にヘッダ類を書き、Flush(true) でディスクへ確実に書き出す。
// 注意: VHDX の最大サイズは 64TB。ブロックサイズは 1MB～256MB の 2 のべき乗。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:44 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 容量可変 VHDX の書き込み。
    /// </summary>
    internal sealed class VhdxWriter : IDisposable
    {
        /// <summary>VHDX の最大仮想サイズ (64TB)。</summary>
        public const long MaxVirtualSize = 64L * 1024 * 1024 * 1024 * 1024;

        private const long LogOffset = 1 * VhdxConst.OneMb;
        private const long LogLength = 1 * VhdxConst.OneMb;
        private const long MetadataOffset = 2 * VhdxConst.OneMb;
        private const long MetadataLength = 1 * VhdxConst.OneMb;
        private const long BatOffset = 3 * VhdxConst.OneMb;
        private const int BatPageBytes = (int)VhdxConst.OneMb;

        private readonly FileStream fs;
        private readonly long virtualSize;
        private readonly int blockSize;
        private readonly int logicalSectorSize;
        private readonly int physicalSectorSize;
        private readonly Guid virtualDiskId;
        private readonly long chunkRatio;
        private readonly long payloadBlocks;
        private readonly long batLength;
        private long nextFree;
        private readonly byte[] batPage = new byte[BatPageBytes];
        private long batPageIndex = -1;
        private bool batPageDirty;
        private long lastBlockWritten = -1;
        private bool finished;

        /// <summary>出力ファイルのパス。</summary>
        public string Path { get; private set; }

        /// <summary>書き込んだ (データを持つ) ブロック数。</summary>
        public long WrittenBlocks { get; private set; }

        /// <summary>新しいディスクの DataWriteGuid。</summary>
        public Guid DataWriteGuid { get; private set; }

        /// <summary>ペイロードブロック数。</summary>
        public long PayloadBlocks { get { return payloadBlocks; } }

        /// <summary>ブロックサイズ。</summary>
        public int BlockSize { get { return blockSize; } }

        /// <summary>
        /// 新しい VHDX ファイルを作成する (既存ファイルがあればエラー)。
        /// </summary>
        /// <param name="path">出力パス</param>
        /// <param name="virtualSize">仮想サイズ (論理セクタの倍数)</param>
        /// <param name="blockSize">ブロックサイズ</param>
        /// <param name="logicalSectorSize">論理セクタサイズ (512/4096)</param>
        /// <param name="physicalSectorSize">物理セクタサイズ (512/4096)</param>
        /// <param name="virtualDiskId">仮想ディスク ID (Page83Data)</param>
        public VhdxWriter(string path, long virtualSize, int blockSize, int logicalSectorSize, int physicalSectorSize, Guid virtualDiskId)
        {
            if (virtualSize <= 0 || virtualSize > MaxVirtualSize)
                throw new ArgumentException(Lang.T("VHDX の仮想サイズが範囲外です: ", "VHDX virtual size out of range: ") + virtualSize);
            if (logicalSectorSize != 512 && logicalSectorSize != 4096) throw new ArgumentException("logicalSectorSize");
            if (physicalSectorSize != 512 && physicalSectorSize != 4096) physicalSectorSize = 4096;
            if (blockSize < VhdxConst.OneMb || blockSize > 256 * VhdxConst.OneMb || (blockSize & (blockSize - 1)) != 0)
                throw new ArgumentException("blockSize");
            if (virtualSize % logicalSectorSize != 0)
                throw new ArgumentException(Lang.T("仮想サイズが論理セクタサイズの倍数ではありません", "Virtual size is not a multiple of the logical sector size"));
            Path = path;
            this.virtualSize = virtualSize;
            this.blockSize = blockSize;
            this.logicalSectorSize = logicalSectorSize;
            this.physicalSectorSize = physicalSectorSize;
            this.virtualDiskId = virtualDiskId == Guid.Empty ? Guid.NewGuid() : virtualDiskId;
            chunkRatio = (1L << 23) * logicalSectorSize / blockSize;
            payloadBlocks = (virtualSize + blockSize - 1) / blockSize;
            long totalEntries = payloadBlocks + (payloadBlocks - 1) / chunkRatio;
            batLength = BinaryUtil.RoundUp(totalEntries * 8, VhdxConst.OneMb);
            nextFree = BatOffset + batLength;
            DataWriteGuid = Guid.NewGuid();
            fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20);
        }

        /// <summary>
        /// ブロックを書き込む (ブロック番号は昇順で呼ぶこと)。
        /// </summary>
        /// <param name="blockIndex">ペイロードブロック番号</param>
        /// <param name="data">データ</param>
        /// <param name="count">有効バイト数 (最終ブロックで短い場合は残りを 0 で埋める)</param>
        public void WriteBlock(long blockIndex, byte[] data, int count)
        {
            if (finished) throw new InvalidOperationException("finished");
            if (blockIndex <= lastBlockWritten || blockIndex >= payloadBlocks) throw new ArgumentException("blockIndex order");
            lastBlockWritten = blockIndex;
            fs.Position = nextFree;
            fs.Write(data, 0, count);
            if (count < blockSize)
            {
                // ブロックの残りを 0 で埋める
                byte[] zero = new byte[Math.Min(blockSize - count, 1 << 20)];
                int remain = blockSize - count;
                while (remain > 0)
                {
                    int n = Math.Min(remain, zero.Length);
                    fs.Write(zero, 0, n);
                    remain -= n;
                }
            }
            ulong entry = ((ulong)(nextFree / VhdxConst.OneMb) << 20) | (ulong)VhdxConst.PayloadFullyPresent;
            SetBatEntry(blockIndex + blockIndex / chunkRatio, entry);
            nextFree += blockSize;
            WrittenBlocks++;
        }

        private void SetBatEntry(long index, ulong entry)
        {
            long byteOffset = index * 8;
            long page = byteOffset / BatPageBytes;
            if (page != batPageIndex)
            {
                FlushBatPage();
                Array.Clear(batPage, 0, batPage.Length);
                batPageIndex = page;
            }
            BinaryUtil.PutU64(batPage, (int)(byteOffset - page * BatPageBytes), entry);
            batPageDirty = true;
        }

        private void FlushBatPage()
        {
            if (batPageIndex < 0 || !batPageDirty) return;
            long pos = BatOffset + batPageIndex * BatPageBytes;
            int len = (int)Math.Min(BatPageBytes, BatOffset + batLength - pos);
            fs.Position = pos;
            fs.Write(batPage, 0, len);
            batPageDirty = false;
        }

        /// <summary>
        /// ヘッダ・リージョンテーブル・メタデータを書いて完成させる。
        /// </summary>
        public void Finish()
        {
            if (finished) return;
            FlushBatPage();
            // ファイル長を確定 (BAT 領域とペイロードの末尾)
            if (fs.Length < nextFree) fs.SetLength(nextFree);

            // ファイル識別子
            byte[] ident = new byte[64 * 1024];
            Encoding.ASCII.GetBytes("vhdxfile", 0, 8, ident, 0);
            byte[] creator = Encoding.Unicode.GetBytes(AppInfo.Name + " " + AppInfo.Version);
            Buffer.BlockCopy(creator, 0, ident, 8, Math.Min(creator.Length, 510));
            fs.Position = 0;
            fs.Write(ident, 0, ident.Length);

            // メタデータ
            byte[] meta = BuildMetadata();
            fs.Position = MetadataOffset;
            fs.Write(meta, 0, meta.Length);

            // リージョンテーブル (2 つ)
            byte[] rt = BuildRegionTable();
            fs.Position = VhdxConst.RegionTableOffset1;
            fs.Write(rt, 0, rt.Length);
            fs.Position = VhdxConst.RegionTableOffset2;
            fs.Write(rt, 0, rt.Length);

            // ヘッダ (2 つ, シーケンス番号 1 と 2)
            Guid fileWrite = Guid.NewGuid();
            byte[] h1 = BuildHeader(1, fileWrite, DataWriteGuid, Guid.Empty, (uint)LogLength, LogOffset);
            byte[] h2 = BuildHeader(2, fileWrite, DataWriteGuid, Guid.Empty, (uint)LogLength, LogOffset);
            fs.Position = VhdxConst.HeaderOffset1;
            fs.Write(h1, 0, h1.Length);
            fs.Position = VhdxConst.HeaderOffset2;
            fs.Write(h2, 0, h2.Length);
            fs.Flush(true);
            finished = true;
        }

        /// <summary>
        /// VHDX ヘッダ (4KB) を作る。VhdxFileEditor からも使う。
        /// </summary>
        public static byte[] BuildHeader(ulong seq, Guid fileWrite, Guid dataWrite, Guid logGuid, uint logLength, long logOffset)
        {
            byte[] h = new byte[VhdxConst.HeaderSize];
            BinaryUtil.PutU32(h, 0, VhdxConst.SigHead);
            BinaryUtil.PutU64(h, 8, seq);
            BinaryUtil.PutGuid(h, 16, fileWrite);
            BinaryUtil.PutGuid(h, 32, dataWrite);
            BinaryUtil.PutGuid(h, 48, logGuid);
            BinaryUtil.PutU16(h, 64, 0);   // LogVersion
            BinaryUtil.PutU16(h, 66, 1);   // Version
            BinaryUtil.PutU32(h, 68, logLength);
            BinaryUtil.PutU64(h, 72, (ulong)logOffset);
            BinaryUtil.PutU32(h, 4, Crc32C.Compute(h, 0, h.Length));
            return h;
        }

        private byte[] BuildRegionTable()
        {
            byte[] rt = new byte[VhdxConst.RegionTableSize];
            BinaryUtil.PutU32(rt, 0, VhdxConst.SigRegi);
            BinaryUtil.PutU32(rt, 8, 2);
            BinaryUtil.PutGuid(rt, 16, VhdxConst.BatRegion);
            BinaryUtil.PutU64(rt, 32, (ulong)BatOffset);
            BinaryUtil.PutU32(rt, 40, (uint)batLength);
            BinaryUtil.PutU32(rt, 44, 1);
            BinaryUtil.PutGuid(rt, 48, VhdxConst.MetadataRegion);
            BinaryUtil.PutU64(rt, 64, (ulong)MetadataOffset);
            BinaryUtil.PutU32(rt, 72, (uint)MetadataLength);
            BinaryUtil.PutU32(rt, 76, 1);
            BinaryUtil.PutU32(rt, 4, Crc32C.Compute(rt, 0, rt.Length));
            return rt;
        }

        private byte[] BuildMetadata()
        {
            byte[] m = new byte[MetadataLength];
            Encoding.ASCII.GetBytes("metadata", 0, 8, m, 0);
            BinaryUtil.PutU16(m, 10, 5);
            int itemBase = 64 * 1024;
            // (ItemId, 相対オフセット, 長さ, フラグ)  フラグ: bit1=IsVirtualDisk, bit2=IsRequired
            AddMetaEntry(m, 0, VhdxConst.FileParameters, itemBase + 0, 8, 4);
            AddMetaEntry(m, 1, VhdxConst.VirtualDiskSize, itemBase + 8, 8, 6);
            AddMetaEntry(m, 2, VhdxConst.Page83Data, itemBase + 16, 16, 6);
            AddMetaEntry(m, 3, VhdxConst.LogicalSectorSize, itemBase + 32, 4, 6);
            AddMetaEntry(m, 4, VhdxConst.PhysicalSectorSize, itemBase + 36, 4, 6);
            BinaryUtil.PutU32(m, itemBase + 0, (uint)blockSize);
            BinaryUtil.PutU32(m, itemBase + 4, 0); // LeaveBlocksAllocated=0, HasParent=0
            BinaryUtil.PutU64(m, itemBase + 8, (ulong)virtualSize);
            BinaryUtil.PutGuid(m, itemBase + 16, virtualDiskId);
            BinaryUtil.PutU32(m, itemBase + 32, (uint)logicalSectorSize);
            BinaryUtil.PutU32(m, itemBase + 36, (uint)physicalSectorSize);
            return m;
        }

        private static void AddMetaEntry(byte[] m, int index, Guid id, int offset, int length, uint flags)
        {
            int o = 32 + index * 32;
            BinaryUtil.PutGuid(m, o, id);
            BinaryUtil.PutU32(m, o + 16, (uint)offset);
            BinaryUtil.PutU32(m, o + 20, (uint)length);
            BinaryUtil.PutU32(m, o + 24, flags);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            fs.Dispose();
        }
    }
}
