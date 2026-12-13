#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (本体には含めない。開発時の検証記録として ai_logs に同梱): hvmock.ps1 の結果 (JSON) を、RestoreCommand テキストの「経過のログ」に記録された
# 元のチェックポイントの木 (本体の解析結果。(14) のスクリプト生成とは別の経路) と照合する。
#
#   check_mock.py TXT JSON [JSON ...]        (v1.01 以降の形式)
#   check_mock.py --v100 TXT JSON [JSON ...] (v1.00 形式: 結果の表示のみ。エラーの再現を確認する)
#   check_mock.py --show TXT JSON [JSON ...] (任意の版: 結果の表示のみ。v1.03 では v1.02 の出力での「ディスク結合が保留中」の再現の確認に使う)
#
# 確認すること:
#   - 再作成したチェックポイントの数・名前 (「元の作成日時 - 元の名前」)・親子関係が元の木と一致する
#     (2 つ目以降の根は Hyper-V の制約で直前の位置の子になるため、親は問わない)
#   - 各チェックポイントのディスク (ファイル名の集合) が、元のチェックポイントのディスク (ログの「ディスク:」) と一致する
#   - 現在の状態の派生元 (ログの「* 現在の状態 (Now) はここから派生」) と、現在のディスク (位置とファイル名) が一致する
#   - 作業ディレクトリのファイルの集合が実行前後で同じ (復元したファイルが削除されていない・一時的な差分ディスクが残っていない)
#   - シナリオごとに想定されたエラーだけが発生し、最後の Test-RestoreCheckpointTree が OK を表示する
#   - (v1.03) 現在のディスクは、ログの「統合後の現在の状態のディスク (位置): ファイル」があればそのファイル
#     (葉と中間のディスクを統合したもの) で照合する。モックの「ディスク結合の保留」(MergeRule) が発生していないこと
#   - (v1.04) モックの「表示の遅れ」(-StaleReads / -StaleValue / -StaleDrives) と WMI の失敗 (-NoWmi) を有効にした結果も、同じ基準で照合する。
#     ただし、Get-VM の表示が戻る操作の後に更新されず (-StaleReads -1)、WMI も使えない (-NoWmi) 環境で、最後の状態変更が戻る操作の場合は、
#     最後の Test-RestoreCheckpointTree が「現在の状態の派生元を確認できません」の 1 件だけを NG とすることを想定どおりとする
#     (実際の位置はモックの内部状態で照合する)。
#   - (v1.04) (14) 全体の再実行 (rerun14) では、位置が「不明」から始まるため、現在の状態の行 (Set-RestoreCurrentState) だけが派生元へ戻る
#     (高々 1 回)。チェックポイントの作成の行は戻る操作を行わない。
#   - (v1.04) failrestore の失敗の注入は 1 回目の実行の中だけ (hvmock.ps1)。1 回目に戻る操作が無い木では注入されないことを想定どおりとする。
#   - (v1.05) モックの「一覧の乱れ」(-ListAnomaly / -ListReads / -ListAfterRestore: Checkpoint-VM や Restore-VMSnapshot の後、Get-VMSnapshot の
#     一覧が一時的に空・欠け・重複・作成したものが無い・親が値なし になる) を有効にした結果も、同じ基準 (エラーなし・最後の確認が OK・
#     木とディスクの一致) で照合する。ただし、親が一覧で常に値なし (-ListAnomaly ParentNull -ListReads -1) で WMI も使えない (-NoWmi) 環境では、
#     最後の Test-RestoreCheckpointTree が「チェックポイント N の親を確認できません」の 1 件だけを NG とすることを想定どおりとする
#     (実際の親はモックの内部状態で照合する)。
import json
import re
import sys

TS = r'^# [0-9/: .]+:     '


