// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Common/NameRules.cs
// 目的: v1.02 で追加したオプション --nwreplace (仮想スイッチ名の置換規則) と --include / --exclude (復元対象の VM の絞り込み) の
//       値の解釈と、ワイルドカードによる名前の照合を行う。
// 仕様:
//   - 値は「,」「;」または空白で区切って複数の項目を並べる。
//   - 項目の一部または全体を '...' または "..." で囲むと、その中の空白・「,」「;」「=」は区切りではなく名前の一部になる。
//     囲みの中で同じ引用符を 2 つ重ねると、その引用符 1 文字を表す (例: 'Bob''s VM')。
//   - --nwreplace の項目は「旧スイッチ名=新スイッチ名」。「=」の前後の空白は無視する。
//     項目全体が 1 組の引用符で囲まれていて中に「=」がある場合 (例: 'VSW1=NEKO1 VSW2=NEKO2') は、中身を規則の並びとして読む。
//     新スイッチ名にワイルドカード (* ?) は使えない。同じ旧スイッチ名に異なる新スイッチ名を指定することはできない。
//     規則は指定の順に調べ、最初に一致した規則で置き換える。どの規則にも一致しない名前はそのまま。
//   - ワイルドカードは * (0 文字以上の任意の文字列) と ? (任意の 1 文字) だけ (正規表現ではない)。大文字小文字は区別しない。
//     照合は名前全体に対して行う (部分一致ではない)。
//   - 書式の誤りは、呼び出し側が起動時の致命的エラーとして扱う (詳細を表示して処理を中断する)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 23:16 JST (初版) / 2026-12-12 23:25 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// ワイルドカード (* と ?) による名前の照合 (大文字小文字を区別しない)。
    /// </summary>
    internal static class Wildcard
    {
        /// <summary>文字列にワイルドカード文字 (* または ?) が含まれるか。</summary>
        public static bool HasWildcard(string s)
        {
            return s != null && (s.IndexOf('*') >= 0 || s.IndexOf('?') >= 0);
        }

        /// <summary>
        /// 名前全体がパターンに一致するかを調べる。
        /// </summary>
        /// <param name="pattern">パターン (* は 0 文字以上、? は任意の 1 文字)</param>
        /// <param name="text">調べる名前</param>
        /// <returns>一致すれば true</returns>
        public static bool IsMatch(string pattern, string text)
        {
            int[] p = Fold(pattern ?? "");
            int[] t = Fold(text ?? "");
            int pi = 0, ti = 0, star = -1, mark = 0;
            while (ti < t.Length)
            {
                if (pi < p.Length && p[pi] == '*') { star = pi++; mark = ti; continue; }
                if (pi < p.Length && (p[pi] == '?' || p[pi] == t[ti])) { pi++; ti++; continue; }
                if (star >= 0) { pi = star + 1; ti = ++mark; continue; }
                return false;
            }
            while (pi < p.Length && p[pi] == '*') pi++;
            return pi == p.Length;
        }

        /// <summary>コードポイントの配列にし、大文字小文字の違いを無くす (? がサロゲートペアの 1 文字にも一致するように)。</summary>
        private static int[] Fold(string s)
        {
            var list = new List<int>(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    list.Add(char.ConvertToUtf32(c, s[i + 1]));
                    i++;
                }
                else list.Add(char.ToUpperInvariant(c));
            }
            return list.ToArray();
        }
    }

    /// <summary>
    /// 区切られた値の 1 項目。
    /// </summary>
    internal sealed class ListItem
    {
        /// <summary>項目を「=」(引用符の外) で分けた各部分 (引用符は取り除いたもの)。「=」で分けない場合は 1 個。</summary>
        public readonly List<string> Parts = new List<string>();
        /// <summary>指定された項目の文字列 (メッセージ用)。</summary>
        public string Raw = "";
        /// <summary>項目全体がちょうど 1 組の引用符で囲まれていたか。</summary>
        public bool WhollyQuoted;
        /// <summary>WhollyQuoted のときの囲みの中身。</summary>
        public string QuotedContent;
    }

    /// <summary>
    /// 「,」「;」空白で区切られ、引用符で囲むこともできる値の分解。
    /// </summary>
    internal static class ListArgument
    {
        private static bool IsSeparator(char c)
        {
            return c == ',' || c == ';' || char.IsWhiteSpace(c);
        }

        /// <summary>
        /// 値に閉じられていない引用符があるかを調べる。
        /// (cmd.exe では '...' が引用符として扱われず空白で別の引数に分かれるため、閉じるまで後続の引数をつなげる判断に使う)
        /// </summary>
        public static bool HasUnclosedQuote(string text)
        {
            if (text == null) return false;
            int i = 0, n = text.Length;
            while (i < n)
            {
                char c = text[i++];
                if (c != '\'' && c != '"') continue;
                bool closed = false;
                while (i < n)
                {
                    if (text[i] == c)
                    {
                        if (i + 1 < n && text[i + 1] == c) { i += 2; continue; }
                        i++;
                        closed = true;
                        break;
                    }
                    i++;
                }
                if (!closed) return true;
            }
            return false;
        }

        /// <summary>
        /// 値を項目に分解する。
        /// </summary>
        /// <param name="text">値</param>
        /// <param name="splitEquals">true なら各項目を引用符の外の「=」で分ける (--nwreplace 用。「=」の前後の空白は無視)</param>
        /// <param name="error">失敗時のエラー詳細</param>
        /// <returns>項目の一覧 (失敗時は null)</returns>
        public static List<ListItem> Tokenize(string text, bool splitEquals, out string error)
        {
            error = null;
            text = text ?? "";
            var items = new List<ListItem>();
            int i = 0, n = text.Length;
            while (true)
            {
                while (i < n && IsSeparator(text[i])) i++;
                if (i >= n) break;
                int start = i;
                var item = new ListItem();
                var part = new StringBuilder();
                bool partTouched = false;   // 直前の「=」の後に文字または引用符の囲みがあったか
                int quotedSections = 0;
                bool unquotedChars = false;
                string lastQuoted = null;
                while (i < n)
                {
                    char ch = text[i];
                    if (ch == '\'' || ch == '"')
                    {
                        int qpos = i;
                        i++;
                        var qs = new StringBuilder();
                        bool closed = false;
                        while (i < n)
                        {
                            if (text[i] == ch)
                            {
                                if (i + 1 < n && text[i + 1] == ch) { qs.Append(ch); i += 2; continue; }
                                i++;
                                closed = true;
                                break;
                            }
                            qs.Append(text[i]);
                            i++;
                        }
                        if (!closed)
                        {
                            error = string.Format(Lang.T("{0} 文字目の引用符 ({1}) が閉じられていません。", "The quote ({1}) at character {0} is not closed."), qpos + 1, ch);
                            return null;
                        }
                        part.Append(qs.ToString());
                        partTouched = true;
                        quotedSections++;
                        lastQuoted = qs.ToString();
                        continue;
                    }
                    if (ch == ',' || ch == ';') break;
                    if (char.IsWhiteSpace(ch))
                    {
                        if (!splitEquals) break;
                        // 「=」の前後の空白は区切りとしない (例: VSW1 = NEKO1)
                        int j = i;
                        while (j < n && char.IsWhiteSpace(text[j])) j++;
                        bool afterEquals = item.Parts.Count > 0 && !partTouched;
                        if ((j < n && text[j] == '=') || (afterEquals && j < n && !IsSeparator(text[j])))
                        {
                            i = j;
                            continue;
                        }
                        break;
                    }
                    if (splitEquals && ch == '=')
                    {
                        item.Parts.Add(part.ToString());
                        part.Length = 0;
                        partTouched = false;
                        unquotedChars = true;
                        i++;
                        continue;
                    }
                    part.Append(ch);
                    partTouched = true;
                    unquotedChars = true;
                    i++;
                }
                item.Parts.Add(part.ToString());
                item.Raw = text.Substring(start, i - start).Trim();
                item.WhollyQuoted = quotedSections == 1 && !unquotedChars;
                item.QuotedContent = item.WhollyQuoted ? lastQuoted : null;
                items.Add(item);
            }
            return items;
        }
    }

    /// <summary>
    /// 仮想スイッチ名の置換規則 1 個。
    /// </summary>
    internal sealed class SwitchNameRule
    {
        /// <summary>規則の番号 (1 起点、指定の順)。</summary>
        public int Number;
        /// <summary>旧スイッチ名 (ワイルドカード可)。</summary>
        public string Old = "";
        /// <summary>新スイッチ名。</summary>
        public string New = "";

        /// <summary>表示用の文字列。</summary>
        public string Text
        {
            get { return "'" + Old + Lang.T("' → '", "' -> '") + New + "'"; }
        }
    }

    /// <summary>
    /// 仮想スイッチ名の置換規則 (--nwreplace)。
    /// </summary>
    internal sealed class SwitchNameRules
    {
        /// <summary>規則 (指定の順)。</summary>
        public readonly List<SwitchNameRule> Rules = new List<SwitchNameRule>();

        /// <summary>規則が無いか。</summary>
        public bool IsEmpty
        {
            get { return Rules.Count == 0; }
        }

        /// <summary>書式の説明 (エラー時の案内用)。</summary>
        public static string FormatHelp
        {
            get
            {
                return Lang.T("書式: 「旧スイッチ名=新スイッチ名」を「,」「;」または空白で区切って並べます (例: VSW1=NEKO1,VSW2=NEKO2)。旧スイッチ名には * と ? のワイルドカードを使えます。" +
                              "名前に空白・「,」「;」「=」を含める場合は、その名前を '...' または \"...\" で囲みます (例: 'Old Switch'='New Switch')。",
                              "Format: \"old_switch=new_switch\" items separated by \",\", \";\" or spaces (e.g. VSW1=NEKO1,VSW2=NEKO2). The old switch name may contain the wildcards * and ?. " +
                              "Enclose a name that contains spaces, \",\", \";\" or \"=\" in '...' or \"...\" (e.g. 'Old Switch'='New Switch').");
            }
        }

        /// <summary>
        /// REPLACE_RULE を解釈して規則を追加する。
        /// </summary>
        /// <param name="text">REPLACE_RULE</param>
        /// <param name="error">失敗時のエラー詳細</param>
        /// <returns>成功なら true (失敗時は何も追加しない)</returns>
        public bool Add(string text, out string error)
        {
            List<ListItem> items = ListArgument.Tokenize(text, true, out error);
            if (items == null) return false;
            if (items.Count == 0)
            {
                error = Lang.T("規則が指定されていません (値が空です)。", "No rule is specified (the value is empty).");
                return false;
            }
            var added = new List<SwitchNameRule>();
            if (!AddItems(items, added, 0, out error)) return false;
            var all = new List<SwitchNameRule>(Rules);
            foreach (SwitchNameRule r in added)
            {
                SwitchNameRule same = all.Find(x => string.Equals(x.Old, r.Old, StringComparison.OrdinalIgnoreCase));
                if (same != null)
                {
                    if (string.Equals(same.New, r.New, StringComparison.Ordinal)) continue;
                    error = string.Format(Lang.T("旧スイッチ名 '{0}' に、異なる新スイッチ名 ('{1}' と '{2}') が指定されています。", "Different new names ('{1}' and '{2}') are given for the old switch name '{0}'."), r.Old, same.New, r.New);
                    return false;
                }
                all.Add(r);
            }
            Rules.Clear();
            Rules.AddRange(all);
            for (int i = 0; i < Rules.Count; i++) Rules[i].Number = i + 1;
            return true;
        }

        private static bool AddItems(List<ListItem> items, List<SwitchNameRule> added, int depth, out string error)
        {
            error = null;
            foreach (ListItem it in items)
            {
                if (it.Parts.Count == 1)
                {
                    if (it.WhollyQuoted && depth == 0 && it.QuotedContent.IndexOf('=') >= 0)
                    {
                        // 規則の並び全体が引用符で囲まれている (例: 'VSW1=NEKO1 VSW2=NEKO2')
                        List<ListItem> inner = ListArgument.Tokenize(it.QuotedContent, true, out error);
                        if (inner == null) return false;
                        if (!AddItems(inner, added, depth + 1, out error)) return false;
                        continue;
                    }
                    error = string.Format(Lang.T("'{0}' に「=」がありません。", "'{0}' has no \"=\"."), it.Raw);
                    return false;
                }
                if (it.Parts.Count > 2)
                {
                    error = string.Format(Lang.T("'{0}' に「=」が 2 個以上あります。", "'{0}' has more than one \"=\"."), it.Raw);
                    return false;
                }
                string oldName = it.Parts[0], newName = it.Parts[1];
                if (oldName.Trim().Length == 0)
                {
                    error = string.Format(Lang.T("'{0}' の旧スイッチ名が空です。", "The old switch name of '{0}' is empty."), it.Raw);
                    return false;
                }
                if (newName.Trim().Length == 0)
                {
                    error = string.Format(Lang.T("'{0}' の新スイッチ名が空です。", "The new switch name of '{0}' is empty."), it.Raw);
                    return false;
                }
                if (Wildcard.HasWildcard(newName))
                {
                    error = string.Format(Lang.T("'{0}' の新スイッチ名にワイルドカード (* ?) は使えません (ワイルドカードは旧スイッチ名だけに使えます)。", "The new switch name of '{0}' cannot contain wildcards (* ?); wildcards are allowed only in the old switch name."), it.Raw);
                    return false;
                }
                added.Add(new SwitchNameRule { Old = oldName, New = newName });
            }
            return true;
        }

        /// <summary>
        /// スイッチ名を置換規則に従って読み替える。
        /// </summary>
        /// <param name="name">元のスイッチ名</param>
        /// <param name="rule">適用した規則 (どの規則にも一致しなければ null)</param>
        /// <returns>読み替えた名前 (一致しなければ元の名前)</returns>
        public string Map(string name, out SwitchNameRule rule)
        {
            rule = null;
            if (string.IsNullOrEmpty(name)) return name ?? "";
            foreach (SwitchNameRule r in Rules)
            {
                if (Wildcard.IsMatch(r.Old, name))
                {
                    rule = r;
                    return r.New;
                }
            }
            return name;
        }

        /// <summary>スイッチ名を読み替える (適用した規則は不要な場合)。</summary>
        public string Map(string name)
        {
            SwitchNameRule rule;
            return Map(name, out rule);
        }
    }

    /// <summary>
    /// VM 名のパターン 1 個。
    /// </summary>
    internal sealed class VmNamePattern
    {
        /// <summary>パターン (ワイルドカード可)。</summary>
        public string Pattern = "";
    }

    /// <summary>
    /// 復元対象の VM の絞り込み (--include / --exclude)。照合はバックアップデータ上の VM 名 (vm_name) に対して行う。
    /// </summary>
    internal sealed class VmNameFilter
    {
        /// <summary>--include のパターン (空なら全 VM が対象 = "*" と同じ)。</summary>
        public readonly List<VmNamePattern> Include = new List<VmNamePattern>();
        /// <summary>--exclude のパターン。</summary>
        public readonly List<VmNamePattern> Exclude = new List<VmNamePattern>();

        /// <summary>絞り込みが指定されているか。</summary>
        public bool IsActive
        {
            get { return Include.Count > 0 || Exclude.Count > 0; }
        }

        /// <summary>書式の説明 (エラー時の案内用)。</summary>
        public static string FormatHelp
        {
            get
            {
                return Lang.T("書式: VM 名を「,」「;」または空白で区切って並べます (例: VM1,VM2,TEST*)。* と ? のワイルドカードを使えます。" +
                              "VM 名に空白・「,」「;」を含める場合は、その名前を '...' または \"...\" で囲むか、空白の位置に ? を使います (例: 'My VM 1' または My?VM?1)。",
                              "Format: VM names separated by \",\", \";\" or spaces (e.g. VM1,VM2,TEST*). The wildcards * and ? can be used. " +
                              "Enclose a VM name that contains spaces, \",\" or \";\" in '...' or \"...\", or use ? for each space (e.g. 'My VM 1' or My?VM?1).");
            }
        }

        /// <summary>
        /// VM_NAME_LIST を解釈してパターンを追加する。
        /// </summary>
        /// <param name="list">追加先 (Include または Exclude)</param>
        /// <param name="text">VM_NAME_LIST</param>
        /// <param name="error">失敗時のエラー詳細</param>
        /// <returns>成功なら true (失敗時は何も追加しない)</returns>
        public static bool AddPatterns(List<VmNamePattern> list, string text, out string error)
        {
            List<ListItem> items = ListArgument.Tokenize(text, false, out error);
            if (items == null) return false;
            if (items.Count == 0)
            {
                error = Lang.T("VM 名が指定されていません (値が空です)。", "No VM name is specified (the value is empty).");
                return false;
            }
            var added = new List<VmNamePattern>();
            foreach (ListItem it in items)
            {
                string p = it.Parts[0];
                if (p.Trim().Length == 0)
                {
                    error = string.Format(Lang.T("空の VM 名があります ({0})。", "An empty VM name is given ({0})."), it.Raw);
                    return false;
                }
                if (list.Exists(x => string.Equals(x.Pattern, p, StringComparison.OrdinalIgnoreCase)) ||
                    added.Exists(x => string.Equals(x.Pattern, p, StringComparison.OrdinalIgnoreCase))) continue;
                added.Add(new VmNamePattern { Pattern = p });
            }
            list.AddRange(added);
            return true;
        }

        /// <summary>
        /// VM が復元の対象かを判定する。
        /// </summary>
        /// <param name="vmName">バックアップデータ上の VM 名</param>
        /// <param name="reason">対象外の理由 (対象なら空)</param>
        /// <returns>対象なら true</returns>
        public bool IsTarget(string vmName, out string reason)
        {
            reason = "";
            if (Include.Count > 0 && !Include.Exists(x => Wildcard.IsMatch(x.Pattern, vmName)))
            {
                reason = Lang.T("--include のどの指定にも一致しません", "matches none of the --include names");
                return false;
            }
            VmNamePattern ex = Exclude.Find(x => Wildcard.IsMatch(x.Pattern, vmName));
            if (ex != null)
            {
                reason = string.Format(Lang.T("--exclude の '{0}' に一致します", "matches '{0}' of --exclude"), ex.Pattern);
                return false;
            }
            return true;
        }

        /// <summary>パターンの一覧を表示用の文字列にする。</summary>
        public static string Join(List<VmNamePattern> list)
        {
            var s = new List<string>();
            foreach (VmNamePattern p in list) s.Add("'" + p.Pattern + "'");
            return string.Join(", ", s.ToArray());
        }
    }
}
