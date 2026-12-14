#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (本体には含めない。開発時の検証記録として ai_logs に同梱): hvmock.ps1 の結果 (JSON) の最後のネットワークアダプターを、
# サンプルの元の VM 構成から本体とは別の実装 (nic_expect.py) で読んだ期待値と照合する (v1.07)。
#
#   nic_check.py EXPECT.json TXT JSON [JSON ...]
#   (環境変数 NICMAP = '旧パターン=新しい名前|...' で、--nwreplace と同じ読み替え (* と ? のワイルドカード・大文字小文字の区別なし・最初に一致した規則) を
#    期待値の接続先に適用する。表示は日本語・英語のどちらの出力にも対応する。同じ VM 名の期待値が複数 (状態・バックアップごと) あり、
#    アダプターが異なる場合は、いずれかに一致すれば OK)
#
# 確認すること (モックの注入 (-NicWmi / -NicListDelay / -NicIdMismatch / -NoWmi / シナリオ rerun5) ごと):
#   成功系 (Ok / Job / 表示の遅れ / Id の不一致 / (5) の再実行):
#     - 合成アダプターの (識別子, MAC, 接続先) の集合が元の構成と一致する (識別子は大文字小文字を区別しない)。重複が無い
#     - レガシーアダプターの (MAC, 接続先) が元の構成の ethernet_cardN の順と一致する ((5) の再実行では 2 回分。従来どおり重複する)
#     - 各アダプターの VLAN・MAC スプーフィング・デバイスの名前付けが、テキストでそのアダプターの変数 ($nicN) に対して指定したものと一致する
#       (作成の関数が返したオブジェクトが正しいアダプターであること)
#     - (5) の行にエラー・警告が無く、Test-RestoreNetworkAdapterId が毎回 OK を表示する
#   代替系 (Fail / JobFail / Throw / -NoWmi): 合成アダプターは (MAC, 接続先) が一致し、識別子は元と異なる (Add-VMNetworkAdapter で作成)。
#     作成の行ごとに「代わりに Add-VMNetworkAdapter」の警告が 1 件あり、エラーは無い。確認の行は NG (WMI なしは「確認できません」) を表示する
#   IgnoreVsi: 合成アダプターは WMI で作成されるが識別子は元と異なる。作成の行に「確認できません」の警告、確認の行は NG
#   JobPending: 合成アダプターは作成されない。作成の行に「特定できません」の警告。エラーは合成アダプターの変数を使う行の「値なし」だけ。確認の行は NG
import json
import os
import re
import sys

# 表示の判定に使う文字列 (日本語, 英語)
KEY = {
    'fallback': ('代わりに Add-VMNetworkAdapter', 'It is created with Add-VMNetworkAdapter instead'),
    'ignore': ('確認できません (作成後に', 'cannot be confirmed that the original identifier was set'),
    'pending': ('特定できません', 'could not be identified with Get-VMNetworkAdapter'),
    'nowmi': ('WMI で確認できません', 'cannot be checked with WMI'),
    'exists': ('作成済みです', 'already exists (it is not created again)'),
    'made': ('元の識別子で作成しました', 'was created with the original identifier'),
}


def has(texts, key):
    return any(k in t for t in texts for k in KEY[key])


def nicmap_rules():
    rules = []
    for part in os.environ.get('NICMAP', '').split('|'):
        if '=' in part:
            o, n = part.split('=', 1)
            rx = ''.join('.*' if ch == '*' else '.' if ch == '?' else re.escape(ch) for ch in o)
            rules.append((re.compile(rx, re.I | re.S), n))
    return rules


def mapsw(name, rules):
    if not name:
        return name
    for rx, n in rules:
        if rx.fullmatch(name):
            return n
    return name


def read_txt(p):
    raw = open(p, 'rb').read()
    t = raw[3:].decode('utf-8') if raw[:3] == b'\xef\xbb\xbf' else raw.decode('utf-8')
    return t.replace('\r\n', '\n').split('\n')


def ps_args(line):
    # -Name 値 / -Switch の組 (値は '...' または空白までの語)
    out = {}
    for m in re.finditer(r"\s-(\w+)(?:\s+('(?:[^']|'')*'|[^\s'-][^\s]*))?", line):
        k, v = m.group(1), m.group(2)
        if v is None:
            out[k] = 'True'
        else:
            out[k] = v[1:-1].replace("''", "'") if v.startswith("'") else v
    return out