def parse_expected(txt_path):
    raw = open(txt_path, 'rb').read()
    t = raw[3:].decode('utf-8') if raw[:3] == b'\xef\xbb\xbf' else raw.decode('utf-8')
    t = t.replace('\r\n', '\n')
    nodes = []
    stack = []
    cur_parent = None
    has_marker = False
    for line in t.split('\n'):
        m = re.match(TS + r'((?:[| ]  )*)\+- \[([^\]]*)\] (.*?)  \(ID [^)]*\)  ディスク: (.*)$', line)
        if m:
            depth = len(m.group(1)) // 3
            disks = [] if m.group(4).startswith('(') else [x.strip() for x in m.group(4).split(', ')]
            parent = stack[depth - 1] if depth > 0 else None
            n = dict(idx=len(nodes), depth=depth, when=m.group(2), name=m.group(3), disks=sorted(disks), parent=parent)
            nodes.append(n)
            stack = stack[:depth] + [n['idx']]
            continue
        m = re.match(TS + r'((?:[| ]  )*)\* ', line)
        if m and nodes:
            has_marker = True
            depth = len(m.group(1)) // 3
            cur_parent = stack[depth - 1] if depth > 0 else None
    cur = sorted((m.group(1), int(m.group(2)), int(m.group(3)), m.group(4).strip())
                 for m in re.finditer(TS + r'- (IDE|SCSI) (\d+):(\d+): (.*)$', t, re.M))
    # v1.03: 葉と中間のディスクを統合した場合は、統合後のファイルが現在の状態のディスク
    folds = {}
    for m in re.finditer(TS + r'    統合後の現在の状態のディスク \((IDE|SCSI) (\d+):(\d+)\): (.*)$', t, re.M):
        folds[(m.group(1), int(m.group(2)), int(m.group(3)))] = m.group(4).strip()
    cur = sorted((ty, n, l, folds.get((ty, n, l), f)) for (ty, n, l, f) in cur)
    for n in nodes:
        nm = n['when'] + ' - ' + n['name']
        n['rname'] = nm[:100]
    return t, nodes, cur_parent, has_marker, cur


def is_back(h):
    # 「チェックポイント N (...) へ戻しました。」(日本語) / "Went back to checkpoint N (...)." (英語)
    return 'へ戻しました' in h or h.startswith('Went back to checkpoint')


def is_unconfirmed(w):
    # v1.04 の Test-RestoreCheckpointTree の「現在の状態の派生元を確認できません」(日本語 / 英語)
    return ('であることを確認できません' in w) or w.startswith('It cannot be confirmed that the current state derives')


def is_parent_unconfirmed(w):
    # v1.05 の Test-RestoreCheckpointTree の「チェックポイント N の親を確認できません」(日本語 / 英語)
    return ('の親を確認できません' in w) or (': its parent cannot be confirmed' in w)


def flags_of(d):
    # シナリオの表示に付ける、モックの規則の印 (+MR: ディスク結合の保留 / +ST<回数|f><P|N>: 表示の遅れ / +SD: ドライブも遅れる / +NW: WMI なし)
    f = ''
    if d.get('merge_rule') and d.get('scenario') != 'mergerule':
        f += '+MR'
    sr = d.get('stale_reads', 0)
    if sr:
        f += '+ST%s%s' % ('f' if sr < 0 else sr, 'N' if d.get('stale_value') == 'Null' else 'P')
    if d.get('stale_drives'):
        f += '+SD'
    if d.get('no_wmi'):
        f += '+NW'
    # v1.05: +LS<回数|f><E|M|D|O|P>[R]: Get-VMSnapshot の一覧の乱れ (E: 空 / M: 欠け / D: 重複 / O: 作成したものが無い / P: 親が値なし。R: 戻る操作の後も)
    la = d.get('list_anomaly', 'None')
    if la and la != 'None' and d.get('list_reads', 0):
        lr = d.get('list_reads', 0)
        f += '+LS%s%s%s' % ('f' if lr < 0 else lr, {'Empty': 'E', 'Missing': 'M', 'Dup': 'D', 'Old': 'O', 'ParentNull': 'P'}.get(la, '?'), 'R' if d.get('list_after_restore') else '')
    return f


def tree_text(d):
    out = []
    for s in d['snapshots']:
        out.append('    %s  <- %s  [%s]' % (s['name'], s['parent_name'], ', '.join('%s %d:%d %s' % (x['type'], x['num'], x['loc'], x['file']) for x in s['drives'])))
    c = d['current']
    out.append('    (現在) <- %s  [%s]' % (c['parent_name'], ', '.join('%s %d:%d %s' % (x['type'], x['num'], x['loc'], x['file']) for x in c['drives'])))
    return '\n'.join(out)


