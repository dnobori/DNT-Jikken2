#!/bin/bash
# 検証専用 (本体には含めない。開発時の検証記録として ai_logs に同梱)。
# v1.05 (v1.06・v1.07 も同じ): Hyper-V モック (hvmock.ps1) の実行の組み合わせ (名前|シナリオ|追加の引数)。source して使う (P = pwsh、M = hvmock.ps1、C = check_mock.py を export しておくこと)。
#   (check_mock.py は v1.05 のもの (ai_logs/20261213_070621_1.05/tools/check_mock.py) を v1.07 でもそのまま使う。hvmock.ps1 は v1.07 のもの (このディレクトリ))
#   v1.04 までの 20 通り:
#     mergerule + 8 シナリオ (「ディスク結合の保留」の規則付き) の 9 通り
#     v1.04 の「Get-VM の表示の遅れ」の規則付きの 11 通り
#       st2p = 戻った後 2 回の Get-VM で前の位置 / st3psd = 3 回 (ドライブの表示も遅れる) / stfn = 次の作成まで値なし / stfnnw = 同、WMI なし
#   v1.05 の「Get-VMSnapshot の一覧の乱れ」の規則付きの 18 通り:
#     lsE / lsM / lsD / lsO / lsP = 作成の後、一覧が 空 / 最も新しいものだけ / 重複 / 最も新しいものが無い / 最も新しいものの親が値なし
#     数字 = 乱れが続く Get-VMSnapshot の呼び出しの回数 (または秒数)、f = 次の作成まで、r = 戻る操作の後も乱れる、nw = WMI なし
#   v1.07: 上の 38 通りの結果は、木の照合 (check_mock.py) に加えて、ネットワークアダプターの照合 (nic_check.py。NC / NE が空でなければ) も行う。
#     また、(5) の合成ネットワークアダプターの作成 (WMI の AddResourceSettings) への注入の 14 通り (nic_variants / run_nic_variants) を追加:
#       nic_ok = 成功 / nic_job = 非同期 (ジョブ) / nic_jobfail = ジョブが失敗 / nic_pending = ジョブが完了しない / nic_fail = 失敗 (ReturnValue) /
#       nic_throw = 例外 / nic_ignore = 識別子が無視される / delay3 = 作成したアダプターが 3 回の読み取りの間 Get-VMNetworkAdapter に現れない /
#       idmis = WMI の InstanceID と Get-VMNetworkAdapter の Id が異なる / rerun5 = (5) 全体の再実行 / nowmi = WMI なし
# NC = nic_check.py (既定: このスクリプトと同じディレクトリ)、NE = nic_expect.py の出力 (JSON。空なら NIC の照合を行わない)
: ${NC=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/nic_check.py}; [ -n "$NE" ] || NC=""; export NC NE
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
  [ -n "$NC" ] && PYTHONDONTWRITEBYTECODE=1 python3 -I "$NC" "$NE" "$t" "${js[@]}"
  rm -rf "$w"
}
# v1.07: (5) の合成ネットワークアダプターの作成への注入の組み合わせ (名前|シナリオ|追加の引数)
nic_variants() { cat <<'EOV'
nic_ok|normal|
nic_job|normal|-NicWmi Job
nic_jobfail|normal|-NicWmi JobFail
nic_pending|normal|-NicWmi JobPending
nic_fail|normal|-NicWmi Fail
nic_throw|normal|-NicWmi Throw
nic_ignore|normal|-NicWmi IgnoreVsi
nic_delay3|normal|-NicListDelay 3
nic_idmis|normal|-NicIdMismatch
nic_delay3_idmis|normal|-NicListDelay 3 -NicIdMismatch
nic_job_delay3|normal|-NicWmi Job -NicListDelay 3
nic_rerun5|rerun5|
nic_rerun5_idmis|rerun5|-NicIdMismatch
nic_nowmi|normal|-NoWmi
EOV
}
# run_nic_variants TXT 出力の接頭辞 作業ディレクトリ: (5) の注入の全組み合わせを実行し、nic_check.py の結果を標準出力に出す
run_nic_variants() {
  local t="$1" o="$2" w="$3" nm sc args
  local js=()
  [ -n "$NC" ] || { echo "NE (nic_expect.py の出力の JSON) を指定してください"; return 1; }
  while IFS='|' read -r nm sc args; do
    "$P" -NoProfile -File "$M" -TxtPath "$t" -WorkDir "$w/$nm" -OutJson "$o.$nm.json" -Scenario $sc $args > "$o.$nm.pwsh.txt" 2>&1 || echo "pwsh exit $? ($nm)"
    js+=("$o.$nm.json")
  done < <(nic_variants)
  PYTHONDONTWRITEBYTECODE=1 python3 -I "$NC" "$NE" "$t" "${js[@]}"
  rm -rf "$w"
}
