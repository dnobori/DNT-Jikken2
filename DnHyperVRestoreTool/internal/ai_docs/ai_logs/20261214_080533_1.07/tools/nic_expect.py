#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (本体には含めない。開発時の検証記録として ai_logs に同梱): サンプルの Export の VM 構成 (XML / VMCX。本体とは別の実装で読む) から、
# 各 VM 名・状態のネットワークアダプター (合成: 識別子 ChannelInstanceGuid・MAC・接続先 / レガシー: ethernet_cardN の順の MAC・接続先) を JSON に出力する。
#   nic_expect.py <サンプルの最上位> <vmcx_dump.py> [wbadmin のバックアップのマウント先 ...] > expect.json
#   (Export は <最上位>/*_Exports/<状態>/<VM>/Virtual Machines/、wbadmin は マウント先の下の Virtual Machines の構成を読む。VM 名は構成の properties/name)
import base64, json, os, re, subprocess, sys
import xml.etree.ElementTree as ET

SYN = '2fc216b0-d2e2-4967-9b6d-b8a5c9ca2778'
LEG = '718032da-6efb-4ef4-8152-9a2fbda945bf'

def flat_xml(path):
    raw = open(path, 'rb').read()
    t = raw.decode('utf-16') if raw[:2] in (b'\xff\xfe', b'\xfe\xff') else raw.decode('utf-8-sig')
    t = re.sub(r'^<\?xml[^>]*\?>', '', t.lstrip())
    root = ET.fromstring(t)
    out = {}
    def walk(e, p):
        kids = list(e)
        if not kids:
            ty = e.get('type', '')
            v = (e.text or '').strip()
            if ty == 'bytes':
                b = base64.b64decode(''.join(v.split())) if v else b''
                v = b.hex().upper()
            out.setdefault(p.lower(), v)
            return
        for k in kids:
            walk(k, p + '/' + k.tag)
    walk(root, root.tag)
    return out

def flat_vmcx(path, dumper):
    r = subprocess.run([sys.executable, '-I', dumper, path], capture_output=True, check=True)
    out = {}
    for line in r.stdout.decode('utf-8', 'replace').splitlines():
        m = re.match(r'^(\S.*?) = ([A-Z])(?:\((?:fo,)?\d+\))?:(.*)$', line)
        if not m:
            continue
        p, ty, v = m.group(1), m.group(2), m.group(3)
        if ty == 'A':
            v = v.upper()
        elif ty == 'B':
            v = 'True' if v == '1' else 'False'
        out.setdefault(p.lower(), v)
    return out

def mac12(v):
    v = re.sub(r'[^0-9A-Fa-f]', '', v or '').upper()
    return v if len(v) == 12 else ''

def nics(f):
    man = {}
    for k, v in f.items():
        m = re.match(r'^configuration/manifest/(vdev\d+)/(device|instance)$', k)
        if m:
            man.setdefault(m.group(1), {})[m.group(2)] = v.lower()
    syn, leg = [], []
    for vd in sorted(man, key=lambda x: int(x[4:])):
        if man[vd].get('device') != SYN:
            continue
        b = 'configuration/_%s_/' % man[vd]['instance']
        if b + 'channelinstanceguid' not in f:
            continue
        conn = any(k.startswith(b + 'connection/') for k in f)
        connected = f.get(b + 'isconnected', 'True') != 'False' and conn
        sw = f.get(b + 'connection/altswitchname', '') if connected else ''
        syn.append(dict(vsi=f[b + 'channelinstanceguid'].lower(), mac=mac12(f.get(b + 'macaddress', '')), static=f.get(b + 'macaddressisstatic') == 'True',
                        name=f.get(b + 'friendlyname', ''), switch=sw or None))
    for i in range(16):
        b = 'configuration/_%s_/ethernet_card%d/' % (LEG, i)
        if not any(k.startswith(b) for k in f):
            continue
        conn = any(k.startswith(b + 'connection/') for k in f)
        connected = f.get(b + 'isconnected', 'True') != 'False' and conn
        sw = f.get(b + 'connection/altswitchname', '') if connected else ''
        leg.append(dict(index=i, mac=mac12(f.get(b + 'mac_address', '')), static=f.get(b + 'mac_address_is_static') == 'True', name=f.get(b + 'friendly_name', ''), switch=sw or None))
    return syn, leg

def read_conf(p, dumper):
    if p.lower().endswith('.xml'):
        return flat_xml(p)
    if p.lower().endswith('.vmcx'):
        return flat_vmcx(p, dumper)
    return None


def main():
    top, dumper = sys.argv[1], sys.argv[2]
    res = {}
    for d in sorted(os.listdir(top)):
        if not d.endswith('_Exports'):
            continue
        for st in sorted(os.listdir(os.path.join(top, d))):
            for vm in sorted(os.listdir(os.path.join(top, d, st))):
                vmdir = os.path.join(top, d, st, vm, 'Virtual Machines')
                if not os.path.isdir(vmdir):
                    continue
                for fn in sorted(os.listdir(vmdir)):
                    f = read_conf(os.path.join(vmdir, fn), dumper)
                    if f is None:
                        continue
                    syn, leg = nics(f)
                    res.setdefault(f.get('configuration/properties/name', vm), []).append(dict(source=d + '/' + st, synthetic=syn, legacy=leg))
    for root in sys.argv[3:]:
        for dp, dns, fns in sorted(os.walk(root)):
            dns.sort()
            if os.path.basename(dp) != 'Virtual Machines':
                continue
            for fn in sorted(fns):
                f = read_conf(os.path.join(dp, fn), dumper)
                if f is None or 'configuration/properties/name' not in f:
                    continue
                syn, leg = nics(f)
                res.setdefault(f['configuration/properties/name'], []).append(dict(source='wbadmin:' + os.path.relpath(dp, root), synthetic=syn, legacy=leg))
    json.dump(res, sys.stdout, ensure_ascii=False, indent=1)


main()
