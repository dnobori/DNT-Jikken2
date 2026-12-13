// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Common/ScanIssues.cs
// 目的: v1.06: 事前検査 (走査・解析) の途中で検出した「本来あってはならない問題」(入出力エラーと論理エラー) を、
//       致命的かどうかに関係なくすべて集め、事前検査の終了後と全体の終了後に、まとめて詳しく表示する。
// 仕様・方針:
//   - 入出力エラー (IO): ディレクトリの列挙の失敗、ファイルの読み出しの失敗など、ファイルシステム (ネットワークを含む) の異常。
//   - 論理エラー: 存在すべき場所にファイルが無い、存在すべき XML の項目が無い、識別子が一致しない、形式が壊れているなど。
//   - 走査中のどの候補 (ディレクトリ) を調べていたかを「場所」として記録する (Context)。
//   - 同じ内容は 1 件にまとめ、回数を数える (同じディレクトリを何度も読む処理があるため)。
//   - 復元準備 (dst_dir への書き出し) の段階で見つかったものは、別の一覧として記録する (事前検査の一覧には混ぜない)。
//   - 表示は Log を通すため、画面とログファイルの両方に出る。見出しの 1 行を警告として出し、各項目は情報として続ける。
// 注意: 複数スレッドから呼ばれても安全なよう lock する。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-13 17:11 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;

namespace DnHyperVRestoreTool
{
    /// <summary>問題の種類。</summary>
    internal enum ScanIssueKind
    {
        /// <summary>入出力エラー (ファイルシステム・ネットワーク等の異常)。</summary>
        Io,
        /// <summary>論理エラー (あるべきファイル・項目が無い、内容が矛盾している、形式が壊れている等)。</summary>
        Logical,
    }

    /// <summary>検出した問題 1 件。</summary>
    internal sealed class ScanIssue
    {
        /// <summary>種類。</summary>
        public ScanIssueKind Kind;
        /// <summary>内容 (対象のパスを含む)。</summary>
        public string Message = "";
        /// <summary>検出したときに調べていた場所 (候補のディレクトリ等。不明なら空)。</summary>
        public string Context = "";
        /// <summary>影響 (例: この VM は復元できません)。空なら表示しない。</summary>
        public string Impact = "";
        /// <summary>同じ内容を検出した回数。</summary>
        public int Count = 1;
        /// <summary>復元準備の段階で検出したものなら true。</summary>
        public bool InRestorePhase;
    }

    /// <summary>
    /// 事前検査で検出した問題の一覧 (プログラム全体で 1 つ)。
    /// </summary>
    internal static class ScanIssues
    {
        private static readonly object SyncRoot = new object();
        private static readonly List<ScanIssue> issues = new List<ScanIssue>();
        private static string context = "";
        private static bool restorePhase;

        /// <summary>いま調べている場所 (走査中の候補のディレクトリ等)。null は空文字列として扱う。</summary>
        public static string Context
        {
            get { lock (SyncRoot) { return context; } }
            set { lock (SyncRoot) { context = value ?? ""; } }
        }

        /// <summary>復元準備の段階に入ったことを記録する (以後の問題は事前検査の一覧に入れない)。</summary>
        public static void EnterRestorePhase()
        {
            lock (SyncRoot) { restorePhase = true; context = ""; }
        }

        /// <summary>入出力エラーを記録する。</summary>
        public static void Io(string message) { Add(ScanIssueKind.Io, message, null, null); }

        /// <summary>論理エラーを記録する。</summary>
        public static void Logical(string message) { Add(ScanIssueKind.Logical, message, null, null); }

        /// <summary>
        /// 問題を記録する。
        /// </summary>
        /// <param name="kind">種類</param>
        /// <param name="message">内容</param>
        /// <param name="where">場所 (null なら現在の Context)</param>
        /// <param name="impact">影響 (null 可)</param>
        public static void Add(ScanIssueKind kind, string message, string where, string impact)
        {
            if (string.IsNullOrEmpty(message)) return;
            lock (SyncRoot)
            {
                string ctx = where ?? context;
                foreach (ScanIssue x in issues)
                {
                    if (x.Kind == kind && x.InRestorePhase == restorePhase && x.Message == message && x.Context == ctx && x.Impact == (impact ?? ""))
                    {
                        x.Count++;
                        return;
                    }
                }
                issues.Add(new ScanIssue { Kind = kind, Message = message, Context = ctx, Impact = impact ?? "", InRestorePhase = restorePhase });
            }
        }

