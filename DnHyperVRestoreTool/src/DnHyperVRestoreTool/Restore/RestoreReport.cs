// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Restore/RestoreReport.cs
// 目的: RestoreCommand_(vm_name).txt (復元準備の結果と復元コマンド列) を書き出す。
// 仕様・方針:
//   - 文字コードは BOM 付き UTF-8、改行は CRLF。
//   - 構成は仕様の出力例に従う: 1. 概要 / 2. 復元準備結果サマリおよび経過のログ / 3. 復元作業のコマンド列。
//   - 「1. 概要」と「2.」はコメント行 (# ) とし、「3.」のコマンドはそのままコピー & ペーストできる形で書く。
//   - v1.02: 「1. 概要」に仮想スイッチ名の置換 (--nwreplace) の内容を記載する (規則が指定された場合のみ)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:23 JST (初版) / 2026-12-12 23:25 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// RestoreCommand テキストの出力。
    /// </summary>
    internal sealed class RestoreReport
    {
        public VmBackup Backup;
        public VmRestoreResult Result;
        public RestoreOptions Options;
        public int TargetVersion;
        public string TargetVersionReason = "";
        public List<string> CompatibilityNotes = new List<string>();
        public List<string> ScriptLimitations = new List<string>();
        public List<string> LogLines = new List<string>();
        public List<string> ScriptLines;
        public bool SnapshotMode;
        public DateTime StartedAt;

        private const string Rule = "# ============================================================";

        /// <summary>
        /// ファイルに書き出す (新規作成)。
        /// </summary>
        public void Write(string path)
        {
            var lines = Build();
            var sb = new StringBuilder();
            foreach (string l in lines) sb.Append(l).Append("\r\n");
            byte[] body = new UTF8Encoding(false).GetBytes(sb.ToString());
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                fs.Write(new byte[] { 0xEF, 0xBB, 0xBF }, 0, 3);
                fs.Write(body, 0, body.Length);
                fs.Flush(true);
            }
        }

        private static string TimeZoneText(DateTime t)
        {
            TimeSpan off = TimeZoneInfo.Local.GetUtcOffset(t);
            string sign = off < TimeSpan.Zero ? "-" : "+";
            off = off.Duration();
            string name;
            try { name = TimeZoneInfo.Local.IsDaylightSavingTime(t) ? TimeZoneInfo.Local.DaylightName : TimeZoneInfo.Local.StandardName; }
            catch (Exception) { name = ""; }
            return "UTC" + sign + off.Hours.ToString("00") + ":" + off.Minutes.ToString("00") + (string.IsNullOrEmpty(name) ? "" : ", " + name);
        }

        private List<string> Build()
        {
            var o = new List<string>();
            VmConfig c = Backup.Config;
            Func<string, string, string> T = Lang.T;

            // ---- 1. 概要 ----
            o.Add(Rule);
            o.Add(T("# 1. 概要", "# 1. Overview"));
            o.Add("# ");
            o.Add(T("# DnHyperVRestoreTool で復元", "# Restored with DnHyperVRestoreTool"));
            o.Add("# " + AppInfo.Name + T(" バージョン ", " version ") + AppInfo.Version + T(" (リリース日時: ", " (released: ") + AppInfo.ReleaseDateTime + ")");
            o.Add("# ");
            o.Add(T("# 復元実施日時: ", "# Restore date/time: ") + StartedAt.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture) + " (" + TimeZoneText(StartedAt) + ")");
            o.Add("# ");
            o.Add(T("# VM 名 (復元先): ", "# VM name (restored): ") + Result.VmName);
            o.Add(T("# VM 名 (本来のバックアップデータ上の名前): ", "# VM name (original name in the backup data): ") + Result.OriginalName);
            o.Add("# ");
            o.Add(T("# 復元元: ", "# Source: ") + Backup.DetectedDirectory);
            o.Add(T("# 復元先: ", "# Destination: ") + (Result.OutputDir.Length > 0 ? BackupScanner.WithSep(Result.OutputDir) : ""));
            if (Result.Files.Count == 0) o.Add(T("# 復元されたファイル群: (なし)", "# Restored files: (none)"));
            else
            {
                o.Add(T("# 復元されたファイル群:", "# Restored files:"));
                foreach (RestoredFile f in Result.Files)
                {
                    o.Add("#     - " + f.FileName + "  (" + ProgressReporter.FormatSize(f.Size) + ")");
                    o.Add(T("#         処理: ", "#         Processing: ") + f.Method);
                    o.Add(T("#         元: ", "#         From: ") + f.Source);
                }
            }
            o.Add("# ");
            o.Add(T("# バックアップの形式: ", "# Backup format: ") + Backup.KindText);
            if (Backup.Wsb != null)
            {
                o.Add(T("#     コンピュータ名: ", "#     Computer name: ") + Backup.Wsb.ComputerName + T(" / バックアップ: ", " / backup: ") + Backup.Wsb.BackupDirName + " (" + Backup.Wsb.Caption + ")");
                o.Add(T("#     構造: 外側の仮想ディスク → NTFS → VM の構成ファイル・仮想ディスク (仮想ディスクの中の仮想ディスク) を本ツールが直接読み取り", "#     Structure: outer virtual disk -> NTFS -> VM configuration and virtual disks (virtual disk inside a virtual disk), read directly by this tool"));
            }
            o.Add(T("# 構成ファイル: ", "# Configuration file: ") + Backup.ConfigEntry.DisplayPath);
            o.Add(T("# 世代: 第 ", "# Generation: ") + c.Generation + T(" 世代", ""));
            o.Add(T("# チェックポイント: ", "# Checkpoints: ") + Backup.UserSnapshotCount + T(" 個", "") + (Backup.HasBackupCheckpoint ? T(" (他にバックアップ時の一時チェックポイントあり: 再現対象外)", " (plus a temporary backup checkpoint: not reproduced)") : ""));
            o.Add(T("# 復元方式: ", "# Restore method: ") + (SnapshotMode
                ? T("チェックポイントの木を再現 (RESTORE_SNAPSHOT=true, New-VM + チェックポイント再作成方式)", "reproduce the checkpoint tree (RESTORE_SNAPSHOT=true, New-VM + checkpoint re-creation method)")
                : (Options.RestoreSnapshot ? T("現在の状態のみ (チェックポイントが無いため)", "current state only (no checkpoints)") : T("現在の状態のみ (RESTORE_SNAPSHOT=false)", "current state only (RESTORE_SNAPSHOT=false)"))));
            o.Add("# ");
            o.Add(T("# 復元元データの Hyper-V 構成バージョン世代: ", "# Hyper-V configuration version of the source data: ") + c.ConfigVersionText + " (" + HyperVVersions.SupportingHostsText(c.ConfigVersion) + ")");
            o.Add(T("# 復元先の想定 OS: ", "# Assumed target OS: ") + HyperVVersions.OsName(Options.Os) + " (" + HyperVVersions.OsKeyword(Options.Os) +
                  (Options.OsSpecified ? T(", --target_os で指定", ", specified by --target_os") : T(", 実行中の Windows から判定", ", detected from the running Windows")) + ")");
            o.Add(T("# 復元先の想定構成バージョン: ", "# Assumed target configuration version: ") + HyperVVersions.VersionText(TargetVersion) + T(" (理由: ", " (reason: ") + TargetVersionReason + ")");
            if (Options.SwitchRules != null && !Options.SwitchRules.IsEmpty)
            {
                var mapped = new List<string>();
                foreach (VmNic n in c.Nics)
                {
                    SwitchNameRule rule;
                    string sw = Options.SwitchRules.Map(n.SwitchName, out rule);
                    string t = "'" + n.SwitchName + T("' → '", "' -> '") + sw + T("' (規則 ", "' (rule ") + (rule != null ? rule.Number.ToString(CultureInfo.InvariantCulture) : "") + ")";
                    if (rule != null && !mapped.Contains(t)) mapped.Add(t);
                }
                o.Add(T("# 仮想スイッチ名の置換 (--nwreplace): ", "# Virtual switch name replacement (--nwreplace): ") + (mapped.Count > 0 ? string.Join(", ", mapped.ToArray()) : T("この VM の仮想スイッチは、どの規則にも一致しません (元の名前のまま)", "no virtual switch of this VM matches the rules (original names kept)")));
            }
            o.Add("# ");
            var compat = new List<string>();
            compat.AddRange(CompatibilityNotes);
            foreach (string s in ScriptLimitations) if (!compat.Contains(s)) compat.Add(s);
            foreach (string s in Backup.Notes) if (!compat.Contains(s)) compat.Add(s);
            if (compat.Count == 0) o.Add(T("# バージョン互換注意事項: 特になし (復元先で再現できない設定は検出されませんでした)", "# Version compatibility notes: none (no settings that cannot be reproduced on the target were detected)"));
            else
            {
                o.Add(T("# バージョン互換注意事項 (忠実に再現できない事項):", "# Version compatibility notes (items that cannot be reproduced faithfully):"));
                foreach (string s in compat) o.Add("#     - " + s);
            }
            o.Add("");
            o.Add("");

            // ---- 2. 結果とログ ----
            o.Add(Rule);
            o.Add(T("# 2. 復元準備結果サマリおよび経過のログ", "# 2. Restore preparation result summary and progress log"));
            o.Add(T("# 結果: ", "# Result: ") + Result.StatusText);
            foreach (string e in Result.Errors) o.Add(T("#       [エラー] ", "#       [ERROR] ") + OneLine(e));
            foreach (string w in Result.Warnings) o.Add(T("#       [警告] ", "#       [WARNING] ") + OneLine(w));
            o.Add("# ");
            o.Add(T("# 復元された合計容量: ", "# Total restored size: ") + (Result.TotalBytes / 1073741824.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB");
            o.Add("#");
            o.Add(T("# ログ:", "# Log:"));
            foreach (string l in LogLines) o.Add("# " + l);
            o.Add("");
            o.Add("");

            // ---- 3. コマンド列 ----
            o.Add(Rule);
            o.Add(T("# 3. 復元作業のコマンド列", "# 3. Commands for the restore work"));
            o.Add("# ");
            if (Result.Fatal)
            {
                o.Add(T("# ※※※ 致命的なエラーが発生したため、復元準備は完了していません。以下のコマンド列は参考情報であり、そのままでは復元できません。 ※※※",
                        "# *** A fatal error occurred and the restore preparation is NOT complete. The commands below are for reference only and cannot restore the VM as is. ***"));
                o.Add("# ");
            }
            if (ScriptLines == null) o.Add(T("# (コマンド列を生成できませんでした)", "# (Commands could not be generated)"));
            else o.AddRange(ScriptLines);
            o.Add("");
            return o;
        }

        private static string OneLine(string s)
        {
            return (s ?? "").Replace("\r\n", " / ").Replace("\n", " / ");
        }
    }
}
