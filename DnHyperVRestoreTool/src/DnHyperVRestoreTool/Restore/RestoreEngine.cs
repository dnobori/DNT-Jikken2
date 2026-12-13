// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Restore/RestoreEngine.cs
// 目的: 1 つの VM バックアップについて「復元準備」(仮想ディスクの書き出しと RestoreCommand テキストの作成) を行う。
// 仕様・方針:
//   - 出力先は <dst_dir>/<vm_name>/。既に存在し、その中に .vhdx/.vhd/.txt/.avhd/.avhdx があれば
//     <vm_name>(2), (3) ... の最初に重複しない名前を使い、vm_name 自体もその名前に置き換える。
//   - RESTORE_SNAPSHOT = false (またはチェックポイントが無い場合):
//       現在の各ディスクについて、差分チェーンが無ければそのままコピー (VHDX の未適用ログは適用)、
//       差分チェーンがあれば統合して新しい可変 VHDX (*.vhdx) を作る。
//   - RESTORE_SNAPSHOT = true かつチェックポイントあり:
//       現在およびチェックポイントが参照する全チェーンのファイルを (根から順に) コピーし、差分ディスクの
//       親ロケータを復元先の親ファイル名へ書き換える (親の同一性を検証してから)。
//       ただし現在の状態のディスクの差分チェーンに、どのチェックポイントからも参照されない中間のディスクがあれば統合する (v1.03)。
//   - 致命的エラーが起きたら、その VM の処理を中断し、RestoreCommand_(vm_name)_ERROR.txt を出力して次の VM へ進む。
//     書きかけのファイルは削除する (完成したファイルは残す)。
// 注意: 復元元は読み取り専用で開く。復元先のファイルは新規作成のみ (既存ファイルを上書きしない)。
//   - v1.01: VM ごとの実際の所要時間 (VmRestoreResult.Elapsed) を記録し、最終サマリで表示できるようにする。
//   - v1.02: 仮想スイッチ名の置換規則 (--nwreplace, RestoreOptions.SwitchRules) をコマンド列の生成に渡し、置き換えをログに記録する。
//   - v1.03: RESTORE_SNAPSHOT = true で、現在の状態のディスクの統合 (VmBackup.CurrentDiskFold) が計画されたドライブは、
//       葉と孤立した中間のディスクをコピーせず、統合先 (最も根に近い孤立した中間のディスク) をコピーしてから子の層を統合する
//       (FoldOne → DiskFileCopier.CopyVhdx + VhdxFold)。現在の状態のディスク (葉) の出力ファイル名は統合後のファイル名とする。
//   - v1.06: 復元先のファイル名は DiskImageInfo.OutputName とする (自動回復で改名されたファイルは元の名前。それ以外は従来どおりファイル名)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:22 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>復元の設定。</summary>
    internal sealed class RestoreOptions
    {
        /// <summary>復元先のルート (dst_dir) のフルパス。</summary>
        public string DstRoot = "";
        /// <summary>復元先の想定 OS。</summary>
        public TargetOs Os;
        /// <summary>TARGET_OS がコマンドラインで指定されたか。</summary>
        public bool OsSpecified;
        /// <summary>チェックポイントを復元するか。</summary>
        public bool RestoreSnapshot;
        /// <summary>仮想スイッチ名の置換規則 (--nwreplace)。</summary>
        public SwitchNameRules SwitchRules = new SwitchNameRules();

        /// <summary>復元先の絶対パスが最終配置場所とみなせるか (Windows で TARGET_OS 未指定 = このマシンで復元する想定)。</summary>
        public bool LocalPathsAreFinal { get { return WindowsVersion.IsWindows && !OsSpecified; } }
    }

    /// <summary>復元した 1 ファイルの情報。</summary>
    internal sealed class RestoredFile
    {
        public string FileName = "";
        public long Size;
        public string Method = "";
        public string Source = "";
    }

    /// <summary>VM 1 個の復元結果。</summary>
    internal sealed class VmRestoreResult
    {
        public string OriginalName = "";
        public string VmName = "";
        public string OutputDir = "";
        public string TxtPath = "";
        public bool Fatal;
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Errors = new List<string>();
        public readonly List<RestoredFile> Files = new List<RestoredFile>();
        public long TotalBytes;
        /// <summary>この VM の復元準備に実際にかかった時間。</summary>
        public TimeSpan Elapsed;

        /// <summary>結果の表示文字列。</summary>
        public string StatusText
        {
            get
            {
                if (Fatal) return Lang.T("致命的な失敗", "FATAL FAILURE");
                if (Warnings.Count > 0) return Lang.T("警告発生したが成功", "succeeded with warnings");
                return Lang.T("成功", "succeeded");
            }
        }
    }

    /// <summary>
    /// 復元処理。
    /// </summary>
    internal sealed class RestoreEngine
    {
        private readonly RestoreOptions opt;

        /// <summary>復元処理を作る。</summary>
        public RestoreEngine(RestoreOptions options) { opt = options; }

        /// <summary>この VM でチェックポイントの再現を行うか。</summary>
        public static bool UseSnapshotMode(VmBackup b, bool restoreSnapshot)
        {
            return restoreSnapshot && b.UserSnapshotCount > 0;
        }

        /// <summary>進捗表示用の処理予定バイト数。</summary>
        public static long PlannedBytes(VmBackup b, bool restoreSnapshot)
        {
            long sum = 0;
            if (UseSnapshotMode(b, restoreSnapshot)) return b.SnapshotModeBytes();
            foreach (DriveDisk dd in b.CurrentDisks)
            {
                if (dd.Disk == null) continue;
                sum += dd.Disk.Chain.Count == 1 ? dd.Disk.FileLength : dd.Disk.MergedDataEstimate;
            }
            return sum;
        }

        /// <summary>復元先で消費される容量の見積り。</summary>
        public static long EstimatedSpace(VmBackup b, bool restoreSnapshot)
        {
            return UseSnapshotMode(b, restoreSnapshot) ? b.EstimateSnapshot : b.EstimateMerge;
        }

        /// <summary>ファイル名に使えない文字を置き換える (Windows 基準)。</summary>
        public static string SanitizeFileName(string name)
        {
            var sb = new StringBuilder();
            foreach (char ch in name ?? "")
            {
                if (ch < 0x20 || "<>:\"/\\|?*".IndexOf(ch) >= 0) sb.Append('_');
                else sb.Append(ch);
            }
            string s = sb.ToString().TrimEnd(' ', '.');
            if (s.Length == 0) s = "VM";
            string upper = s.ToUpperInvariant();
            foreach (string reserved in new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "LPT1", "LPT2", "LPT3" })
                if (upper == reserved) return "_" + s;
            return s;
        }

        private static bool DirHasRestoreFiles(string dir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext == ".vhdx" || ext == ".vhd" || ext == ".txt" || ext == ".avhd" || ext == ".avhdx") return true;
                }
            }
            catch (Exception) { return true; }
            return false;
        }

        /// <summary>
        /// 出力先ディレクトリと (必要なら補正した) VM 名を決める。
        /// </summary>
        public string ChooseOutputDir(string vmName, out string finalVmName)
        {
            string baseDir = SanitizeFileName(vmName);
            for (int n = 1; n < 100000; n++)
            {
                string suffix = n == 1 ? "" : "(" + n.ToString(CultureInfo.InvariantCulture) + ")";
                string dir = Path.Combine(opt.DstRoot, baseDir + suffix);
                if (!Directory.Exists(dir) && !File.Exists(dir))
                {
                    finalVmName = vmName + suffix;
                    return dir;
                }
                if (Directory.Exists(dir) && !DirHasRestoreFiles(dir))
                {
                    finalVmName = vmName + suffix;
                    return dir;
                }
            }
            throw new IOException(Lang.T("出力先ディレクトリ名を決められません: ", "Cannot determine the output directory: ") + vmName);
        }

        private static long FreeSpace(string dir)
        {
            try
            {
                string full = Path.GetFullPath(dir);
                DriveInfo best = null;
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    string root;
                    try { if (!di.IsReady) continue; root = di.RootDirectory.FullName; } catch (Exception) { continue; }
                    bool match = WindowsVersion.IsWindows
                        ? full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                        : (full == root || full.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal) || root == "/");
                    if (match && (best == null || root.Length > best.RootDirectory.FullName.Length)) best = di;
                }
                return best != null ? best.AvailableFreeSpace : -1;
            }
            catch (Exception) { return -1; }
        }

        /// <summary>
        /// VM 1 個の復元準備を行う。
        /// </summary>
        /// <param name="b">VM バックアップ (解析済み)</param>
        /// <param name="index">何個目か (1 起点)</param>
        /// <param name="count">全 VM 数</param>
        /// <returns>結果</returns>
        public VmRestoreResult Restore(VmBackup b, int index, int count)
        {
            var r = new VmRestoreResult { OriginalName = b.VmName };
            LogCapture cap = Log.BeginCapture();
            string partialFile = null;
            bool snapshotMode = UseSnapshotMode(b, opt.RestoreSnapshot);
            var dstNames = new Dictionary<DiskImageInfo, string>();
            var restoredNames = new List<string>();
            var filesToTest = new List<string>();
            string reason = "";
            int targetVersion = 0;
            List<string> compat = new List<string>();
            List<string> scriptLines = null;
            var scriptLimitations = new List<string>();
            DateTime started = DateTime.Now;
            try
            {
                Log.Blank();
                Log.Section(string.Format(Lang.T("VM {0}/{1} の復元準備: {2}", "Preparing restore of VM {0}/{1}: {2}"), index, count, b.VmName));
                string finalName;
                string outDir = ChooseOutputDir(b.VmName, out finalName);
                r.VmName = finalName;
                r.OutputDir = outDir;
                if (finalName != b.VmName)
                    Log.Info(Lang.T("出力先ディレクトリ名が既存のものと重複するため、VM 名を補正しました: ", "The output directory already exists with restore files, so the VM name was adjusted: ") + b.VmName + " → " + finalName);
                Directory.CreateDirectory(outDir);
                Log.Info(Lang.T("出力先: ", "Output directory: ") + BackupScanner.WithSep(outDir));
                Log.Info(Lang.T("復元方式: ", "Method: ") + (snapshotMode
                    ? Lang.T("チェックポイントの木を再現 (元の差分ディスクの親子関係を活用してコピー)", "reproduce the checkpoint tree (copy, reusing the original differencing disk relationships)")
                    : Lang.T("現在の状態のみ (差分チェーンは統合して 1 個の可変 VHDX にする)", "current state only (differencing chains are merged into one dynamic VHDX)")));
                if (opt.RestoreSnapshot && !snapshotMode)
                    Log.Info(Lang.T("  (チェックポイントが無いため、現在の状態のみの復元と同じ処理を行います)", "  (there are no checkpoints, so the same processing as current-state-only restore is performed)"));
                // 解析結果をログに残す
                b.Describe(s => Log.Detail(s), opt.SwitchRules);
                foreach (VmNic n in b.Config.Nics)
                {
                    SwitchNameRule rule;
                    string mapped = opt.SwitchRules.Map(n.SwitchName, out rule);
                    if (rule != null)
                        Log.Info(string.Format(Lang.T("仮想スイッチ名の置換 (--nwreplace の規則 {0}): ネットワークアダプター '{1}' の接続先 '{2}' → '{3}'", "Virtual switch name replaced (--nwreplace rule {0}): network adapter '{1}' '{2}' -> '{3}'"),
                            rule.Number, n.Name, n.SwitchName, mapped));
                }

                targetVersion = HyperVVersions.ChooseTargetVersion(b.Config.ConfigVersion, opt.Os, out reason);
                compat = HyperVVersions.CompatibilityNotes(b.Config, opt.Os, targetVersion);
                Log.Info(Lang.T("復元先の想定構成バージョン: ", "Target configuration version: ") + HyperVVersions.VersionText(targetVersion) + " (" + reason + ")");
                foreach (string w in b.Warnings) Log.Warn(w);
                foreach (string w in compat) Log.Warn(w);

                if (!b.CanRestoreCurrent)
                {
                    foreach (string p in b.Problems) Log.Error(p);
                    throw new RestoreFatalException(Lang.T("復元に必要なデータが揃っていないため、この VM は復元できません。", "Required data is missing, so this VM cannot be restored."));
                }
                if (snapshotMode && !b.CanRestoreSnapshots)
                {
                    foreach (string p in b.SnapshotProblems) Log.Error(p);
                    throw new RestoreFatalException(Lang.T("チェックポイントの再現に必要なデータが揃っていないため中断しました (--restore_snapshot を指定しなければ現在の状態のみ復元できます)。",
                        "Data required to reproduce the checkpoints is missing, so the restore was aborted (without --restore_snapshot the current state alone can be restored)."));
                }

                long planned = PlannedBytes(b, opt.RestoreSnapshot);
                long space = EstimatedSpace(b, opt.RestoreSnapshot);
                long free = FreeSpace(outDir);
                Log.Info(Lang.T("必要容量の見積り: ", "Estimated space required: ") + ProgressReporter.FormatSize(space) +
                         (free >= 0 ? Lang.T("  (空き容量: ", "  (free space: ") + ProgressReporter.FormatSize(free) + ")" : ""));
                if (free >= 0 && space > free)
                    Log.Warn(Lang.T("復元先の空き容量が見積りより少ないため、途中で容量不足になる可能性があります。", "Free space at the destination is less than the estimate; the restore may run out of space."));

                var progress = ProgressReporter.Current;
                progress.StartVm(index, count, b.VmName, planned);
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Func<string, string> uniqueName = name =>
                {
                    string n = name;
                    string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
                    for (int k = 2; used.Contains(n) || File.Exists(Path.Combine(outDir, n)); k++) n = stem + " (" + k + ")" + ext;
                    used.Add(n);
                    return n;
                };

                if (snapshotMode)
                {
                    List<DiskImageInfo> files = b.SnapshotModeFiles();
                    foreach (CurrentDiskFold f in b.CurrentFolds)
                    {
                        Log.Info(string.Format(Lang.T(
                            "現在の状態のディスク ({0}) は、葉 {1} と、どのチェックポイントからも参照されない中間のディスクを統合して、{2} (親: {3}) として保存します{4}。",
                            "The current-state disk ({0}): the leaf {1} and the intermediate disk(s) not referenced by any checkpoint are folded and saved as {2} (parent: {3}){4}."),
                            f.Drive.Drive.LocationText, f.Drive.Disk.FileName, f.Target.FileName, f.Anchor.FileName,
                            f.BackupCheckpoint != null ? Lang.T(" (中間のディスクはバックアップ時の一時チェックポイントのディスク。Export-VM の出力と同じ構成にするため)", " (the intermediate disk belongs to the temporary backup checkpoint; this gives the same layout as an Export-VM output)") : Lang.T(" (Export-VM の出力と同じ構成にするため)", " (to give the same layout as an Export-VM output)")));
                    }
                    int i = 0;
                    foreach (DiskImageInfo d in files)
                    {
                        i++;
                        CurrentDiskFold fold = b.FoldOfTarget(d);
                        // v1.06: バックアップ時に改名して保存されていたファイルは元の名前で保存する (OutputName。改名されていなければ FileName と同じ)
                        string name = uniqueName(d.OutputName);
                        if (!string.Equals(name, d.OutputName, StringComparison.OrdinalIgnoreCase))
                            Log.Warn(Lang.T("ファイル名が重複するため名前を変更して保存します: ", "File name collision; saved under a different name: ") + d.OutputName + " → " + name);
                        string dst = Path.Combine(outDir, name);
                        string parentName = d.Parent != null ? dstNames[d.Parent] : null;
                        string op = d.IsDifferencing
                            ? Lang.T("コピー + 親ロケータの書き換え", "copy + rewrite parent locator")
                            : Lang.T("コピー", "copy");
                        if (d.HadPendingLog) op += Lang.T(" + 未適用ログの適用", " + apply pending log");
                        long fileBytes = d.FileLength;
                        if (fold != null)
                        {
                            op += Lang.T(" + 現在の状態の差分ディスクの統合 (", " + fold the current-state differencing disk(s) (") + fold.LayerNames + ")";
                            foreach (DiskImageInfo l in fold.Layers) fileBytes += l.AllocatedBytes;
                        }
                        string complexity = d.FormatDescription + (d.Entry.Fs is NtfsFileSystem ? Lang.T(", 仮想ディスク内の NTFS から読み出し", ", read from NTFS inside a virtual disk") : "");
                        progress.StartFile(i, files.Count, name, op, complexity, fileBytes);
                        partialFile = dst;
                        string foldNote = null;
                        if (fold != null) foldNote = FoldOne(fold, dst, parentName, outDir);
                        else CopyOne(d, dst, parentName, outDir);
                        partialFile = null;
                        progress.CompleteFile();
                        progress.EndFile();
                        dstNames[d] = name;
                        // 統合した場合、現在の状態のディスク (葉) は統合後のファイルになる (ScriptBuilder の DstFileOf で使う)
                        if (fold != null) dstNames[fold.Drive.Disk] = name;
                        restoredNames.Add(name);
                        filesToTest.Add(name);
                        long len = new FileInfo(dst).Length;
                        string source = d.DisplayPath;
                        if (fold != null) foreach (DiskImageInfo l in fold.Layers) source += " + " + l.DisplayPath;
                        r.Files.Add(new RestoredFile { FileName = name, Size = len, Method = op + (parentName != null ? Lang.T(" (親: ", " (parent: ") + parentName + ")" : ""), Source = source });
                        r.TotalBytes += len;
                        Log.Info(Lang.T("  保存: ", "  Saved: ") + name + " (" + ProgressReporter.FormatSize(len) + ")");
                        if (foldNote != null) Log.Info("  " + foldNote);
                    }
                }
                else
                {
                    int i = 0;
                    int total = 0;
                    foreach (DriveDisk dd in b.CurrentDisks) if (dd.Disk != null) total++;
                    foreach (DriveDisk dd in b.CurrentDisks)
                    {
                        if (dd.Disk == null) continue;
                        i++;
                        if (dstNames.ContainsKey(dd.Disk)) continue;
                        List<DiskImageInfo> chain = dd.Disk.Chain;
                        if (chain.Count == 1)
                        {
                            DiskImageInfo d = dd.Disk;
                            string name = uniqueName(d.OutputName);
                            string dst = Path.Combine(outDir, name);
                            string op = Lang.T("コピー (差分チェーン無し)", "copy (no differencing chain)") + (d.HadPendingLog ? Lang.T(" + 未適用ログの適用", " + apply pending log") : "");
                            string complexity = d.FormatDescription + (d.Entry.Fs is NtfsFileSystem ? Lang.T(", 仮想ディスク内の NTFS から読み出し", ", read from NTFS inside a virtual disk") : "");
                            progress.StartFile(i, total, name, op, complexity, d.FileLength);
                            partialFile = dst;
                            CopyOne(d, dst, null, outDir);
                            partialFile = null;
                            progress.CompleteFile();
                            progress.EndFile();
                            dstNames[d] = name;
                            restoredNames.Add(name);
                            filesToTest.Add(name);
                            long len = new FileInfo(dst).Length;
                            r.Files.Add(new RestoredFile { FileName = name, Size = len, Method = op + " [" + dd.Drive.LocationText + "]", Source = d.DisplayPath });
                            r.TotalBytes += len;
                            Log.Info(Lang.T("  保存: ", "  Saved: ") + name + " (" + ProgressReporter.FormatSize(len) + ")");
                        }
                        else
                        {
                            DiskImageInfo root = chain[chain.Count - 1];
                            string name = uniqueName(Path.GetFileNameWithoutExtension(root.OutputName) + ".vhdx");
                            string dst = Path.Combine(outDir, name);
                            var srcs = new List<string>();
                            foreach (DiskImageInfo d in chain) srcs.Add(d.FileName);
                            string op = string.Format(Lang.T("差分チェーン {0} 層を統合して新しい可変 VHDX を作成", "merge a {0}-layer differencing chain into a new dynamic VHDX"), chain.Count);
                            string complexity = Lang.T("葉→根: ", "leaf->root: ") + string.Join(" -> ", srcs.ToArray()) + (dd.Disk.Entry.Fs is NtfsFileSystem ? Lang.T(" (仮想ディスク内の NTFS から読み出し)", " (read from NTFS inside a virtual disk)") : "");
                            // 進捗はデータのあるブロックだけを数える (仮想サイズが巨大でも実データ量に比例した表示にする)
                            progress.StartFile(i, total, name, op, complexity, dd.Disk.MergedDataEstimate);
                            partialFile = dst;
                            long blocks = MergeOne(dd.Disk, dst);
                            partialFile = null;
                            progress.CompleteFile();
                            progress.EndFile();
                            dstNames[dd.Disk] = name;
                            restoredNames.Add(name);
                            filesToTest.Add(name);
                            long len = new FileInfo(dst).Length;
                            r.Files.Add(new RestoredFile { FileName = name, Size = len, Method = op + " [" + dd.Drive.LocationText + "]", Source = string.Join(" <- ", srcs.ToArray()) });
                            r.TotalBytes += len;
                            Log.Info(Lang.T("  保存: ", "  Saved: ") + name + " (" + ProgressReporter.FormatSize(len) + Lang.T(", 書き込んだデータブロック ", ", data blocks written ") + blocks + ")");
                        }
                    }
                }

                // コマンド列の生成
                var sctx = new ScriptContext
                {
                    Backup = b,
                    VmName = finalName,
                    Os = opt.Os,
                    TargetVersion = targetVersion,
                    SnapshotMode = snapshotMode,
                    CdDirectory = opt.LocalPathsAreFinal ? BackupScanner.WithSep(Path.GetFullPath(outDir)) : null,
                    TxtFileName = TxtName(finalName, false),
                    DstFileOf = d => dstNames[d],
                    SwitchRules = opt.SwitchRules,
                };
                sctx.RestoredFiles.AddRange(restoredNames);
                sctx.FilesToTest.AddRange(filesToTest);
                scriptLines = new ScriptBuilder(sctx).Build();
                scriptLimitations.AddRange(sctx.Limitations);
                foreach (string l in sctx.Limitations) Log.Warn(l);
                Log.Info(string.Format(Lang.T("VM '{0}' の復元準備が完了しました。所要時間 {1}", "Restore preparation of VM '{0}' completed. Elapsed {1}"), finalName, ProgressReporter.FormatTime(DateTime.Now - started)));
            }
            catch (Exception ex)
            {
                r.Fatal = true;
                var rf = ex as RestoreFatalException;
                Log.Error(rf != null ? rf.Message : Lang.T("致命的なエラーが発生したため、この VM の処理を中断しました: ", "A fatal error occurred and processing of this VM was aborted: ") + ex.Message);
                if (rf == null) Log.Detail(ex.ToString());
                if (partialFile != null)
                {
                    try
                    {
                        if (File.Exists(partialFile)) { File.Delete(partialFile); Log.Info(Lang.T("書きかけのファイルを削除しました: ", "Deleted the incomplete file: ") + partialFile); }
                    }
                    catch (Exception ex2) { Log.Warn(Lang.T("書きかけのファイルを削除できませんでした: ", "Could not delete the incomplete file: ") + partialFile + " (" + ex2.Message + ")"); }
                }
                // コマンド列は可能な範囲で生成する (参考用)
                if (scriptLines == null && b.Config != null && r.OutputDir.Length > 0)
                {
                    try
                    {
                        var sctx = new ScriptContext
                        {
                            Backup = b,
                            VmName = r.VmName.Length > 0 ? r.VmName : b.VmName,
                            Os = opt.Os,
                            TargetVersion = targetVersion,
                            SnapshotMode = false,
                            CdDirectory = opt.LocalPathsAreFinal ? BackupScanner.WithSep(Path.GetFullPath(r.OutputDir)) : null,
                            TxtFileName = TxtName(r.VmName.Length > 0 ? r.VmName : b.VmName, true),
                            DstFileOf = d => dstNames.ContainsKey(d) ? dstNames[d] : d.OutputName,
                            SwitchRules = opt.SwitchRules,
                        };
                        sctx.RestoredFiles.AddRange(restoredNames);
                        sctx.FilesToTest.AddRange(filesToTest);
                        scriptLines = new ScriptBuilder(sctx).Build();
                    }
                    catch (Exception ex3)
                    {
                        Log.Detail("script generation failed: " + ex3);
                    }
                }
            }
            finally
            {
                Log.EndCapture();
            }
            r.Warnings.AddRange(cap.Warnings);
            r.Errors.AddRange(cap.Errors);

            // テキストの出力
            if (r.OutputDir.Length > 0 && Directory.Exists(r.OutputDir))
            {
                string txt = Path.Combine(r.OutputDir, TxtName(r.VmName, r.Fatal));
                try
                {
                    var rep = new RestoreReport
                    {
                        Backup = b,
                        Result = r,
                        Options = opt,
                        TargetVersion = targetVersion,
                        TargetVersionReason = reason,
                        CompatibilityNotes = compat,
                        ScriptLimitations = scriptLimitations,
                        LogLines = cap.Lines,
                        ScriptLines = scriptLines,
                        SnapshotMode = snapshotMode,
                        StartedAt = started,
                    };
                    rep.Write(txt);
                    r.TxtPath = txt;
                    Log.Info(Lang.T("RestoreCommand テキストを保存しました: ", "Saved the RestoreCommand text: ") + txt);
                }
                catch (Exception ex)
                {
                    r.Fatal = true;
                    string m = Lang.T("RestoreCommand テキストを保存できませんでした: ", "Could not save the RestoreCommand text: ") + txt + " (" + ex.Message + ")";
                    Log.Error(m);
                    r.Errors.Add(m);
                }
            }
            r.Elapsed = DateTime.Now - started;
            return r;
        }

        /// <summary>RestoreCommand テキストのファイル名。</summary>
        public static string TxtName(string vmName, bool error)
        {
            return "RestoreCommand_" + SanitizeFileName(vmName) + (error ? "_ERROR" : "") + ".txt";
        }

        private void CopyOne(DiskImageInfo d, string dst, string parentName, string outDir)
        {
            using (IVirtualDiskImage img = d.OpenImage())
            {
                if (img.IdentityGuid != d.Identity)
                    throw new InvalidDataException(Lang.T("解析後にファイルが変化しています: ", "The file changed after analysis: ") + d.DisplayPath);
                string parentAbs = null, parentDst = null;
                if (parentName != null)
                {
                    parentDst = Path.Combine(outDir, parentName);
                    if (opt.LocalPathsAreFinal) parentAbs = Path.GetFullPath(parentDst);
                }
                var vx = img as VhdxImage;
                if (vx != null)
                {
                    DiskFileCopier.CopyVhdx(vx, dst, parentName, parentAbs, parentDst);
                    return;
                }
                var vh = img as VhdImage;
                if (vh != null)
                {
                    DiskFileCopier.CopyVhd(vh, dst, parentName, parentAbs, parentDst);
                    return;
                }
                throw new InvalidDataException(Lang.T("未対応の形式です: ", "Unsupported format: ") + d.DisplayPath);
            }
        }

        /// <summary>
        /// v1.03: 統合先 (fold.Target) をコピーし (ログの適用・親ロケータの書き換え・構造の検証)、その上に子の層 (葉まで) を統合する。
        /// 子の層にデータが無ければコピーのみ。統合した場合は、内容が元の層の重ね合わせと一致することを検証する。
        /// </summary>
        /// <returns>ログに記録する結果の説明</returns>
        private string FoldOne(CurrentDiskFold fold, string dst, string parentName, string outDir)
        {
            var opened = new List<IVirtualDiskImage>();
            try
            {
                var infos = new List<DiskImageInfo> { fold.Target };
                infos.AddRange(fold.Layers);
                var images = new List<VhdxImage>();
                for (int i = 0; i < infos.Count; i++)
                {
                    IVirtualDiskImage img = infos[i].OpenImage();
                    opened.Add(img);
                    if (img.IdentityGuid != infos[i].Identity)
                        throw new InvalidDataException(Lang.T("解析後にファイルが変化しています: ", "The file changed after analysis: ") + infos[i].DisplayPath);
                    if (i > 0 && !infos[i].IsParentIdentityMatch(infos[i - 1]))
                        throw new InvalidDataException(Lang.T("差分ディスクの親の識別子が一致しません: ", "Parent identifier mismatch: ") + infos[i].DisplayPath);
                    var vx = img as VhdxImage;
                    if (vx == null)
                        throw new InvalidDataException(Lang.T("VHDX 以外は統合できません: ", "Only VHDX can be folded: ") + infos[i].DisplayPath);
                    images.Add(vx);
                }
                string parentAbs = null, parentDst = null;
                if (parentName != null)
                {
                    parentDst = Path.Combine(outDir, parentName);
                    if (opt.LocalPathsAreFinal) parentAbs = Path.GetFullPath(parentDst);
                }
                DiskFileCopier.CopyVhdx(images[0], dst, parentName, parentAbs, parentDst);
                List<VhdxImage> layers = images.GetRange(1, images.Count - 1);
                VhdxFoldResult res = VhdxFold.Apply(dst, images[0], layers);
                if (res.LayersEmpty)
                    return string.Format(Lang.T("統合: {0} にはデータが無いため、{1} のコピーのみで統合が完了しました (内容は葉と同じ)。",
                        "Fold: {0} contains no data, so copying {1} completes the fold (content identical to the leaf)."), fold.LayerNames, fold.Target.FileName);
                VhdxFold.Verify(dst, images[0], layers);
                return string.Format(Lang.T("統合: {0} のデータ {1} を書き込みました (新規ブロック {2}, セクタビットマップ {3}, 状態のみ {4})。内容が元の葉と一致することを検証済み。",
                    "Fold: wrote {1} of data from {0} (new blocks {2}, sector bitmaps {3}, state only {4}). Verified that the content matches the original leaf."),
                    fold.LayerNames, ProgressReporter.FormatSize(res.BytesWritten), res.BlocksAllocated, res.BitmapsAllocated, res.BlocksStateOnly);
            }
            finally
            {
                foreach (IVirtualDiskImage x in opened) x.Dispose();
            }
        }

        private long MergeOne(DiskImageInfo leaf, string dst)
        {
            var layers = new List<IVirtualDiskImage>();
            try
            {
                List<DiskImageInfo> chain = leaf.Chain;
                for (int i = 0; i < chain.Count; i++)
                {
                    IVirtualDiskImage img = chain[i].OpenImage();
                    layers.Add(img);
                    if (img.IdentityGuid != chain[i].Identity)
                        throw new InvalidDataException(Lang.T("解析後にファイルが変化しています: ", "The file changed after analysis: ") + chain[i].DisplayPath);
                    if (i > 0 && !chain[i - 1].IsParentIdentityMatch(chain[i]))
                        throw new InvalidDataException(Lang.T("差分ディスクの親の識別子が一致しません: ", "Parent identifier mismatch: ") + chain[i - 1].DisplayPath);
                }
            }
            catch
            {
                foreach (IVirtualDiskImage x in layers) x.Dispose();
                throw;
            }
            using (var vc = new VirtualDiskChain(layers, true))
            {
                return DiskFileCopier.MergeChainToVhdx(vc, dst);
            }
        }
    }

    /// <summary>VM の復元を中断する致命的エラー。</summary>
    internal sealed class RestoreFatalException : Exception
    {
        public RestoreFatalException(string message) : base(message) { }
    }
}
