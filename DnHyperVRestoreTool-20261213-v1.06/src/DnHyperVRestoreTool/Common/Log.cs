// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Common/Log.cs
// 目的: 画面表示とログファイル出力 (リアルタイム書き出し) および VM ごとの経過ログ収集を行う。
// 仕様・方針:
//   - ログファイル名: DnHyperVRestoreTool-Log-YYYYMMDD-HHMMSS.MMM.log (追記モード)。
//   - v1.06: ログの保存先は次の順に試し、最初にログを書き込めた場所とする (OpenAuto)。どこにしたかと、その理由を画面とログに示す。
//       (ア) EXE_LOG_DIR = 本ツールの実行可能ファイルがあるディレクトリの「DnHyperVRestoreTool-Logs」(無ければ作成する)
//       (イ) 実行開始時のカレントディレクトリ (当初の仕様の保存先)
//       (ウ) ユーザのホームディレクトリの「DnHyperVRestoreTool-Logs」(無ければ作成する)
//     「書き込めた」は、実際にログファイルを作成して最初の行 (保存先とその理由) を書き込み、ディスクへの書き出しまで成功したことで判定する。
//     失敗した場合、作成した空のファイルは削除して次の候補へ進む。いずれにも書き込めなければ画面にのみ出力する。
//     候補が src_dir (復元元) の中にある場合は、復元元を変更しないため書き込まず、次の候補へ進む。
//   - 各行の形式: "2026/12/11 13:45:56.123: テキスト" 。区切りは "###### ====..." 。
//   - 1 行ごとに Flush し、異常終了してもそこまでの内容が残るようにする。
//   - VM ごとの RestoreCommand テキストの「経過のログ」節に同じ内容を入れるため、キャプチャ機能を持つ。
//   - 警告・エラーは件数を数え、VM ごと・全体の最後に一覧表示できるよう記録する。
//   - v1.01: 数秒ごとの進捗表示は画面のみ (ScreenOnly) とし、ログファイル・キャプチャには書かない。
// 注意: 複数スレッドから呼ばれても安全なよう lock する。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:37 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// ログの重要度。
    /// </summary>
    internal enum LogLevel
    {
        /// <summary>通常の情報。</summary>
        Info,
        /// <summary>警告 (処理は継続)。</summary>
        Warning,
        /// <summary>エラー (当該 VM の処理は中断)。</summary>
        Error,
    }

    /// <summary>
    /// VM 単位で収集するログ (RestoreCommand テキストの経過ログ用)。
    /// </summary>
    internal sealed class LogCapture
    {
        /// <summary>タイムスタンプ付きの行。</summary>
        public readonly List<string> Lines = new List<string>();

        /// <summary>警告メッセージ一覧。</summary>
        public readonly List<string> Warnings = new List<string>();

        /// <summary>エラーメッセージ一覧。</summary>
        public readonly List<string> Errors = new List<string>();
    }

    /// <summary>
    /// 画面とログファイルへの出力。
    /// </summary>
    internal static class Log
    {
        /// <summary>セクション区切り行。</summary>
        public const string SectionLine = "###### =========================================";

        private static readonly object SyncRoot = new object();
        private static StreamWriter writer;
        private static LogCapture capture;
        private static readonly List<string> allWarnings = new List<string>();
        private static readonly List<string> allErrors = new List<string>();

        /// <summary>ログファイルのフルパス (作成できなかった場合は null)。</summary>
        public static string LogFilePath { get; private set; }

        /// <summary>v1.06: ログを置くディレクトリの名前 (実行可能ファイルのディレクトリ内・ホームディレクトリ内に作る)。</summary>
        public const string LogDirName = "DnHyperVRestoreTool-Logs";

        /// <summary>
        /// v1.06: ログの保存先を、(ア) 実行可能ファイルのディレクトリの DnHyperVRestoreTool-Logs → (イ) 実行開始時のカレントディレクトリ →
        /// (ウ) ホームディレクトリの DnHyperVRestoreTool-Logs の順に試して開く。保存先とその理由を画面とログファイルに出力する。
        /// </summary>
        /// <param name="startDir">実行開始時のカレントディレクトリ</param>
        /// <param name="sourceOf">ディレクトリが src_dir (復元元) の中ならその src_dir を返す関数 (null 可)</param>
        public static void OpenAuto(string startDir, Func<string, string> sourceOf)
        {
            string name = AppInfo.Name + "-Log-" + DateTime.Now.ToString("yyyyMMdd-HHmmss.fff", CultureInfo.InvariantCulture) + ".log";
            var failures = new List<string>();
            string exeDir = null;
            try { exeDir = AppDomain.CurrentDomain.BaseDirectory; } catch (Exception) { }
            string exeLogDir = null;
            if (!string.IsNullOrEmpty(exeDir))
            {
                try { exeLogDir = Path.Combine(Path.GetFullPath(exeDir), LogDirName); }
                catch (Exception ex) { failures.Add("(ア) EXE_LOG_DIR: " + ex.Message); }
            }
            else failures.Add(Lang.T("(ア) EXE_LOG_DIR: 実行可能ファイルのディレクトリを特定できません", "(a) EXE_LOG_DIR: the directory of the executable cannot be determined"));

            // (ア) EXE_LOG_DIR
            if (exeLogDir != null)
            {
                bool created;
                string err = TryOpenIn(exeLogDir, true, name, sourceOf, out created);
                if (err == null)
                {
                    Announce(string.Format(Lang.T(
                        "パターン (i): 本ツールの実行可能ファイルがあるディレクトリの {0} {1}に、ログを書き込めたためです。",
                        "pattern (i): the log could be written to {0} in the directory of this tool's executable{1}."),
                        LogDirName, created ? Lang.T("(今回作成しました) ", " (created now)") : ""), failures);
                    return;
                }
                failures.Add(Lang.T("(ア) EXE_LOG_DIR ", "(a) EXE_LOG_DIR ") + exeLogDir + ": " + err);
            }
            // (イ) 実行開始時のカレントディレクトリ
            if (!string.IsNullOrEmpty(startDir))
            {
                bool created;
                string err = TryOpenIn(startDir, false, name, sourceOf, out created);
                if (err == null)
                {
                    Announce(Lang.T("パターン (ii): 実行可能ファイルのディレクトリの " + LogDirName + " (EXE_LOG_DIR) を作成できない、または書き込めないため、当初の仕様どおり実行開始時のカレントディレクトリに保存します。",
                                    "pattern (ii): " + LogDirName + " in the directory of the executable (EXE_LOG_DIR) cannot be created or written, so the log is saved in the current directory at startup, as originally specified."), failures);
                    return;
                }
                failures.Add(Lang.T("(イ) 実行開始時のカレントディレクトリ ", "(b) current directory at startup ") + startDir + ": " + err);
            }
            // (ウ) ホームディレクトリの DnHyperVRestoreTool-Logs
            string home = null;
            try { home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } catch (Exception) { }
            if (string.IsNullOrEmpty(home))
            {
                try { home = Environment.GetEnvironmentVariable(WindowsVersion.IsWindows ? "USERPROFILE" : "HOME"); } catch (Exception) { }
            }
            if (!string.IsNullOrEmpty(home))
            {
                string homeLogDir = Path.Combine(home, LogDirName);
                bool created;
                string err = TryOpenIn(homeLogDir, true, name, sourceOf, out created);
                if (err == null)
                {
                    Announce(string.Format(Lang.T(
                        "EXE_LOG_DIR にも実行開始時のカレントディレクトリにも書き込めないため、ユーザのホームディレクトリの {0} {1}に保存します。",
                        "neither EXE_LOG_DIR nor the current directory at startup can be written, so the log is saved in {0} in the user's home directory{1}."),
                        LogDirName, created ? Lang.T("(今回作成しました) ", " (created now)") : ""), failures);
                    return;
                }
                failures.Add(Lang.T("(ウ) ホームディレクトリの ", "(c) ") + homeLogDir + Lang.T(": ", " in the home directory: ") + err);
            }
            else failures.Add(Lang.T("(ウ) ホームディレクトリを特定できません", "(c) the home directory cannot be determined"));

            writer = null;
            LogFilePath = null;
            Console.WriteLine(Lang.T("ログファイルを作成できませんでした。画面にのみ出力します。書き込めなかった場所:", "Failed to create the log file. Output goes to the screen only. Places that could not be written:"));
            foreach (string f in failures) Console.WriteLine("  " + f);
            Console.WriteLine();
        }

        /// <summary>保存先と理由を、ログファイルの先頭と画面に出力する。</summary>
        private static void Announce(string reason, List<string> failures)
        {
            Info(Lang.T("ログの保存先: ", "Log location: ") + Path.GetDirectoryName(LogFilePath) + Path.DirectorySeparatorChar);
            Info(Lang.T("  理由: ", "  Reason: ") + reason);
            if (failures.Count > 0)
            {
                Info(Lang.T("  書き込めなかった場所:", "  Places that could not be written:"));
                foreach (string f in failures) Info("    " + f);
            }
            Info("");
        }

        /// <summary>
        /// ディレクトリにログファイルを作成し、最初の行を書き込んで、書き込めるかを確かめる。成功すればそのまま開いたままにする。
        /// </summary>
        /// <returns>成功なら null、失敗なら理由</returns>
        private static string TryOpenIn(string dir, bool createDir, string fileName, Func<string, string> sourceOf, out bool createdDir)
        {
            createdDir = false;
            string full;
            try { full = Path.GetFullPath(dir); }
            catch (Exception ex) { return ex.Message; }
            if (sourceOf != null)
            {
                string src = sourceOf(full);
                if (src != null) return Lang.T("src_dir (復元元) ", "it is inside src_dir (source) ") + src + Lang.T(" の中のため、復元元を変更しないよう書き込みません", ", so nothing is written there to keep the source unchanged");
            }
            if (!Directory.Exists(full))
            {
                if (!createDir) return Lang.T("ディレクトリが存在しません", "the directory does not exist");
                try
                {
                    Directory.CreateDirectory(full);
                    createdDir = true;
                }
                catch (Exception ex)
                {
                    return Lang.T("ディレクトリを作成できません (", "cannot create the directory (") + ex.Message + ")";
                }
            }
            string path = Path.Combine(full, fileName);
            bool exists = File.Exists(path);
            FileStream fs = null;
            StreamWriter w = null;
            try
            {
                fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                // 新規作成時のみ BOM を付ける (Windows のメモ帳等で文字化けしないように)
                w = new StreamWriter(fs, new UTF8Encoding(!exists));
                w.NewLine = "\r\n";
                // 最初の行を書き込んで、ディスクまで書き出せることを確かめる
                w.WriteLine(DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": " + AppInfo.Name + " " + AppInfo.Version + Lang.T(" のログ", " log"));
                w.Flush();
                fs.Flush(true);
                w.AutoFlush = true;
                lock (SyncRoot)
                {
                    writer = w;
                    LogFilePath = Path.GetFullPath(path);
                }
                return null;
            }
            catch (Exception ex)
            {
                try { if (w != null) w.Dispose(); else if (fs != null) fs.Dispose(); } catch (Exception) { }
                // 今回作成した (空または書きかけの) ファイルは削除する
                if (!exists)
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
                }
                if (createdDir)
                {
                    try { Directory.Delete(full, false); } catch (Exception) { }
                    createdDir = false;
                }
                return Lang.T("ログファイルを書き込めません (", "cannot write the log file (") + ex.Message + ")";
            }
        }

        /// <summary>全体の警告一覧。</summary>
        public static IList<string> AllWarnings { get { return allWarnings; } }

        /// <summary>全体のエラー一覧。</summary>
        public static IList<string> AllErrors { get { return allErrors; } }

        /// <summary>
        /// ログファイルを開く。失敗しても処理は継続する (画面のみ出力)。
        /// </summary>
        /// <param name="directory">ログを置くディレクトリ (起動時のカレントディレクトリ)</param>
        public static void Open(string directory)
        {
            DateTime now = DateTime.Now;
            string name = AppInfo.Name + "-Log-" + now.ToString("yyyyMMdd-HHmmss.fff", CultureInfo.InvariantCulture) + ".log";
            string path = Path.Combine(directory, name);
            try
            {
                bool exists = File.Exists(path);
                var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                // 新規作成時のみ BOM を付ける (Windows のメモ帳等で文字化けしないように)
                writer = new StreamWriter(fs, new UTF8Encoding(!exists));
                writer.NewLine = "\r\n";
                writer.AutoFlush = true;
                LogFilePath = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                writer = null;
                LogFilePath = null;
                Console.WriteLine(Lang.T("ログファイルを作成できませんでした: ", "Failed to create the log file: ") + path + " (" + ex.Message + ")");
            }
        }

        /// <summary>ログファイルを閉じる。</summary>
        public static void Close()
        {
            lock (SyncRoot)
            {
                if (writer != null)
                {
                    try { writer.Flush(); writer.Dispose(); } catch (Exception) { }
                    writer = null;
                }
            }
        }

        /// <summary>VM 単位のログ収集を開始する。</summary>
        public static LogCapture BeginCapture()
        {
            lock (SyncRoot)
            {
                capture = new LogCapture();
                return capture;
            }
        }

        /// <summary>VM 単位のログ収集を終了する。</summary>
        public static void EndCapture()
        {
            lock (SyncRoot) { capture = null; }
        }

        /// <summary>情報メッセージを出力する。</summary>
        public static void Info(string message) { Write(LogLevel.Info, message, true); }

        /// <summary>画面には出さずログファイルとキャプチャにのみ書く (詳細情報用)。</summary>
        public static void Detail(string message) { Write(LogLevel.Info, message, false); }

        /// <summary>
        /// 画面にのみ出力し、ログファイルとキャプチャには書かない (数秒ごとの進捗表示用。ログが長くなりすぎないように)。
        /// </summary>
        public static void ScreenOnly(string message)
        {
            string[] lines = (message ?? "").Replace("\r\n", "\n").Split('\n');
            lock (SyncRoot)
            {
                foreach (string line in lines)
                {
                    try { Console.WriteLine(line); } catch (Exception) { }
                }
            }
        }

        /// <summary>警告メッセージを出力し、警告一覧に記録する。</summary>
        public static void Warn(string message) { Write(LogLevel.Warning, message, true); }

        /// <summary>エラーメッセージを出力し、エラー一覧に記録する。</summary>
        public static void Error(string message) { Write(LogLevel.Error, message, true); }

        /// <summary>セクション見出しを出力する。</summary>
        public static void Section(string title)
        {
            Info(SectionLine);
            Info("###### " + title);
            Info(SectionLine);
        }

        /// <summary>空行を出力する。</summary>
        public static void Blank() { Write(LogLevel.Info, "", true); }

        /// <summary>
        /// 1 行 (改行を含む場合は複数行) を出力する。
        /// </summary>
        /// <param name="level">重要度</param>
        /// <param name="message">メッセージ</param>
        /// <param name="toConsole">画面にも出すか</param>
        public static void Write(LogLevel level, string message, bool toConsole)
        {
            if (message == null) message = "";
            string prefix = "";
            if (level == LogLevel.Warning) prefix = Lang.T("[警告] ", "[WARNING] ");
            else if (level == LogLevel.Error) prefix = Lang.T("[エラー] ", "[ERROR] ");
            string[] lines = message.Replace("\r\n", "\n").Split('\n');
            lock (SyncRoot)
            {
                if (level == LogLevel.Warning)
                {
                    allWarnings.Add(message);
                    if (capture != null) capture.Warnings.Add(message);
                }
                else if (level == LogLevel.Error)
                {
                    allErrors.Add(message);
                    if (capture != null) capture.Errors.Add(message);
                }
                string stamp = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + ": ";
                for (int i = 0; i < lines.Length; i++)
                {
                    string text = (i == 0 ? prefix : "") + lines[i];
                    if (toConsole)
                    {
                        try { Console.WriteLine(text); } catch (Exception) { }
                    }
                    string fileLine = stamp + text;
                    if (writer != null)
                    {
                        try { writer.WriteLine(fileLine); }
                        catch (Exception) { }
                    }
                    if (capture != null) capture.Lines.Add(fileLine);
                }
            }
        }
    }
}
