#!/bin/bash
# 検証専用 (本体には含めない。開発時の検証記録として ai_logs に同梱)。
# v1.05: Hyper-V モック (hvmock.ps1) の実行の組み合わせ (名前|シナリオ|追加の引数)。source して使う (P = pwsh、M = hvmock.ps1、C = check_mock.py を export しておくこと)。
#   v1.04 までの 20 通り:
#     mergerule + 8 シナリオ (「ディスク結合の保留」の規則付き) の 9 通り
#     v1.04 の「Get-VM の表示の遅れ」の規則付きの 11 通り
#       st2p = 戻った後 2 回の Get-VM で前の位置 / st3psd = 3 回 (ドライブの表示も遅れる) / stfn = 次の作成まで値なし / stfnnw = 同、WMI なし
#   v1.05 の「Get-VMSnapshot の一覧の乱れ」の規則付きの 18 通り:
#     lsE / lsM / lsD / lsO / lsP = 作成の後、一覧が 空 / 最も新しいものだけ / 重複 / 最も新しいものが無い / 最も新しいものの親が値なし
#     数字 = 乱れが続く Get-VMSnapshot の呼び出しの回数 (または秒数)、f = 次の作成まで、r = 戻る操作の後も乱れる、nw = WMI なし
variants() { cat <<'EOV'
mergerule|mergerule|
normal|normal|-MergeRule
twice|twice|-MergeRule
rerun14|rerun14|-MergeRule
failrestore|failrestore|-MergeRule
failcheckpoint|failcheckpoint|-MergeRule
partial|partial|-MergeRule
running|running|-MergeRule
dup1|dup1|-MergeRule
normal_st2p|normal|-MergeRule -StaleReads 2
normal_st3psd|normal|-MergeRule -StaleReads 3 -StaleDrives
normal_stfn|normal|-MergeRule -StaleReads -1 -StaleValue Null
normal_stfnnw|normal|-MergeRule -StaleReads -1 -StaleValue Null -NoWmi
twice_stfn|twice|-MergeRule -StaleReads -1 -StaleValue Null
rerun14_st2p|rerun14|-MergeRule -StaleReads 2
failrestore_st2p|failrestore|-MergeRule -StaleReads 2
failcheckpoint_stfn|failcheckpoint|-MergeRule -StaleReads -1 -StaleValue Null
partial_st3psd|partial|-MergeRule -StaleReads 3 -StaleDrives
running_st2p|running|-MergeRule -StaleReads 2
dup1_stfnnw|dup1|-MergeRule -StaleReads -1 -StaleValue Null -NoWmi
normal_lsE3|normal|-MergeRule -ListAnomaly Empty -ListReads 3
normal_lsM3|normal|-MergeRule -ListAnomaly Missing -ListReads 3
normal_lsD3|normal|-MergeRule -ListAnomaly Dup -ListReads 3
normal_lsO3|normal|-MergeRule -ListAnomaly Old -ListReads 3
normal_lsP3|normal|-MergeRule -ListAnomaly ParentNull -ListReads 3
normal_lsPf|normal|-MergeRule -ListAnomaly ParentNull -ListReads -1
normal_lsE40r|normal|-MergeRule -ListAnomaly Empty -ListReads 40 -ListAfterRestore
normal_lsM9r_st3psd|normal|-MergeRule -ListAnomaly Missing -ListReads 9 -ListAfterRestore -StaleReads 3 -StaleDrives
normal_lsE3_stfnnw|normal|-MergeRule -ListAnomaly Empty -ListReads 3 -StaleReads -1 -StaleValue Null -NoWmi
twice_lsD3|twice|-MergeRule -ListAnomaly Dup -ListReads 3
rerun14_lsE3r|rerun14|-MergeRule -ListAnomaly Empty -ListReads 3 -ListAfterRestore
partial_lsM5|partial|-MergeRule -ListAnomaly Missing -ListReads 5
partial_lsM5nw|partial|-MergeRule -ListAnomaly Missing -ListReads 5 -NoWmi
partial_lsE5|partial|-MergeRule -ListAnomaly Empty -ListReads 5
failrestore_lsO3|failrestore|-MergeRule -ListAnomaly Old -ListReads 3
failcheckpoint_lsM3|failcheckpoint|-MergeRule -ListAnomaly Missing -ListReads 3
dup1_lsE3|dup1|-MergeRule -ListAnomaly Empty -ListReads 3
running_lsD3|running|-MergeRule -ListAnomaly Dup -ListReads 3
EOV
}
# run_variants TXT 出力の接頭辞 作業ディレクトリ: 全組み合わせを実行し、check_mock.py の結果を標準出力に出す
run_variants() {
  local t="$1" o="$2" w="$3" nm sc args
  local js=()
  while IFS='|' read -r nm sc args; do
    "$P" -NoProfile -File "$M" -TxtPath "$t" -WorkDir "$w/$nm" -OutJson "$o.$nm.json" -Scenario $sc $args > "$o.$nm.pwsh.txt" 2>&1 || echo "pwsh exit $? ($nm)"
    js+=("$o.$nm.json")
  done < <(variants)
  PYTHONDONTWRITEBYTECODE=1 python3 -I "$C" "$t" "${js[@]}"
  rm -rf "$w"
}
