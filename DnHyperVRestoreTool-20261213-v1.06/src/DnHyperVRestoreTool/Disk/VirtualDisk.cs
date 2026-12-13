// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Disk/VirtualDisk.cs
// 目的: 仮想ディスク (VHDX / VHD / AVHDX / AVHD) 共通のインターフェース、形式判定、差分チェーンの統合読み取りを提供する。
// 仕様・方針:
//   - 各形式は「指定位置から同じ種類 (このファイルのデータ / ゼロ / 親を参照) が続く長さ」を返す GetRun を実装する。
//   - VirtualDiskChain は末端 (現在) から親へたどって、セクタ単位で正しいデータを返す。
//     差分の部分ブロック (セクタビットマップ) も正しく扱う。
//   - 一時ファイルを作らず、ブロック単位でストリーミング処理できるようにする (巨大ディスク対応)。
// 注意: 親子の整合性検査 (parent_linkage と親の DataWriteGuid の一致等) は DiskChainResolver 側で行う。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:40 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 仮想ディスク内のある範囲のデータの所在。
    /// </summary>
    internal enum RunKind
    {
        /// <summary>このファイル内にデータがある。</summary>
        Data,
        /// <summary>内容は 0。</summary>
        Zero,
        /// <summary>親ディスクの内容を参照する (差分ディスクの未書き込み領域)。</summary>
        Parent,
    }

    /// <summary>
    /// 仮想ディスクの形式。
    /// </summary>
    internal enum VirtualDiskFormat
    {
        /// <summary>不明。</summary>
        Unknown,
        /// <summary>VHDX (AVHDX を含む)。</summary>
        Vhdx,
        /// <summary>VHD (AVHD を含む)。</summary>
        Vhd,
    }

    /// <summary>
    /// 仮想ディスクイメージ 1 ファイル分の読み取りインターフェース。
    /// </summary>
    internal interface IVirtualDiskImage : IDisposable
    {
        /// <summary>表示名 (ファイル名)。</summary>
        string Name { get; }

        /// <summary>形式。</summary>
        VirtualDiskFormat Format { get; }

        /// <summary>形式の説明 (例: "VHDX 可変 (差分)")。</summary>
        string FormatDescription { get; }

        /// <summary>仮想ディスクのサイズ (バイト)。</summary>
        long VirtualSize { get; }

        /// <summary>論理セクタサイズ。</summary>
        int LogicalSectorSize { get; }

        /// <summary>物理セクタサイズ。</summary>
        int PhysicalSectorSize { get; }

        /// <summary>ブロックサイズ (割り当て単位)。</summary>
        int BlockSize { get; }

        /// <summary>差分ディスクなら true。</summary>
        bool IsDifferencing { get; }

        /// <summary>固定サイズディスクなら true。</summary>
        bool IsFixed { get; }

        /// <summary>このディスクの同一性 ID (VHDX: DataWriteGuid, VHD: UniqueId)。子の親参照と照合する。</summary>
        Guid IdentityGuid { get; }

        /// <summary>親の同一性 ID (VHDX: parent_linkage, VHD: ParentUniqueId)。差分でなければ Guid.Empty。</summary>
        Guid ParentIdentityGuid { get; }

        /// <summary>仮想ディスク ID (VHDX: Page83Data, VHD: UniqueId)。</summary>
        Guid VirtualDiskId { get; }

        /// <summary>親のパス候補 (相対パス優先の順)。</summary>
        IList<string> ParentPathCandidates { get; }

        /// <summary>未適用のログがあれば true (VHDX のみ)。</summary>
        bool HadPendingLog { get; }

        /// <summary>ファイル自体の長さ。</summary>
        long FileLength { get; }

        /// <summary>ファイルの生データ (読み取り専用。コピー用)。</summary>
        IRandomAccess RawFile { get; }

        /// <summary>このファイル内でデータを持つブロックのバイト数の概算。</summary>
        long AllocatedBytesEstimate { get; }

        /// <summary>
        /// 指定位置から最大 maxLength バイトのうち、同じ種類が続く長さを返す。
        /// </summary>
        /// <param name="offset">仮想ディスク上の位置</param>
        /// <param name="maxLength">最大長</param>
        /// <param name="kind">種類</param>
        /// <param name="fileOffset">Data の場合のファイル内位置</param>
        /// <returns>同じ種類が続くバイト数 (1 以上)</returns>
        long GetRun(long offset, long maxLength, out RunKind kind, out long fileOffset);

        /// <summary>ファイル内位置からデータを読む (GetRun の Data 用)。</summary>
        void ReadFileData(long fileOffset, byte[] buffer, int bufferOffset, int count);
    }

    /// <summary>
    /// 仮想ディスクファイルの形式判定と生成。
    /// </summary>
    internal static class VirtualDiskFactory
    {
        /// <summary>拡張子が仮想ディスクか判定する (.vhd/.vhdx/.avhd/.avhdx)。</summary>
        public static bool IsVirtualDiskExtension(string fileName)
        {
            string ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
            return ext == ".vhd" || ext == ".vhdx" || ext == ".avhd" || ext == ".avhdx";
        }

        /// <summary>
        /// 先頭と末尾の署名から形式を判定する。
        /// </summary>
        public static VirtualDiskFormat Detect(IRandomAccess ra)
        {
            if (ra.Length >= 8)
            {
                byte[] head = new byte[8];
                ra.ReadExactly(0, head, 0, 8);
                if (System.Text.Encoding.ASCII.GetString(head) == "vhdxfile") return VirtualDiskFormat.Vhdx;
                if (System.Text.Encoding.ASCII.GetString(head) == "conectix") return VirtualDiskFormat.Vhd;
            }
            if (ra.Length >= 512)
            {
                byte[] tail = new byte[512];
                ra.ReadExactly(ra.Length - 512, tail, 0, 512);
                if (System.Text.Encoding.ASCII.GetString(tail, 0, 8) == "conectix") return VirtualDiskFormat.Vhd;
                // 古い実装では 511 バイトのフッタもある
                if (System.Text.Encoding.ASCII.GetString(tail, 1, 8) == "conectix") return VirtualDiskFormat.Vhd;
            }
            return VirtualDiskFormat.Unknown;
        }

        /// <summary>
        /// IRandomAccess から仮想ディスクイメージを開く。
        /// </summary>
        /// <param name="ra">ファイルの中身 (所有権を移す)</param>
        /// <returns>イメージ</returns>
        public static IVirtualDiskImage Open(IRandomAccess ra)
        {
            VirtualDiskFormat f = Detect(ra);
            if (f == VirtualDiskFormat.Vhdx) return new VhdxImage(ra);
            if (f == VirtualDiskFormat.Vhd) return new VhdImage(ra);
            throw new InvalidDataException(Lang.T("仮想ディスクの形式を判別できません: ", "Unknown virtual disk format: ") + ra.Name);
        }
    }

    /// <summary>
    /// 差分チェーン (末端→…→ベース) を 1 つの仮想ディスクとして読む。
    /// </summary>
    internal sealed class VirtualDiskChain : IRandomAccess
    {
        private readonly List<IVirtualDiskImage> layers;
        private readonly bool ownsLayers;

        /// <summary>
        /// チェーンを作る。
        /// </summary>
        /// <param name="layersLeafFirst">末端 (子) を先頭、ベースを最後にした一覧</param>
        /// <param name="ownsLayers">Dispose 時に各レイヤを閉じるか</param>
        public VirtualDiskChain(IList<IVirtualDiskImage> layersLeafFirst, bool ownsLayers)
        {
            if (layersLeafFirst == null || layersLeafFirst.Count == 0) throw new ArgumentException("layers");
            layers = new List<IVirtualDiskImage>(layersLeafFirst);
            this.ownsLayers = ownsLayers;
        }

        /// <summary>レイヤ一覧 (末端が先頭)。</summary>
        public IList<IVirtualDiskImage> Layers { get { return layers; } }

        /// <summary>末端ディスク。</summary>
        public IVirtualDiskImage Leaf { get { return layers[0]; } }

        /// <summary>ベースディスク。</summary>
        public IVirtualDiskImage Base { get { return layers[layers.Count - 1]; } }

        /// <inheritdoc/>
        public long Length { get { return layers[0].VirtualSize; } }

        /// <inheritdoc/>
        public string Name { get { return layers[0].Name; } }

        /// <inheritdoc/>
        public int ReadAt(long position, byte[] buffer, int offset, int count)
        {
            if (position >= Length) return 0;
            int n = (int)Math.Min(count, Length - position);
            ReadLayer(0, position, buffer, offset, n);
            return n;
        }

        /// <summary>
        /// 指定レイヤから読み、親参照の部分は親レイヤから読む (再帰)。
        /// </summary>
        private void ReadLayer(int index, long position, byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                if (index >= layers.Count)
                {
                    // ベースより下は存在しないので 0
                    Array.Clear(buffer, offset, count);
                    return;
                }
                IVirtualDiskImage layer = layers[index];
                if (position >= layer.VirtualSize)
                {
                    // 親が子より小さい場合 (拡張後の差分) の超過部分は 0
                    Array.Clear(buffer, offset, count);
                    return;
                }
                RunKind kind;
                long fileOffset;
                long run = layer.GetRun(position, Math.Min(count, layer.VirtualSize - position), out kind, out fileOffset);
                if (run <= 0) throw new InvalidDataException("GetRun returned 0: " + layer.Name);
                int len = (int)Math.Min(run, count);
                if (kind == RunKind.Data) layer.ReadFileData(fileOffset, buffer, offset, len);
                else if (kind == RunKind.Zero) Array.Clear(buffer, offset, len);
                else ReadLayer(index + 1, position, buffer, offset, len);
                position += len; offset += len; count -= len;
            }
        }

        /// <summary>
        /// 指定範囲に、どれかのレイヤの実データが含まれるか判定する (ブロック割り当て情報のみで高速判定)。
        /// </summary>
        public bool HasAnyData(long position, long length)
        {
            return HasDataInLayer(0, position, Math.Min(length, Length - position));
        }

        private bool HasDataInLayer(int index, long position, long length)
        {
            while (length > 0)
            {
                if (index >= layers.Count) return false;
                IVirtualDiskImage layer = layers[index];
                if (position >= layer.VirtualSize) return false;
                RunKind kind;
                long fileOffset;
                long run = layer.GetRun(position, Math.Min(length, layer.VirtualSize - position), out kind, out fileOffset);
                if (run <= 0) throw new InvalidDataException("GetRun returned 0: " + layer.Name);
                if (kind == RunKind.Data) return true;
                if (kind == RunKind.Parent && HasDataInLayer(index + 1, position, run)) return true;
                position += run; length -= run;
            }
            return false;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (!ownsLayers) return;
            foreach (var l in layers)
            {
                try { l.Dispose(); } catch (Exception) { }
            }
        }
    }
}
