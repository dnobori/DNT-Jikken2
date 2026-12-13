// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Common/ProgressReporter.cs
// 目的: 長時間処理 (ディスクのコピー・マージ・検証) の進捗を約 3 秒ごとに表示する。
// 仕様・方針:
//   - 現在処理中のファイル名、処理内容、複雑さ (差分チェーン段数など) を表示する。
//   - ファイル単位・VM 単位・全体それぞれについて、処理済み MB / 全体 MB、%、経過時間、残り時間の目安を表示する。
//   - 全体は「VM i 個目 / 全 N 個」「ディスク j 個目 / 全 M 個」も表示する。
//   - v1.01: ログファイル (および RestoreCommand テキストの経過ログ) には、各ファイルの開始時 (0%) と完了時 (100%) の
//     進捗だけを記録し、完了時には実際の所要時間と平均速度も記録する。数秒ごとの進捗は画面にのみ表示する。
// 注意: 残り時間は単純な平均速度からの推定値。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:38 JST (初版) / 2026-12-12 20:39 JST (最終更新)

using System;
using System.Diagnostics;
using System.Globalization;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 進捗表示 (アプリ全体で 1 つ)。
    /// </summary>
    internal sealed class ProgressReporter
    {
        /// <summary>表示間隔 (ミリ秒)。</summary>
        private const long IntervalMs = 3000;

        /// <summary>唯一のインスタンス。</summary>
        public static readonly ProgressReporter Current = new ProgressReporter();

        private readonly Stopwatch overallWatch = new Stopwatch();
        private readonly Stopwatch vmWatch = new Stopwatch();
        private readonly Stopwatch fileWatch = new Stopwatch();
        private long lastPrintMs = -IntervalMs;

        private long overallTotal, overallDone;
        private int vmIndex, vmCount;
        private string vmName = "";
        private long vmTotal, vmDone;
        private int diskIndex, diskCount;
        private string fileLabel = "", operation = "", complexity = "";
        private long fileTotal, fileDone;

        /// <summary>全体の処理を開始する。</summary>
        /// <param name="totalBytes">全 VM の処理予定バイト数</param>
        public void StartOverall(long totalBytes)
        {
            overallTotal = Math.Max(0, totalBytes);
            overallDone = 0;
            overallWatch.Restart2();
        }

        /// <summary>全体の予定バイト数を補正する (見積りより増減した場合)。</summary>
        public void AdjustOverallTotal(long delta)
        {
            overallTotal = Math.Max(overallDone, overallTotal + delta);
        }

        /// <summary>VM 単位の処理を開始する。</summary>
        public void StartVm(int index, int count, string name, long totalBytes)
        {
            vmIndex = index; vmCount = count; vmName = name ?? "";
            vmTotal = Math.Max(0, totalBytes); vmDone = 0;
            vmWatch.Restart2();
        }

        /// <summary>ファイル (ディスク) 単位の処理を開始する。</summary>
        /// <param name="index">ディスク番号 (1 起点)</param>
        /// <param name="count">VM 内のディスク (ファイル) 総数</param>
        /// <param name="label">ファイル名</param>
        /// <param name="op">処理内容</param>
        /// <param name="complexityText">複雑さの説明</param>
        /// <param name="totalBytes">処理予定バイト数</param>
        public void StartFile(int index, int count, string label, string op, string complexityText, long totalBytes)
        {
            diskIndex = index; diskCount = count;
            fileLabel = label ?? ""; operation = op ?? ""; complexity = complexityText ?? "";
            fileTotal = Math.Max(0, totalBytes); fileDone = 0;
            fileWatch.Restart2();
            lastPrintMs = overallWatch.ElapsedMilliseconds;
            // 開始時 (0%) の進捗は画面とログの両方に出す
            Log.Info(Lang.T("[開始] ", "[START] ") + DescribeHead() + "\n" + DescribeLines());
        }

        /// <summary>処理済みバイト数を加算し、必要なら表示する。</summary>
        public void Add(long bytes)
        {
            fileDone += bytes; vmDone += bytes; overallDone += bytes;
            if (fileDone > fileTotal) fileTotal = fileDone;
            if (vmDone > vmTotal) vmTotal = vmDone;
            if (overallDone > overallTotal) overallTotal = overallDone;
            MaybePrint(false);
        }

        /// <summary>
        /// 前回表示から 3 秒以上経過していれば進捗を表示する。
        /// </summary>
        /// <param name="force">経過時間に関係なく表示する</param>
        public void MaybePrint(bool force)
        {
            long now = overallWatch.ElapsedMilliseconds;
            if (!force && now - lastPrintMs < IntervalMs) return;
            lastPrintMs = now;
            // 数秒ごとの進捗は画面のみ (ログファイル・RestoreCommand テキストの経過ログには、開始時と完了時だけを記録する)
            Log.ScreenOnly(Lang.T("[進捗] ", "[PROGRESS] ") + DescribeHead() + "\n" + DescribeLines());
        }

        /// <summary>進捗の 2 行 (ファイル単位 / VM 単位と全体)。</summary>
        private string DescribeLines()
        {
            string line2 = "    " + Lang.T("ファイル: ", "File: ") + Describe(fileDone, fileTotal, fileWatch);
            string line3 = "    " + Lang.T("VM: ", "VM: ") + Describe(vmDone, vmTotal, vmWatch) +
                           "  /  " + Lang.T("全体: ", "Overall: ") + Describe(overallDone, overallTotal, overallWatch);
            return line2 + "\n" + line3;
        }

        /// <summary>
        /// ファイル単位の処理を完了扱いにする。見積りより実際の処理量が少なかった場合は、
        /// その差をファイル・VM・全体の予定量から差し引く (全体の % と残り時間の見積りを正しく保つため)。
        /// </summary>
        public void CompleteFile()
        {
            long rest = fileTotal - fileDone;
            if (rest <= 0) return;
            fileTotal = fileDone;
            vmTotal = Math.Max(vmDone, vmTotal - rest);
            overallTotal = Math.Max(overallDone, overallTotal - rest);
        }

        /// <summary>
        /// ファイル単位の処理完了 (100%) を、実際にかかった所要時間とともに画面とログの両方に出す。
        /// </summary>
        public void EndFile()
        {
            TimeSpan t = fileWatch.Elapsed;
            double pct = fileTotal > 0 ? fileDone * 100.0 / fileTotal : 100.0;
            string line2 = "    " + Lang.T("ファイル: ", "File: ") + FormatMb(fileDone) + " / " + FormatMb(fileTotal) + " MB (" + pct.ToString("0.0", CultureInfo.InvariantCulture) + "%)" +
                           Lang.T("  所要時間 ", "  time taken ") + FormatDuration(t);
            if (t.TotalSeconds >= 0.001 && fileDone > 0)
                line2 += Lang.T("  (平均 ", "  (average ") + (fileDone / 1048576.0 / t.TotalSeconds).ToString("#,0.0", CultureInfo.InvariantCulture) + Lang.T(" MB/秒)", " MB/s)");
            string line3 = "    " + Lang.T("VM: ", "VM: ") + Describe(vmDone, vmTotal, vmWatch) +
                           "  /  " + Lang.T("全体: ", "Overall: ") + Describe(overallDone, overallTotal, overallWatch);
            Log.Info(Lang.T("[完了] ", "[DONE] ") + DescribeHead() + "\n" + line2 + "\n" + line3);
        }

        /// <summary>全体の処理を開始してからの経過時間。</summary>
        public TimeSpan OverallElapsed { get { return overallWatch.Elapsed; } }

        private string DescribeHead()
        {
            string vm = Lang.T("VM ", "VM ") + vmIndex + "/" + vmCount + " '" + vmName + "'";
            string disk = Lang.T("ファイル ", "file ") + diskIndex + "/" + diskCount;
            string c = string.IsNullOrEmpty(complexity) ? "" : " (" + complexity + ")";
            return vm + " " + disk + ": " + operation + c + " : " + fileLabel;
        }

        private static string Describe(long done, long total, Stopwatch watch)
        {
            double pct = total > 0 ? done * 100.0 / total : 100.0;
            string s = FormatMb(done) + " / " + FormatMb(total) + " MB (" + pct.ToString("0.0", CultureInfo.InvariantCulture) + "%)";
            TimeSpan elapsed = watch.Elapsed;
            s += Lang.T("  経過 ", "  elapsed ") + FormatTime(elapsed);
            if (done > 0 && total > done)
            {
                double sec = elapsed.TotalSeconds * (total - done) / done;
                s += Lang.T("  残り約 ", "  remaining ~") + FormatTime(TimeSpan.FromSeconds(Math.Min(sec, 360000 * 24.0)));
            }
            return s;
        }

        /// <summary>バイト数を MB 表記にする。</summary>
        public static string FormatMb(long bytes)
        {
            return (bytes / 1048576.0).ToString("#,0.0", CultureInfo.InvariantCulture);
        }

        /// <summary>バイト数を読みやすい単位 (GB / MB / KB) で表す。</summary>
        public static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return (bytes / 1073741824.0).ToString("#,0.00", CultureInfo.InvariantCulture) + " GB";
            if (bytes >= 1024L * 1024) return (bytes / 1048576.0).ToString("#,0.0", CultureInfo.InvariantCulture) + " MB";
            return (bytes / 1024.0).ToString("#,0.0", CultureInfo.InvariantCulture) + " KB";
        }

        /// <summary>時間を hh:mm:ss 表記にする。</summary>
        public static string FormatTime(TimeSpan t)
        {
            long total = (long)t.TotalSeconds;
            return (total / 3600).ToString("00") + ":" + (total / 60 % 60).ToString("00") + ":" + (total % 60).ToString("00");
        }

        /// <summary>所要時間を "hh:mm:ss (12.3 秒)" の形にする (1 秒未満の処理でも実時間が分かるように秒も添える)。</summary>
        public static string FormatDuration(TimeSpan t)
        {
            return FormatTime(t) + " (" + t.TotalSeconds.ToString("#,0.0", CultureInfo.InvariantCulture) + Lang.T(" 秒)", " s)");
        }
    }

    /// <summary>
    /// .NET Framework 4.5 には Stopwatch.Restart があるが、念のため拡張メソッドで統一する。
    /// </summary>
    internal static class StopwatchExtensions
    {
        /// <summary>計測をリセットして開始する。</summary>
        public static void Restart2(this Stopwatch sw)
        {
            sw.Reset();
            sw.Start();
        }
    }
}
