// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Config/MiniJson.cs
// 目的: 標準ライブラリだけで動く最小限の JSON パーサ (.NET Framework 4.5 には System.Text.Json が無いため)。
// 仕様・方針:
//   - オブジェクト → Dictionary<string, object> (キーの大文字小文字を区別しない), 配列 → List<object>,
//     数値 → double (整数で表せるものは long), 文字列 → string, true/false → bool, null → null。
//   - 先頭の完全な JSON 値だけを解析し、後ろに続く余分なデータ (NUL 等) は無視する。
// 注意: VMGS 内の JSON は数十万文字程度なので再帰下降で十分。深さ 512 を超える入力は拒否する。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:56 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 最小限の JSON パーサ。
    /// </summary>
    internal sealed class MiniJson
    {
        private readonly string s;
        private int p;
        private int depth;

        private MiniJson(string text) { s = text; }

        /// <summary>
        /// JSON 文字列を解析する (先頭の 1 値のみ)。
        /// </summary>
        /// <param name="text">JSON</param>
        /// <returns>解析結果</returns>
        public static object Parse(string text)
        {
            var j = new MiniJson(text);
            j.SkipWs();
            return j.ParseValue();
        }

        /// <summary>オブジェクトから子を得る (無ければ null)。</summary>
        public static object GetPath(object root, params string[] keys)
        {
            object cur = root;
            foreach (string k in keys)
            {
                var d = cur as Dictionary<string, object>;
                if (d == null) return null;
                if (!d.TryGetValue(k, out cur)) return null;
            }
            return cur;
        }

        private void SkipWs()
        {
            while (p < s.Length && (s[p] == ' ' || s[p] == '\t' || s[p] == '\r' || s[p] == '\n')) p++;
        }

        private InvalidDataException Error(string msg)
        {
            return new InvalidDataException("JSON: " + msg + " at " + p);
        }

        private object ParseValue()
        {
            if (p >= s.Length) throw Error("unexpected end");
            char c = s[p];
            switch (c)
            {
                case '{': return ParseObject();
                case '[': return ParseArray();
                case '"': return ParseString();
                case 't': Expect("true"); return true;
                case 'f': Expect("false"); return false;
                case 'n': Expect("null"); return null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                    throw Error("unexpected char '" + c + "'");
            }
        }

        private void Expect(string word)
        {
            if (string.CompareOrdinal(s, p, word, 0, word.Length) != 0) throw Error("expected " + word);
            p += word.Length;
        }

        private Dictionary<string, object> ParseObject()
        {
            if (++depth > 512) throw Error("too deep");
            var d = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            p++; // {
            SkipWs();
            if (p < s.Length && s[p] == '}') { p++; depth--; return d; }
            while (true)
            {
                SkipWs();
                if (p >= s.Length || s[p] != '"') throw Error("expected key");
                string key = ParseString();
                SkipWs();
                if (p >= s.Length || s[p] != ':') throw Error("expected ':'");
                p++;
                SkipWs();
                d[key] = ParseValue();
                SkipWs();
                if (p >= s.Length) throw Error("unexpected end in object");
                if (s[p] == ',') { p++; continue; }
                if (s[p] == '}') { p++; break; }
                throw Error("expected ',' or '}'");
            }
            depth--;
            return d;
        }

        private List<object> ParseArray()
        {
            if (++depth > 512) throw Error("too deep");
            var list = new List<object>();
            p++; // [
            SkipWs();
            if (p < s.Length && s[p] == ']') { p++; depth--; return list; }
            while (true)
            {
                SkipWs();
                list.Add(ParseValue());
                SkipWs();
                if (p >= s.Length) throw Error("unexpected end in array");
                if (s[p] == ',') { p++; continue; }
                if (s[p] == ']') { p++; break; }
                throw Error("expected ',' or ']'");
            }
            depth--;
            return list;
        }

        private string ParseString()
        {
            p++; // "
            var sb = new StringBuilder();
            while (true)
            {
                if (p >= s.Length) throw Error("unterminated string");
                char c = s[p++];
                if (c == '"') break;
                if (c != '\\') { sb.Append(c); continue; }
                if (p >= s.Length) throw Error("bad escape");
                char e = s[p++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (p + 4 > s.Length) throw Error("bad \\u escape");
                        sb.Append((char)int.Parse(s.Substring(p, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        p += 4;
                        break;
                    default: throw Error("bad escape");
                }
            }
            return sb.ToString();
        }

        private object ParseNumber()
        {
            int start = p;
            if (s[p] == '-') p++;
            while (p < s.Length && ((s[p] >= '0' && s[p] <= '9') || s[p] == '.' || s[p] == 'e' || s[p] == 'E' || s[p] == '+' || s[p] == '-')) p++;
            string num = s.Substring(start, p - start);
            long l;
            if (long.TryParse(num, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out l)) return l;
            double d;
            if (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            throw Error("bad number");
        }
    }
}