def check(txt, js, v100=False):
    t, nodes, cur_parent, has_marker, cur = parse_expected(txt)
    d = json.load(open(js, encoding='utf-8-sig'))
    sc = d['scenario']
    ng = []
    info = []
    lines = d['lines']
    errs = [(l['pass'], l['sec'], l['text'], e) for l in lines for e in l['errors']]
    if v100:
        print('=== %s / シナリオ %s%s: エラー %d 件' % ('v1.00 形式' if v100 == 'v100' else '表示のみ', sc + flags_of(d), ' (MergeRule)' if d.get('merge_rule') else '', len(errs)))
        for p, s, tx, e in errs:
            print('  [pass %d] (%d) %s\n      -> %s' % (p, s, tx[:120], e.splitlines()[0][:300]))
        print('  結果の木:')
        print(tree_text(d))
        if d.get('merge_pending'):
            print('  ディスク結合の保留: %s' % d['merge_pending'])
        tl = [l for l in lines if l['text'].startswith('Test-RestoreCheckpointTree ')]
        if tl:
            print('  最後の Test-RestoreCheckpointTree: %s' % (tl[-1]['host'] + tl[-1]['warnings']))
        return True
    # --- (4)〜(12) にエラーが無いこと
    for p, s, tx, e in errs:
        if s < 14:
            ng.append('(%d) の行でエラー: %s -> %s' % (s, tx[:80], e[:200]))
    e14 = [(p, tx, e) for p, s, tx, e in errs if s >= 14]
    calls = d.get('calls', [])
    nrestore_calls = sum(1 for c in calls if c.startswith('Restore-VMSnapshot'))
    nckpt_calls = sum(1 for c in calls if c.startswith('Checkpoint-VM'))
    went_back = lambda p: sum(1 for l in lines if l['pass'] == p for h in l['host'] if is_back(h))
    if sc in ('normal', 'twice', 'dup1', 'partial', 'mergerule'):
        for p, tx, e in e14:
            ng.append('想定外のエラー: [pass %d] %s -> %s' % (p, tx[:80], e[:200]))
        if sc == 'normal':
            info.append('戻る操作 %d 回' % nrestore_calls)
    elif sc == 'rerun14':
        # (14) 全体の再実行: エラーは発生せず、作成済みのチェックポイントは警告で飛ばし、VM は動かさない (戻る操作 0 回)
        for p, tx, e in e14:
            ng.append('想定外のエラー: [pass %d] %s -> %s' % (p, tx[:80], e[:200]))
        nskip = sum(1 for l in lines if l['pass'] == 2 and l['text'].startswith('New-RestoreCheckpoint ') and any('既に作成済み' in w for w in l['warnings']))
        if nskip != len(nodes):
            ng.append('2 回目に「既に作成済み」で飛ばしたチェックポイント %d 個 (想定 %d 個)' % (nskip, len(nodes)))
        # v1.04: 2 回目は位置が「不明」から始まるため、現在の状態の行だけが派生元へ戻る (高々 1 回)。作成の行は戻らない
        wb2 = [l for l in lines if l['pass'] == 2 and any(is_back(h) for h in l['host'])]
        for l in wb2:
            if not l['text'].startswith('Set-RestoreCurrentState '):
                ng.append('完成後の再実行で、現在の状態の行以外が戻る操作を行いました: %s' % l['text'][:80])
        if went_back(2) > 1:
            ng.append('完成後の再実行で戻る操作が %d 回行われました (想定 高々 1 回)' % went_back(2))
        info.append('2 回目: 作成済みのため飛ばした %d 個 (警告のみ)、戻る操作 %d 回 (現在の状態の行のみ)' % (nskip, went_back(2)))
    elif sc == 'running':
        # VM が起動中の 1 回目は、作成・接続の行がすべて「停止していません」で中止され (何も変更しない)、停止後の 2 回目で完成する
        p1 = [x for x in e14 if x[0] == 1]
        p2 = [x for x in e14 if x[0] == 2]
        acts = [l for l in lines if l['pass'] == 1 and (l['text'].startswith('New-RestoreCheckpoint ') or l['text'].startswith('Set-RestoreCurrentState '))]
        for l in acts:
            if not any('停止していません' in e for e in l['errors']):
                ng.append('起動中なのに中止されなかった行: %s' % l['text'][:80])
        for p, tx, e in p1:
            if '停止していません' not in e:
                ng.append('1 回目の想定外のエラー: %s -> %s' % (tx[:80], e[:200]))
        if nckpt_calls != len(nodes):
            ng.append('Checkpoint-VM の呼び出し %d 回 (想定 %d 回。起動中に作成された可能性)' % (nckpt_calls, len(nodes)))
        for p, tx, e in p2:
            ng.append('2 回目 (停止後) でエラー: %s -> %s' % (tx[:80], e[:200]))
        info.append('1 回目 (起動中) は %d 行すべて中止' % len(acts))
    elif sc in ('failrestore', 'failcheckpoint'):
        # 失敗を 1 回注入して (14) を実行し、その後 (14) 全体を再実行する。1 回目は注入した失敗と、その後の安全のための中止だけが
        # エラーになり、2 回目はエラー無しで完成すること。
        p1 = [x for x in e14 if x[0] == 1]
        p2 = [x for x in e14 if x[0] == 2]
        injected = any('注入した' in e for p, tx, e in p1)
        if injected:
            if '注入した' not in p1[0][2]:
                ng.append('1 回目の最初のエラーが、注入した失敗ではありません: %s' % (p1[:1],))
            for p, tx, e in p1[1:]:
                if not ('何も変更していません' in e or 'まだ作成されていません' in e):
                    ng.append('失敗後の行のエラーが「何も変更しない」ものではありません: %s -> %s' % (tx[:80], e[:200]))
            t1 = [l for l in lines if l['pass'] == 1 and l['text'].startswith('Test-RestoreCheckpointTree ')]
            if t1 and not any('NG:' in w for w in t1[-1]['warnings']):
                ng.append('失敗後の 1 回目の Test-RestoreCheckpointTree が NG を表示していません')
            info.append('1 回目のエラー %d 件 (注入した失敗とその後の中止)、2 回目の戻る操作 %d 回' % (len(p1), went_back(2)))
        else:
            # v1.04: 失敗の注入は 1 回目の実行の中だけ (hvmock.ps1)。1 回目に戻る操作があったのに注入されていなければ NG
            if sc == 'failrestore' and went_back(1) > 0:
                ng.append('1 回目に戻る操作があるのに、失敗が注入されていません')
            if sc == 'failcheckpoint' and len(nodes) >= 2:
                ng.append('チェックポイントが 2 個以上あるのに、失敗が注入されていません')
            info.append('(%sの無い木のため、失敗は注入されない)' % ('1 回目に戻る操作' if sc == 'failrestore' else '2 個目のチェックポイント'))
            for p, tx, e in p1:
                ng.append('想定外のエラー: [pass 1] %s -> %s' % (tx[:80], e[:200]))
        for p, tx, e in p2:
            ng.append('2 回目 (回復) でエラー: %s -> %s' % (tx[:80], e[:200]))
    # --- 最後の Test-RestoreCheckpointTree が OK
    tl = [l for l in lines if l['text'].startswith('Test-RestoreCheckpointTree ')]
    if nodes:
        if not tl:
            ng.append('Test-RestoreCheckpointTree の行がありません')
        elif not any(h.startswith('OK:') for h in tl[-1]['host']):
            w = tl[-1]['warnings']
            unc = [x for x in w if is_unconfirmed(x)]
            others = [x for x in w if x not in unc and not x.startswith('NG:')]
            last = [c for c in calls if c.startswith('Restore-VMSnapshot') or c.startswith('Checkpoint-VM')]
            punc = [x for x in others if is_parent_unconfirmed(x)]
            if d.get('stale_reads', 0) < 0 and d.get('no_wmi') and last and last[-1].startswith('Restore-VMSnapshot') and len(unc) == 1 and not others:
                info.append('Get-VM の表示が更新されず WMI も使えないため、最後の確認は派生元を「確認できません」(想定どおり。実際の位置はモックの状態で照合)')
            elif d.get('list_anomaly') == 'ParentNull' and d.get('list_reads', 0) < 0 and d.get('no_wmi') and not unc and len(punc) == 1 and len(others) == 1:
                # v1.05: 最も新しいチェックポイントの親が一覧で常に値なしで WMI も使えない環境では、そのチェックポイントの親だけを「確認できません」とする
                info.append('一覧で親が値なしのままで WMI も使えないため、最後の確認は 1 個のチェックポイントの親を「確認できません」(想定どおり。実際の親はモックの状態で照合)')
            else:
                ng.append('最後の Test-RestoreCheckpointTree が OK ではありません: %s' % (w,))
    # --- 木・ディスクの照合
    snaps = d['snapshots']
    by_name = {}
    for s in snaps:
        by_name.setdefault(s['name'], []).append(s)
    if len(snaps) != len(nodes):
        ng.append('チェックポイントの数 %d (元 %d)' % (len(snaps), len(nodes)))
    roots = [n for n in nodes if n['parent'] is None]
    for n in nodes:
        lst = by_name.get(n['rname'], [])
        if len(lst) != 1:
            ng.append('「%s」が %d 個' % (n['rname'], len(lst)))
            continue
        s = lst[0]
        files = sorted(x['file'] for x in s['drives'])
        if files != n['disks']:
            ng.append('「%s」のディスクが不一致: %s (元 %s)' % (n['rname'], files, n['disks']))
        if not all(x['in_workdir'] for x in s['drives']):
            ng.append('「%s」のディスクが作業ディレクトリ外' % n['rname'])
        if n['parent'] is not None:
            want = nodes[n['parent']]['rname']
            if s['parent_name'] != want:
                ng.append('「%s」の親が不一致: %s (元 %s)' % (n['rname'], s['parent_name'], want))
        elif n is roots[0]:
            if s['parent_name'] is not None:
                ng.append('最初の根「%s」に親があります: %s' % (n['rname'], s['parent_name']))
        else:
            info.append('2 つ目以降の根「%s」は「%s」の子 (Hyper-V の制約)' % (n['rname'], s['parent_name']))
    c = d['current']
    if nodes:
        if has_marker and cur_parent is not None:
            want = nodes[cur_parent]['rname']
            if c['parent_name'] != want:
                ng.append('現在の状態の派生元が不一致: %s (元 %s)' % (c['parent_name'], want))
        else:
            info.append('元の現在の状態は親なし。再作成では「%s」から派生 (Hyper-V の制約)' % c['parent_name'])
    got_cur = sorted((x['type'], x['num'], x['loc'], x['file']) for x in c['drives'])
    want_cur = [tuple(x) for x in cur]
    if got_cur != want_cur:
        ng.append('現在のディスクが不一致: %s (元 %s)' % (got_cur, want_cur))
    if d['files_before'] != d['files_after']:
        lost = sorted(set(d['files_before']) - set(d['files_after']))
        extra = sorted(set(d['files_after']) - set(d['files_before']))
        ng.append('ファイルの増減: 消えた %s / 残った %s' % (lost, extra))
    for x in d['notes']:
        ng.append('モックの注記: %s' % x)
    if d.get('merge_pending'):
        ng.append('ディスク結合の保留が発生 (チェックポイントの無い VM に差分ディスクを接続): %s' % d['merge_pending'])
    if d['vm_count'] != 1:
        ng.append('VM の数 %d' % d['vm_count'])
    ok = not ng
    vm = re.sub(r'^.*/', '', txt)
    scl = sc + flags_of(d)
    if d.get('stale_reads', 0) or d.get('no_wmi'):
        info.append('Get-VM の古い表示 %d 回 / ドライブの古い表示 %d 回 / 待ち %.0f 秒 / WMI %d 回' % (d.get('stale_hits', 0), d.get('stale_drive_hits', 0), d.get('slept', 0), d.get('wmi_calls', 0)))
    la = d.get('list_anomaly', 'None')
    if la and la != 'None' and d.get('list_reads', 0):
        info.append('一覧の乱れ %d 回 (Get-VMSnapshot %d 回中) / 待ち %.0f 秒 / WMI %d 回' % (d.get('list_hits', 0), d.get('list_calls', 0), d.get('slept', 0), d.get('wmi_calls', 0)))
        if d.get('list_hits', 0) == 0 and len(nodes) > 0:
            ng.append('一覧の乱れが一度も発生していません (モックの規則が働いていない)')
            ok = False
    print('MOCK %s %-20s %s  (チェックポイント %d 個%s)' % ('OK' if ok else 'NG', scl, vm, len(nodes), ('; ' + '; '.join(info)) if info else ''))
    for x in ng:
        print('    NG: ' + x)
    return ok


if __name__ == '__main__':
    a = sys.argv[1:]
    v100 = False
    if a and a[0] in ('--v100', '--show'):
        v100 = a[0][2:]
        a = a[1:]
    txt = a[0]
    allok = True
    for js in a[1:]:
        allok = check(txt, js, v100) and allok
    sys.exit(0 if allok else 1)