def text_plan(lines):
    # $nicN の作成の行と、その変数に対する後続の設定 (VLAN / スプーフィング / 名前付け / 接続先)
    plan = {}
    order = []
    for l in lines:
        m = re.match(r"^(\$nic\d+) = (Add-RestoreNetworkAdapter|Add-VMNetworkAdapter) (.*)$", l)
        if m:
            a = ps_args(' ' + m.group(3))
            v = m.group(1)
            plan[v] = dict(var=v, wmi=m.group(2) == 'Add-RestoreNetworkAdapter', legacy=a.get('IsLegacy') == '$true',
                           vsi=a.get('Id', '').lower(), mac=(a.get('Mac') or a.get('StaticMacAddress') or '').upper(), vlan=None, spoofing=None,
                           device_naming=a.get('DeviceNaming'), switch=None)
            order.append(v)
            continue
        m = re.match(r"^(Connect-VMNetworkAdapter|Set-VMNetworkAdapter|Set-VMNetworkAdapterVlan) -VMNetworkAdapter (\$nic\d+)(.*)$", l)
        if m and m.group(2) in plan:
            a = ps_args(m.group(3))
            p = plan[m.group(2)]
            if m.group(1) == 'Connect-VMNetworkAdapter':
                p['switch'] = a.get('SwitchName')
            elif m.group(1) == 'Set-VMNetworkAdapterVlan':
                p['vlan'] = ';'.join('%s=%s' % (k, a[k]) for k in sorted(a))
            else:
                if 'MacAddressSpoofing' in a:
                    p['spoofing'] = a['MacAddressSpoofing']
                if 'DeviceNaming' in a:
                    p['device_naming'] = a['DeviceNaming']
    return [plan[v] for v in order]


def check(expect, txt, js):
    # 同じ VM 名の期待値 (アダプターの構成が異なるもの) のそれぞれで照合し、NG の最も少ないものを結果とする
    lines = read_txt(txt)
    vm = None
    for l in lines:
        m = re.match(r"^\$vm = New-VM -Name '((?:[^']|'')*)'", l)
        if m:
            vm = m.group(1).replace("''", "'")
            break
    exp_list = expect.get(vm) or []
    keyf = lambda e: json.dumps([sorted((x['vsi'], x['mac'], x['switch']) for x in e['synthetic']), [(x['mac'], x['switch']) for x in e['legacy']]])
    uniq = {}
    for e in exp_list:
        uniq.setdefault(keyf(e), e)
    if not uniq:
        return False, ['期待値がありません (VM 名 %s)' % vm], []
    best = None
    for e in uniq.values():
        r = check1(e, lines, js)
        if best is None or len(r[1]) < len(best[1]):
            best = r
    if len(uniq) > 1:
        best[2].append('期待値 %d 通り (状態・バックアップによりアダプターが異なる) のうち最も一致するもので照合' % len(uniq))
    return best


