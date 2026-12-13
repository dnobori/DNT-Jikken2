// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Program.cs
// 目的: DnHyperVRestoreTool のエントリポイント。コマンドライン引数の解析、走査 (検出・解析の逐次表示)、
//       復元準備 (vm_name 順)、最終サマリの表示、ログファイルの案内を行う。
// 仕様:
//   DnHyperVRestoreTool <src_dir>[,src_dir2][,src_dir3...] [dst_dir] [--target_os:TARGET_OS] [--restore_snapshot:RESTORE_SNAPSHOT]
//                       [--nwreplace:REPLACE_RULE] [--include:VM_NAME_LIST] [--exclude:VM_NAME_LIST]
//   - src_dir は "," または ";" で区切って複数指定できる。
//   - dst_dir を省略すると検出・解析のみ (何も書き込まない。ログファイルのみ作成)。
//   - TARGET_OS: WIN2012 / WIN2012R2 / WIN2016 / WIN2019 / WIN2022 / WIN2025 (大文字小文字無視)。
//     省略時: Windows なら実行中の Windows を RtlGetVersion で判定、Windows 以外ではエラー。
//   - RESTORE_SNAPSHOT: 1 以上の整数、t/y/e で始まる、または "on" なら true。
//   - v1.02: REPLACE_RULE (仮想スイッチ名の置換規則) と VM_NAME_LIST (--include / --exclude) の書式は Common/NameRules.cs を参照。
//     書式の誤りは起動時の致命的エラーとして、詳細を表示して処理を中断する (終了コード 1)。
//     --include / --exclude はバックアップデータ上の VM 名 (vm_name) で照合し、両方に一致する VM は除外する。
//     対象外の VM は検出の表示を 1 行に省略し、一覧の後に理由とともに列挙する。対象の VM が無ければ終了コード 3。
//     cmd.exe では '...' が引用符として扱われず空白で別の引数に分かれるため、これらのオプションの値は引用符が閉じるまで後続の引数をつなげる。
// 方針・注意:
//   - 復元元 (src_dir) は読み取り専用で扱う。dst_dir が src_dir の中 (または同一) の場合は安全のため拒否する。
//   - 致命的エラーは VM 単位で扱い、残りの VM の処理は継続する。
//   - v1.01: 最終サマリに VM ごとの所要時間と全体の所要時間を表示する (ログファイルにも記録される)。
//   - v1.06: ログの保存先は Log.OpenAuto で決める (実行可能ファイルのディレクトリの DnHyperVRestoreTool-Logs → 実行開始時のカレントディレクトリ →
//     ホームディレクトリの DnHyperVRestoreTool-Logs)。src_dir の中には書き込まないよう、引数の src_dir を先に読む。
//   - v1.06: 走査の後、同じ VM 名のバックアップが複数あれば 1 個を選ぶ (BackupSelector。dst_dir を省略した場合も同じ)。
//     選ばれなかったものは対象外として列挙する。最新のものが復元できず次点以下を選んだ場合は重要な警告とし、最後にも再掲する。
//   - v1.06: 事前検査 (走査・解析) で検出した入出力・論理の問題 (ScanIssues) を、事前検査の終了後と全体の終了後に詳しく表示する。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:24 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// エントリポイント。
    /// </summary>
    internal static class Program
    {
        /// <summary>コマンドライン引数の解析結果。</summary>
        private sealed class Arguments
        {
            public readonly List<string> Sources = new List<string>();
            public string Destination;
            public string TargetOsText;
            public string RestoreSnapshotText;
            public readonly List<string> NwReplace = new List<string>();
            public readonly List<string> Include = new List<string>();
            public readonly List<string> Exclude = new List<string>();
            public bool Help;
            public readonly List<string> Errors = new List<string>();
        }

        /// <summary>
        /// メイン。
        /// </summary>
        /// <param name="args">コマンドライン引数</param>
        /// <returns>終了コード (0: 成功, 1: 引数エラー等, 2: 致命的エラーの VM あり, 3: VM が見つからない)</returns>
        public static int Main(string[] args)
        {
            string startDir = Environment.CurrentDirectory;
            Console.WriteLine(AppInfo.Name + Lang.T(" バージョン ", " version ") + AppInfo.Version + Lang.T("  (リリース日時: ", "  (released: ") + AppInfo.ReleaseDateTime + ")");
            Console.WriteLine(Lang.T("Hyper-V VM バックアップデータ (Export-VM / wbadmin) の検出・解析・復元準備ツール", "Detects, analyzes and prepares restore of Hyper-V VM backup data (Export-VM / wbadmin)"));
            Console.WriteLine();
            int rc;
            // v1.06: ログの保存先を決める。src_dir (復元元) の中には書き込まないよう、引数の src_dir を先に読む
            var srcFull = new List<string>();
            try
            {
                foreach (string s in Parse(args).Sources)
                {
                    try { srcFull.Add(Path.GetFullPath(s)); } catch (Exception) { }
                }
            }
            catch (Exception) { }
            Log.OpenAuto(startDir, dir =>
            {
                foreach (string s in srcFull)
                {
                    try { if (IsSameOrInside(dir, s)) return s; } catch (Exception) { }
                }
                return null;
            });
            try
            {
                rc = Run(args);
            }
            catch (Exception ex)
            {
                Log.Error(Lang.T("予期しないエラーで終了します: ", "Terminating due to an unexpected error: ") + ex.Message);
                Log.Detail(ex.ToString());
                rc = 1;
                // v1.06: 事前検査が終わっていれば、検出した問題と重要な警告を再掲する
                Action end = pendingEndReport;
                if (end != null)
                {
                    try { end(); } catch (Exception) { }
                }
            }
            if (Log.LogFilePath != null)
            {
                Console.WriteLine();
                Log.Detail(Lang.T("終了コード: ", "Exit code: ") + rc);
                Console.WriteLine(Lang.T("ログを ", "The log was saved to ") + Log.LogFilePath + Lang.T(" に保存しました。", "."));
            }
            Log.Close();
            return rc;
        }

        private static void Usage()
        {
            Log.Info(Lang.T("使い方:", "Usage:"));
            Log.Info("  " + AppInfo.Name + " <src_dir>[,src_dir2][,src_dir3...] [dst_dir] [--target_os:TARGET_OS] [--restore_snapshot:RESTORE_SNAPSHOT]");
            Log.Info("      [--nwreplace:REPLACE_RULE] [--include:VM_NAME_LIST] [--exclude:VM_NAME_LIST]");
            Log.Info("");
            Log.Info(Lang.T("  src_dir           : バックアップデータを探すディレクトリ (\",\" または \";\" 区切りで複数指定可。再帰的に走査)", "  src_dir           : directories to search for backup data (several can be given separated by \",\" or \";\"; scanned recursively)"));
            Log.Info(Lang.T("  dst_dir           : 復元先ディレクトリ (省略時は検出・解析結果の表示のみ)", "  dst_dir           : restore destination (if omitted, only detection/analysis results are shown)"));
            Log.Info(Lang.T("  TARGET_OS         : WIN2012 / WIN2012R2 / WIN2016 / WIN2019 / WIN2022 / WIN2025 (省略時は実行中の Windows。Windows 以外では必須)", "  TARGET_OS         : WIN2012 / WIN2012R2 / WIN2016 / WIN2019 / WIN2022 / WIN2025 (default: the running Windows; required on non-Windows)"));
            Log.Info(Lang.T("  RESTORE_SNAPSHOT  : true / false (true の場合チェックポイントの木を再現。省略時 false)", "  RESTORE_SNAPSHOT  : true / false (true reproduces the checkpoint tree; default false)"));
            Log.Info(Lang.T("  REPLACE_RULE      : 仮想スイッチ名の置換規則。旧スイッチ名=新スイッチ名 を「,」「;」または空白で区切って並べる (例: VSW1=NEKO1,VSW2=NEKO2)。",
                            "  REPLACE_RULE      : virtual switch name replacement rules: old_switch=new_switch items separated by \",\", \";\" or spaces (e.g. VSW1=NEKO1,VSW2=NEKO2)."));
            Log.Info(Lang.T("                      旧スイッチ名には * と ? のワイルドカードを使える。一致しないスイッチ名はそのまま。",
                            "                      The old switch name may contain the wildcards * and ?. Names that match no rule are kept."));
            Log.Info(Lang.T("  VM_NAME_LIST      : VM 名 (バックアップデータ上の名前) を「,」「;」または空白で区切って並べる。* と ? のワイルドカードを使える。",
                            "  VM_NAME_LIST      : VM names (as in the backup data) separated by \",\", \";\" or spaces. The wildcards * and ? can be used."));
            Log.Info(Lang.T("                      --include: 一致する VM だけを復元の対象にする (省略時はすべて) / --exclude: 一致する VM を対象から除く (--include より優先)",
                            "                      --include: only matching VMs are restored (default: all) / --exclude: matching VMs are excluded (takes precedence over --include)"));
            Log.Info(Lang.T("  ※ 名前に空白・「,」「;」「=」を含める場合は、その名前を '...' または \"...\" で囲む (例: --include:\"'My VM 1',VM2\")。",
                            "  * Enclose a name that contains spaces, \",\", \";\" or \"=\" in '...' or \"...\" (e.g. --include:\"'My VM 1',VM2\")."));
        }

        private static Arguments Parse(string[] args)
        {
            var a = new Arguments();
            var positional = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string s = (args[i] ?? "").Trim();
                if (s.StartsWith("--", StringComparison.Ordinal))
                {
                    int q = s.IndexOfAny(new[] { ':', '=' });
                    string listKey = (q >= 0 ? s.Substring(2, q - 2) : s.Substring(2)).Trim().ToLowerInvariant().Replace("-", "_");
                    if (listKey == "nwreplace" || listKey == "include" || listKey == "exclude")
                    {
                        // 値の引用符は名前の一部の囲みとして解釈するため、ここでは取り除かない。
                        // cmd.exe では '...' の中の空白で別の引数に分かれるため、引用符が閉じるまで後続の引数をつなげる。
                        string listVal = q >= 0 ? s.Substring(q + 1) : "";
                        while (ListArgument.HasUnclosedQuote(listVal) && i + 1 < args.Length) listVal += " " + (args[++i] ?? "");
                        if (listKey == "nwreplace") a.NwReplace.Add(listVal);
                        else if (listKey == "include") a.Include.Add(listVal);
                        else a.Exclude.Add(listVal);
                        continue;
                    }
                }
                // Windows の "C:\dir\" のような引数で末尾に " が残る場合への対処
                s = s.Trim('"');
                if (s.Length == 0) continue;
                string lower = s.ToLowerInvariant();
                if (lower == "/?" || lower == "-?" || lower == "-h" || lower == "--help" || lower == "/help" || lower == "-help")
                {
                    a.Help = true;
                    continue;
                }
                if (lower.StartsWith("--"))
                {
                    int p = s.IndexOfAny(new[] { ':', '=' });
                    string key = (p >= 0 ? s.Substring(2, p - 2) : s.Substring(2)).Trim().ToLowerInvariant().Replace("-", "_");
                    string val = p >= 0 ? s.Substring(p + 1).Trim() : "";
                    if (key == "target_os") a.TargetOsText = val;
                    else if (key == "restore_snapshot") a.RestoreSnapshotText = val.Length > 0 ? val : "true";
                    else a.Errors.Add(Lang.T("不明なオプションです: ", "Unknown option: ") + s);
                    continue;
                }
                positional.Add(s);
            }
            if (positional.Count >= 1)
            {
                foreach (string part in positional[0].Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string p = part.Trim().Trim('"');
                    if (p.Length > 0) a.Sources.Add(p);
                }
            }
            if (positional.Count >= 2) a.Destination = positional[1];
            if (positional.Count >= 3) a.Errors.Add(Lang.T("引数が多すぎます: ", "Too many arguments: ") + string.Join(" ", positional.GetRange(2, positional.Count - 2).ToArray()));
            return a;
        }

        /// <summary>RESTORE_SNAPSHOT の値を解釈する。</summary>
        public static bool ParseBoolLike(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            string t = s.Trim();
            long n;
            if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n >= 1;
            if (t.Length == 0) return false;
            char c0 = char.ToLowerInvariant(t[0]);
            if (c0 == 't' || c0 == 'y' || c0 == 'e') return true;
            return string.Equals(t, "on", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSameOrInside(string child, string parent)
        {
            string c = BackupScanner.WithSep(Path.GetFullPath(child));
            string p = BackupScanner.WithSep(Path.GetFullPath(parent));
            StringComparison cmp = WindowsVersion.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return c.StartsWith(p, cmp);
        }

        private static int Run(string[] args)
        {
            Log.Detail(Lang.T("起動: ", "Started: ") + AppInfo.Name + " " + AppInfo.Version + " (" + AppInfo.ReleaseDateTime + ")");
            Log.Detail(Lang.T("コマンドライン引数: ", "Command line arguments: ") + string.Join(" ", Array.ConvertAll(args, x => "[" + x + "]")));
            Log.Detail(Lang.T("カレントディレクトリ: ", "Current directory: ") + Environment.CurrentDirectory);
            Log.Detail(Lang.T("実行環境: ", "Runtime: ") + Environment.OSVersion + " / .NET " + Environment.Version + " / " + (IntPtr.Size * 8) + "bit");

            Arguments a = Parse(args);
            if (a.Help || args.Length == 0)
            {
                Usage();
                return args.Length == 0 ? 1 : 0;
            }
            foreach (string e in a.Errors) Log.Error(e);
            if (a.Errors.Count > 0) { Usage(); return 1; }
            if (a.Sources.Count == 0) { Log.Error(Lang.T("src_dir が指定されていません。", "src_dir is not specified.")); Usage(); return 1; }

            // --nwreplace / --include / --exclude (書式の誤りは致命的エラーとして中断する)
            var switchRules = new SwitchNameRules();
            foreach (string v in a.NwReplace)
            {
                string err;
                if (!switchRules.Add(v, out err)) return FatalOptionError("--nwreplace", "REPLACE_RULE", v, err, SwitchNameRules.FormatHelp);
            }
            var filter = new VmNameFilter();
            foreach (string v in a.Include)
            {
                string err;
                if (!VmNameFilter.AddPatterns(filter.Include, v, out err)) return FatalOptionError("--include", "VM_NAME_LIST", v, err, VmNameFilter.FormatHelp);
            }
            foreach (string v in a.Exclude)
            {
                string err;
                if (!VmNameFilter.AddPatterns(filter.Exclude, v, out err)) return FatalOptionError("--exclude", "VM_NAME_LIST", v, err, VmNameFilter.FormatHelp);
            }

            // TARGET_OS
            var opt = new RestoreOptions();
            if (!string.IsNullOrEmpty(a.TargetOsText))
            {
                opt.Os = HyperVVersions.ParseTargetOs(a.TargetOsText);
                if (opt.Os == TargetOs.None)
                {
                    Log.Error(Lang.T("--target_os の値が不正です: ", "Invalid --target_os value: ") + a.TargetOsText + Lang.T(" (WIN2012 / WIN2012R2 / WIN2016 / WIN2019 / WIN2022 / WIN2025 のいずれか)", " (one of WIN2012 / WIN2012R2 / WIN2016 / WIN2019 / WIN2022 / WIN2025)"));
                    return 1;
                }
                opt.OsSpecified = true;
                Log.Info(Lang.T("復元先の想定 OS: ", "Assumed target OS: ") + HyperVVersions.OsName(opt.Os) + Lang.T(" (--target_os で指定)", " (specified by --target_os)"));
            }
            else if (WindowsVersion.IsWindows)
            {
                string desc;
                opt.Os = WindowsVersion.DetectTargetOs(out desc);
                if (opt.Os == TargetOs.None)
                {
                    Log.Error(desc + Lang.T("。--target_os を指定してください。", ". Specify --target_os."));
                    return 1;
                }
                Log.Info(Lang.T("--target_os が指定されていないため、実行中の Windows のバージョンを使用します: ", "--target_os is not specified, so the version of the running Windows is used: ") + desc);
                Log.Info(Lang.T("復元先の想定 OS: ", "Assumed target OS: ") + HyperVVersions.OsName(opt.Os) + " (" + HyperVVersions.OsKeyword(opt.Os) + ")");
            }
            else
            {
                Log.Error(Lang.T("Windows 以外の OS で実行する場合は、--target_os を指定しなければなりません (WIN2012 / WIN2012R2 / WIN2016 / WIN2019 / WIN2022 / WIN2025)。",
                                 "When running on a non-Windows OS, --target_os must be specified (WIN2012 / WIN2012R2 / WIN2016 / WIN2019 / WIN2022 / WIN2025)."));
                return 1;
            }
            opt.RestoreSnapshot = ParseBoolLike(a.RestoreSnapshotText);
            Log.Info(Lang.T("スナップショット (チェックポイント) の復元: ", "Restore snapshots (checkpoints): ") + (opt.RestoreSnapshot ? Lang.T("する", "yes") : Lang.T("しない (現在の状態のみ)", "no (current state only)")));
            opt.SwitchRules = switchRules;
            if (!switchRules.IsEmpty)
            {
                Log.Info(string.Format(Lang.T("仮想スイッチ名の置換規則 (--nwreplace): {0} 個 (上から順に調べ、最初に一致した規則で置き換えます。大文字小文字は区別しません)",
                                              "Virtual switch name replacement rules (--nwreplace): {0} (checked from the top; the first matching rule is used; case-insensitive)"), switchRules.Rules.Count));
                foreach (SwitchNameRule r in switchRules.Rules) Log.Info("  " + r.Number + ". " + r.Text + (Wildcard.HasWildcard(r.Old) ? Lang.T("  (ワイルドカード)", "  (wildcard)") : ""));
            }
            if (filter.Include.Count > 0) Log.Info(Lang.T("復元の対象に含める VM (--include): ", "VMs to include (--include): ") + VmNameFilter.Join(filter.Include));
            if (filter.Exclude.Count > 0) Log.Info(Lang.T("復元の対象から除外する VM (--exclude): ", "VMs to exclude (--exclude): ") + VmNameFilter.Join(filter.Exclude));
            if (filter.IsActive) Log.Info(Lang.T("  (バックアップデータ上の VM 名で照合します。大文字小文字は区別しません。両方に一致する VM は除外します)", "  (matched against the VM name in the backup data, case-insensitive; a VM matching both is excluded)"));

            // ディレクトリの確認
            var sources = new List<string>();
            foreach (string s in a.Sources)
            {
                string full;
                try { full = Path.GetFullPath(s); }
                catch (Exception ex) { Log.Error(Lang.T("src_dir が不正です: ", "Invalid src_dir: ") + s + " (" + ex.Message + ")"); return 1; }
                if (!Directory.Exists(full)) { Log.Error(Lang.T("src_dir が存在しません: ", "src_dir does not exist: ") + full); return 1; }
                sources.Add(full);
            }
            if (a.Destination != null)
            {
                try { opt.DstRoot = Path.GetFullPath(a.Destination); }
                catch (Exception ex) { Log.Error(Lang.T("dst_dir が不正です: ", "Invalid dst_dir: ") + a.Destination + " (" + ex.Message + ")"); return 1; }
                foreach (string s in sources)
                {
                    if (IsSameOrInside(opt.DstRoot, s) || IsSameOrInside(s, opt.DstRoot))
                    {
                        Log.Error(Lang.T("dst_dir と src_dir が重なっています。復元元を変更しないため、src_dir の外 (かつ src_dir を含まない場所) を dst_dir に指定してください: ", "dst_dir overlaps src_dir. To keep the source untouched, specify a dst_dir outside src_dir (and not containing it): ") + opt.DstRoot);
                        return 1;
                    }
                }
                Log.Info(Lang.T("復元先 (dst_dir): ", "Destination (dst_dir): ") + BackupScanner.WithSep(opt.DstRoot));
            }
            else
            {
                Log.Info(Lang.T("dst_dir が指定されていないため、検出・解析結果の表示のみを行います (何も書き込みません)。", "dst_dir is not specified, so only detection/analysis results are shown (nothing is written)."));
            }

            // ---- 走査 (逐次表示) ----
            var found = new List<VmBackup>();
            Log.Blank();
            Log.Section(Lang.T("Hyper-V VM バックアップデータの走査", "Scanning for Hyper-V VM backup data"));
            using (var scanner = new BackupScanner(b =>
            {
                found.Add(b);
                Log.Blank();
                Log.Info(string.Format(Lang.T("■ VM バックアップ #{0} を検出しました: {1}", "■ VM backup #{0} found: {1}"), found.Count, b.VmName));
                string why;
                if (!filter.IsTarget(b.VmName, out why))
                {
                    Log.Info(Lang.T("  検出ディレクトリ : ", "  Detected at      : ") + b.DetectedDirectory);
                    Log.Info(Lang.T("  → 復元の対象外です (", "  -> Not a restore target (") + why + Lang.T(")。解析結果の表示は省略します。", "). Analysis details are omitted."));
                    return;
                }
                b.Describe(s => Log.Info(s), switchRules);
                string reason;
                int tv = HyperVVersions.ChooseTargetVersion(b.Config.ConfigVersion, opt.Os, out reason);
                Log.Info(Lang.T("  復元先の想定構成  : ", "  Target config    : ") + HyperVVersions.OsName(opt.Os) + " / " + HyperVVersions.VersionText(tv) + " (" + reason + ")");
                foreach (string n in HyperVVersions.CompatibilityNotes(b.Config, opt.Os, tv)) Log.Info(Lang.T("  [互換注意] ", "  [compatibility] ") + n);
                Log.Info(Lang.T("  この指定で復元した場合の容量 : ", "  Space with these options : ") + ProgressReporter.FormatSize(RestoreEngine.EstimatedSpace(b, opt.RestoreSnapshot)) +
                         (RestoreEngine.UseSnapshotMode(b, opt.RestoreSnapshot) ? Lang.T(" (チェックポイントの木を再現)", " (checkpoint tree reproduced)") : Lang.T(" (現在の状態のみ)", " (current state only)")));
            }))
            {
                foreach (string s in sources) scanner.Scan(s);

                // ---- 一覧 ----
                found.Sort((x, y) =>
                {
                    int r = string.Compare(x.VmName, y.VmName, StringComparison.OrdinalIgnoreCase);
                    return r != 0 ? r : string.Compare(x.DetectedDirectory, y.DetectedDirectory, StringComparison.OrdinalIgnoreCase);
                });
                // --include / --exclude による絞り込み
                var candidates = new List<VmBackup>();
                var skipped = new List<VmBackup>();
                var skipReasons = new List<string>();
                foreach (VmBackup b in found)
                {
                    string why;
                    if (filter.IsTarget(b.VmName, out why)) candidates.Add(b);
                    else { skipped.Add(b); skipReasons.Add(why); }
                }
                // v1.06: 同じ VM 名のバックアップが複数あれば、最新で復元できるものを 1 個選ぶ (src_dir 全体で判定)
                List<VmBackup> targets, notSelected;
                List<SameNameGroup> groups = BackupSelector.Select(candidates, out targets, out notSelected);
                BackupSelector.Report(groups, opt.RestoreSnapshot);
                List<string> important = BackupSelector.ImportantWarnings(groups);
                Log.Blank();
                Log.Section(filter.IsActive ? Lang.T("検出結果の一覧 (復元の対象、vm_name 順)", "Detected backups (restore targets, sorted by vm_name)") : Lang.T("検出結果の一覧 (vm_name 順)", "Detected backups (sorted by vm_name)"));
                long totalSpace = 0, totalMerge = 0, totalSnap = 0;
                int restorable = 0;
                if (found.Count > 0 && targets.Count == 0) Log.Info(Lang.T("(復元の対象の VM はありません)", "(no VM is a restore target)"));
                for (int i = 0; i < targets.Count; i++)
                {
                    VmBackup b = targets[i];
                    string verdict = !b.CanRestoreCurrent ? Lang.T("復元不可", "NOT restorable")
                        : (opt.RestoreSnapshot && b.UserSnapshotCount > 0 && !b.CanRestoreSnapshots ? Lang.T("チェックポイント再現不可", "checkpoints NOT reproducible") : Lang.T("復元可能", "restorable"));
                    if (b.CanRestoreCurrent) restorable++;
                    long sp = RestoreEngine.EstimatedSpace(b, opt.RestoreSnapshot);
                    totalSpace += b.CanRestoreCurrent ? sp : 0;
                    totalMerge += b.CanRestoreCurrent ? b.EstimateMerge : 0;
                    totalSnap += b.CanRestoreCurrent ? b.EstimateSnapshot : 0;
                    Log.Info(string.Format("{0,3}. {1}", i + 1, b.VmName));
                    Log.Info(Lang.T("       形式: ", "       Format: ") + b.KindText + Lang.T(" / 第 ", " / Gen ") + b.Config.Generation + Lang.T(" 世代 / 構成バージョン ", " / config version ") + b.Config.ConfigVersionText +
                             Lang.T(" / チェックポイント ", " / checkpoints ") + b.UserSnapshotCount);
                    Log.Info(Lang.T("       場所: ", "       Location: ") + b.DetectedDirectory);
                    if (b.Time != null) Log.Info(Lang.T("       バックアップ日時: ", "       Backup time: ") + BackupTimeInfo.Format(b.Time.EffectiveUtc));
                    SameNameGroup grp = groups.Find(g => g.Selected == b);
                    if (grp != null)
                        Log.Info(string.Format(Lang.T("       選定: 同じ VM 名のバックアップ {0} 個のうち{1}", "       Selection: out of {0} backups with the same VM name, {1}"), grp.Candidates.Count,
                            grp.NoneRestorable ? Lang.T("、どれも復元できないため最新のもの", "none can be restored; the newest one")
                            : grp.FellBack ? Lang.T("、最新のものは復元できないため、次に新しい復元可能なもの (重要な警告を参照)", "the newest cannot be restored, so the next newest restorable one (see the important warning)")
                            : Lang.T("、最新のもの", "the newest one")));
                    Log.Info(Lang.T("       判定: ", "       Verdict: ") + verdict + Lang.T(" / 必要容量 ", " / space ") + ProgressReporter.FormatSize(sp));
                }
                if (found.Count == 0)
                {
                    Log.Info(Lang.T("Hyper-V VM のバックアップデータは見つかりませんでした。", "No Hyper-V VM backup data was found."));
                    ReportScanIssues(important);
                    return 3;
                }
                if (skipped.Count > 0)
                {
                    Log.Blank();
                    Log.Info(string.Format(Lang.T("復元の対象外 (--include / --exclude の指定による): {0} 個", "Not restore targets (by --include / --exclude): {0}"), skipped.Count));
                    for (int i = 0; i < skipped.Count; i++)
                    {
                        Log.Info("  - " + skipped[i].VmName + "  (" + skipReasons[i] + ")");
                        Log.Info(Lang.T("      場所: ", "      Location: ") + skipped[i].DetectedDirectory);
                    }
                }
                if (notSelected.Count > 0)
                {
                    Log.Blank();
                    Log.Info(string.Format(Lang.T("復元の対象外 (同じ VM 名のバックアップのうち、ほかのものを選定したため): {0} 個", "Not restore targets (another backup with the same VM name was chosen): {0}"), notSelected.Count));
                    foreach (VmBackup b in notSelected)
                    {
                        SameNameGroup g = groups.Find(x => x.Candidates.Contains(b));
                        bool newer = g != null && g.Candidates.IndexOf(b) < g.Candidates.IndexOf(g.Selected);
                        Log.Info("  - " + b.VmName + "  (" + Lang.T("バックアップ日時 ", "backup time ") + BackupTimeInfo.Format(b.Time != null ? b.Time.EffectiveUtc : null) +
                                 (newer ? Lang.T("、選定したものより新しいが復元できない", "; newer than the chosen one but cannot be restored") : Lang.T("、より新しいものを選定", "; a newer one was chosen")) + ")");
                        Log.Info(Lang.T("      場所: ", "      Location: ") + b.DetectedDirectory);
                    }
                }
                ReportUnmatched(filter, found, targets, switchRules);
                Log.Blank();
                if (notSelected.Count > 0)
                    Log.Info(string.Format(Lang.T("合計 {0} 個の VM バックアップを検出。復元の対象 {1} 個 (復元可能 {2} 個)、同じ VM 名のため対象外 {3} 個、--include / --exclude による対象外 {4} 個。",
                                                  "{0} VM backup(s) detected: {1} restore target(s) ({2} restorable), {3} not targeted because of the same VM name, {4} not targeted by --include / --exclude."),
                        found.Count, targets.Count, restorable, notSelected.Count, skipped.Count));
                else if (filter.IsActive)
                    Log.Info(string.Format(Lang.T("合計 {0} 個の VM バックアップを検出。復元の対象 {1} 個 (復元可能 {2} 個)、対象外 {3} 個。", "{0} VM backup(s) detected: {1} restore target(s) ({2} restorable), {3} not targeted."),
                        found.Count, targets.Count, restorable, skipped.Count));
                else
                    Log.Info(string.Format(Lang.T("合計 {0} 個の VM バックアップを検出 (復元可能 {1} 個)。", "{0} VM backup(s) detected ({1} restorable)."), found.Count, restorable));
                if (targets.Count == 0)
                {
                    Log.Info(Lang.T("--include / --exclude の指定に一致する VM が無いため、復元の対象はありません。", "No VM matches the --include / --exclude conditions, so there is nothing to restore."));
                    ReportScanIssues(important);
                    return 3;
                }
                Log.Info(Lang.T("復元に必要な容量の見積り (この指定の場合): ", "Estimated space required (with these options): ") + ProgressReporter.FormatSize(totalSpace));
                Log.Info(Lang.T("  参考: 現在の状態のみ = ", "  Reference: current state only = ") + ProgressReporter.FormatSize(totalMerge) +
                         Lang.T(" / チェックポイントも再現 = ", " / with checkpoints = ") + ProgressReporter.FormatSize(totalSnap));

                // v1.06: 事前検査の終了: 検出した入出力・論理の問題をまとめて表示する。
                // 以後、どの経路で終了しても (予期しない例外を含む) 全体の終了時に再掲する
                ScanIssues.Report(false, false);
                pendingEndReport = () => ReportAtEnd(important);
                if (opt.DstRoot.Length == 0)
                {
                    Log.Blank();
                    Log.Info(Lang.T("dst_dir を指定すると、上記の VM の復元準備 (仮想ディスクの書き出しと RestoreCommand テキストの作成) を行います。", "Specify dst_dir to prepare the restore of the VMs above (write the virtual disks and create the RestoreCommand texts)."));
                    ReportAtEnd(important);
                    return 0;
                }

                // ---- 復元準備 ----
                ScanIssues.EnterRestorePhase();
                try { Directory.CreateDirectory(opt.DstRoot); }
                catch (Exception ex) { Log.Error(Lang.T("dst_dir を作成できません: ", "Cannot create dst_dir: ") + opt.DstRoot + " (" + ex.Message + ")"); ReportAtEnd(important); return 1; }
                long overall = 0;
                foreach (VmBackup b in targets) if (b.CanRestoreCurrent) overall += RestoreEngine.PlannedBytes(b, opt.RestoreSnapshot);
                ProgressReporter.Current.StartOverall(overall);
                var engine = new RestoreEngine(opt);
                var results = new List<VmRestoreResult>();
                for (int i = 0; i < targets.Count; i++)
                {
                    VmRestoreResult r = engine.Restore(targets[i], i + 1, targets.Count);
                    results.Add(r);
                    Log.Blank();
                    Log.Info(Lang.T("---- VM '", "---- Result of VM '") + r.VmName + Lang.T("' の結果: ", "': ") + r.StatusText);
                    foreach (string e in r.Errors) Log.Info(Lang.T("  [エラー] ", "  [ERROR] ") + e);
                    foreach (string w in r.Warnings) Log.Info(Lang.T("  [警告] ", "  [WARNING] ") + w);
                }

                // ---- 最終サマリ ----
                Log.Blank();
                Log.Section(Lang.T("全 VM の復元準備の結果", "Results of all VMs"));
                int fatal = 0;
                long bytes = 0;
                foreach (VmRestoreResult r in results)
                {
                    if (r.Fatal) fatal++;
                    bytes += r.TotalBytes;
                    Log.Info("● " + r.VmName + (r.VmName != r.OriginalName ? Lang.T(" (元の名前: ", " (original name: ") + r.OriginalName + ")" : "") + " : " + r.StatusText);
                    if (r.OutputDir.Length > 0) Log.Info(Lang.T("    出力先: ", "    Output: ") + BackupScanner.WithSep(r.OutputDir));
                    if (r.TxtPath.Length > 0) Log.Info(Lang.T("    コマンド: ", "    Commands: ") + r.TxtPath);
                    Log.Info(Lang.T("    容量: ", "    Size: ") + ProgressReporter.FormatSize(r.TotalBytes));
                    Log.Info(Lang.T("    所要時間: ", "    Time taken: ") + ProgressReporter.FormatDuration(r.Elapsed));
                    foreach (string e in r.Errors) Log.Info(Lang.T("    [エラー] ", "    [ERROR] ") + e);
                    foreach (string w in r.Warnings) Log.Info(Lang.T("    [警告] ", "    [WARNING] ") + w);
                }
                Log.Blank();
                Log.Info(string.Format(Lang.T("VM {0} 個中、成功 {1} 個 / 致命的な失敗 {2} 個。復元された合計容量 {3}。全体の所要時間 {4}",
                                              "{0} VM(s): {1} succeeded / {2} fatal failure(s). Total restored size {3}. Total time taken {4}"),
                    results.Count, results.Count - fatal, fatal, ProgressReporter.FormatSize(bytes), ProgressReporter.FormatDuration(ProgressReporter.Current.OverallElapsed)));
                if (skipped.Count > 0)
                    Log.Info(string.Format(Lang.T("(--include / --exclude の指定により、ほかに検出した {0} 個の VM バックアップは処理していません)", "({0} other detected VM backup(s) were not processed because of --include / --exclude)"), skipped.Count));
                if (notSelected.Count > 0)
                    Log.Info(string.Format(Lang.T("(同じ VM 名のバックアップのうち、ほかのものを選定したため、ほかに検出した {0} 個の VM バックアップは処理していません)", "({0} other detected VM backup(s) were not processed because another backup with the same VM name was chosen)"), notSelected.Count));
                ReportAtEnd(important);
                return fatal > 0 ? 2 : 0;
            }
        }

        /// <summary>
        /// v1.06: 事前検査の後、全体の終了時の表示 (ReportAtEnd) がまだ行われていなければ、その処理。
        /// 予期しない例外で終了する場合にも、事前検査で検出した問題と重要な警告を必ず再掲するために使う。
        /// </summary>
        private static Action pendingEndReport;

        /// <summary>
        /// v1.06: 対象が無いため事前検査の直後に終了する場合の表示 (事前検査の問題を表示し、全体の終了時の再掲も行う)。
        /// </summary>
        private static void ReportScanIssues(List<string> important)
        {
            ScanIssues.Report(false, false);
            ReportAtEnd(important);
        }

        /// <summary>
        /// v1.06: 全体の終了時の表示。事前検査で検出した問題と、同じ VM 名のバックアップの選定に関する重要な警告を再掲する。
        /// 復元準備の段階で検出した入出力・論理の問題があれば、それも表示する。
        /// </summary>
        private static void ReportAtEnd(List<string> important)
        {
            pendingEndReport = null;
            if (ScanIssues.List(true).Count > 0) ScanIssues.Report(true, false);
            ScanIssues.Report(false, true);
            if (important.Count > 0)
            {
                Log.Blank();
                Log.Section(Lang.T("同じ VM 名のバックアップの選定に関する重要な警告 (再掲)", "Important warnings about the selection among backups with the same VM name (repeated)"));
                foreach (string w in important) Log.Warn(w);
            }
        }

        /// <summary>
        /// --nwreplace / --include / --exclude の値の書式の誤りを致命的エラーとして表示する。
        /// </summary>
        /// <returns>終了コード 1</returns>
        private static int FatalOptionError(string option, string valueName, string value, string detail, string help)
        {
            Log.Error(string.Format(Lang.T("致命的エラー: {0} の {1} の書式を解釈できません: {2}", "Fatal error: cannot parse {1} of {0}: {2}"), option, valueName, detail));
            Log.Info(Lang.T("  指定された値: [", "  Given value: [") + value + "]");
            Log.Info("  " + help);
            Log.Info(Lang.T("処理を中断します。", "Processing is aborted."));
            return 1;
        }

        /// <summary>
        /// どの VM にも一致しなかった --include / --exclude の指定と、適用されなかった --nwreplace の規則を表示する。
        /// また、適用される置換の一覧を表示する。
        /// </summary>
        private static void ReportUnmatched(VmNameFilter filter, List<VmBackup> found, List<VmBackup> targets, SwitchNameRules rules)
        {
            foreach (VmNamePattern p in filter.Include)
                if (!found.Exists(b => Wildcard.IsMatch(p.Pattern, b.VmName))) Log.Warn(string.Format(Lang.T("--include の '{0}' に一致する VM バックアップはありません。", "No VM backup matches '{0}' of --include."), p.Pattern));
            foreach (VmNamePattern p in filter.Exclude)
                if (!found.Exists(b => Wildcard.IsMatch(p.Pattern, b.VmName))) Log.Warn(string.Format(Lang.T("--exclude の '{0}' に一致する VM バックアップはありません。", "No VM backup matches '{0}' of --exclude."), p.Pattern));
            if (rules.IsEmpty) return;
            Log.Blank();
            Log.Info(Lang.T("仮想スイッチ名の置換 (--nwreplace) の適用 (復元の対象の VM):", "Virtual switch name replacement (--nwreplace) applied to the restore targets:"));
            foreach (SwitchNameRule r in rules.Rules)
            {
                // 元のスイッチ名 → この規則で置き換えられる VM の数
                var names = new List<string>();
                var counts = new List<int>();
                foreach (VmBackup b in targets)
                {
                    var seen = new List<string>();
                    foreach (VmNic n in b.Config.Nics)
                    {
                        SwitchNameRule used;
                        rules.Map(n.SwitchName, out used);
                        if (used != r || seen.Contains(n.SwitchName)) continue;
                        seen.Add(n.SwitchName);
                        int k = names.IndexOf(n.SwitchName);
                        if (k < 0) { names.Add(n.SwitchName); counts.Add(1); }
                        else counts[k]++;
                    }
                }
                if (names.Count == 0)
                {
                    Log.Warn(string.Format(Lang.T("--nwreplace の規則 {0} ({1}) で置き換えられる仮想スイッチは、復元の対象の VM にありません。", "Rule {0} of --nwreplace ({1}) replaces no virtual switch of the restore targets."), r.Number, r.Text));
                    continue;
                }
                for (int i = 0; i < names.Count; i++)
                    Log.Info(string.Format(Lang.T("  規則 {0}: '{1}' → '{2}'  (VM {3} 個)", "  Rule {0}: '{1}' -> '{2}'  ({3} VM(s))"), r.Number, names[i], r.New, counts[i]));
            }
        }
    }
}
