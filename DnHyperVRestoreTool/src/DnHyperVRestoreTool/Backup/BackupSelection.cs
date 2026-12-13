// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Backup/BackupSelection.cs
// 目的: v1.06: (1) 各 VM バックアップの「バックアップ実行日時」を、復元元の構造物の中の信頼できる時刻情報から求める。
//       (2) 同じ VM 名のバックアップが複数見つかった場合 (複数の src_dir にまたがる場合を含む)、復元の対象を 1 個に決める。
// 仕様・方針:
//   - バックアップ実行日時:
//     * wbadmin: 「WindowsImageBackup\<PC 名>\Backup yyyy-MM-dd HHmmss」のディレクトリ名。wbadmin がバックアップの開始時に UTC で付ける名前で、
//       wbadmin のバージョン識別子 (wbadmin get versions の表示) の元でもある。コピーしても変わらない。
//       照合: 同じディレクトリの BackupSpecs.xml / *_Components.xml (バックアップ中に書かれる) の更新日時が、この日時より大幅に (10 分を超えて) 前でないこと
//       (コピーで更新日時が新しくなるのは矛盾ではない)。前なら、ディレクトリ名が変えられた可能性があるため注意を示し、順位付けには古い方 (ファイルの更新日時) を使う。
//     * Export-VM: エクスポートされた VM 構成ファイル (Virtual Machines\<VM ID>.vmcx / .xml) の最終更新日時 (Export-VM の実行時に書き込まれる)。
//       構成ファイルの中にはエクスポート日時の記録が無いため、これを用いる。更新日時を保たずにコピーした場合はコピーした日時になる (README に記載)。
//     * 検証: バックアップ内の記録 (VM の最後の起動・停止・状態変化の日時、チェックポイントの作成日時) のうち最も新しいものは、
//       バックアップ実行日時より後にはなり得ない。1 時間を超えて後なら矛盾として注意を示し、順位付けには「その記録の日時」を使う
//       (バックアップは少なくともその記録より後に取得されたことが確実なため)。
//     * 未来の日時 (この PC の時計で 1 日より先) は、バックアップ実行日時・記録のいずれも使わない (注意を示す)。
//     * 新しく見える誤りを避けることを優先する (古いバックアップを最新と誤って復元することは、利用者にとって致命的なため)。
//   - 選定: 同じ VM 名 (大文字小文字を区別しない) のバックアップを、順位付けの日時の新しい順に並べ、現在の状態を復元できる (致命的な問題が無い)
//     最初のものを選ぶ。最新のものが復元できず次点以下を選んだ場合は重要な警告とする。どれも復元できなければ最新のものを選ぶ (復元不能として報告)。
//   - 日時が分からないものは最後に並べ、注意を示す。日時の差が 2 分未満のもの・同時刻のものは注記する。
// 注意: 日時はすべて UTC で比較する。表示は実行している PC の地域の時刻 (UTC からの差を付記)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-13 17:22 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// v1.06: バックアップ実行日時と、その根拠・検証結果。
    /// </summary>
    internal sealed class BackupTimeInfo
    {
        /// <summary>バックアップ内の記録がバックアップ実行日時より後になってもよい幅 (バックアップ中の状態変化の分)。</summary>
        public static readonly TimeSpan EvidenceTolerance = TimeSpan.FromHours(1);

        /// <summary>wbadmin のディレクトリ内のファイルの更新日時が、ディレクトリ名の日時より前になってもよい幅 (時計の誤差の分)。</summary>
        public static readonly TimeSpan MetadataTolerance = TimeSpan.FromMinutes(10);

        /// <summary>バックアップ実行日時 (UTC)。特定できなければ null。</summary>
        public DateTime? TimeUtc;
        /// <summary>バックアップ実行日時の根拠。</summary>
        public string Source = "";
        /// <summary>バックアップ内の記録のうち最も新しい日時 (UTC)。無ければ null。</summary>
        public DateTime? EvidenceUtc;
        /// <summary>EvidenceUtc の項目。</summary>
        public string EvidenceSource = "";
        /// <summary>照合に使った、wbadmin のディレクトリ内のファイルの最も古い更新日時 (UTC)。</summary>
        public DateTime? MetadataWriteUtc;
        /// <summary>矛盾・不確かさ (無ければ空)。</summary>
        public readonly List<string> Doubts = new List<string>();
        /// <summary>順位付けに使う日時 (UTC)。特定できなければ null。</summary>
        public DateTime? EffectiveUtc;
        /// <summary>順位付けにバックアップ内の記録の日時を使った場合 true。</summary>
        public bool EffectiveFromEvidence;
        /// <summary>順位付けに wbadmin のディレクトリ内のファイルの更新日時 (ディレクトリ名の日時より古い) を使った場合 true。</summary>
        public bool EffectiveFromMetadata;
        /// <summary>バックアップ実行日時として読み取った日時が未来だったため使わなかった場合 true。</summary>
        public bool FutureTime;

        /// <summary>表示用の文字列 (日時と根拠)。</summary>
        public string DisplayText
        {
            get
            {
                if (!TimeUtc.HasValue && !EffectiveUtc.HasValue) return Lang.T("不明", "unknown") + (Doubts.Count > 0 ? " (" + Doubts[0] + ")" : "");
                string s = TimeUtc.HasValue ? Format(TimeUtc.Value) + Lang.T("  根拠: ", "  from: ") + Source : Lang.T("不明", "unknown");
                if (EffectiveFromEvidence && EffectiveUtc.HasValue)
                    s += Lang.T("  [順位付けには ", "  [ranked by ") + Format(EffectiveUtc.Value) + Lang.T(" (バックアップ内の記録) を使用]", " (record inside the backup)]");
                else if (EffectiveFromMetadata && EffectiveUtc.HasValue)
                    s += Lang.T("  [順位付けには ", "  [ranked by ") + Format(EffectiveUtc.Value) + Lang.T(" (ディレクトリ内のファイルの更新日時) を使用]", " (modification time of the files in the directory)]");
                return s;
            }
        }

        /// <summary>日時の表示 (地域の時刻と UTC からの差)。</summary>
        public static string Format(DateTime utc)
        {
            DateTime local = utc.ToLocalTime();
            TimeSpan off = local - utc;
            string sign = off < TimeSpan.Zero ? "-" : "+";
            off = off.Duration();
            return local.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture) + " (UTC" + sign + off.Hours.ToString("00", CultureInfo.InvariantCulture) + ":" + off.Minutes.ToString("00", CultureInfo.InvariantCulture) + ")";
        }

        /// <summary>日時の表示 (null なら「不明」)。</summary>
        public static string Format(DateTime? utc)
        {
            return utc.HasValue ? Format(utc.Value) : Lang.T("不明", "unknown");
        }

        private static readonly Regex WsbDirName = new Regex(@"^Backup (\d{4})-(\d{2})-(\d{2}) (\d{2})(\d{2})(\d{2})$", RegexOptions.CultureInvariant);

        /// <summary>wbadmin のバックアップのディレクトリ名「Backup yyyy-MM-dd HHmmss」(UTC) を日時にする。</summary>
        public static bool TryParseWsbDirName(string name, out DateTime utc)
        {
            utc = DateTime.MinValue;
            Match m = WsbDirName.Match((name ?? "").Trim());
            if (!m.Success) return false;
            try
            {
                int[] v = new int[6];
                for (int i = 0; i < 6; i++) v[i] = int.Parse(m.Groups[i + 1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
                utc = new DateTime(v[0], v[1], v[2], v[3], v[4], v[5], DateTimeKind.Utc);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        /// <summary>
        /// バックアップ実行日時を求める (解析済みの VM バックアップから)。
        /// </summary>
        public static BackupTimeInfo Compute(VmBackup b)
        {
            var t = new BackupTimeInfo();
            if (b.Kind == BackupKind.WindowsImageBackup && b.Wsb != null)
            {
                DateTime dt;
                if (TryParseWsbDirName(b.Wsb.BackupDirName, out dt))
                {
                    t.TimeUtc = dt;
                    t.Source = Lang.T("wbadmin のバックアップのディレクトリ名「", "the wbadmin backup directory name \"") + b.Wsb.BackupDirName +
                               Lang.T("」(wbadmin がバックアップ開始時に UTC で付ける名前)", "\" (named by wbadmin in UTC when the backup started)");
                    t.MetadataWriteUtc = OldestMetadataWriteTime(b.Wsb.BackupDirPath);
                    if (t.MetadataWriteUtc.HasValue && t.MetadataWriteUtc.Value < dt - MetadataTolerance)
                    {
                        // ディレクトリ名より古いファイルがある = ディレクトリ名が後から変えられた可能性。新しく見えるものを誤って最新としないよう、古い方の日時で順位付けする
                        t.Doubts.Add(string.Format(Lang.T(
                            "バックアップのディレクトリ内のファイル (BackupSpecs.xml 等) の更新日時 ({0}) が、ディレクトリ名の日時 ({1}) より前です。ディレクトリ名が変更された可能性があるため、順位付けには古い方の日時 ({0}) を使います。",
                            "The modification time ({0}) of the files in the backup directory (BackupSpecs.xml etc.) is earlier than the time in the directory name ({1}). The directory may have been renamed, so the older time ({0}) is used for ranking."),
                            Format(t.MetadataWriteUtc.Value), Format(dt)));
                        t.EffectiveFromMetadata = true;
                    }
                }
                else
                {
                    t.Doubts.Add(Lang.T("wbadmin のバックアップのディレクトリ名から日時を読み取れません: ", "Cannot read the time from the wbadmin backup directory name: ") + b.Wsb.BackupDirName);
                }
            }
            else if (b.Kind == BackupKind.ExportVm && b.ConfigEntry != null)
            {
                try
                {
                    if (File.Exists(b.ConfigEntry.Path))
                    {
                        t.TimeUtc = File.GetLastWriteTimeUtc(b.ConfigEntry.Path);
                        t.Source = Lang.T("エクスポートされた VM 構成ファイル ", "the last write time of the exported VM configuration file ") + b.ConfigEntry.Name +
                                   Lang.T(" の最終更新日時 (Export-VM の実行時に書き込まれる)", " (written when Export-VM ran)");
                    }
                    else
                    {
                        t.Doubts.Add(Lang.T("エクスポートされた VM 構成ファイルの更新日時を得られません: ", "Cannot get the modification time of the exported VM configuration file: ") + b.ConfigEntry.Path);
                    }
                }
                catch (Exception ex)
                {
                    t.Doubts.Add(Lang.T("エクスポートされた VM 構成ファイルの更新日時を得られません: ", "Cannot get the modification time of the exported VM configuration file: ") + b.ConfigEntry.Path + " (" + ex.Message + ")");
                    ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("ファイルの更新日時を読めません: ", "Cannot read the modification time of a file: ") + b.ConfigEntry.Path + " (" + ex.Message + ")", null, null);
                }
            }

            // バックアップ実行日時が未来 (この PC の時計で 1 日より先) なら、あり得ないため使わない
            // (例: 更新日時を誤った時計のまま保ってコピーした Export-VM の出力)。順位付けにはバックアップ内の記録を下限として使う。
            DateTime limit = DateTime.UtcNow.AddDays(1);
            if (t.TimeUtc.HasValue && t.TimeUtc.Value > limit)
            {
                t.Doubts.Add(string.Format(Lang.T("バックアップ実行日時として読み取った日時 ({0}。根拠: {1}) が未来の日時のため、使いません。",
                                                  "The time read as the backup time ({0}, from {1}) is in the future, so it is not used."),
                                           Format(t.TimeUtc.Value), t.Source));
                t.TimeUtc = null;
                t.Source = "";
                t.FutureTime = true;
                t.EffectiveFromMetadata = false;
                if (b.Kind == BackupKind.WindowsImageBackup && t.MetadataWriteUtc.HasValue && t.MetadataWriteUtc.Value <= limit)
                {
                    // wbadmin のディレクトリ名が未来なら、ディレクトリ内のファイル (バックアップ中に書かれる) の最も古い更新日時を使う
                    t.TimeUtc = t.MetadataWriteUtc;
                    t.Source = Lang.T("wbadmin のバックアップのディレクトリ内のファイル (BackupSpecs.xml 等) の最も古い更新日時 (ディレクトリ名の日時が未来のため)",
                                      "the oldest modification time of the files in the wbadmin backup directory (BackupSpecs.xml etc.), because the time in the directory name is in the future");
                }
            }

            // バックアップ内の記録 (VM の状態変化・チェックポイントの作成) のうち最も新しいもの
            Action<DateTime?, string> evidence = (dt, what) =>
            {
                if (!dt.HasValue) return;
                if (dt.Value > limit)
                {
                    t.Doubts.Add(string.Format(Lang.T("バックアップ内の記録 ({0}) が未来の日時です: {1} (使いません)", "A record inside the backup ({0}) is in the future: {1} (ignored)"), what, Format(dt.Value)));
                    return;
                }
                if (!t.EvidenceUtc.HasValue || dt.Value > t.EvidenceUtc.Value)
                {
                    t.EvidenceUtc = dt.Value;
                    t.EvidenceSource = what;
                }
            };
            if (b.Config != null)
            {
                evidence(b.Config.LastStateChangeUtc, Lang.T("VM の最後の状態変化の日時 (last_state_change_time)", "the last state change time of the VM (last_state_change_time)"));
                evidence(b.Config.LastPoweredOnUtc, Lang.T("VM の最後の起動日時 (last_powered_on_time)", "the last power-on time of the VM (last_powered_on_time)"));
                evidence(b.Config.LastPoweredOffUtc, Lang.T("VM の最後の停止日時 (last_powered_off_time)", "the last power-off time of the VM (last_powered_off_time)"));
            }
            foreach (SnapshotNode n in b.AllSnapshots)
            {
                string what = n.IsBackupCheckpoint
                    ? Lang.T("バックアップ時の一時チェックポイントの作成日時", "the creation time of the temporary backup checkpoint")
                    : Lang.T("チェックポイント「", "the creation time of the checkpoint \"") + n.Config.Name + Lang.T("」の作成日時", "\"");
                evidence(n.Config.CreationTimeUtc, what);
            }

            if (t.TimeUtc.HasValue)
            {
                t.EffectiveUtc = t.EffectiveFromMetadata ? t.MetadataWriteUtc : t.TimeUtc;
                if (t.EvidenceUtc.HasValue && t.EvidenceUtc.Value > t.EffectiveUtc.Value + EvidenceTolerance)
                {
                    t.Doubts.Add(string.Format(Lang.T(
                        "バックアップ内の記録 ({0}: {1}) が、バックアップ実行日時として用いる日時 ({2}) より 1 時間以上新しく、矛盾しています。このバックアップは少なくとも {1} 以降に取得されたものとして順位付けします。",
                        "A record inside the backup ({0}: {1}) is more than one hour newer than the time used as the backup time ({2}), which is contradictory. This backup is ranked as taken at {1} or later."),
                        t.EvidenceSource, Format(t.EvidenceUtc.Value), Format(t.EffectiveUtc.Value)));
                    t.EffectiveUtc = t.EvidenceUtc;
                    t.EffectiveFromEvidence = true;
                    t.EffectiveFromMetadata = false;
                }
            }
            else if (t.EvidenceUtc.HasValue)
            {
                t.EffectiveUtc = t.EvidenceUtc;
                t.EffectiveFromEvidence = true;
                t.Doubts.Add(string.Format(Lang.T(
                    "バックアップ実行日時を特定できないため、バックアップ内の記録のうち最も新しい日時 ({0}: {1}) を下限として順位付けに用います。",
                    "The backup time cannot be determined, so the newest record inside the backup ({0}: {1}) is used as a lower bound for ranking."),
                    t.EvidenceSource, Format(t.EvidenceUtc.Value)));
            }
            else
            {
                t.Doubts.Add(Lang.T("バックアップ実行日時を特定できません。", "The backup time cannot be determined."));
            }
            return t;
        }

        /// <summary>wbadmin のバックアップのディレクトリ内の BackupSpecs.xml / *_Components.xml の最も古い更新日時 (UTC)。</summary>
        private static DateTime? OldestMetadataWriteTime(string backupDir)
        {
            try
            {
                if (string.IsNullOrEmpty(backupDir) || !Directory.Exists(backupDir)) return null;
                DateTime? oldest = null;
                foreach (string f in Directory.GetFiles(backupDir, "*.xml"))
                {
                    string n = Path.GetFileName(f);
                    if (!string.Equals(n, "BackupSpecs.xml", StringComparison.OrdinalIgnoreCase) && !n.EndsWith("_Components.xml", StringComparison.OrdinalIgnoreCase)) continue;
                    DateTime w = File.GetLastWriteTimeUtc(f);
                    if (w.Year < 1980) continue;
                    if (!oldest.HasValue || w < oldest.Value) oldest = w;
                }
                return oldest;
            }
            catch (Exception ex)
            {
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("ファイルの更新日時を読めません: ", "Cannot read file modification times: ") + backupDir + " (" + ex.Message + ")", null, null);
                return null;
            }
        }
    }

    /// <summary>
    /// v1.06: 同じ VM 名のバックアップの組と、その選定結果。
    /// </summary>
    internal sealed class SameNameGroup
    {
        /// <summary>VM 名 (最初に見つかったものの表記)。</summary>
        public string Name = "";
        /// <summary>候補 (順位付けの日時の新しい順)。</summary>
        public readonly List<VmBackup> Candidates = new List<VmBackup>();
        /// <summary>最新の候補。</summary>
        public VmBackup Newest;
        /// <summary>選んだ候補。</summary>
        public VmBackup Selected;
        /// <summary>最新のものが復元できず、次点以下を選んだ場合 true。</summary>
        public bool FellBack;
        /// <summary>どの候補も復元できない場合 true。</summary>
        public bool NoneRestorable;
        /// <summary>注記。</summary>
        public readonly List<string> Notes = new List<string>();
        /// <summary>重要な警告 (最新ではないものを選んだ等)。</summary>
        public readonly List<string> ImportantWarnings = new List<string>();
    }

    /// <summary>
    /// v1.06: 同じ VM 名のバックアップから復元の対象を 1 個選ぶ。
    /// </summary>
    internal static class BackupSelector
    {
        /// <summary>日時の差がこれより小さい場合は「ほぼ同時刻」と注記する。</summary>
        public static readonly TimeSpan CloseTime = TimeSpan.FromMinutes(2);

        /// <summary>
        /// 候補の順位付け (新しい順)。順位付けの日時 → バックアップ実行日時 → バックアップ内の記録 → 検出ディレクトリ名 (降順) の順に比べる。
        /// </summary>
        public static int CompareNewestFirst(VmBackup x, VmBackup y)
        {
            BackupTimeInfo a = x.Time ?? new BackupTimeInfo(), b = y.Time ?? new BackupTimeInfo();
            int r = CompareDesc(a.EffectiveUtc, b.EffectiveUtc);
            if (r != 0) return r;
            r = CompareDesc(a.TimeUtc, b.TimeUtc);
            if (r != 0) return r;
            r = CompareDesc(a.EvidenceUtc, b.EvidenceUtc);
            if (r != 0) return r;
            return -string.Compare(x.DetectedDirectory, y.DetectedDirectory, StringComparison.Ordinal);
        }

        /// <summary>新しい順 (null は最後)。</summary>
        private static int CompareDesc(DateTime? a, DateTime? b)
        {
            if (a.HasValue && b.HasValue) return -a.Value.CompareTo(b.Value);
            if (a.HasValue) return -1;
            if (b.HasValue) return 1;
            return 0;
        }

        /// <summary>
        /// 同じ VM 名のバックアップを組にし、各組から復元の対象を 1 個選ぶ。
        /// </summary>
        /// <param name="targets">復元の対象の候補 (--include / --exclude で対象外のものは含めない)。この順序を保って結果を返す</param>
        /// <param name="selected">選ばれたもの (targets の順)</param>
        /// <param name="notSelected">選ばれなかったもの (targets の順)</param>
        /// <returns>候補が 2 個以上ある組 (VM 名の順)</returns>
        public static List<SameNameGroup> Select(List<VmBackup> targets, out List<VmBackup> selected, out List<VmBackup> notSelected)
        {
            var byName = new Dictionary<string, SameNameGroup>(StringComparer.OrdinalIgnoreCase);
            var order = new List<SameNameGroup>();
            foreach (VmBackup b in targets)
            {
                if (b.Time == null) b.Time = BackupTimeInfo.Compute(b);
                SameNameGroup g;
                if (!byName.TryGetValue(b.VmName, out g))
                {
                    g = new SameNameGroup { Name = b.VmName };
                    byName[b.VmName] = g;
                    order.Add(g);
                }
                g.Candidates.Add(b);
            }
            var chosen = new HashSet<VmBackup>();
            var groups = new List<SameNameGroup>();
            foreach (SameNameGroup g in order)
            {
                g.Candidates.Sort(CompareNewestFirst);
                g.Newest = g.Candidates[0];
                if (g.Candidates.Count == 1)
                {
                    g.Selected = g.Newest;
                    chosen.Add(g.Selected);
                    continue;
                }
                g.Selected = g.Candidates.Find(c => c.CanRestoreCurrent);
                if (g.Selected == null)
                {
                    g.Selected = g.Newest;
                    g.NoneRestorable = true;
                }
                g.FellBack = g.Selected != g.Newest;
                chosen.Add(g.Selected);
                AddNotes(g);
                groups.Add(g);
            }
            selected = targets.FindAll(b => chosen.Contains(b));
            notSelected = targets.FindAll(b => !chosen.Contains(b));
            return groups;
        }

        private static void AddNotes(SameNameGroup g)
        {
            VmBackup n0 = g.Candidates[0], n1 = g.Candidates[1];
            DateTime? t0 = n0.Time.EffectiveUtc, t1 = n1.Time.EffectiveUtc;
            if (t0.HasValue && t1.HasValue)
            {
                TimeSpan d = t0.Value - t1.Value;
                if (d == TimeSpan.Zero)
                    g.Notes.Add(Lang.T("最新の 2 個のバックアップの日時が同じです。検出したディレクトリの名前の順 (降順) で順位を決めました。内容が同じ時点のものか確認してください。",
                                       "The two newest backups have the same time. They were ranked by the detected directory name (descending). Check whether they are of the same point in time."));
                else if (d < CloseTime)
                    g.Notes.Add(string.Format(Lang.T("最新と次点のバックアップの日時の差は {0} 秒しかありません (ほぼ同時刻)。日時の新しい方を最新としました。",
                                                     "The newest and the second newest backups are only {0} second(s) apart (almost the same time). The newer one is treated as the newest."), (long)d.TotalSeconds));
            }
            int unknown = g.Candidates.FindAll(c => !c.Time.EffectiveUtc.HasValue).Count;
            if (unknown > 0)
                g.Notes.Add(string.Format(Lang.T("バックアップ実行日時が分からないものが {0} 個あります (最も古いものとして扱いました)。", "{0} backup(s) have no known backup time (treated as the oldest)."), unknown));
            foreach (VmBackup c in g.Candidates)
            {
                foreach (string s in c.Time.Doubts) g.Notes.Add(Lang.T("日時の注意 (", "Time caution (") + c.DetectedDirectory + "): " + s);
            }
            var ids = new HashSet<Guid>();
            foreach (VmBackup c in g.Candidates) if (c.Config != null) ids.Add(c.Config.Id);
            if (ids.Count > 1)
                g.Notes.Add(string.Format(Lang.T("VM ID の異なるバックアップが含まれています ({0} 種類)。同じ名前の別の VM の可能性があります (選定は VM 名だけで行います)。",
                                                 "The backups include {0} different VM IDs. They may be different VMs with the same name (selection is by VM name only)."), ids.Count));
            if (g.FellBack)
            {
                var skippedNewer = new List<string>();
                foreach (VmBackup c in g.Candidates)
                {
                    if (c == g.Selected) break;
                    skippedNewer.Add(BackupTimeInfo.Format(c.Time.EffectiveUtc) + " " + c.DetectedDirectory + Lang.T(" (理由: ", " (reason: ") + FirstProblem(c) + ")");
                }
                g.ImportantWarnings.Add(string.Format(Lang.T(
                    "【重要】VM「{0}」: 最新のバックアップが復元できないため、次に新しい復元可能なバックアップ ({1} {2}) を復元の対象にしました。復元されるのは最新ではない時点の状態です。復元できなかった新しいバックアップ: {3}",
                    "[IMPORTANT] VM \"{0}\": the newest backup cannot be restored, so the next newest restorable backup ({1} {2}) was chosen. The restored state is NOT the newest one. Newer backup(s) that cannot be restored: {3}"),
                    g.Name, BackupTimeInfo.Format(g.Selected.Time.EffectiveUtc), g.Selected.DetectedDirectory, string.Join(" / ", skippedNewer.ToArray())));
            }
            if (g.NoneRestorable)
                g.ImportantWarnings.Add(string.Format(Lang.T(
                    "【重要】VM「{0}」: 同じ名前のバックアップ {1} 個のいずれも復元できません。最新のもの ({2}) を対象として扱いますが、復元できません。",
                    "[IMPORTANT] VM \"{0}\": none of the {1} backups with this name can be restored. The newest one ({2}) is kept as the target, but it cannot be restored."),
                    g.Name, g.Candidates.Count, g.Newest.DetectedDirectory));
        }

        /// <summary>復元できない理由 (最初の致命的な問題)。</summary>
        public static string FirstProblem(VmBackup b)
        {
            if (b.Problems.Count > 0) return b.Problems[0] + (b.Problems.Count > 1 ? string.Format(Lang.T(" ほか {0} 件", " and {0} more"), b.Problems.Count - 1) : "");
            if (b.Config == null) return Lang.T("構成を読めません", "the configuration cannot be read");
            return "-";
        }

        /// <summary>
        /// 選定の結果を表示する (画面とログファイル)。
        /// </summary>
        /// <param name="groups">候補が 2 個以上ある組</param>
        /// <param name="restoreSnapshot">チェックポイントも復元するか</param>
        public static void Report(List<SameNameGroup> groups, bool restoreSnapshot)
        {
            if (groups.Count == 0) return;
            Log.Blank();
            Log.Section(Lang.T("同じ VM 名のバックアップの選定 (各 VM 名につき 1 個だけを復元の対象にします)", "Selection among backups with the same VM name (only one per VM name is a restore target)"));
            Log.Info(Lang.T("同じ VM 名のバックアップが複数あるため、バックアップ実行日時が最も新しく、復元できるものを 1 個選びました (src_dir 全体で判定)。",
                            "Several backups have the same VM name, so the newest restorable one was chosen for each name (across all src_dir)."));
            Log.Info(Lang.T("  日時の根拠: wbadmin はバックアップのディレクトリ名 (UTC)、Export-VM はエクスポートされた構成ファイルの最終更新日時。バックアップ内の記録 (VM の状態変化・チェックポイントの作成日時) と矛盾しないことも確かめています。",
                            "  Time sources: the backup directory name (UTC) for wbadmin, and the last write time of the exported configuration file for Export-VM; checked against records inside the backup (VM state changes, checkpoint creation)."));
            foreach (SameNameGroup g in groups)
            {
                Log.Blank();
                Log.Info(string.Format(Lang.T("VM 名「{0}」: {1} 個 (新しい順)", "VM name \"{0}\": {1} backup(s) (newest first)"), g.Name, g.Candidates.Count));
                for (int i = 0; i < g.Candidates.Count; i++)
                {
                    VmBackup c = g.Candidates[i];
                    string mark;
                    if (c == g.Selected) mark = g.NoneRestorable ? Lang.T("[対象 (復元不可)]", "[target (NOT restorable)]") : (g.FellBack ? Lang.T("[対象 (次点以下から選定)]", "[target (chosen from the next newest)]") : Lang.T("[対象]", "[target]"));
                    else if (i < g.Candidates.IndexOf(g.Selected)) mark = Lang.T("[対象外: 復元できない]", "[not target: cannot be restored]");
                    else mark = Lang.T("[対象外: より新しいものを選定]", "[not target: a newer one was chosen]");
                    string verdict = !c.CanRestoreCurrent ? Lang.T("復元不可", "NOT restorable")
                        : (restoreSnapshot && c.UserSnapshotCount > 0 && !c.CanRestoreSnapshots ? Lang.T("現在の状態は復元可能 / チェックポイント再現不可", "current state restorable / checkpoints NOT reproducible") : Lang.T("復元可能", "restorable"));
                    Log.Info(string.Format("  {0,2}. {1} {2}", i + 1, mark, BackupTimeInfo.Format(c.Time.EffectiveUtc)));
                    Log.Info(Lang.T("        形式: ", "        Format: ") + c.KindText + Lang.T(" / 判定: ", " / verdict: ") + verdict + Lang.T(" / チェックポイント ", " / checkpoints ") + c.UserSnapshotCount);
                    Log.Info(Lang.T("        場所: ", "        Location: ") + c.DetectedDirectory);
                    Log.Info(Lang.T("        日時: ", "        Time: ") + c.Time.DisplayText);
                    if (!c.CanRestoreCurrent) Log.Info(Lang.T("        復元できない理由: ", "        Why not restorable: ") + FirstProblem(c));
                }
                if (restoreSnapshot && !g.FellBack && !g.NoneRestorable && g.Selected.UserSnapshotCount > 0 && !g.Selected.CanRestoreSnapshots &&
                    g.Candidates.Exists(c => c != g.Selected && c.CanRestoreSnapshots && c.UserSnapshotCount > 0))
                    g.Notes.Add(Lang.T("選んだ最新のバックアップではチェックポイントを再現できません (現在の状態のみ復元します)。より古いバックアップではチェックポイントを再現できますが、最新の状態を優先しました。",
                                       "Checkpoints cannot be reproduced from the chosen newest backup (only the current state is restored). An older backup could reproduce them, but the newest state takes priority."));
                foreach (string n in g.Notes) Log.Info(Lang.T("  ※ ", "  * ") + n);
                foreach (string w in g.ImportantWarnings) Log.Warn(w);
            }
        }

        /// <summary>重要な警告の一覧 (全組)。</summary>
        public static List<string> ImportantWarnings(List<SameNameGroup> groups)
        {
            var list = new List<string>();
            foreach (SameNameGroup g in groups) list.AddRange(g.ImportantWarnings);
            return list;
        }
    }
}