def check1(exp, lines, js):
    d = json.load(open(js, encoding='utf-8-sig'))
    ng, info = [], []
    rules = nicmap_rules()
    exp = dict(synthetic=[dict(x, switch=mapsw(x['switch'], rules)) for x in exp['synthetic']], legacy=[dict(x, switch=mapsw(x['switch'], rules)) for x in exp['legacy']])
    gen2 = any(re.search(r'-Generation 2\b', l) for l in lines if l.startswith('$vm = New-VM '))
    esyn = exp['synthetic']
    eleg = [] if gen2 else exp['legacy']
    plan = text_plan(lines)
    mode = d.get('nic_wmi', 'Ok')
    nowmi = bool(d.get('no_wmi'))
    sc = d['scenario']
    cls = 'ok'
    if nowmi or mode in ('Fail', 'JobFail', 'Throw'):
        cls = 'fallback'
    elif mode == 'IgnoreVsi':
        cls = 'ignore'
    elif mode == 'JobPending':
        cls = 'pending'
    nics = d['nics']
    gsyn = [n for n in nics if not n['legacy']]
    gleg = [n for n in nics if n['legacy']]
    evsi = set(x['vsi'] for x in esyn)
    # --- 合成アダプター
    if cls == 'ok':
        got = sorted(((n['vsi'] or '').lower(), n['mac'] if not n['dynamic'] else '', n['switch']) for n in gsyn)
        want = sorted((x['vsi'], x['mac'], x['switch']) for x in esyn)
        if got != want:
            ng.append('合成アダプター (識別子, MAC, 接続先) が不一致: %s (元 %s)' % (got, want))
        if any(n['via'] != 'wmi' for n in gsyn):
            ng.append('WMI 以外で作成された合成アダプターがあります: %s' % [n['name'] for n in gsyn if n['via'] != 'wmi'])
    elif cls in ('fallback', 'ignore'):
        got = sorted((n['mac'] if not n['dynamic'] else '', n['switch']) for n in gsyn)
        want = sorted((x['mac'], x['switch']) for x in esyn)
        if got != want:
            ng.append('合成アダプター (MAC, 接続先) が不一致: %s (元 %s)' % (got, want))
        if any((n['vsi'] or '').lower() in evsi for n in gsyn):
            ng.append('代替の作成なのに元の識別子のアダプターがあります')
        via = 'wmi' if cls == 'ignore' else 'cmdlet'
        if any(n['via'] != via for n in gsyn):
            ng.append('合成アダプターの作成方法が %s ではありません' % via)
    elif cls == 'pending':
        if gsyn:
            ng.append('完了しない作成なのに合成アダプターがあります: %d 個' % len(gsyn))
    # --- レガシーアダプター
    gl = [(n['mac'] if not n['dynamic'] else '', n['switch']) for n in gleg]
    wl = [(x['mac'], x['switch']) for x in eleg]
    if sc == 'rerun5':
        wl = wl + wl
    if gl != wl:
        ng.append('レガシーアダプター (MAC, 接続先) が不一致: %s (元 %s)' % (gl, wl))
    # --- 変数ごとの設定 (正しいアダプターに適用されたか)
    used = set()
    for p in plan:
        if p['wmi'] and cls == 'pending':
            continue
        cand = []
        for i, n in enumerate(nics):
            if i in used or n['legacy'] != p['legacy']:
                continue
            if p['wmi'] and cls == 'ok':
                if (n['vsi'] or '').lower() == p['vsi']:
                    cand.append(i)
            elif p['mac']:
                if n['mac'] == p['mac']:
                    cand.append(i)
        if not cand:
            ng.append('%s に対応するアダプターがありません' % p['var'])
            continue
        i = cand[0]
        used.add(i)
        n = nics[i]
        for k in ('vlan', 'spoofing', 'device_naming', 'switch'):
            if (n[k] or None) != (p[k] or None):
                ng.append('%s の %s が不一致: %s (テキスト %s)' % (p['var'], k, n[k], p[k]))
    # --- 行のエラー・警告
    sec5 = [l for l in d['lines'] if l['sec'] == 5]
    adds = [l for l in sec5 if l['text'].split(' = ')[-1].startswith('Add-RestoreNetworkAdapter ')]
    tests = [l for l in d['lines'] if l['text'].startswith('Test-RestoreNetworkAdapterId ')]
    synvars = set(p['var'] for p in plan if p['wmi'])
    for l in sec5:
        for e in l['errors']:
            if cls == 'pending' and any(re.search(re.escape(v) + r'\b', l['text']) for v in synvars) and 'null' in e:
                continue
            ng.append('(5) の行でエラー: %s -> %s' % (l['text'][:70], e[:160]))
    if cls == 'ok':
        for l in sec5:
            for w in l['warnings']:
                ng.append('(5) の行で警告: %s -> %s' % (l['text'][:70], w[:160]))
        for l in tests:
            if not any(h.startswith('OK:') for h in l['host']) or l['warnings']:
                ng.append('Test-RestoreNetworkAdapterId が OK ではありません: %s' % (l['warnings'][:3],))
        for l in adds:
            if l['pass'] == 1 and not has(l['host'], 'made'):
                ng.append('作成の行が「元の識別子で作成しました」を表示していません: %s' % (l['host'] + l['warnings'])[:2])
        if sc == 'rerun5':
            again = sum(1 for l in adds if l['pass'] == 2 and has(l['host'], 'exists'))
            if again != len(adds) // 2:
                ng.append('(5) の再実行で「作成済み」と表示した行 %d (想定 %d)' % (again, len(adds) // 2))
            info.append('(5) の再実行: 合成アダプター %d 個は作成済みとして重複させず、レガシー %d 個は従来どおり重複' % (again, len(eleg)))
    else:
        for l in adds:
            if len(l['warnings']) != 1 or not has(l['warnings'], cls):
                ng.append('作成の行の警告が想定と異なります (%s): %s' % (KEY[cls][0], [w[:100] for w in l['warnings']]))
        for l in tests:
            if not (has(l['warnings'], 'nowmi') if nowmi else any(w.startswith('NG:') for w in l['warnings'])):
                ng.append('Test-RestoreNetworkAdapterId が %s を表示していません: %s' % ('WMI で確認できません' if nowmi else 'NG', [w[:80] for w in l['warnings']]))
    if not tests and esyn:
        ng.append('Test-RestoreNetworkAdapterId の行がありません')
    for x in d.get('notes', []):
        if '識別子' in x:
            ng.append('モックの注記: %s' % x)
    nadd = d.get('nic_add_calls', 0)
    if cls == 'ok' and nadd != len(esyn):
        ng.append('AddResourceSettings の呼び出し %d 回 (想定 %d 回)' % (nadd, len(esyn)))
    info.append('合成 %d 個 (%s)、レガシー %d 個' % (len(gsyn), cls, len(gleg)))
    return not ng, ng, info


def main():
    expect = json.load(open(sys.argv[1], encoding='utf-8'))
    txt = sys.argv[2]
    allok = True
    for js in sys.argv[3:]:
        ok, ng, info = check(expect, txt, js)
        d = json.load(open(js, encoding='utf-8-sig'))
        tag = '%s/%s%s%s%s' % (d['scenario'], d.get('nic_wmi'), ' nowmi' if d.get('no_wmi') else '', ' delay%d' % d['nic_list_delay'] if d.get('nic_list_delay') else '', ' idmis' if d.get('nic_id_mismatch') else '')
        print('%s %s %s: %s' % ('NICOK' if ok else 'NICNG', re.sub(r'^.*/', '', txt), tag, '; '.join(info)))
        for x in ng:
            print('    NG: ' + x)
        allok = allok and ok
    return 0 if allok else 1


sys.exit(main())
