// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: internal/ai_docs/ai_logs/20261213_070621_1.05/tools/cdlines_test/Program.cs
// 目的: 検証専用 (本体には含めない)。ビルドした DnHyperVRestoreTool.dll の ScriptBuilder.CdLines (v1.05 の (3) ディレクトリに移動 の行の生成) を
//       リフレクションで呼び出し、入力ファイルの各行 (ディレクトリのパス。"(null)" は案内文) に対する出力を UTF-8 で表示する。
//   CdLinesTest <DnHyperVRestoreTool.dll> <入力ファイル (UTF-8、1 行 1 パス)>
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-13 07:40 JST (初版) / 2026-12-13 07:40 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace CdLinesTest
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Assembly asm = Assembly.LoadFrom(args[0]);
            Type t = asm.GetType("DnHyperVRestoreTool.ScriptBuilder", true);
            MethodInfo m = t.GetMethod("CdLines", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            foreach (string line in File.ReadAllLines(args[1], new UTF8Encoding(false)))
            {
                if (line.Length == 0) continue;
                string dir = line == "(null)" ? null : line;
                var r = (List<string>)m.Invoke(null, new object[] { dir });
                Console.WriteLine("== " + (dir ?? "(null)"));
                foreach (string x in r) Console.WriteLine(x);
            }
            return 0;
        }
    }
}
