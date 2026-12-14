// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Backup/VmBackup.cs
// 目的: 検出された 1 つの「Hyper-V VM バックアップデータ」(Export-VM 出力 / wbadmin バックアップ内の VM) を解析し、
//       構成・チェックポイント木・仮想ディスクチェーン・復元可否・必要容量をまとめる。
// 仕様・方針:
//   - 「現在」の状態は、VM 構成が直接参照している仮想ディスクを起点とする (最新のチェックポイントや日時から推測しない)。
//   - バックアップ時に作成される一時 (回復) チェックポイント (種別 32768) は利用者向けの木からは除き、
//     その仮想ディスクは現在のディスクチェーンの一部としてのみ扱う。
//   - ディスクは復元元の中 (Export ではエクスポート先ディレクトリ配下、wbadmin では外側イメージ内の NTFS) だけから探す。
//     元ホストの絶対パスにあるファイルは使わない (元データ以外を誤って参照しないため)。
//   - 親ディスクは識別子が一致したものだけ採用する (DiskImageInfo.IsParentIdentityMatch)。
//   - v1.02: 解析結果の表示で、仮想スイッチ名の置換規則 (--nwreplace) に一致する接続先は置き換え後の名前も示す。
//   - v1.03: チェックポイントの再現 (RESTORE_SNAPSHOT) では、現在の状態の差分チェーンのうち「どのチェックポイントからも参照されない
//     中間のディスク」(wbadmin のバックアップ時に作られる一時的な回復チェックポイントのディスク等) と葉を、1 個の差分ディスクに統合
//     (折りたたみ) する計画 (CurrentDiskFold) を作る。統合後のディスクは中間のディスクのうち最も根に近いものの名前とし、その親は
//     チェックポイントが参照するディスク (またはチェーンの根) とする (Export-VM の出力・バックアップ完了後の Hyper-V と同じ構成)。
//     元の構成のまま (葉 → 孤立した中間のディスク → …) 接続すると、復元先の Hyper-V で「ディスク結合が保留中」となり、
//     チェックポイントの再作成でディスクを差し替えられない事例があったため (v1.02 の不具合)。
//   - v1.06: wbadmin の稼働中のバックアップで、Hyper-V が自動回復 (AutoRecovery) を行い、現在の状態の差分ディスクを別の名前
//     (例: <親の名前>-AutoRecovery.avhdx) で保存した場合、Components.xml の renamed_files により、構成が参照する元の名前から
//     バックアップ内の名前を引いて読む (RenamedEntryFor)。復元先のファイル名は元の名前 (DiskImageInfo.OutputName)。
//     renamed_files が空のバックアップ (v1.05 までに扱ったすべての例) では、ディスクの探し方と結果は v1.05 と同じ。
//     解析中の問題 (必要な項目・ファイルの欠落、読み取りエラー) を ScanIssues に記録する。バックアップ実行日時 (Time) と、その注意を表示する。
//   - v1.07: 解析結果の表示で、合成ネットワークアダプターの識別子 (VirtualSystemIdentifiers = 構成の ChannelInstanceGuid) も表示する。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:06 JST (初版) / 2026-12-14 08:51 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>バックアップの形式。</summary>
    internal enum BackupKind
    {
        /// <summary>Export-VM の出力。</summary>
        ExportVm,
        /// <summary>wbadmin (Windows Server バックアップ) の出力。</summary>
        WindowsImageBackup,
    }

    /// <summary>ドライブと、それが参照する仮想ディスク (葉)。</summary>
    internal sealed class DriveDisk
    {
        public VmDrive Drive;
        public DiskImageInfo Disk;
        public string Problem;
        /// <summary>v1.06: Problem が「本来あってはならない問題」(ファイルが無い・壊れている等) なら true (未対応の形式等は false)。</summary>
        public bool IsAnomaly;
        /// <summary>v1.06: IsAnomaly の種類。</summary>
        public ScanIssueKind AnomalyKind = ScanIssueKind.Logical;
    }

    /// <summary>チェックポイント (スナップショット) の木のノード。</summary>
    internal sealed class SnapshotNode
    {
        public VmConfig Config;
        /// <summary>利用者向けの木での親 (回復チェックポイントを飛ばした親)。</summary>
        public SnapshotNode Parent;
        /// <summary>利用者向けの木での子 (作成日時順)。</summary>
        public readonly List<SnapshotNode> Children = new List<SnapshotNode>();
        public readonly List<DriveDisk> Disks = new List<DriveDisk>();
        public bool HasMemoryState;
        public SourceEntry ConfigEntry;
        public bool IsBackupCheckpoint { get { return Config.SnapshotType == 32768; } }
        public Guid Id { get { return Config.Id; } }
    }

    /// <summary>
    /// チェックポイントの再現で、現在の状態のディスク (葉) と、どのチェックポイントからも参照されない中間のディスクを
    /// 1 個の差分ディスクに統合 (折りたたみ) する計画 (v1.03)。
    /// 例: 葉 X_(回復チェックポイント ID).avhdx → 中間 X_(GUID).avhdx (回復チェックポイントのディスク) → チェックポイントのディスク
    ///     を、「中間 X_(GUID).avhdx の名前で、内容は葉の現在の状態、親はチェックポイントのディスク」の 1 個にする。
    /// </summary>
    internal sealed class CurrentDiskFold
    {
        /// <summary>現在の状態のドライブ (Disk が葉)。</summary>
        public DriveDisk Drive;
        /// <summary>統合先 (出力のファイル名と、BAT 等の構造の元にするディスク)。孤立した中間のディスクのうち最も根に近いもの。</summary>
        public DiskImageInfo Target;
        /// <summary>Target に重ねる層 (Target の子から葉の順。最後が現在の状態のディスク)。</summary>
        public readonly List<DiskImageInfo> Layers = new List<DiskImageInfo>();
        /// <summary>統合後のディスクの親 (チェックポイントが参照するディスク、またはチェーンの根)。</summary>
        public DiskImageInfo Anchor;
        /// <summary>Target を参照しているバックアップ時の一時 (回復) チェックポイント (無ければ null)。</summary>
        public SnapshotNode BackupCheckpoint;

        /// <summary>統合で取り除かれる (出力しない) ファイル名の一覧 (表示用)。</summary>
        public string LayerNames
        {
            get
            {
                var names = new List<string>();
                foreach (DiskImageInfo d in Layers) names.Add(d.FileName);
                return string.Join(", ", names.ToArray());
            }
        }
    }

    /// <summary>
    /// v1.06: wbadmin のバックアップで、Hyper-V VSS ライターがバックアップ時に改名して保存したファイル
    /// (*_Components.xml の BACKUP_METADATA の renamed_files)。
    /// 稼働中の VM をゲスト内の VSS と整合させてバックアップすると (Windows Server 2012 R2 の Hyper-V 等)、Hyper-V はシャドウコピー内で
    /// 自動回復 (AutoRecovery) を行い、現在の状態の差分ディスクを「&lt;親の名前&gt;-AutoRecovery.avhdx」等の名前で保存する。
    /// Windows Server バックアップの復元は、このファイルを元の名前に戻して復元する。
    /// </summary>
    internal sealed class WsbRenamedFile
    {
        /// <summary>元のパス (VM の構成が参照しているパス)。</summary>
        public string OriginalPath = "";
        /// <summary>バックアップ内のパス (改名後)。</summary>
        public string RenamedPath = "";
    }

    /// <summary>wbadmin バックアップの付帯情報。</summary>
    internal sealed class WsbBackupInfo
    {
        public string WindowsImageBackupDir = "";
        public string ComputerName = "";
        public string BackupDirName = "";
        public string BackupDirPath = "";
        public string ComponentName = "";
        public string Caption = "";
        public readonly List<string> OuterImages = new List<string>();
        public readonly List<NtfsFileSystem> Volumes = new List<NtfsFileSystem>();
        public string ErrorLogText = "";
        public long ConfigVersionFromMetadata;
        /// <summary>v1.06: *_Components.xml から Hyper-V ライターのバックアップメタデータ (BACKUP_METADATA) を読めた場合 true。</summary>
        public bool HasBackupMetadata;
        /// <summary>v1.06: 稼働中の VM のバックアップか (hot_backup)。不明なら null。</summary>
        public bool? HotBackup;
        /// <summary>v1.06: シャドウコピー内のイメージがそのまま整合しているか (consistent_image_in_snapshot。0 = 自動回復が必要だった)。不明なら null。</summary>
        public long? ConsistentImageInSnapshot;
        /// <summary>v1.06: バックアップ時に改名して保存されたファイル (renamed_files)。</summary>
        public readonly List<WsbRenamedFile> RenamedFiles = new List<WsbRenamedFile>();
    }

    /// <summary>
    /// 1 つの VM バックアップ。
    /// </summary>
    internal sealed class VmBackup
    {
        public BackupKind Kind;
        /// <summary>検出されたディレクトリ (表示用, 末尾に区切り文字付き)。</summary>
        public string DetectedDirectory = "";
        /// <summary>Export-VM の場合のルート (Virtual Machines の親) のローカルパス。</summary>
        public string ExportRoot = "";
        public SourceFileSystem ConfigFs;
        public SourceEntry ConfigEntry;
        public VmConfig Config;
        public WsbBackupInfo Wsb;

        // ---- 解析結果 ----
        public readonly List<SnapshotNode> AllSnapshots = new List<SnapshotNode>();
        public readonly Dictionary<Guid, SnapshotNode> SnapshotById = new Dictionary<Guid, SnapshotNode>();
        public readonly List<SnapshotNode> Roots = new List<SnapshotNode>();
        public SnapshotNode CurrentParent;
        public readonly List<DriveDisk> CurrentDisks = new List<DriveDisk>();
        public UefiNvram Nvram;
        public bool CurrentHasMemoryState;
        public bool HasBackupCheckpoint;
        /// <summary>チェックポイントの再現で行う、現在の状態のディスクの統合 (v1.03)。</summary>
        public readonly List<CurrentDiskFold> CurrentFolds = new List<CurrentDiskFold>();
        public readonly List<string> Problems = new List<string>();
        public readonly List<string> SnapshotProblems = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Notes = new List<string>();
        public long EstimateMerge;
        public long EstimateSnapshot;
        public bool Analyzed;
        /// <summary>v1.06: バックアップ実行日時 (同名の VM のバックアップが複数ある場合の選定に使う)。</summary>
        public BackupTimeInfo Time;

        private readonly Dictionary<string, DiskImageInfo> diskCache = new Dictionary<string, DiskImageInfo>(StringComparer.OrdinalIgnoreCase);
        /// <summary>v1.06: 改名して保存されたファイル: 元のパス (正規化) → バックアップ内のエントリ。</summary>
        private readonly Dictionary<string, SourceEntry> renamedByOriginal = new Dictionary<string, SourceEntry>(StringComparer.OrdinalIgnoreCase);
        /// <summary>v1.06: 改名して保存されたファイル: バックアップ内のエントリの表示用パス → 元のパス。</summary>
        private readonly Dictionary<string, string> originalByRenamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>VM 名。</summary>
        public string VmName { get { return Config != null ? Config.Name : ""; } }

        /// <summary>形式の表示名。</summary>
        public string KindText
        {
            get
            {
                return Kind == BackupKind.ExportVm
                    ? Lang.T("Export-VM によるエクスポート", "Export-VM export")
                    : Lang.T("wbadmin (Windows Server バックアップ) の Hyper-V VM バックアップ", "wbadmin (Windows Server Backup) Hyper-V VM backup");
            }
        }

        /// <summary>利用者向けチェックポイント (回復チェックポイント以外) の数。</summary>
        public int UserSnapshotCount
        {
            get { int n = 0; foreach (SnapshotNode s in AllSnapshots) if (!s.IsBackupCheckpoint) n++; return n; }
        }

        // ============================================================
        // 解析
        // ============================================================

        /// <summary>
        /// 構成・チェックポイント・ディスクを解析する。
        /// </summary>
        public void Analyze()
        {
            Analyzed = true;
            PrepareRenamedFiles();
            CheckRequiredItems();
            LoadSnapshots();
            BuildTree();
            ResolveCurrentDisks();
            ResolveSnapshotDisks();
            PlanCurrentFolds();
            LoadNvram();
            DetectMemoryState();
            CheckOtherNotes();
            ComputeEstimates();
            NoteRenamedFiles();
        }

        /// <summary>
        /// v1.06: Hyper-V VSS ライターがバックアップ時に改名して保存したファイル (renamed_files) を、バックアップ内のファイルと対応付ける。
        /// 対応付けたファイルは、元のパスでディスクを探す際に最優先で使う (Windows Server バックアップの復元と同じ解釈)。
        /// </summary>
        private void PrepareRenamedFiles()
        {
            if (Wsb == null || Wsb.RenamedFiles.Count == 0) return;
            foreach (WsbRenamedFile rf in Wsb.RenamedFiles)
            {
                if (string.IsNullOrEmpty(rf.OriginalPath) || string.IsNullOrEmpty(rf.RenamedPath))
                {
                    ScanIssues.Logical(Lang.T("Hyper-V ライターのメタデータの renamed_files に、元の名前または改名後の名前が空の項目があります: ", "An item of renamed_files in the Hyper-V writer metadata has an empty original or renamed name: ") +
                                       "[" + rf.OriginalPath + "] -> [" + rf.RenamedPath + "]");
                    continue;
                }
                string vg;
                string inVol = StripVolume(rf.RenamedPath, out vg);
                SourceEntry hit = null;
                foreach (NtfsFileSystem fs in Wsb.Volumes)
                {
                    if (vg != null && !string.Equals(fs.ImageBaseName, vg, StringComparison.OrdinalIgnoreCase)) continue;
                    SourceEntry e = fs.GetEntry(inVol);
                    if (e != null && !e.IsDirectory) { hit = e; break; }
                }
                if (hit == null && vg != null)
                {
                    foreach (NtfsFileSystem fs in Wsb.Volumes)
                    {
                        SourceEntry e = fs.GetEntry(inVol);
                        if (e != null && !e.IsDirectory) { hit = e; break; }
                    }
                }
                if (hit == null)
                {
                    ScanIssues.Add(ScanIssueKind.Logical,
                        Lang.T("Hyper-V ライターのメタデータ (renamed_files) に記載された改名後のファイルが、バックアップ内に見つかりません: ", "The renamed file listed in the Hyper-V writer metadata (renamed_files) is not found in the backup: ") +
                        rf.RenamedPath + Lang.T(" (元の名前: ", " (original name: ") + rf.OriginalPath + ")", null, null);
                    continue;
                }
                renamedByOriginal[NormalizeOriginalPath(rf.OriginalPath)] = hit;
                originalByRenamed[hit.DisplayPath] = rf.OriginalPath;
            }
        }

        /// <summary>v1.06: 元のパスの比較用の正規化 (区切り文字の統一と、\?\ の除去)。</summary>
        private static string NormalizeOriginalPath(string p)
        {
            string s = (p ?? "").Replace('/', '\\').Trim();
            if (s.StartsWith("\\\\?\\", StringComparison.Ordinal) && !s.StartsWith("\\\\?\\Volume{", StringComparison.OrdinalIgnoreCase)) s = s.Substring(4);
            return s;
        }

        /// <summary>v1.06: 元のパスに対応する、改名して保存されたファイル (無ければ null)。</summary>
        private SourceEntry RenamedEntryFor(string originalPath)
        {
            if (renamedByOriginal.Count == 0) return null;
            SourceEntry e;
            if (renamedByOriginal.TryGetValue(NormalizeOriginalPath(originalPath), out e)) return e;
            // ドライブ文字とボリューム GUID パスの表記の違いに備え、ボリューム内のパスが一意に一致する場合も対応付ける
            string vg;
            string inVol = StripVolume(originalPath, out vg);
            SourceEntry only = null;
            int n = 0;
            foreach (KeyValuePair<string, SourceEntry> kv in renamedByOriginal)
            {
                string vg2;
                if (string.Equals(StripVolume(kv.Key, out vg2), inVol, StringComparison.OrdinalIgnoreCase)) { only = kv.Value; n++; }
            }
            return n == 1 ? only : null;
        }

        /// <summary>v1.06: 改名して保存されたファイルを使った場合の注記。</summary>
        private void NoteRenamedFiles()
        {
            var used = new List<string>();
            foreach (DiskImageInfo d in diskCache.Values)
            {
                if (d.RenamedFrom != null) used.Add(d.FileName + Lang.T(" (元の名前: ", " (original name: ") + FileNameOf(d.RenamedFrom) + ")");
            }
            if (used.Count == 0) return;
            used.Sort(StringComparer.OrdinalIgnoreCase);
            Notes.Add(string.Format(Lang.T(
                "このバックアップは稼働中の VM をゲスト内の VSS と整合させて取得したもの (オンラインバックアップ) で、Hyper-V がバックアップ時に自動回復 (AutoRecovery) を行い、現在の状態の差分ディスクを別の名前で保存しています: {0}。Hyper-V VSS ライターのメタデータ (*_Components.xml の renamed_files) に従い、Windows Server バックアップの復元と同じく、このファイルを元の名前のディスクとして扱います。",
                "This backup was taken while the VM was running, made consistent with the in-guest VSS (online backup). Hyper-V performed auto-recovery during the backup and saved the current-state differencing disk under another name: {0}. Following the Hyper-V VSS writer metadata (renamed_files in *_Components.xml), this file is treated as the disk of the original name, as the Windows Server Backup restore does."),
                string.Join(", ", used.ToArray())));
        }

        /// <summary>
        /// v1.06: VM の構成に存在すべき基本的な項目があるかを調べ、無ければ事前検査の問題として記録する (復元可否の判定は変えない)。
        /// </summary>
        private void CheckRequiredItems()
        {
            if (Config == null) return;
            ConfigNode r = Config.Root;
            if (r == null) return;
            var missing = new List<string>();
            if (Config.Id == Guid.Empty) missing.Add("properties/global_id");
            if (r.Get("properties/version") == null) missing.Add("properties/version");
            if (r.Get("properties/type_id") == null) missing.Add("properties/type_id");
            if (!Config.MemoryStartupMb.HasValue) missing.Add("settings/memory/bank/size");
            if (!Config.ProcessorCount.HasValue) missing.Add("settings/processors/count");
            if (missing.Count > 0)
                ScanIssues.Logical(Lang.T("VM の構成ファイルに、存在すべき項目がありません (または値が不正です): ", "Items that should exist are missing (or invalid) in the VM configuration file: ") +
                                   string.Join(", ", missing.ToArray()) + " (" + ConfigEntry.DisplayPath + ")");
        }

        private void LoadSnapshots()
        {
            string vmDir = ConfigFs.GetDirectory(ConfigEntry.Path);
            string root = ConfigFs.GetDirectory(vmDir);
            var dirs = new List<string>();
            SourceEntry sd = ConfigFs.FindChild(root, "Snapshots");
            if (sd != null && sd.IsDirectory) dirs.Add(sd.Path);
            foreach (string dir in dirs)
            {
                foreach (SourceEntry e in ConfigFs.ListDirectory(dir))
                {
                    if (e.IsDirectory) continue;
                    string ext = Path.GetExtension(e.Name).ToLowerInvariant();
                    if (ext != ".xml" && ext != ".vmcx") continue;
                    try
                    {
                        byte[] data = e.ReadAll(64L * 1024 * 1024);
                        ConfigNode n = ConfigFileReader.Read(data, e.DisplayPath);
                        VmConfig c = VmConfig.FromConfig(n, e.DisplayPath);
                        if (!c.IsSnapshot) continue;
                        bool mine = (c.LogicalId != Guid.Empty && c.LogicalId == Config.Id) || Config.SnapshotList.Contains(c.Id);
                        if (!mine) continue;
                        if (SnapshotById.ContainsKey(c.Id)) continue;
                        if (!c.CreationTimeUtc.HasValue)
                        {
                            // 稼働中の構成 (wbadmin バックアップ等) には作成日時が無い。Hyper-V は構成ファイルの作成日時を
                            // チェックポイントの作成日時として扱う (エクスポート時に書き込まれる値と一致することを確認済み)
                            c.CreationTimeUtc = ConfigFs.GetCreationTimeUtc(e);
                            c.CreationTimeFromFile = c.CreationTimeUtc.HasValue;
                        }
                        var node = new SnapshotNode { Config = c, ConfigEntry = e };
                        AllSnapshots.Add(node);
                        SnapshotById[c.Id] = node;
                    }
                    catch (Exception ex)
                    {
                        Warnings.Add(Lang.T("チェックポイント構成を読めません: ", "Cannot read checkpoint configuration: ") + e.DisplayPath + " (" + ex.Message + ")");
                        ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("チェックポイント構成を読めません: ", "Cannot read checkpoint configuration: ") + e.DisplayPath + " (" + ex.Message + ")", null, null);
                    }
                }
            }
            if (AllSnapshots.Exists(x => x.Config.CreationTimeFromFile && !x.IsBackupCheckpoint))
                Notes.Add(Lang.T("チェックポイントの構成内に作成日時の記録が無いため、各チェックポイント構成ファイルの作成日時 (NTFS) を作成日時として用いました (Hyper-V がエクスポート時に記録する値と同じです)。",
                                 "The checkpoint configurations have no creation time recorded, so the creation time (NTFS) of each checkpoint configuration file is used (the same value Hyper-V writes on export)."));
            foreach (Guid g in Config.SnapshotList)
            {
                if (!SnapshotById.ContainsKey(g))
                {
                    SnapshotProblems.Add(Lang.T("VM 構成に記載されたチェックポイントの構成ファイルが見つかりません: ", "Checkpoint configuration listed in the VM configuration not found: ") + g.ToString("D").ToUpperInvariant());
                    ScanIssues.Add(ScanIssueKind.Logical, Lang.T("VM 構成に記載されたチェックポイントの構成ファイルが見つかりません: ", "Checkpoint configuration listed in the VM configuration not found: ") + g.ToString("D").ToUpperInvariant(),
                                   null, Lang.T("チェックポイントを再現できません", "the checkpoints cannot be reproduced"));
                }
            }
            foreach (SnapshotNode n in AllSnapshots)
            {
                if (!n.IsBackupCheckpoint && !n.Config.CreationTimeUtc.HasValue)
                    ScanIssues.Logical(Lang.T("チェックポイントの作成日時が分かりません (構成内に記録が無く、ファイルの作成日時も得られません): ", "The creation time of a checkpoint is unknown (not recorded in the configuration, and the file creation time is unavailable): ") +
                                       n.Config.Name + " (" + n.ConfigEntry.DisplayPath + ")");
            }
        }

        /// <summary>回復チェックポイントを飛ばした「利用者向けの親」を得る。</summary>
        private SnapshotNode EffectiveParentOf(Guid parentId, HashSet<Guid> guard)
        {
            SnapshotNode p;
            while (parentId != Guid.Empty && SnapshotById.TryGetValue(parentId, out p))
            {
                if (!guard.Add(parentId)) return null;
                if (!p.IsBackupCheckpoint) return p;
                parentId = p.Config.ParentInstanceId;
            }
            return null;
        }

        private void BuildTree()
        {
            foreach (SnapshotNode n in AllSnapshots)
            {
                if (n.IsBackupCheckpoint) { HasBackupCheckpoint = true; continue; }
                Guid pid = n.Config.ParentInstanceId;
                SnapshotNode parent = EffectiveParentOf(pid, new HashSet<Guid>());
                if (pid != Guid.Empty && parent == null && !SnapshotById.ContainsKey(pid))
                {
                    SnapshotProblems.Add(Lang.T("チェックポイントの親が見つかりません: ", "Parent of checkpoint not found: ") + n.Config.Name + " (parent " + pid.ToString("D").ToUpperInvariant() + ")");
                    ScanIssues.Add(ScanIssueKind.Logical, Lang.T("チェックポイントの親が見つかりません: ", "Parent of checkpoint not found: ") + n.Config.Name + " (parent " + pid.ToString("D").ToUpperInvariant() + ")",
                                   null, Lang.T("チェックポイントを再現できません", "the checkpoints cannot be reproduced"));
                }
                n.Parent = parent;
                if (parent == null) Roots.Add(n); else parent.Children.Add(n);
            }
            Comparison<SnapshotNode> byTime = (a, b) =>
            {
                DateTime ta = a.Config.CreationTimeUtc ?? DateTime.MinValue, tb = b.Config.CreationTimeUtc ?? DateTime.MinValue;
                int r = ta.CompareTo(tb);
                return r != 0 ? r : string.Compare(a.Config.Name, b.Config.Name, StringComparison.OrdinalIgnoreCase);
            };
            Roots.Sort(byTime);
            foreach (SnapshotNode n in AllSnapshots) n.Children.Sort(byTime);
            CurrentParent = EffectiveParentOf(Config.ParentInstanceId, new HashSet<Guid>());
            if (Config.ParentInstanceId != Guid.Empty && !SnapshotById.ContainsKey(Config.ParentInstanceId))
            {
                SnapshotProblems.Add(Lang.T("現在の状態の親チェックポイントが見つかりません: ", "Parent checkpoint of the current state not found: ") + Config.ParentInstanceId.ToString("D").ToUpperInvariant());
                ScanIssues.Add(ScanIssueKind.Logical, Lang.T("現在の状態の親チェックポイントが見つかりません: ", "Parent checkpoint of the current state not found: ") + Config.ParentInstanceId.ToString("D").ToUpperInvariant(),
                               null, Lang.T("チェックポイントを再現できません", "the checkpoints cannot be reproduced"));
            }
            if (Roots.Count > 1)
                Warnings.Add(string.Format(Lang.T("チェックポイントの木の根が {0} 個あります。New-VM での再作成では根を 1 つにしかできないため、2 つ目以降の根は直前の状態の子として作成されます。",
                    "The checkpoint tree has {0} roots. Re-creation with New-VM can produce only one root, so the second and later roots are created as children of the preceding state."), Roots.Count));
        }

        private void ResolveCurrentDisks()
        {
            foreach (VmDrive d in Config.AllHardDisks)
            {
                var dd = ResolveDrive(d);
                CurrentDisks.Add(dd);
                if (dd.Problem != null)
                {
                    Problems.Add(dd.Problem);
                    if (dd.IsAnomaly) ScanIssues.Add(dd.AnomalyKind, dd.Problem, null, Lang.T("この VM は復元できません", "this VM cannot be restored"));
                }
            }
            foreach (VmDrive d in Config.IdeDrives) if (d.IsPhysical) Warnings.Add(Lang.T("物理ディスク (パススルー) は復元できません: ", "Physical (pass-through) disks cannot be restored: ") + d.LocationText);
            foreach (VmScsiController c in Config.ScsiControllers) foreach (VmDrive d in c.Drives) if (d.IsPhysical) Warnings.Add(Lang.T("物理ディスク (パススルー) は復元できません: ", "Physical (pass-through) disks cannot be restored: ") + d.LocationText);
        }

        private void ResolveSnapshotDisks()
        {
            foreach (SnapshotNode n in AllSnapshots)
            {
                if (n.IsBackupCheckpoint) continue;
                foreach (VmDrive d in n.Config.AllHardDisks)
                {
                    var dd = ResolveDrive(d);
                    n.Disks.Add(dd);
                    if (dd.Problem != null)
                    {
                        SnapshotProblems.Add("[" + n.Config.Name + "] " + dd.Problem);
                        if (dd.IsAnomaly) ScanIssues.Add(dd.AnomalyKind, "[" + n.Config.Name + "] " + dd.Problem, null, Lang.T("チェックポイントを再現できません (現在の状態の復元には影響しません)", "the checkpoints cannot be reproduced (restoring the current state is not affected)"));
                    }
                }
            }
        }

        /// <summary>
        /// v1.03: チェックポイントの再現で行う「現在の状態のディスクの統合 (折りたたみ)」を計画する。
        /// 現在の状態の差分チェーンを葉から根の方向へたどり、最初に現れる「チェックポイントが参照するディスク
        /// (チェックポイントのディスクのチェーンに含まれるもの)」またはチェーンの根を統合後の親 (Anchor) とする。
        /// 葉と Anchor の間に、どのチェックポイントからも参照されない中間のディスクが 1 個以上あれば、それらと葉を統合する。
        /// 中間のディスクが無ければ (葉の親がチェックポイントのディスク = Export-VM と同じ構成) 何もしない。
        /// VHDX 以外 (VHD) を含むチェーンは統合できないため、従来どおりそのまま復元し、警告を記録する。
        /// </summary>
        private void PlanCurrentFolds()
        {
            if (UserSnapshotCount == 0) return;
            var needed = new HashSet<DiskImageInfo>();
            foreach (SnapshotNode n in AllSnapshots)
            {
                if (n.IsBackupCheckpoint) continue;
                foreach (DriveDisk dd in n.Disks)
                {
                    if (dd.Disk == null) continue;
                    foreach (DiskImageInfo x in dd.Disk.Chain) needed.Add(x);
                }
            }
            foreach (DriveDisk dd in CurrentDisks)
            {
                if (dd.Disk == null || dd.Problem != null || !dd.Disk.ChainComplete) continue;
                List<DiskImageInfo> chain = dd.Disk.Chain;
                // 現在の状態のディスクそのものをチェックポイントも参照している (通常は起こらない) 場合は統合しない
                if (needed.Contains(chain[0])) continue;
                int k = 1;
                while (k < chain.Count - 1 && !needed.Contains(chain[k])) k++;
                // chain[k] が統合後の親。k < 2 は葉の親がすでにチェックポイントのディスク (または根) で、統合は不要
                if (k < 2) continue;
                var f = new CurrentDiskFold { Drive = dd, Target = chain[k - 1], Anchor = chain[k] };
                for (int i = k - 2; i >= 0; i--) f.Layers.Add(chain[i]);
                f.BackupCheckpoint = BackupCheckpointReferencing(f.Target);
                bool allVhdx = true;
                for (int i = 0; i < k; i++) if (chain[i].Format != VirtualDiskFormat.Vhdx) allVhdx = false;
                if (!allVhdx)
                {
                    var mids = new List<string>();
                    for (int i = 1; i < k; i++) mids.Add(chain[i].FileName);
                    Warnings.Add(string.Format(Lang.T(
                        "現在の状態のディスク ({0}) の差分チェーンに、どのチェックポイントからも参照されない中間のディスク ({1}) がありますが、VHD 形式のため統合できません。チェックポイントの再現 (--restore_snapshot:true) では、そのまま復元します (復元先の Hyper-V で「ディスク結合が保留中」のエラーになる場合があります)。",
                        "The differencing chain of the current-state disk ({0}) contains intermediate disk(s) not referenced by any checkpoint ({1}), but they cannot be folded because they are in VHD format. When reproducing checkpoints (--restore_snapshot:true) they are restored as they are (the target Hyper-V may report that a disk merge is pending)."),
                        dd.Drive.LocationText, string.Join(", ", mids.ToArray())));
                    continue;
                }
                CurrentFolds.Add(f);
            }
        }

        /// <summary>ディスク d を参照しているバックアップ時の一時 (回復) チェックポイント (ファイル名で照合。無ければ null)。</summary>
        private SnapshotNode BackupCheckpointReferencing(DiskImageInfo d)
        {
            foreach (SnapshotNode n in AllSnapshots)
            {
                if (!n.IsBackupCheckpoint) continue;
                foreach (VmDrive v in n.Config.AllHardDisks)
                {
                    if (string.Equals(FileNameOf(v.PathName), d.FileName, StringComparison.OrdinalIgnoreCase)) return n;
                    if (d.RenamedFrom != null && string.Equals(FileNameOf(v.PathName), d.OutputName, StringComparison.OrdinalIgnoreCase)) return n;
                }
            }
            return null;
        }

        /// <summary>現在の状態のドライブ dd の統合の計画 (無ければ null)。</summary>
        public CurrentDiskFold FoldOf(DriveDisk dd)
        {
            foreach (CurrentDiskFold f in CurrentFolds) if (f.Drive == dd) return f;
            return null;
        }

        /// <summary>統合先が d である統合の計画 (無ければ null)。</summary>
        public CurrentDiskFold FoldOfTarget(DiskImageInfo d)
        {
            foreach (CurrentDiskFold f in CurrentFolds) if (f.Target == d) return f;
            return null;
        }

        private DriveDisk ResolveDrive(VmDrive d)
        {
            var dd = new DriveDisk { Drive = d };
            if (string.IsNullOrEmpty(d.PathName))
            {
                dd.Problem = Lang.T("ハードディスクのパスが空です: ", "Hard disk path is empty: ") + d.LocationText;
                dd.IsAnomaly = true;
                return dd;
            }
            if (d.PathName.EndsWith(".vhds", StringComparison.OrdinalIgnoreCase))
            {
                dd.Problem = Lang.T("VHD セット (.vhds, 共有ディスク) には対応していません: ", "VHD Set (.vhds, shared disk) is not supported: ") + d.PathName;
                return dd;
            }
            SourceEntry e = FindDiskByOriginalPath(d.PathName, null);
            if (e == null)
            {
                dd.Problem = Lang.T("仮想ディスクが復元元に見つかりません: ", "Virtual disk not found in the source: ") + d.PathName + " (" + d.LocationText + ")";
                dd.IsAnomaly = true;
                return dd;
            }
            dd.Disk = GetDiskInfo(e);
            ResolveParents(dd.Disk, 0);
            string cp = dd.Disk.ChainProblem;
            if (cp != null)
            {
                dd.Problem = cp + " (" + d.LocationText + ")";
                dd.IsAnomaly = true;
                foreach (DiskImageInfo x in dd.Disk.Chain) if (x.LoadError != null && x.LoadErrorIsIo) dd.AnomalyKind = ScanIssueKind.Io;
            }
            return dd;
        }

        /// <summary>ディスク情報を得る (キャッシュ付き)。</summary>
        public DiskImageInfo GetDiskInfo(SourceEntry e)
        {
            DiskImageInfo info;
            if (diskCache.TryGetValue(e.DisplayPath, out info)) return info;
            info = DiskImageInfo.Load(e);
            // v1.06: バックアップ時に改名して保存されたファイルなら、元のパスを記録する
            string orig;
            if (originalByRenamed.TryGetValue(e.DisplayPath, out orig)) info.RenamedFrom = orig;
            diskCache[e.DisplayPath] = info;
            return info;
        }

        /// <summary>ファイル名部分 (\ / どちらの区切りにも対応)。</summary>
        public static string FileNameOf(string path)
        {
            if (path == null) return "";
            int i = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
            return i >= 0 ? path.Substring(i + 1) : path;
        }

        /// <summary>ドライブ文字・ボリューム GUID パス等を取り除いたボリューム内パス ("\dir\file")。</summary>
        public static string StripVolume(string path, out string volumeGuid)
        {
            volumeGuid = null;
            if (path == null) return "";
            string p = path.Replace('/', '\\');
            if (p.StartsWith("\\\\?\\Volume{", StringComparison.OrdinalIgnoreCase))
            {
                int close = p.IndexOf('}');
                if (close > 0)
                {
                    volumeGuid = p.Substring(11, close - 11);
                    return p.Substring(close + 1);
                }
            }
            if (p.StartsWith("\\\\?\\")) p = p.Substring(4);
            if (p.Length >= 2 && p[1] == ':') return p.Substring(2);
            return p;
        }

        private IEnumerable<SourceEntry> CandidateEntriesForPath(string originalPath, SourceEntry relativeTo)
        {
            string name = FileNameOf(originalPath);
            if (name.Length == 0) yield break;
            if (relativeTo != null)
            {
                SourceEntry s = relativeTo.Fs.FindChild(relativeTo.Fs.GetDirectory(relativeTo.Path), name);
                if (s != null && !s.IsDirectory) yield return s;
            }
            if (Kind == BackupKind.ExportVm)
            {
                SourceEntry vhdDir = ConfigFs.FindChild(ExportRoot, "Virtual Hard Disks");
                if (vhdDir != null)
                {
                    SourceEntry s = ConfigFs.FindChild(vhdDir.Path, name);
                    if (s != null && !s.IsDirectory) yield return s;
                }
                SourceEntry snapDir = ConfigFs.FindChild(ExportRoot, "Snapshots");
                if (snapDir != null)
                {
                    SourceEntry s = ConfigFs.FindFileRecursive(snapDir.Path, name, 3);
                    if (s != null) yield return s;
                }
                SourceEntry r = ConfigFs.FindFileRecursive(ExportRoot, name, 4);
                if (r != null) yield return r;
            }
            else if (Wsb != null)
            {
                // v1.06: Hyper-V VSS ライターが改名して保存したファイル (renamed_files) は、元のパスに対して最優先で使う
                // (Windows Server バックアップの復元は、改名後のファイルを元の名前に戻して復元する)
                SourceEntry renamed = RenamedEntryFor(originalPath);
                if (renamed != null) yield return renamed;
                string vg;
                string inVol = StripVolume(originalPath, out vg);
                foreach (NtfsFileSystem fs in Wsb.Volumes)
                {
                    if (vg != null && !string.Equals(fs.ImageBaseName, vg, StringComparison.OrdinalIgnoreCase)) continue;
                    SourceEntry s = fs.GetEntry(inVol);
                    if (s != null && !s.IsDirectory) yield return s;
                }
                if (vg != null)
                {
                    foreach (NtfsFileSystem fs in Wsb.Volumes)
                    {
                        SourceEntry s = fs.GetEntry(inVol);
                        if (s != null && !s.IsDirectory) yield return s;
                    }
                }
                // 既知のディスクと同じディレクトリを名前で探す
                var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (DiskImageInfo known in diskCache.Values)
                {
                    string dir = known.Entry.Fs.GetDirectory(known.Entry.Path);
                    if (!dirs.Add(known.Entry.Fs.DisplayPath(dir))) continue;
                    SourceEntry s = known.Entry.Fs.FindChild(dir, name);
                    if (s != null && !s.IsDirectory) yield return s;
                }
            }
        }

        /// <summary>
        /// 構成に書かれた元のパスから、復元元の中のディスクファイルを探す。
        /// </summary>
        public SourceEntry FindDiskByOriginalPath(string originalPath, SourceEntry relativeTo)
        {
            foreach (SourceEntry e in CandidateEntriesForPath(originalPath, relativeTo)) return e;
            return null;
        }

        /// <summary>
        /// 差分ディスクの親を (識別子を検証しながら) 再帰的に解決する。
        /// </summary>
        private void ResolveParents(DiskImageInfo child, int depth)
        {
            if (child == null || child.LoadError != null || !child.IsDifferencing || child.Parent != null || child.ParentProblem != null) return;
            if (depth > 512)
            {
                child.ParentProblem = Lang.T("差分ディスクのチェーンが深すぎます (循環の可能性): ", "Differencing chain too deep (possible loop): ") + child.DisplayPath;
                return;
            }
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var mismatches = new List<string>();
            string firstName = null;
            foreach (string cand in child.ParentCandidates)
            {
                if (string.IsNullOrEmpty(cand)) continue;
                if (firstName == null) firstName = FileNameOf(cand);
                var list = new List<SourceEntry>();
                SourceEntry rel = ResolveRelative(child.Entry, cand);
                if (rel != null) list.Add(rel);
                list.AddRange(CandidateEntriesForPath(cand, child.Entry));
                foreach (SourceEntry e in list)
                {
                    if (!tried.Add(e.DisplayPath)) continue;
                    if (string.Equals(e.DisplayPath, child.DisplayPath, StringComparison.OrdinalIgnoreCase)) continue;
                    DiskImageInfo p = GetDiskInfo(e);
                    if (child.IsParentIdentityMatch(p))
                    {
                        child.Parent = p;
                        ResolveParents(p, depth + 1);
                        return;
                    }
                    mismatches.Add(e.DisplayPath + (p.LoadError != null ? " (" + p.LoadError + ")" : " (ID " + p.Identity.ToString("B") + ")"));
                }
            }
            if (mismatches.Count > 0)
            {
                child.ParentProblem = string.Format(Lang.T(
                    "親ディスクの候補はありますが識別子が一致しないため、親子関係を成立させられません: 子={0} 期待する親 ID={1} 候補={2}",
                    "Parent candidates exist but their identifiers do not match, so the parent-child link cannot be established: child={0} expected parent ID={1} candidates={2}"),
                    child.DisplayPath, child.ParentIdentity.ToString("B"), string.Join(", ", mismatches.ToArray()));
            }
            else
            {
                child.ParentProblem = Lang.T("親ディスクが復元元に見つかりません: ", "Parent disk not found in the source: ") + (firstName ?? "?") + " (" + Lang.T("子: ", "child: ") + child.DisplayPath + ")";
            }
        }

        /// <summary>親ロケータの相対パスを子の位置から解決する。</summary>
        private static SourceEntry ResolveRelative(SourceEntry child, string cand)
        {
            string p = cand.Replace('/', '\\');
            if (p.StartsWith("\\\\") || (p.Length >= 2 && p[1] == ':')) return null; // 絶対パスは対象外
            var parts = new List<string>();
            SourceFileSystem fs = child.Fs;
            string dir = fs.GetDirectory(child.Path);
            string[] segs = p.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            string cur = dir;
            foreach (string s in segs)
            {
                if (s == ".") continue;
                if (s == "..") { cur = fs.GetDirectory(cur); continue; }
                cur = fs.Combine(cur, s);
            }
            SourceEntry e = fs.GetEntry(cur);
            if (e == null)
            {
                // 大文字小文字の違いを許容して名前で探す
                e = fs.FindChild(fs.GetDirectory(cur), FileNameOf(cur));
            }
            return e != null && !e.IsDirectory ? e : null;
        }

        private void LoadNvram()
        {
            if (Config.Generation != 2) return;
            if (Config.ConfigNvram != null) { Nvram = Config.ConfigNvram; return; }
            string dir = ConfigFs.GetDirectory(ConfigEntry.Path);
            string baseName = Path.GetFileNameWithoutExtension(ConfigEntry.Name);
            SourceEntry vmgs = ConfigFs.FindChild(dir, baseName + ".vmgs");
            if (vmgs == null && Config.GuestStateFilePath.Length > 0) vmgs = ConfigFs.FindChild(dir, FileNameOf(Config.GuestStateFilePath));
            if (vmgs == null)
            {
                Warnings.Add(Lang.T("第 2 世代 VM のゲスト状態ファイル (.vmgs) が見つからないため、UEFI の起動順序を復元できません。", "The guest state file (.vmgs) of the Generation 2 VM was not found, so the UEFI boot order cannot be restored."));
                ScanIssues.Add(ScanIssueKind.Logical, Lang.T("第 2 世代 VM のゲスト状態ファイル (.vmgs) が見つかりません: ", "The guest state file (.vmgs) of the Generation 2 VM is not found: ") + ConfigFs.DisplayPath(dir) + " (" + baseName + ".vmgs)",
                               null, Lang.T("UEFI の起動順序を復元できません", "the UEFI boot order cannot be restored"));
                return;
            }
            var warns = new List<string>();
            try
            {
                using (IRandomAccess ra = vmgs.Open())
                {
                    Nvram = UefiNvram.FromVmgs(ra, vmgs.DisplayPath, warns);
                }
            }
            catch (Exception ex)
            {
                warns.Add(Lang.T("VMGS を読めません: ", "Cannot read VMGS: ") + vmgs.DisplayPath + " (" + ex.Message + ")");
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("VMGS を読めません: ", "Cannot read VMGS: ") + vmgs.DisplayPath + " (" + ex.Message + ")", null, Lang.T("UEFI の起動順序を復元できません", "the UEFI boot order cannot be restored"));
            }
            Warnings.AddRange(warns);
            if (Nvram == null && warns.Count == 0)
                Warnings.Add(Lang.T("VMGS から UEFI 変数を取り出せませんでした: ", "Could not extract UEFI variables from VMGS: ") + vmgs.DisplayPath);
        }

        private void DetectMemoryState()
        {
            CurrentHasMemoryState = HasSavedState(Config, ConfigEntry);
            if (CurrentHasMemoryState)
                Notes.Add(Lang.T("バックアップ/エクスポート時点の VM はメモリ状態 (保存状態) を含んでいますが、New-VM による再作成ではメモリ状態は復元できません。VM はコールドブート (電源オフからの起動) になります。",
                    "The VM at backup/export time includes a memory (saved) state, but re-creation with New-VM cannot restore memory. The VM will cold boot."));
            int withMem = 0;
            foreach (SnapshotNode n in AllSnapshots)
            {
                if (n.IsBackupCheckpoint) continue;
                n.HasMemoryState = HasSavedState(n.Config, n.ConfigEntry);
                if (n.HasMemoryState) withMem++;
            }
            if (withMem > 0)
                Notes.Add(string.Format(Lang.T("{0} 個のチェックポイントがメモリ状態を含んでいますが、再作成したチェックポイントにはメモリ状態は含まれません (ディスク状態のみ)。",
                    "{0} checkpoint(s) include a memory state, but the re-created checkpoints contain disk state only."), withMem));
        }

        private bool HasSavedState(VmConfig c, SourceEntry configEntry)
        {
            const long threshold = 4L * 1024 * 1024;
            SourceFileSystem fs = configEntry.Fs;
            string dir = fs.GetDirectory(configEntry.Path);
            string baseName = Path.GetFileNameWithoutExtension(configEntry.Name);
            // 新形式: <GUID>.vmrs (メモリ状態があると大きい)
            SourceEntry vmrs = fs.FindChild(dir, baseName + ".vmrs");
            if (vmrs != null && vmrs.Length > threshold) return true;
            // 旧形式: <GUID>\<GUID>.bin
            if (c.SavedStateMemLocation.Length > 0)
            {
                SourceEntry sub = fs.FindChild(dir, baseName);
                if (sub != null && sub.IsDirectory)
                {
                    SourceEntry bin = fs.FindChild(sub.Path, FileNameOf(c.SavedStateMemLocation));
                    if (bin != null && bin.Length > threshold) return true;
                }
            }
            return false;
        }

        private void CheckOtherNotes()
        {
            ConfigNode man = Config.Root.Child("manifest");
            if (man != null)
            {
                foreach (ConfigNode v in man.Children)
                {
                    string nm = v.GetString("name", "") ?? "";
                    if (nm.IndexOf("TPM", StringComparison.OrdinalIgnoreCase) >= 0 || nm.IndexOf("Key Storage", StringComparison.OrdinalIgnoreCase) >= 0 || nm.IndexOf("Security", StringComparison.OrdinalIgnoreCase) >= 0)
                        Notes.Add(Lang.T("元の VM にはセキュリティデバイス (", "The original VM has a security device (") + nm + Lang.T(") があります。鍵などの保護状態は再作成した VM には引き継がれません (BitLocker 等の回復キーを用意してください)。", "). Protection state such as keys is not carried over to the re-created VM (prepare BitLocker recovery keys etc.)."));
                }
            }
            if (Wsb != null && Wsb.ErrorLogText.Trim().Length > 0)
                Warnings.Add(Lang.T("wbadmin のエラーログに記録があります: ", "The wbadmin error log has entries: ") + Wsb.ErrorLogText.Trim().Replace("\r", " ").Replace("\n", " "));
        }

        private void ComputeEstimates()
        {
            long merge = 0;
            foreach (DriveDisk dd in CurrentDisks)
            {
                if (dd.Disk == null) continue;
                List<DiskImageInfo> chain = dd.Disk.Chain;
                merge += chain.Count == 1 ? dd.Disk.FileLength : dd.Disk.MergedSizeEstimate;
            }
            EstimateMerge = merge;
            EstimateSnapshot = SnapshotModeBytes();
        }

        /// <summary>
        /// スナップショット復元モードで処理するバイト数の見積り (コピーするファイルのサイズ + 統合する層の割り当て量)。
        /// 必要容量の見積りと進捗表示の予定量に使う。
        /// </summary>
        public long SnapshotModeBytes()
        {
            long sum = 0;
            foreach (DiskImageInfo d in SnapshotModeFiles()) sum += d.FileLength;
            foreach (CurrentDiskFold f in CurrentFolds) foreach (DiskImageInfo l in f.Layers) sum += l.AllocatedBytes;
            return sum;
        }

        /// <summary>
        /// スナップショット復元モードでコピーする全ファイル (根に近い順)。
        /// v1.03: 統合 (CurrentDiskFold) するドライブは、葉の代わりに統合先 (Target) を起点にする (葉と中間の層は出力しない)。
        /// </summary>
        public List<DiskImageInfo> SnapshotModeFiles()
        {
            var result = new List<DiskImageInfo>();
            var seen = new HashSet<DiskImageInfo>();
            var leaves = new List<DiskImageInfo>();
            foreach (DriveDisk dd in CurrentDisks)
            {
                if (dd.Disk == null) continue;
                CurrentDiskFold f = FoldOf(dd);
                leaves.Add(f != null ? f.Target : dd.Disk);
            }
            foreach (SnapshotNode n in AllSnapshots)
            {
                if (n.IsBackupCheckpoint) continue;
                foreach (DriveDisk dd in n.Disks) if (dd.Disk != null) leaves.Add(dd.Disk);
            }
            foreach (DiskImageInfo leaf in leaves)
            {
                List<DiskImageInfo> chain = leaf.Chain;
                for (int i = chain.Count - 1; i >= 0; i--)
                {
                    if (seen.Add(chain[i])) result.Add(chain[i]);
                }
            }
            return result;
        }

        /// <summary>致命的な問題が無く、現在の状態を復元できるか。</summary>
        public bool CanRestoreCurrent { get { return Problems.Count == 0 && Config != null; } }

        /// <summary>チェックポイントも含めて復元できるか。</summary>
        public bool CanRestoreSnapshots { get { return CanRestoreCurrent && SnapshotProblems.Count == 0; } }

        // ============================================================
        // 表示
        // ============================================================

        /// <summary>
        /// 解析結果を人が読める形で出力する (1 行ずつ writer に渡す)。
        /// </summary>
        public void Describe(Action<string> w)
        {
            Describe(w, null);
        }

        /// <summary>
        /// 解析結果を人が読める形で出力する (1 行ずつ writer に渡す)。仮想スイッチ名の置換規則があれば、置き換え後の名前も示す。
        /// </summary>
        public void Describe(Action<string> w, SwitchNameRules rules)
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            w(Lang.T("  VM 名            : ", "  VM name          : ") + VmName);
            w(Lang.T("  検出ディレクトリ : ", "  Detected at      : ") + DetectedDirectory);
            w(Lang.T("  バックアップ形式 : ", "  Backup format    : ") + KindText);
            if (Time != null)
            {
                w(Lang.T("  バックアップ日時 : ", "  Backup time      : ") + Time.DisplayText);
                foreach (string d in Time.Doubts) w(Lang.T("    ※ 日時の注意: ", "    * Time caution: ") + d);
            }
            if (Wsb != null)
            {
                w(Lang.T("    コンピュータ名 : ", "    Computer name  : ") + Wsb.ComputerName + Lang.T("  バックアップ: ", "  backup: ") + Wsb.BackupDirName + "  (" + Wsb.Caption + ")");
                foreach (string img in Wsb.OuterImages) w(Lang.T("    外側イメージ   : ", "    Outer image    : ") + img);
                w(Lang.T("    ※ 特殊構造: 外側の仮想ディスク → NTFS ボリューム → その中の VM 構成ファイルと仮想ディスク (仮想ディスクの中の仮想ディスク) を直接読み取ります。",
                         "    * Nested structure: outer virtual disk -> NTFS volume -> VM configuration and virtual disks inside it (virtual disk inside a virtual disk) are read directly."));
            }
            w(Lang.T("  構成ファイル     : ", "  Configuration    : ") + ConfigEntry.DisplayPath);
            w(Lang.T("  VM ID            : ", "  VM ID            : ") + Config.Id.ToString("D").ToUpperInvariant());
            w(Lang.T("  世代             : 第 ", "  Generation       : ") + Config.Generation + Lang.T(" 世代 (", " (") + (Config.Generation == 2 ? "UEFI" : "BIOS") + ")");
            w(Lang.T("  構成バージョン   : ", "  Config version   : ") + Config.ConfigVersionText + "  (" + HyperVVersions.SupportingHostsText(Config.ConfigVersion) + ")");
            string mem = Config.MemoryStartupMb.HasValue ? Config.MemoryStartupMb.Value + " MB" : "?";
            if (Config.DynamicMemory == true) mem += Lang.T(" (動的メモリ: 最小 ", " (dynamic: min ") + Config.MemoryMinimumMb + " MB / " + Lang.T("最大 ", "max ") + Config.MemoryMaximumMb + " MB)";
            else mem += Lang.T(" (静的)", " (static)");
            w(Lang.T("  メモリ           : ", "  Memory           : ") + mem);
            w(Lang.T("  プロセッサ数     : ", "  Processors       : ") + (Config.ProcessorCount.HasValue ? Config.ProcessorCount.Value.ToString(ci) : "?"));
            w(Lang.T("  ネットワーク     : ", "  Network adapters : ") + Config.Nics.Count + Lang.T(" 個", ""));
            foreach (VmNic n in Config.Nics)
            {
                w("    - " + (n.IsLegacy ? Lang.T("[レガシー] ", "[legacy] ") : "") + n.Name + "  MAC " + n.MacDisplay + (n.StaticMac ? Lang.T(" (静的)", " (static)") : Lang.T(" (動的)", " (dynamic)")) +
                  Lang.T("  スイッチ: ", "  switch: ") + (n.SwitchName.Length > 0 ? n.SwitchName + MappedSwitchText(n.SwitchName, rules) : Lang.T("(未接続)", "(not connected)")) +
                  (n.Vlan != null && n.Vlan.Mode != 0 ? "  VLAN: " + n.Vlan : "") + (n.MacSpoofing ? Lang.T("  MAC スプーフィング許可", "  MAC spoofing on") : ""));
                // v1.07: 合成ネットワークアダプターの識別子 (ゲストの OS がアダプターを区別する値。復元時はこの値で作成する)
                if (!n.IsLegacy)
                    w(Lang.T("      識別子 (VirtualSystemIdentifiers): ", "      Identifier (VirtualSystemIdentifiers): ") +
                      (n.ChannelInstanceGuid != Guid.Empty ? n.ChannelInstanceGuid.ToString("B") : Lang.T("(構成に記録なし)", "(not recorded in the configuration)")));
            }
            w(Lang.T("  仮想ディスク (現在の状態):", "  Virtual disks (current state):"));
            if (CurrentDisks.Count == 0) w(Lang.T("    (なし)", "    (none)"));
            foreach (DriveDisk dd in CurrentDisks)
            {
                w("    - " + dd.Drive.LocationText + ": " + FileNameOf(dd.Drive.PathName));
                if (dd.Disk != null)
                {
                    List<DiskImageInfo> chain = dd.Disk.Chain;
                    for (int i = 0; i < chain.Count; i++)
                    {
                        DiskImageInfo d = chain[i];
                        w("        " + (i == 0 ? Lang.T("葉 ", "leaf ") : new string(' ', Math.Min(i, 8)) + "<- ") + d.FileName + "  [" + d.FormatDescription +
                          Lang.T(", 仮想 ", ", virtual ") + ProgressReporter.FormatSize(d.VirtualSize) + Lang.T(", ファイル ", ", file ") + ProgressReporter.FormatSize(d.FileLength) +
                          ", LSS/PSS " + d.LogicalSectorSize + "/" + d.PhysicalSectorSize + (d.HadPendingLog ? Lang.T(", 未適用ログあり", ", pending log") : "") + "]");
                        if (d.RenamedFrom != null)
                            w("        " + new string(' ', i == 0 ? 3 : Math.Min(i, 8) + 3) + Lang.T("※ 元の名前 ", "* original name ") + FileNameOf(d.RenamedFrom) +
                              Lang.T(" (Hyper-V がバックアップ時に自動回復 (AutoRecovery) を行い、この名前で保存。Components.xml の renamed_files による)", " (Hyper-V performed auto-recovery during the backup and saved it under this name; from renamed_files in Components.xml)"));
                    }
                }
                CurrentDiskFold f = FoldOf(dd);
                if (f != null)
                {
                    var mids = new List<string>();
                    List<DiskImageInfo> chain = dd.Disk.Chain;
                    for (int i = 1; i < chain.Count && chain[i] != f.Anchor; i++) mids.Add(chain[i].FileName);
                    string bc = f.BackupCheckpoint != null
                        ? Lang.T("。バックアップ時の一時チェックポイント ", "; disk of the temporary backup checkpoint ") + f.BackupCheckpoint.Id.ToString("D").ToUpperInvariant().Substring(0, 8) + Lang.T("… のディスク", "…")
                        : "";
                    w(Lang.T("        ※ チェックポイントの再現では、葉と、どのチェックポイントからも参照されない中間のディスク (",
                             "        * When reproducing checkpoints, the leaf and the intermediate disk(s) not referenced by any checkpoint (") +
                      string.Join(", ", mids.ToArray()) + bc + Lang.T(") を 1 個の差分ディスクに統合して復元します (親: ", ") are folded into one differencing disk (parent: ") +
                      f.Anchor.FileName + Lang.T("。Export-VM の出力と同じ構成)。", "; the same layout as an Export-VM output)."));
                    w(Lang.T("        統合後の現在の状態のディスク (", "        Current-state disk after folding (") + dd.Drive.LocationText + "): " + f.Target.FileName);
                }
                if (dd.Problem != null) w(Lang.T("      [問題] ", "      [problem] ") + dd.Problem);
            }
            foreach (VmDrive d in Config.IdeDrives) if (d.IsDvd) w(Lang.T("    - DVD ドライブ ", "    - DVD drive ") + d.LocationText);
            foreach (VmScsiController c in Config.ScsiControllers) foreach (VmDrive d in c.Drives) if (d.IsDvd) w(Lang.T("    - DVD ドライブ ", "    - DVD drive ") + d.LocationText);
            w(Lang.T("  チェックポイント : ", "  Checkpoints      : ") + UserSnapshotCount + Lang.T(" 個", "") +
              (HasBackupCheckpoint ? Lang.T(" (他にバックアップ時の一時チェックポイントあり: 木からは除外)", " (plus a temporary backup checkpoint: excluded from the tree)") : ""));
            if (UserSnapshotCount > 0 || CurrentParent != null)
            {
                foreach (SnapshotNode r in Roots) DescribeNode(r, "    ", w);
                if (CurrentParent == null) w("    * " + Lang.T("現在の状態 (どのチェックポイントの子でもない)", "Current state (not a child of any checkpoint)"));
            }
            if (Nvram != null)
            {
                w(Lang.T("  UEFI 起動順序    : (", "  UEFI boot order  : (") + Nvram.Source + ")");
                foreach (EfiBootEntry be in Nvram.GetBootEntries()) w("    - " + be);
            }
            else if (Config.Generation == 1 && Config.BiosBootOrder.Count > 0)
            {
                w(Lang.T("  BIOS 起動順序    : ", "  BIOS boot order  : ") + string.Join(", ", Config.BiosBootOrder.ToArray()));
            }
            if (Config.Generation == 2 && Config.SecureBoot.HasValue)
                w(Lang.T("  セキュアブート   : ", "  Secure boot      : ") + (Config.SecureBoot.Value ? "On" : "Off") + (Config.SecureBootTemplateId.Length > 0 ? "  template " + Config.SecureBootTemplateId : ""));
            w(Lang.T("  必要容量の見積   : 現在の状態のみ (統合) ", "  Estimated space  : current state only (merged) ") + ProgressReporter.FormatSize(EstimateMerge) +
              Lang.T(" / チェックポイントも復元 ", " / with checkpoints ") + ProgressReporter.FormatSize(EstimateSnapshot));
            foreach (string s in Problems) w(Lang.T("  [致命的な問題] ", "  [FATAL] ") + s);
            foreach (string s in SnapshotProblems) w(Lang.T("  [チェックポイント復元の問題] ", "  [checkpoint problem] ") + s);
            foreach (string s in Warnings) w(Lang.T("  [警告] ", "  [warning] ") + s);
            foreach (string s in Notes) w(Lang.T("  [注記] ", "  [note] ") + s);
            string verdict;
            if (!CanRestoreCurrent) verdict = Lang.T("復元できません (上記の致命的な問題を参照)", "NOT restorable (see the fatal problems above)");
            else if (!CanRestoreSnapshots && UserSnapshotCount > 0) verdict = Lang.T("現在の状態は復元可能 / チェックポイントの再現は不可", "current state restorable / checkpoints cannot be reproduced");
            else verdict = Lang.T("復元可能", "restorable");
            w(Lang.T("  復元可否         : ", "  Restorable       : ") + verdict);
        }

        /// <summary>置換規則で読み替えられる場合の表示 (" → 新しい名前 (--nwreplace)")。読み替えなければ空文字列。</summary>
        private static string MappedSwitchText(string name, SwitchNameRules rules)
        {
            if (rules == null || rules.IsEmpty) return "";
            SwitchNameRule rule;
            string mapped = rules.Map(name, out rule);
            return rule == null ? "" : Lang.T(" → ", " -> ") + mapped + Lang.T(" (--nwreplace の規則 ", " (--nwreplace rule ") + rule.Number + ")";
        }

        private void DescribeNode(SnapshotNode n, string indent, Action<string> w)
        {
            string t = n.Config.CreationTimeUtc.HasValue ? n.Config.CreationTimeUtc.Value.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture) : "????/??/?? ??:??:??";
            var disks = new List<string>();
            foreach (DriveDisk dd in n.Disks) disks.Add(FileNameOf(dd.Drive.PathName));
            w(indent + "+- [" + t + "] " + n.Config.Name + "  (ID " + n.Id.ToString("D").ToUpperInvariant().Substring(0, 8) + "…" +
              (n.HasMemoryState ? Lang.T(", メモリ状態あり", ", with memory") : "") + ")  " + Lang.T("ディスク: ", "disks: ") + string.Join(", ", disks.ToArray()));
            if (CurrentParent == n) w(indent + "|  * " + Lang.T("現在の状態 (Now) はここから派生", "Current state (Now) derives from here"));
            foreach (SnapshotNode c in n.Children) DescribeNode(c, indent + "|  ", w);
        }
    }
}
