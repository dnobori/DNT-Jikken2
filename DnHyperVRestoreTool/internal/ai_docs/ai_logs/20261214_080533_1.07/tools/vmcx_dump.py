#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# VMCX (HyperVStorage 0x400) の簡易ダンプ (解析用プロトタイプ, 独自実装)
# 検証専用 (本体には含めない。開発時の検証記録として ai_logs に同梱): v1.00 の形式解析で作成した、本体 (C#) とは別の実装の VMCX の表示ツール。
# v1.07 では nic_expect.py が VMCX の構成のネットワークアダプターを読むのに使う。 使い方: vmcx_dump.py [-m] [-f] <構成.vmcx> ...
import struct, sys

FULL = 64
def u16(b, o): return struct.unpack_from('<H', b, o)[0]
def u32(b, o): return struct.unpack_from('<I', b, o)[0]
def u64(b, o): return struct.unpack_from('<Q', b, o)[0]

def parse(path, show_meta=False):
    data = open(path, 'rb').read()
    hdrs = []
    for ho in (0, 0x1000):
        sig = u32(data, ho); seq = u16(data, ho+8); ver = u32(data, ho+10)
        align = u32(data, ho+22); rlo = u64(data, ho+26); rls = u64(data, ho+34); hs = u32(data, ho+42)
        hdrs.append((seq, ho, sig, ver, align, rlo, rls, hs))
    hdr = max(hdrs)
    if show_meta:
        print('# headers', [tuple(hex(x) for x in h) for h in hdrs])
    seq, ho, sig, ver, align, rlo, rls, hs = hdr
    # replay log
    rsig = u32(data, rlo); rnum = u32(data, rlo+8)
    if show_meta: print('# replaylog sig=%x num=%d' % (rsig, rnum))
    # object table
    ot = 0x2000
    osig = u32(data, ot); onum = u32(data, ot+4)
    if show_meta: print('# objtable sig=%x num=%d' % (osig, onum))
    tables = {}
    fileobjs = {}
    for i in range(onum):
        e = ot + 8 + i*18
        typ = data[e]; off = u64(data, e+5); size = u32(data, e+13); alloc = data[e+17]
        if show_meta: print('#  obj type=%d off=%x size=%x alloc=%d' % (typ, off, size, alloc))
        if not alloc: continue
        if typ == 2:
            raw = data[off:off+size]
            ksig = u16(raw, 0); idx = u16(raw, 2); kseq = u16(raw, 4)
            tables.setdefault(idx, []).append((kseq, off, raw))
        elif typ == 3:
            fileobjs[off] = size
    entries = {}
    for idx, lst in tables.items():
        lst.sort(reverse=True)
        kseq, off, raw = lst[0]
        p = 10
        while p + 21 <= len(raw):
            t = u16(raw, p); sz = u32(raw, p+2)
            if sz == 0: break
            pti = u16(raw, p+6); po = u32(raw, p+8); ins = u32(raw, p+16); do = raw[p+20]
            body = raw[p+21:p+sz]
            entries[(idx, p)] = dict(type=t & 0xff, flags=t >> 8, pti=pti, po=po, body=body, do=do, ins=ins, children=[])
            p += sz
    roots = []
    for k, e in entries.items():
        if e['type'] == 1: continue
        e['key'] = e['body'][:e['do']-1].decode('utf-8', 'replace')
        if e['pti'] == 0: roots.append(e)
        else:
            par = entries.get((e['pti'], e['po']))
            if par is None: print('# orphan', k, e['key']); continue
            par['children'].append(e)
    def val(e):
        t = e['type']; d = e['body'][e['do']:]
        if e['flags'] & 1:
            size, off = struct.unpack_from('<IQ', d, 0)
            d2 = data[off:off+size]
            if t == 6: return 'S(fo):' + d2.decode('utf-16-le', 'replace')
            return 'A(fo,%d):%s' % (size, d2[:FULL].hex())
        if t == 3: return 'I:%d' % struct.unpack_from('<q', d, 0)[0]
        if t == 4: return 'U:%d' % struct.unpack_from('<Q', d, 0)[0]
        if t == 5: return 'D:%r' % struct.unpack_from('<d', d, 0)[0]
        if t == 6:
            n = u32(d, 0); return 'S:' + d[4:4+n].decode('utf-16-le', 'replace').rstrip('\0')
        if t == 7:
            n = u32(d, 0); b = d[4:4+n]
            return 'A(%d):%s' % (n, b.hex() if n <= FULL else b[:FULL].hex() + '...')
        if t == 8: return 'B:%d' % u32(d, 0)
        return 'T%d?' % t
    def walk(e, path, depth):
        if e['type'] == 9:
            for c in sorted(e['children'], key=lambda x: x['ins']):
                walk(c, path + '/' + c['key'], depth+1)
        else:
            print('%s = %s' % (path, val(e)))
    for r in sorted(roots, key=lambda x: x['ins']):
        walk(r, r['key'], 0)

if __name__ == '__main__':
    meta = '-m' in sys.argv
    if '-f' in sys.argv: FULL = 400
    for p in sys.argv[1:]:
        if p in ('-m', '-f'): continue
        print('######', p)
        parse(p, meta)
