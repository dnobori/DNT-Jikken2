// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Backup/DiskImageInfo.cs
// 目的: 復元元の仮想ディスクファイル 1 つ分のメタデータ (形式・サイズ・識別子・親の候補) と、
//       解決済みの親 (差分チェーン) を保持する。
// 仕様・方針:
//   - 解析時に一度だけ開いてメタデータを取り出し、すぐ閉じる (多数の VM を扱ってもファイルを開きっぱなしにしない)。
//   - 親の特定はパス (relative_path 等) で候補を探し、識別子 (VHDX: DataWriteGuid と parent_linkage,
//     VHD: UniqueId と ParentUniqueId) が一致したものだけを親として採用する。一致しなければ親子関係を作らない。
//   - v1.06: RenamedFrom (自動回復で改名されたファイルの元のパス) と OutputName (復元先のファイル名。改名されたファイルは元の名前、
//     それ以外は従来どおりファイル名) を持つ。読み込みの失敗が入出力エラーか (LoadErrorIsIo) を記録する。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:03 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 仮想ディスクファイルの情報。
    /// </summary>
    internal sealed class DiskImageInfo
    {
        /// <summary>ファイル。</summary>
        public SourceEntry Entry;
        /// <summary>形式。</summary>
        public VirtualDiskFormat Format;
        /// <summary>形式の説明。</summary>
        public string FormatDescription = "";
        /// <summary>差分ディスクか。</summary>
        public bool IsDifferencing;
        /// <summary>固定サイズか。</summary>
        public bool IsFixed;
        /// <summary>仮想サイズ。</summary>
        public long VirtualSize;
        /// <summary>ファイルサイズ。</summary>
        public long FileLength;
        /// <summary>データを持つ領域の概算。</summary>
        public long AllocatedBytes;
        /// <summary>論理セクタサイズ。</summary>
        public int LogicalSectorSize;
        /// <summary>物理セクタサイズ。</summary>
        public int PhysicalSectorSize;
        /// <summary>ブロックサイズ。</summary>
        public int BlockSize;
        /// <summary>同一性 ID (VHDX: DataWriteGuid / VHD: UniqueId)。</summary>
        public Guid Identity;
        /// <summary>親の同一性 ID。</summary>
        public Guid ParentIdentity;
        /// <summary>親の同一性 ID その 2 (VHDX parent_linkage2)。</summary>
        public Guid ParentIdentity2;
        /// <summary>仮想ディスク ID。</summary>
        public Guid VirtualDiskId;
        /// <summary>未適用ログがあったか。</summary>
        public bool HadPendingLog;
        /// <summary>親のパス候補。</summary>
        public List<string> ParentCandidates = new List<string>();
        /// <summary>解決済みの親。</summary>
        public DiskImageInfo Parent;
        /// <summary>親の解決に失敗した場合の理由。</summary>
        public string ParentProblem;
        /// <summary>読み込みに失敗した場合の理由。</summary>
        public string LoadError;
        /// <summary>v1.06: 読み込みの失敗が入出力エラー (読み出しの失敗等) なら true (形式の破損等なら false)。</summary>
        public bool LoadErrorIsIo;
        /// <summary>
        /// v1.06: wbadmin のバックアップで、Hyper-V VSS ライターがこのファイルを改名して保存していた場合の、元のパス
        /// (VM の構成が参照しているパス。Components.xml の renamed_files の original_file_name)。改名されていなければ null。
        /// </summary>
        public string RenamedFrom;

        /// <summary>ファイル名。</summary>
        public string FileName { get { return Entry.Name; } }

        /// <summary>
        /// v1.06: 復元先で使うファイル名。改名されて保存されていたファイルは、Windows Server バックアップの復元と同じく元の名前に戻す。
        /// 改名されていなければ FileName と同じ。
        /// </summary>
        public string OutputName { get { return RenamedFrom != null ? VmBackup.FileNameOf(RenamedFrom) : FileName; } }

        /// <summary>表示用パス。</summary>
        public string DisplayPath { get { return Entry.DisplayPath; } }

        /// <summary>
        /// ファイルを開いてメタデータを読む (失敗しても例外にせず LoadError に記録)。
        /// </summary>
        public static DiskImageInfo Load(SourceEntry entry)
        {
            var info = new DiskImageInfo { Entry = entry };
            try
            {
                using (IVirtualDiskImage img = VirtualDiskFactory.Open(entry.Open()))
                {
                    info.Format = img.Format;
                    info.FormatDescription = img.FormatDescription;
                    info.IsDifferencing = img.IsDifferencing;
                    info.IsFixed = img.IsFixed;
                    info.VirtualSize = img.VirtualSize;
                    info.FileLength = img.FileLength;
                    info.AllocatedBytes = img.AllocatedBytesEstimate;
                    info.LogicalSectorSize = img.LogicalSectorSize;
                    info.PhysicalSectorSize = img.PhysicalSectorSize;
                    info.BlockSize = img.BlockSize;
                    info.Identity = img.IdentityGuid;
                    info.ParentIdentity = img.ParentIdentityGuid;
                    info.VirtualDiskId = img.VirtualDiskId;
                    info.HadPendingLog = img.HadPendingLog;
                    var vx = img as VhdxImage;
                    if (vx != null) info.ParentIdentity2 = vx.ParentIdentityGuid2;
                    if (img.ParentPathCandidates != null) info.ParentCandidates.AddRange(img.ParentPathCandidates);
                    entry.Length = img.FileLength;
                }
            }
            catch (Exception ex)
            {
                info.LoadError = ex.Message;
                info.LoadErrorIsIo = ScanIssues.KindOf(ex) == ScanIssueKind.Io;
            }
            return info;
        }

        /// <summary>イメージを開く (呼び出し側で Dispose)。</summary>
        public IVirtualDiskImage OpenImage()
        {
            return VirtualDiskFactory.Open(Entry.Open());
        }

        /// <summary>
        /// candidate がこのディスクの正しい親であるか (識別子の一致) を判定する。
        /// </summary>
        public bool IsParentIdentityMatch(DiskImageInfo candidate)
        {
            if (candidate == null || candidate.LoadError != null) return false;
            if (Format == VirtualDiskFormat.Vhdx)
            {
                if (candidate.Format != VirtualDiskFormat.Vhdx) return false;
                return (ParentIdentity != Guid.Empty && ParentIdentity == candidate.Identity) ||
                       (ParentIdentity2 != Guid.Empty && ParentIdentity2 == candidate.Identity);
            }
            if (candidate.Format != VirtualDiskFormat.Vhd) return false;
            return ParentIdentity != Guid.Empty && ParentIdentity == candidate.Identity;
        }

        /// <summary>葉から根までのチェーン (先頭が自分)。親が解決できない場合は途中まで。</summary>
        public List<DiskImageInfo> Chain
        {
            get
            {
                var list = new List<DiskImageInfo>();
                var seen = new HashSet<DiskImageInfo>();
                DiskImageInfo cur = this;
                while (cur != null && seen.Add(cur))
                {
                    list.Add(cur);
                    cur = cur.Parent;
                }
                return list;
            }
        }

        /// <summary>チェーン全体が解決済みか (根が非差分で、読み込みエラーが無い)。</summary>
        public bool ChainComplete
        {
            get
            {
                foreach (DiskImageInfo d in Chain)
                {
                    if (d.LoadError != null) return false;
                    if (d.IsDifferencing && d.Parent == null) return false;
                }
                return true;
            }
        }

        /// <summary>チェーンの問題の説明 (無ければ null)。</summary>
        public string ChainProblem
        {
            get
            {
                foreach (DiskImageInfo d in Chain)
                {
                    if (d.LoadError != null) return Lang.T("仮想ディスクを読めません: ", "Cannot read virtual disk: ") + d.DisplayPath + " (" + d.LoadError + ")";
                    if (d.IsDifferencing && d.Parent == null) return d.ParentProblem ?? (Lang.T("親ディスクが見つかりません: ", "Parent disk not found: ") + d.DisplayPath);
                }
                return null;
            }
        }

        /// <summary>統合 (マージ) 時に処理するデータ量の概算 (チェーン内の割り当て量の和。仮想サイズで頭打ち)。</summary>
        public long MergedDataEstimate
        {
            get
            {
                // 統合時に実際に読み書きするデータ量の見積り (チェーン各層の割り当て量の合計。仮想サイズが上限)
                long sum = 0;
                foreach (DiskImageInfo d in Chain) sum += d.AllocatedBytes;
                return Math.Min(sum, VirtualSize);
            }
        }

        /// <summary>統合 (マージ) 後の容量の概算 (チェーン内の割り当て量の和を仮想サイズで頭打ち + メタデータ・BAT 等)。</summary>
        public long MergedSizeEstimate
        {
            get
            {
                long sum = 0;
                foreach (DiskImageInfo d in Chain) sum += d.AllocatedBytes;
                if (sum > VirtualSize) sum = VirtualSize;
                return sum + 4L * 1024 * 1024 + (VirtualSize / (32L * 1024 * 1024)) * 8;
            }
        }
    }
}
