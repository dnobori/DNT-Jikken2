// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Backup/BackupScanner.cs
// 目的: 指定されたディレクトリ群を再帰的に走査し、Hyper-V の VM バックアップデータを発見する。
//       発見するたびに (全部を集め終わるのを待たずに) 解析して呼び出し元へ通知する (ストリーミング)。
// 仕様・方針:
//   - (a) Export-VM 出力: 「Virtual Machines」ディレクトリを持つディレクトリ。中の構成ファイル (.xml / .vmcx) のうち
//         type_id が "Virtual Machines" のもの 1 つにつき 1 VM。
//   - (b) wbadmin 出力: 「WindowsImageBackup\<PC 名>\Backup <日時>」。BackupSpecs.xml の ComponentSpec のうち
//         Hyper-V VSS ライター {66841cd4-...} のものが VM (1 つのバックアップに複数 VM・他コンポーネントが混在しうる)。
//         VM の構成ファイル・仮想ディスクは同じディレクトリの外側仮想ディスク (.vhdx / .vhd) 内の NTFS から読む。
//   - シンボリックリンク/ジャンクションのディレクトリは辿らない。深さは 40 まで。
// 注意: 外側イメージ (NTFS) は VM の復元が終わるまで開いたままにする (Dispose で一括して閉じる)。
//   - v1.06: wbadmin の *_Components.xml (Hyper-V VSS ライターの BACKUP_METADATA) を読み、稼働中のバックアップか (hot_backup /
//     consistent_image_in_snapshot) と、Hyper-V がバックアップ時の自動回復 (AutoRecovery) で改名して保存したファイルの対応
//     (renamed_files: 元の名前 → バックアップ内の名前) を VM ごとに WsbBackupInfo へ渡す。各 VM のバックアップ実行日時 (BackupTimeInfo) を求める。
//     走査・解析中の入出力エラー・論理エラーは ScanIssues に記録する (事前検査の終了後と全体の終了時にまとめて表示)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:07 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// バックアップデータの走査。
    /// </summary>
    internal sealed class BackupScanner : IDisposable
    {
        /// <summary>Hyper-V VSS ライターの ID。</summary>
        public static readonly Guid HyperVWriterId = new Guid("66841cd4-6ded-4f4b-8f17-fd23f8ddc3de");

        private readonly List<IDisposable> resources = new List<IDisposable>();
        private readonly HashSet<string> visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Action<VmBackup> onFound;
        private int candidateCount;

        /// <summary>発見した候補 (ディレクトリ) の数。</summary>
        public int CandidateCount { get { return candidateCount; } }

        /// <summary>
        /// 走査器を作る。
        /// </summary>
        /// <param name="onFound">VM を発見・解析するたびに呼ばれる</param>
        public BackupScanner(Action<VmBackup> onFound)
        {
            this.onFound = onFound;
        }

        /// <summary>ディレクトリを走査する。</summary>
        public void Scan(string root)
        {
            string full;
            try { full = Path.GetFullPath(root); }
            catch (Exception ex)
            {
                Log.Error(Lang.T("ディレクトリ名が不正です: ", "Invalid directory: ") + root + " (" + ex.Message + ")");
                ScanIssues.Add(ScanIssueKind.Logical, Lang.T("ディレクトリ名が不正です: ", "Invalid directory: ") + root + " (" + ex.Message + ")", "", Lang.T("このディレクトリは走査できません", "this directory cannot be scanned"));
                return;
            }
            if (!Directory.Exists(full))
            {
                Log.Error(Lang.T("ディレクトリが存在しません: ", "Directory does not exist: ") + full);
                ScanIssues.Add(ScanIssueKind.Io, Lang.T("走査するディレクトリが存在しない (または読めない) 状態です: ", "The directory to scan does not exist (or cannot be read): ") + full, "", Lang.T("このディレクトリは走査できません", "this directory cannot be scanned"));
                return;
            }
            Log.Info(Lang.T("走査開始: ", "Scanning: ") + full);
            ScanIssues.Context = WithSep(full);
            ScanDir(full, 0);
            ScanIssues.Context = "";
        }

        private void ScanDir(string dir, int depth)
        {
            if (depth > 40) return;
            if (!visited.Add(dir)) return;
            List<SourceEntry> entries = LocalFileSystem.Instance.ListDirectory(dir);
            SourceEntry vmDir = entries.Find(e => e.IsDirectory && string.Equals(e.Name, "Virtual Machines", StringComparison.OrdinalIgnoreCase));
            bool isExport = false;
            if (vmDir != null) isExport = TryExport(dir, vmDir);
            if (string.Equals(Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar)), "WindowsImageBackup", StringComparison.OrdinalIgnoreCase))
            {
                ScanWindowsImageBackup(dir);
                return;
            }
            foreach (SourceEntry e in entries)
            {
                if (!e.IsDirectory) continue;
                if (isExport && (string.Equals(e.Name, "Virtual Machines", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(e.Name, "Virtual Hard Disks", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(e.Name, "Snapshots", StringComparison.OrdinalIgnoreCase))) continue;
                ScanDir(e.Path, depth + 1);
            }
        }

        // ============================================================
        // (a) Export-VM
        // ============================================================

        private bool TryExport(string root, SourceEntry vmDir)
        {
            var configs = new List<SourceEntry>();
            foreach (SourceEntry e in LocalFileSystem.Instance.ListDirectory(vmDir.Path))
            {
                if (e.IsDirectory) continue;
                string ext = Path.GetExtension(e.Name).ToLowerInvariant();
                if (ext == ".xml" || ext == ".vmcx") configs.Add(e);
                else if (ext == ".exp")
                    Log.Warn(Lang.T("Windows Server 2008/2008 R2 形式のエクスポート (.exp) には対応していません: ", "Windows Server 2008/2008 R2 export format (.exp) is not supported: ") + e.Path);
            }
            if (configs.Count == 0) return false;
            candidateCount++;
            string savedContext = ScanIssues.Context;
            ScanIssues.Context = WithSep(root);
            try
            {
                return TryExportCore(root, configs);
            }
            finally
            {
                ScanIssues.Context = savedContext;
            }
        }

        private bool TryExportCore(string root, List<SourceEntry> configs)
        {
            Log.Blank();
            Log.Section(Lang.T("候補を発見 (Export-VM 形式): ", "Candidate found (Export-VM format): ") + WithSep(root));
            Log.Info(Lang.T("内容を解析しています...", "Analyzing contents..."));
            bool any = false;
            foreach (SourceEntry ce in configs)
            {
                VmConfig cfg;
                try
                {
                    byte[] data = ce.ReadAll(64L * 1024 * 1024);
                    ConfigNode n = ConfigFileReader.Read(data, ce.Path);
                    cfg = VmConfig.FromConfig(n, ce.Path);
                }
                catch (Exception ex)
                {
                    Log.Warn(Lang.T("構成ファイルを解析できません: ", "Cannot parse configuration file: ") + ce.Path + " (" + ex.Message + ")");
                    ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("構成ファイルを読めない (または解析できない) 状態です: ", "A configuration file cannot be read (or parsed): ") + ce.Path + " (" + ex.Message + ")", null,
                                   Lang.T("この構成ファイルの VM は検出できません", "the VM of this configuration file cannot be detected"));
                    continue;
                }
                if (cfg.IsSnapshot) continue;
                if (!string.Equals(cfg.TypeId, "Virtual Machines", StringComparison.OrdinalIgnoreCase) && cfg.TypeId.Length > 0) continue;
                var b = new VmBackup
                {
                    Kind = BackupKind.ExportVm,
                    DetectedDirectory = WithSep(root),
                    ExportRoot = root,
                    ConfigFs = LocalFileSystem.Instance,
                    ConfigEntry = ce,
                    Config = cfg,
                };
                AnalyzeAndNotify(b);
                any = true;
            }
            if (!any) Log.Info(Lang.T("  VM 構成が見つかりませんでした。", "  No VM configuration found."));
            return any;
        }

        private void AnalyzeAndNotify(VmBackup b)
        {
            string savedContext = ScanIssues.Context;
            ScanIssues.Context = b.DetectedDirectory + " (VM: " + b.VmName + ")";
            try
            {
                b.Analyze();
            }
            catch (Exception ex)
            {
                b.Problems.Add(Lang.T("解析中にエラーが発生しました: ", "Error during analysis: ") + ex.Message);
                Log.Detail(ex.ToString());
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("解析中にエラーが発生しました: ", "Error during analysis: ") + ex.Message, null, Lang.T("この VM は復元できません", "this VM cannot be restored"));
            }
            // v1.06: バックアップ実行日時 (同名の VM のバックアップの選定に使う)
            try
            {
                b.Time = BackupTimeInfo.Compute(b);
            }
            catch (Exception ex)
            {
                Log.Detail(ex.ToString());
                ScanIssues.Logical(Lang.T("バックアップ実行日時を求められません: ", "Cannot determine the backup time: ") + ex.Message);
            }
            ScanIssues.Context = savedContext;
            onFound(b);
        }

        /// <summary>ディレクトリ名の末尾に区切り文字を付ける。</summary>
        public static string WithSep(string dir)
        {
            char sep = Path.DirectorySeparatorChar;
            return dir.EndsWith(sep.ToString()) ? dir : dir + sep;
        }

        // ============================================================
        // (b) WindowsImageBackup
        // ============================================================

        private void ScanWindowsImageBackup(string wibDir)
        {
            foreach (SourceEntry pc in LocalFileSystem.Instance.ListDirectory(wibDir))
            {
                if (!pc.IsDirectory) continue;
                foreach (SourceEntry bk in LocalFileSystem.Instance.ListDirectory(pc.Path))
                {
                    if (!bk.IsDirectory || !bk.Name.StartsWith("Backup", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        ScanBackupDir(wibDir, pc, bk);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(Lang.T("wbadmin バックアップの解析に失敗しました: ", "Failed to analyze the wbadmin backup: ") + bk.Path + " (" + ex.Message + ")");
                        Log.Detail(ex.ToString());
                        ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("wbadmin バックアップの解析に失敗しました: ", "Failed to analyze the wbadmin backup: ") + bk.Path + " (" + ex.Message + ")", WithSep(bk.Path),
                                       Lang.T("このバックアップの VM は検出できません", "the VMs in this backup cannot be detected"));
                    }
                }
            }
        }

        private sealed class ComponentSpec
        {
            public Guid WriterId;
            public string ComponentName = "";
            public string Caption = "";
            public string LogicalPath = "";
        }

        private void ScanBackupDir(string wibDir, SourceEntry pc, SourceEntry bk)
        {
            string savedContext = ScanIssues.Context;
            ScanIssues.Context = WithSep(bk.Path);
            try
            {
                ScanBackupDirCore(wibDir, pc, bk);
            }
            finally
            {
                ScanIssues.Context = savedContext;
            }
        }

        private void ScanBackupDirCore(string wibDir, SourceEntry pc, SourceEntry bk)
        {
            candidateCount++;
            Log.Blank();
            Log.Section(Lang.T("候補を発見 (wbadmin / WindowsImageBackup 形式): ", "Candidate found (wbadmin / WindowsImageBackup format): ") + WithSep(bk.Path));
            Log.Info(Lang.T("内容を解析しています...", "Analyzing contents..."));
            List<SourceEntry> files = LocalFileSystem.Instance.ListDirectory(bk.Path);
            string listError = LocalFileSystem.Instance.LastListError;
            SourceEntry specs = files.Find(e => !e.IsDirectory && string.Equals(e.Name, "BackupSpecs.xml", StringComparison.OrdinalIgnoreCase));
            if (specs == null && listError != null)
            {
                // v1.06: ディレクトリを列挙できない (入出力エラーとして記録済み)。BackupSpecs.xml の有無は判断できない
                Log.Warn(Lang.T("  バックアップのディレクトリの内容を読めないため、対象外とします: ", "  The contents of the backup directory cannot be read, so it is skipped: ") + WithSep(bk.Path) + " (" + listError + ")");
                return;
            }
            if (specs == null)
            {
                Log.Warn(Lang.T("  BackupSpecs.xml がありません。Hyper-V VM のバックアップか判定できないため対象外とします。", "  BackupSpecs.xml not found; cannot tell whether this is a Hyper-V VM backup, skipping."));
                ScanIssues.Add(ScanIssueKind.Logical, Lang.T("wbadmin のバックアップのディレクトリに BackupSpecs.xml がありません: ", "BackupSpecs.xml is missing in the wbadmin backup directory: ") + WithSep(bk.Path), null,
                               Lang.T("このバックアップは対象外になります (Hyper-V VM のバックアップか判定できないため)", "this backup is skipped (cannot tell whether it is a Hyper-V VM backup)"));
                return;
            }
            var comps = ParseBackupSpecs(specs.ReadAll(16 * 1024 * 1024), out string specSummary);
            var vms = comps.FindAll(c => c.WriterId == HyperVWriterId);
            var others = comps.FindAll(c => c.WriterId != HyperVWriterId);
            Log.Info(Lang.T("  バックアップ内容: ", "  Backup contents: ") + specSummary);
            foreach (ComponentSpec c in others)
                Log.Info(Lang.T("  (Hyper-V 以外のコンポーネント: 対象外) ", "  (non-Hyper-V component: ignored) ") + c.Caption + " [writer " + c.WriterId.ToString("B") + "]");
            if (vms.Count == 0)
            {
                Log.Info(Lang.T("  Hyper-V VM のバックアップは含まれていません。", "  No Hyper-V VM backup is included."));
                return;
            }
            Log.Info(string.Format(Lang.T("  Hyper-V VM のバックアップ {0} 個を含みます。", "  Contains {0} Hyper-V VM backup(s)."), vms.Count));

            // Hyper-V ライターのファイル一覧
            var fileLists = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            SourceEntry writerXml = files.Find(e => !e.IsDirectory && e.Name.EndsWith("_Writer" + HyperVWriterId.ToString("D") + ".xml", StringComparison.OrdinalIgnoreCase));
            if (writerXml != null)
            {
                try { fileLists = ParseWriterFileLists(writerXml.ReadAll(256L * 1024 * 1024)); }
                catch (Exception ex)
                {
                    Log.Warn("Writer XML: " + ex.Message);
                    ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("Hyper-V ライターのメタデータを読めない (または解析できない) 状態です: ", "The Hyper-V writer metadata cannot be read (or parsed): ") + writerXml.Path + " (" + ex.Message + ")", null, null);
                }
            }
            else
            {
                ScanIssues.Logical(Lang.T("Hyper-V ライターのメタデータ (*_Writer", "The Hyper-V writer metadata (*_Writer") + HyperVWriterId.ToString("D") + Lang.T(".xml) がありません: ", ".xml) is missing: ") + WithSep(bk.Path));
            }
            long metaVersion = 0;
            SourceEntry compXml = files.Find(e => !e.IsDirectory && e.Name.EndsWith("_Components.xml", StringComparison.OrdinalIgnoreCase));
            // v1.06: バックアップ時のコンポーネントのメタデータ (稼働中のバックアップか、改名して保存したファイル等)
            var compMeta = new Dictionary<string, ComponentMeta>(StringComparer.OrdinalIgnoreCase);
            bool compParsed = false;
            if (compXml != null)
            {
                try { compMeta = ParseComponents(compXml.ReadAll(64L * 1024 * 1024)); compParsed = true; }
                catch (Exception ex)
                {
                    Log.Warn(Lang.T("  コンポーネントのメタデータを読めません: ", "  Cannot read the component metadata: ") + compXml.Path + " (" + ex.Message + ")");
                    ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("バックアップのコンポーネントのメタデータを読めない (または解析できない) 状態です: ", "The component metadata of the backup cannot be read (or parsed): ") + compXml.Path + " (" + ex.Message + ")", null,
                                   Lang.T("改名して保存されたファイル (稼働中のバックアップの自動回復) を認識できません", "files saved under another name (auto-recovery of an online backup) cannot be recognized"));
                }
            }
            else
            {
                ScanIssues.Logical(Lang.T("バックアップのコンポーネントのメタデータ (*_Components.xml) がありません: ", "The component metadata of the backup (*_Components.xml) is missing: ") + WithSep(bk.Path));
            }

            // 外側の仮想ディスク → NTFS ボリューム
            var info = new WsbBackupInfo
            {
                WindowsImageBackupDir = wibDir,
                ComputerName = pc.Name,
                BackupDirName = bk.Name,
                BackupDirPath = bk.Path,
            };
            foreach (SourceEntry f in files)
            {
                if (f.IsDirectory) continue;
                string ext = Path.GetExtension(f.Name).ToLowerInvariant();
                if (ext != ".vhdx" && ext != ".vhd") continue;
                OpenOuterImage(f, info);
            }
            info.ErrorLogText = ReadErrorLog(pc.Path, bk.Name);
            if (info.Volumes.Count == 0)
            {
                Log.Error(Lang.T("  外側の仮想ディスク内に NTFS ボリュームが見つかりません。", "  No NTFS volume found in the outer virtual disks."));
                ScanIssues.Add(ScanIssueKind.Logical, Lang.T("wbadmin のバックアップの外側の仮想ディスク内に NTFS ボリュームが見つかりません: ", "No NTFS volume is found in the outer virtual disks of the wbadmin backup: ") + WithSep(bk.Path), null,
                               Lang.T("このバックアップの VM は復元できません", "the VMs in this backup cannot be restored"));
            }
            foreach (ComponentSpec c in vms)
            {
                var b = new VmBackup { Kind = BackupKind.WindowsImageBackup, DetectedDirectory = WithSep(bk.Path) };
                var wsb = new WsbBackupInfo
                {
                    WindowsImageBackupDir = info.WindowsImageBackupDir,
                    ComputerName = info.ComputerName,
                    BackupDirName = info.BackupDirName,
                    BackupDirPath = info.BackupDirPath,
                    ComponentName = c.ComponentName,
                    Caption = c.Caption,
                    ErrorLogText = info.ErrorLogText,
                    ConfigVersionFromMetadata = metaVersion,
                };
                wsb.OuterImages.AddRange(info.OuterImages);
                wsb.Volumes.AddRange(info.Volumes);
                ComponentMeta cm;
                if (compMeta.TryGetValue(c.ComponentName, out cm))
                {
                    wsb.HasBackupMetadata = cm.HasMetadata;
                    wsb.HotBackup = cm.HotBackup;
                    wsb.ConsistentImageInSnapshot = cm.Consistent;
                    wsb.RenamedFiles.AddRange(cm.Renamed);
                    if (cm.Error != null)
                        ScanIssues.Add(ScanIssueKind.Logical, Lang.T("Hyper-V ライターのバックアップメタデータ (BACKUP_METADATA) を解析できません: ", "Cannot parse the Hyper-V writer backup metadata (BACKUP_METADATA): ") + c.Caption + " (" + cm.Error + ")", null,
                                       Lang.T("改名して保存されたファイル (稼働中のバックアップの自動回復) を認識できません", "files saved under another name (auto-recovery of an online backup) cannot be recognized"));
                    if (cm.Renamed.Count > 0)
                    {
                        Log.Info(string.Format(Lang.T("  {0}: 稼働中のバックアップ (自動回復済み) です。Hyper-V がバックアップ時に改名して保存したファイルが {1} 個あります (Components.xml の renamed_files):",
                                                      "  {0}: an online backup (auto-recovered). {1} file(s) were saved under another name by Hyper-V during the backup (renamed_files in Components.xml):"), c.Caption, cm.Renamed.Count));
                        foreach (WsbRenamedFile rf in cm.Renamed)
                            Log.Info(Lang.T("    元の名前 ", "    original ") + rf.OriginalPath + Lang.T(" → バックアップ内の名前 ", " -> in the backup ") + rf.RenamedPath);
                    }
                }
                else if (compParsed)
                {
                    ScanIssues.Logical(Lang.T("バックアップのコンポーネントのメタデータ (*_Components.xml) に、この VM のコンポーネントがありません: ", "The component metadata of the backup (*_Components.xml) has no component for this VM: ") + c.Caption + " (" + c.ComponentName + ")");
                }
                b.Wsb = wsb;
                // 構成ファイルの場所
                List<string> fl;
                fileLists.TryGetValue(c.ComponentName, out fl);
                SourceEntry cfgEntry = LocateConfig(c, fl, info.Volumes);
                string captionName = c.Caption;
                int bs = captionName.IndexOf('\\');
                if (bs >= 0) captionName = captionName.Substring(bs + 1);
                if (cfgEntry == null)
                {
                    Log.Error(Lang.T("  VM の構成ファイルがバックアップ内に見つかりません: ", "  VM configuration file not found in the backup: ") + captionName + " (" + c.ComponentName + ")");
                    ScanIssues.Add(ScanIssueKind.Logical, Lang.T("VM の構成ファイルがバックアップ内に見つかりません: ", "VM configuration file not found in the backup: ") + captionName + " (" + c.ComponentName + ")", null,
                                   Lang.T("この VM は検出・復元できません", "this VM cannot be detected or restored"));
                    continue;
                }
                try
                {
                    byte[] data = cfgEntry.ReadAll(64L * 1024 * 1024);
                    ConfigNode n = ConfigFileReader.Read(data, cfgEntry.DisplayPath);
                    b.Config = VmConfig.FromConfig(n, cfgEntry.DisplayPath);
                }
                catch (Exception ex)
                {
                    Log.Error(Lang.T("  VM の構成ファイルを解析できません: ", "  Cannot parse the VM configuration file: ") + cfgEntry.DisplayPath + " (" + ex.Message + ")");
                    ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("VM の構成ファイルを読めない (または解析できない) 状態です: ", "The VM configuration file cannot be read (or parsed): ") + cfgEntry.DisplayPath + " (" + ex.Message + ")", null,
                                   Lang.T("この VM は検出・復元できません", "this VM cannot be detected or restored"));
                    continue;
                }
                b.ConfigFs = cfgEntry.Fs;
                b.ConfigEntry = cfgEntry;
                if (b.Config.Name.Length == 0)
                {
                    ScanIssues.Logical(Lang.T("VM の構成ファイルに VM 名 (properties/name) がありません (バックアップの表示名を使います): ", "The VM configuration file has no VM name (properties/name); the caption of the backup is used: ") + cfgEntry.DisplayPath);
                    b.Config.Name = captionName;
                }
                AnalyzeAndNotify(b);
            }
        }

        private static List<ComponentSpec> ParseBackupSpecs(byte[] data, out string summary)
        {
            var list = new List<ComponentSpec>();
            XmlDocument doc = LoadXml(data);
            var sb = new StringBuilder();
            foreach (XmlElement e in doc.GetElementsByTagName("*"))
            {
                string ln = e.LocalName;
                if (ln == "ComponentSpec")
                {
                    var c = new ComponentSpec
                    {
                        WriterId = VmConfig.ParseGuid(e.GetAttribute("WriterId")),
                        ComponentName = e.GetAttribute("ComponentName"),
                        Caption = e.GetAttribute("Caption"),
                        LogicalPath = e.GetAttribute("LogicalPath"),
                    };
                    list.Add(c);
                }
                else if (ln == "SystemState" || ln == "AllCritical")
                {
                    if (string.Equals(e.GetAttribute("IsPresent"), "true", StringComparison.OrdinalIgnoreCase))
                        sb.Append(ln == "SystemState" ? Lang.T("システム状態, ", "system state, ") : Lang.T("ベアメタル回復 (重要ボリューム), ", "bare-metal recovery (critical volumes), "));
                }
                else if (ln == "FileSpec" || ln == "VolumeSpec")
                {
                    sb.Append(Lang.T("ファイル/ボリューム指定 ", "file/volume spec ")).Append(e.GetAttribute("FilePath")).Append(e.GetAttribute("VolumeName")).Append(", ");
                }
            }
            sb.Append(Lang.T("コンポーネント ", "components ")).Append(list.Count).Append(Lang.T(" 個", ""));
            summary = sb.ToString();
            return list;
        }

        /// <summary>v1.06: Hyper-V ライターのコンポーネント 1 個分のバックアップメタデータ。</summary>
        private sealed class ComponentMeta
        {
            public bool HasMetadata;
            public bool? HotBackup;
            public long? Consistent;
            public readonly List<WsbRenamedFile> Renamed = new List<WsbRenamedFile>();
            public string Error;
        }

        /// <summary>
        /// v1.06: *_Components.xml (バックアップ時の VSS のコンポーネント文書) から、Hyper-V ライターの各コンポーネント (VM) の
        /// BACKUP_METADATA (metadata 属性に入った Hyper-V 構成形式の XML) を読む。
        /// 例: &lt;configuration&gt;&lt;hot_backup type="bool"&gt;True&lt;/hot_backup&gt;&lt;consistent_image_in_snapshot type="integer"&gt;0&lt;/...&gt;
        ///     &lt;renamed_files&gt;&lt;count&gt;1&lt;/count&gt;&lt;file0&gt;&lt;original_file_name&gt;D:\VHD\X_(GUID).avhdx&lt;/...&gt;&lt;renamed_file_name&gt;D:\VHD\X-AutoRecovery.avhdx&lt;/...&gt;
        /// </summary>
        private static Dictionary<string, ComponentMeta> ParseComponents(byte[] data)
        {
            var map = new Dictionary<string, ComponentMeta>(StringComparer.OrdinalIgnoreCase);
            XmlDocument doc = LoadXml(data);
            foreach (XmlElement wc in doc.GetElementsByTagName("*"))
            {
                if (wc.LocalName != "WRITER_COMPONENTS") continue;
                if (VmConfig.ParseGuid(wc.GetAttribute("writerId")) != HyperVWriterId) continue;
                foreach (XmlNode cn in wc.ChildNodes)
                {
                    var comp = cn as XmlElement;
                    if (comp == null || comp.LocalName != "COMPONENT") continue;
                    var m = new ComponentMeta();
                    map[comp.GetAttribute("componentName")] = m;
                    foreach (XmlNode bn in comp.ChildNodes)
                    {
                        var bm = bn as XmlElement;
                        if (bm == null || bm.LocalName != "BACKUP_METADATA") continue;
                        string meta = bm.GetAttribute("metadata");
                        if (meta.Length == 0) continue;
                        try
                        {
                            ParseHyperVBackupMetadata(meta, m);
                        }
                        catch (Exception ex)
                        {
                            m.Error = ex.Message;
                        }
                    }
                }
            }
            return map;
        }

        /// <summary>v1.06: BACKUP_METADATA の metadata 属性 (Hyper-V 構成形式の XML 文字列) を読む。</summary>
        private static void ParseHyperVBackupMetadata(string xml, ComponentMeta m)
        {
            // 文字列として渡された XML を、宣言 (encoding="UTF-16") に合う UTF-16LE (BOM 付き) のバイト列にして既存の構成ファイルの読み込みで解析する
            byte[] pre = Encoding.Unicode.GetPreamble();
            byte[] body = Encoding.Unicode.GetBytes(xml);
            var data = new byte[pre.Length + body.Length];
            Buffer.BlockCopy(pre, 0, data, 0, pre.Length);
            Buffer.BlockCopy(body, 0, data, pre.Length, body.Length);
            ConfigNode root = XmlConfigReader.Parse(data, "BACKUP_METADATA");
            m.HasMetadata = true;
            m.HotBackup = root.GetBool("hot_backup");
            m.Consistent = root.GetInt("consistent_image_in_snapshot");
            ConfigNode rf = root.Get("renamed_files");
            if (rf == null) return;
            foreach (ConfigNode f in rf.Children)
            {
                if (!f.Name.StartsWith("file", StringComparison.OrdinalIgnoreCase)) continue;
                string o = f.GetString("original_file_name", "") ?? "";
                string r = f.GetString("renamed_file_name", "") ?? "";
                m.Renamed.Add(new WsbRenamedFile { OriginalPath = o.Trim(), RenamedPath = r.Trim() });
            }
            long? count = rf.GetInt("count");
            if (count.HasValue && count.Value != m.Renamed.Count)
                throw new InvalidDataException(string.Format(Lang.T("renamed_files の count ({0}) と項目の数 ({1}) が一致しません", "count of renamed_files ({0}) does not match the number of items ({1})"), count.Value, m.Renamed.Count));
        }

        private static Dictionary<string, List<string>> ParseWriterFileLists(byte[] data)
        {
            var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            XmlDocument doc = LoadXml(data);
            foreach (XmlElement g in doc.GetElementsByTagName("*"))
            {
                if (g.LocalName != "FILE_GROUP") continue;
                string comp = g.GetAttribute("componentName");
                var list = new List<string>();
                foreach (XmlNode cn in g.ChildNodes)
                {
                    var fe = cn as XmlElement;
                    if (fe == null || fe.LocalName != "FILE_LIST") continue;
                    string p = fe.GetAttribute("path");
                    string spec = fe.GetAttribute("filespec");
                    if (spec.IndexOf('*') >= 0) continue;
                    list.Add(p.TrimEnd('\\') + "\\" + spec);
                }
                map[comp] = list;
            }
            return map;
        }

        /// <summary>
        /// XML を安全に読み込む (DTD 無効)。wbadmin の XML は BOM 無しの UTF-16LE のことがあるため、
        /// BOM と先頭バイトの 0x00 の位置から文字コードを判定してから解析する。末尾の NUL 文字は取り除く。
        /// </summary>
        public static XmlDocument LoadXml(byte[] data)
        {
            string text = DecodeText(data).TrimEnd('\0', ' ', '\r', '\n', '\t');
            int lt = text.IndexOf('<');
            if (lt > 0) text = text.Substring(lt);
            // XML 宣言の encoding は文字列として読むため無視される (XmlReader に文字列で渡す)
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            var doc = new XmlDocument();
            doc.XmlResolver = null;
            using (var sr = new StringReader(text))
            using (var xr = XmlReader.Create(sr, settings))
            {
                doc.Load(xr);
            }
            return doc;
        }

        /// <summary>テキストの文字コード (UTF-8 / UTF-16LE / UTF-16BE) を判定して文字列にする。</summary>
        public static string DecodeText(byte[] b)
        {
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, (b.Length - 2) & ~1);
            if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, (b.Length - 2) & ~1);
            if (b.Length >= 2 && b[0] != 0 && b[1] == 0) return Encoding.Unicode.GetString(b, 0, b.Length & ~1);
            if (b.Length >= 2 && b[0] == 0 && b[1] != 0) return Encoding.BigEndianUnicode.GetString(b, 0, b.Length & ~1);
            return Encoding.UTF8.GetString(b);
        }

        private void OpenOuterImage(SourceEntry f, WsbBackupInfo info)
        {
            IVirtualDiskImage img;
            try
            {
                img = VirtualDiskFactory.Open(new FileRandomAccess(f.Path));
            }
            catch (Exception ex)
            {
                Log.Warn(Lang.T("  外側の仮想ディスクを開けません: ", "  Cannot open outer virtual disk: ") + f.Path + " (" + ex.Message + ")");
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("wbadmin のバックアップの外側の仮想ディスクを開けません: ", "Cannot open an outer virtual disk of the wbadmin backup: ") + f.Path + " (" + ex.Message + ")", null, null);
                return;
            }
            var layers = new List<IVirtualDiskImage> { img };
            // 外側イメージが差分の場合は同じディレクトリから親を探す
            IVirtualDiskImage cur = img;
            while (cur.IsDifferencing && layers.Count < 64)
            {
                IVirtualDiskImage parent = null;
                foreach (string cand in cur.ParentPathCandidates)
                {
                    string pp = Path.Combine(Path.GetDirectoryName(f.Path) ?? "", VmBackup.FileNameOf(cand));
                    if (!File.Exists(pp)) continue;
                    try
                    {
                        IVirtualDiskImage p = VirtualDiskFactory.Open(new FileRandomAccess(pp));
                        if (p.IdentityGuid == cur.ParentIdentityGuid) { parent = p; break; }
                        p.Dispose();
                    }
                    catch (Exception ex)
                    {
                        ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("外側の仮想ディスクの親の候補を開けません: ", "Cannot open a parent candidate of an outer virtual disk: ") + pp + " (" + ex.Message + ")", null, null);
                    }
                }
                if (parent == null)
                {
                    ScanIssues.Logical(Lang.T("外側の仮想ディスク (差分) の親が見つかりません: ", "The parent of an outer (differencing) virtual disk is not found: ") + f.Path);
                    break;
                }
                layers.Add(parent);
                cur = parent;
            }
            var chain = new VirtualDiskChain(layers, true);
            info.OuterImages.Add(f.Path + "  (" + img.FormatDescription + ", " + Lang.T("仮想 ", "virtual ") + ProgressReporter.FormatSize(img.VirtualSize) + Lang.T(", ファイル ", ", file ") + ProgressReporter.FormatSize(img.FileLength) + ")");
            bool usedChain = false;
            try
            {
                List<PartitionInfo> parts = PartitionTable.Read(chain, img.LogicalSectorSize);
                foreach (PartitionInfo p in parts)
                {
                    var sub = new SubRangeRandomAccess(chain, p.Offset, p.Length, f.Path + "#" + p.Index, false);
                    if (!PartitionTable.IsNtfs(chain, p)) continue;
                    try
                    {
                        var vol = new NtfsVolume(sub, f.Name + "#" + p.Index, false);
                        string label = p.Scheme == "NONE" ? Lang.T("パーティション無し", "no partition table") : Lang.T("パーティション ", "partition ") + p.Index + " (" + p.Scheme + ")";
                        var fs = new NtfsFileSystem(vol, f.Path, label);
                        info.Volumes.Add(fs);
                        resources.Add(fs);
                        usedChain = true;
                        Log.Info(Lang.T("  NTFS ボリュームを検出: ", "  NTFS volume found: ") + f.Name + " " + label + Lang.T(" サイズ ", " size ") + ProgressReporter.FormatSize(p.Length));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Lang.T("  NTFS を読めません: ", "  Cannot read NTFS: ") + f.Path + " #" + p.Index + " (" + ex.Message + ")");
                        ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("外側の仮想ディスク内の NTFS を読めません: ", "Cannot read NTFS in an outer virtual disk: ") + f.Path + " #" + p.Index + " (" + ex.Message + ")", null, null);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Lang.T("  パーティションを読めません: ", "  Cannot read partitions: ") + f.Path + " (" + ex.Message + ")");
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("外側の仮想ディスクのパーティションを読めません: ", "Cannot read the partitions of an outer virtual disk: ") + f.Path + " (" + ex.Message + ")", null, null);
            }
            if (usedChain) resources.Add(chain);
            else chain.Dispose();
        }

        private static SourceEntry LocateConfig(ComponentSpec c, List<string> fileList, List<NtfsFileSystem> volumes)
        {
            var candidates = new List<string>();
            if (fileList != null)
            {
                foreach (string p in fileList)
                {
                    string name = VmBackup.FileNameOf(p);
                    string ext = Path.GetExtension(name).ToLowerInvariant();
                    if ((ext == ".xml" || ext == ".vmcx") && name.StartsWith(c.ComponentName, StringComparison.OrdinalIgnoreCase))
                        candidates.Add(p);
                }
            }
            foreach (string cand in candidates)
            {
                string vg;
                string inVol = VmBackup.StripVolume(cand, out vg);
                foreach (NtfsFileSystem fs in volumes)
                {
                    SourceEntry e = fs.GetEntry(inVol);
                    if (e != null && !e.IsDirectory) return e;
                }
            }
            // ファイル一覧が無い場合: 各ボリュームの "Virtual Machines" ディレクトリを探す (浅い範囲)
            foreach (NtfsFileSystem fs in volumes)
            {
                SourceEntry hit = FindVmConfigInVolume(fs, "\\", c.ComponentName, 0);
                if (hit != null) return hit;
            }
            return null;
        }

        private static SourceEntry FindVmConfigInVolume(NtfsFileSystem fs, string dir, string vmId, int depth)
        {
            if (depth > 6) return null;
            foreach (SourceEntry e in fs.ListDirectory(dir))
            {
                if (!e.IsDirectory) continue;
                if (e.Name.StartsWith("$") || string.Equals(e.Name, "System Volume Information", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(e.Name, "Virtual Machines", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string ext in new[] { ".vmcx", ".xml" })
                    {
                        SourceEntry f = fs.FindChild(e.Path, vmId + ext);
                        if (f != null) return f;
                    }
                    continue;
                }
                SourceEntry r = FindVmConfigInVolume(fs, e.Path, vmId, depth + 1);
                if (r != null) return r;
            }
            return null;
        }

        private static string ReadErrorLog(string pcDir, string backupDirName)
        {
            try
            {
                string logs = Path.Combine(pcDir, "Logs");
                if (!Directory.Exists(logs)) return "";
                // "Backup 2026-12-11 191039" → 時刻 "19-10-39"
                string digits = backupDirName.Length >= 6 ? backupDirName.Substring(backupDirName.Length - 6) : "";
                string timeKey = digits.Length == 6 ? digits.Substring(0, 2) + "-" + digits.Substring(2, 2) + "-" + digits.Substring(4, 2) : "";
                var sb = new StringBuilder();
                foreach (string f in Directory.GetFiles(logs, "*.log"))
                {
                    if (timeKey.Length > 0 && Path.GetFileName(f).IndexOf(timeKey, StringComparison.Ordinal) < 0) continue;
                    byte[] b = File.ReadAllBytes(f);
                    string text;
                    if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) text = Encoding.Unicode.GetString(b, 2, b.Length - 2);
                    else if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) text = Encoding.UTF8.GetString(b, 3, b.Length - 3);
                    else text = Encoding.UTF8.GetString(b);
                    text = text.Trim('\0', ' ', '\r', '\n', '﻿');
                    if (text.Length > 0) sb.Append(Path.GetFileName(f)).Append(": ").Append(text.Length > 2000 ? text.Substring(0, 2000) + "..." : text).Append('\n');
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("wbadmin のエラーログを読めません: ", "Cannot read the wbadmin error logs: ") + Path.Combine(pcDir, "Logs") + " (" + ex.Message + ")", null, null);
                return "";
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            for (int i = resources.Count - 1; i >= 0; i--)
            {
                try { resources[i].Dispose(); } catch (Exception) { }
            }
            resources.Clear();
        }
    }
}