        /// <summary>例外の種類から、入出力エラーか論理エラー (形式の破損等) かを判定する。</summary>
        public static ScanIssueKind KindOf(Exception ex)
        {
            if (ex is System.IO.EndOfStreamException) return ScanIssueKind.Logical;
            if (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) return ScanIssueKind.Io;
            return ScanIssueKind.Logical;
        }

        /// <summary>事前検査 (または復元準備) の段階で検出した問題の一覧のコピー。</summary>
        public static List<ScanIssue> List(bool restore)
        {
            lock (SyncRoot)
            {
                return issues.FindAll(x => x.InRestorePhase == restore);
            }
        }

        /// <summary>種類の表示名。</summary>
        public static string KindText(ScanIssueKind k)
        {
            return k == ScanIssueKind.Io ? Lang.T("IO エラー", "I/O error") : Lang.T("論理エラー", "logical error");
        }

        /// <summary>
        /// 問題の一覧を表示する (画面とログファイル)。
        /// </summary>
        /// <param name="restore">false: 事前検査の一覧 / true: 復元準備の段階の一覧</param>
        /// <param name="again">全体の終了後の再掲なら true (見出しに「再掲」と付ける)</param>
        public static void Report(bool restore, bool again)
        {
            List<ScanIssue> list = List(restore);
            int io = list.FindAll(x => x.Kind == ScanIssueKind.Io).Count;
            string title = restore
                ? Lang.T("復元準備の途中で検出した入出力・論理の問題", "I/O and logical problems detected during the restore preparation")
                : Lang.T("事前検査 (走査・解析) で検出した問題", "Problems detected by the pre-check (scan and analysis)");
            Log.Blank();
            Log.Section(title + " (" + (again ? Lang.T("再掲: ", "repeated: ") : "") + list.Count + Lang.T(" 件)", ")"));
            if (list.Count == 0)
            {
                Log.Info(restore ? Lang.T("問題は検出されませんでした。", "No problem was detected.")
                                 : Lang.T("事前検査で、入出力エラー・論理エラーは検出されませんでした。", "The pre-check detected no I/O error and no logical error."));
                return;
            }
            Log.Warn(string.Format(restore
                ? Lang.T("復元準備の途中で、本来あってはならない問題を {0} 件 (IO エラー {1} 件、論理エラー {2} 件) 検出しました。詳細は次のとおりです。",
                         "{0} problem(s) that should not occur were detected during the restore preparation ({1} I/O error(s), {2} logical error(s)). Details:")
                : Lang.T("事前検査で、本来あってはならない問題を {0} 件 (IO エラー {1} 件、論理エラー {2} 件) 検出しました。致命的でないものも含めて、すべて示します。",
                         "The pre-check detected {0} problem(s) that should not occur ({1} I/O error(s), {2} logical error(s)). All of them are listed, including non-fatal ones."),
                list.Count, io, list.Count - io));
            for (int i = 0; i < list.Count; i++)
            {
                ScanIssue x = list[i];
                Log.Info(string.Format("  {0,3}. [{1}] {2}{3}", i + 1, KindText(x.Kind), x.Message,
                    x.Count > 1 ? string.Format(Lang.T(" ({0} 回)", " ({0} times)"), x.Count) : ""));
                if (x.Impact.Length > 0) Log.Info(Lang.T("         影響: ", "         Impact: ") + x.Impact);
                // 内容に同じパスが含まれている場合は、場所の行を省く
                string ctx = x.Context.TrimEnd('\\', '/');
                if (ctx.Length > 0 && x.Message.IndexOf(ctx, StringComparison.Ordinal) < 0)
                    Log.Info(Lang.T("         検出時に調べていた場所: ", "         Location being examined: ") + x.Context);
            }
        }
    }
}
