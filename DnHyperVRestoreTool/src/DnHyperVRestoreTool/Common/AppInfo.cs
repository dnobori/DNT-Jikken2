// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Common/AppInfo.cs
// 目的: ソフトウェア名・バージョン・リリース日時などの定数と、表示言語 (日本語/英語) の切替を提供する。
// 仕様・方針:
//   - 起動時にバージョンとリリース日時を表示する (仕様)。
//   - ユーザーの UI 言語が日本語なら日本語、それ以外は英語でメッセージ・ログを出す (Lang.T で切替)。
// 注意: リリース日時は JST のソース生成日時 (仕様)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:37 JST (初版) / 2026-12-14 08:51 JST (最終更新)

using System;
using System.Globalization;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// アプリケーション情報の定数。
    /// </summary>
    internal static class AppInfo
    {
        /// <summary>ソフトウェア名。</summary>
        public const string Name = "DnHyperVRestoreTool";

        /// <summary>バージョン。</summary>
        public const string Version = "1.07";

        /// <summary>リリース日時 (JST)。</summary>
        public const string ReleaseDateTime = "2026/12/14 08:51 JST";

        /// <summary>開発識別番号 (DNNT)。</summary>
        public const string DnntId = "DNNT 261212_ANJ2V2";
    }

    /// <summary>
    /// 表示言語の切替。
    /// </summary>
    internal static class Lang
    {
        private static bool? isJapanese;

        /// <summary>UI 言語が日本語なら true。</summary>
        public static bool IsJapanese
        {
            get
            {
                if (!isJapanese.HasValue)
                {
                    bool ja = false;
                    try
                    {
                        ja = string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "ja", StringComparison.OrdinalIgnoreCase);
                        if (!ja)
                        {
                            // Linux 等で UI カルチャが取得できない場合に備え、環境変数 LANG/LC_ALL も参照する
                            string lang = Environment.GetEnvironmentVariable("LC_ALL");
                            if (string.IsNullOrEmpty(lang)) lang = Environment.GetEnvironmentVariable("LC_MESSAGES");
                            if (string.IsNullOrEmpty(lang)) lang = Environment.GetEnvironmentVariable("LANG");
                            if (!string.IsNullOrEmpty(lang) && lang.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) ja = true;
                        }
                    }
                    catch (Exception)
                    {
                        ja = false;
                    }
                    isJapanese = ja;
                }
                return isJapanese.Value;
            }
        }

        /// <summary>
        /// 日本語・英語のどちらかを返す。
        /// </summary>
        /// <param name="ja">日本語メッセージ</param>
        /// <param name="en">英語メッセージ</param>
        /// <returns>現在の UI 言語に応じたメッセージ</returns>
        public static string T(string ja, string en)
        {
            return IsJapanese ? ja : en;
        }
    }
}
