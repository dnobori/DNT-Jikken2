#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (本体には含めない): CdLinesTest の出力 (v1.05 の (3) ディレクトリに移動 の行) を PowerShell (pwsh) で検査する。
#   cd_exec_test.py <pwsh> <CdLinesTest の出力 (Windows 形式のパス)> <CdLinesTest の出力 (Linux の実在するディレクトリ)>
#   1) すべての行を PowerShell のパーサーで構文検査する (案内文の行を除く)。
#   2) Linux の実在するディレクトリ (特殊文字を含む名前) について、cd の行を実際に実行し、移動先が想定のディレクトリになることを確かめる。
import os
import subprocess
import sys
import tempfile

pwsh, win_out, lin_out = sys.argv[1:4]


def blocks(path):
    cur = None
    out = []
    for line in open(path, encoding='utf-8').read().split('\n'):
        if line.startswith('== '):
            cur = [line[3:], []]
            out.append(cur)
        elif line and cur is not None:
            cur[1].append(line)
    return out


ng = 0
tmp = tempfile.mkdtemp(prefix='cdtest_')
# 1) 構文検査
lines = [l for b in blocks(win_out) for l in b[1] if not (l.startswith('※') or l.startswith('*'))]
lines += [l for b in blocks(lin_out) for l in b[1]]
pf = os.path.join(tmp, 'parse.ps1')
with open(pf, 'w', encoding='utf-8-sig') as f:
    f.write('$bad = 0\n')
    for i, l in enumerate(lines):
        f.write('$t = $null; $e = $null; [void][System.Management.Automation.Language.Parser]::ParseInput(' +
                "'" + l.replace("'", "''").replace('‘', '‘‘').replace('’', '’’').replace('‚', '‚‚').replace('‛', '‛‛') + "'" +
                ', [ref]$t, [ref]$e); if ($e.Count -gt 0) { $bad++; Write-Output ("PARSE ERROR: " + ' + str(i) + ') }\n')
    f.write('Write-Output ("parsed: ' + str(len(lines)) + ' lines, errors: " + $bad)\n')
r = subprocess.run([pwsh, '-NoProfile', '-File', pf], capture_output=True, text=True, encoding='utf-8')
print(r.stdout.strip())
if 'errors: 0' not in r.stdout:
    ng += 1
# 2) 実際の移動
for want, ls in blocks(lin_out):
    cd = [l for l in ls if l.startswith('cd ')]
    sf = os.path.join(tmp, 'exec.ps1')
    with open(sf, 'w', encoding='utf-8-sig') as f:
        f.write('Set-Location /\n' + '\n'.join(ls) + '\n[Console]::Out.Write((Get-Location).ProviderPath)\n')
    r = subprocess.run([pwsh, '-NoProfile', '-File', sf], capture_output=True, text=True, encoding='utf-8')
    got = r.stdout
    ok = (got == want.rstrip('/')) and not r.stderr.strip() and len(cd) == 1
    if not ok:
        ng += 1
    print('%s %-45s %s' % ('OK' if ok else 'NG', os.path.basename(want.rstrip('/')), cd[0] if cd else '(cd 行なし)'))
    if not ok:
        print('    got: %r  stderr: %s' % (got, r.stderr.strip()[:300]))
print('CDTEST %s (NG %d)' % ('OK' if ng == 0 else 'NG', ng))
sys.exit(1 if ng else 0)
