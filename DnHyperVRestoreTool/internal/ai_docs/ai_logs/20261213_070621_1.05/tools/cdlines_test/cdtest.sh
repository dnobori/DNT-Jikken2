#!/bin/bash
# 検証専用 (本体には含めない): v1.05 の (3) ディレクトリに移動 の行 (ScriptBuilder.CdLines) の検査。サンドボックスで実行する。
#   cdtest.sh <DnHyperVRestoreTool.dll> <pwsh> <作業ディレクトリ>
set -u
DLL=$1; P=$2; W=$3; T=$(cd "$(dirname "$0")" && pwd)
export DOTNET_ROOT=$HOME/.dotnet; export PATH=$HOME/.dotnet:$PATH
rm -rf "$W"; mkdir -p "$W/d"
dotnet build -c Release -nologo -o "$W/bin" "$T/CdLinesTest.csproj" > "$W/build.txt" 2>&1 || { echo "build NG"; tail -5 "$W/build.txt"; exit 1; }
echo "== 日本語";  LANG=ja_JP.UTF-8 dotnet "$W/bin/CdLinesTest.dll" "$DLL" "$T/paths_win.txt" | tee "$W/out_win_ja.txt"
echo "== 英語";    LANG=C.UTF-8 LC_ALL=C.UTF-8 dotnet "$W/bin/CdLinesTest.dll" "$DLL" "$T/paths_win.txt" | grep -A2 "^== (null)" | tee "$W/out_win_en.txt"
# Linux の実在するディレクトリ (特殊文字を含む名前) で、cd の行を実際に実行する
: > "$W/paths_lin.txt"
for n in 'vm bios1 サンプル♪(5)' 'a$b' 'a[1]' "it's" 'a‘b’' 'a“b”' 'a`b' "a'\$b[x]" 'a&b;c{d}%e' 'x y'; do
  mkdir -p "$W/d/$n"; printf '%s\n' "$W/d/$n/" >> "$W/paths_lin.txt"
done
LANG=ja_JP.UTF-8 dotnet "$W/bin/CdLinesTest.dll" "$DLL" "$W/paths_lin.txt" > "$W/out_lin.txt"
PYTHONDONTWRITEBYTECODE=1 python3 -I "$T/cd_exec_test.py" "$P" "$W/out_win_ja.txt" "$W/out_lin.txt" | sed "s#$W/d/##g"
