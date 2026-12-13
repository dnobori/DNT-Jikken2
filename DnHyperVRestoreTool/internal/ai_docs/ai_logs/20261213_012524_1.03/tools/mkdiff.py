#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (配布物の本体には含めない。開発時の検証記録として ai_logs に同梱):
# MS-VHDX に従って、親付きの差分 VHDX を独立に作成する (本体の C# 実装とは別の、最小限の実装)。
# v1.03 の「現在の状態の葉と中間のディスクの統合」(VhdxFold) を、データのある層で試験するためのテスト用の層を作る。
#
#   mkdiff.py OUT_PATH PARENT_PATH BLOCK_SIZE SPEC_JSON LAYER_ID
#
# SPEC_JSON: {"<この層のブロック番号>": {"type": 種類, "sectors": [[a, b], ...]}, ...}
#   full           ブロック全体にデータ (FULLY_PRESENT)
#   partial        sectors (ブロック内のセクタ番号の半開区間 [a, b) のリスト) だけにデータ (PARTIALLY_PRESENT + セクタビットマップ)。
#                  存在しないセクタの位置には、ごみ (0xEE) を書いておく (読み手がそれを使わないことの確認)
#   zero / undefined / unmapped   それぞれ PAYLOAD_BLOCK_ZERO / UNDEFINED / UNMAPPED (FileOffsetMB = 0)
#   unmapped_stale UNMAPPED だが、FileOffsetMB にごみ (0xDD) のブロックを指させる (内容が使われないことの確認)
# データの内容は、セクタごとに (LAYER_ID, 仮想セクタ番号) を 16 バイト単位で繰り返したもの (どの層のどのセクタか判別できる)。
# ログは空 (LogGuid = 0)。親ロケータは parent_linkage (親の DataWriteGuid)・relative_path・absolute_win32_path。
import json
import os
import struct
import sys
import uuid

# vhdxtool.py (v1.00 の ai_logs/20261212_121348_1.00/tools/ に同梱) を読み込む
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '20261212_121348_1.00', 'tools'))
import vhdxtool  # noqa: E402  (crc32c のみ使用)

MB = 1 << 20
KB = 1 << 10
G_BAT = '2dc27766-f623-4200-9d64-115e9bfd4a08'
G_META = '8b7ca206-4790-4b9a-b8fe-575f050f886e'
G_FILEPARAM = 'caa16737-fa36-4d43-b3b6-33f0aa44e76b'
G_VSIZE = '2fa54224-cd1b-4876-b211-5dbed83bf4b8'
G_PAGE83 = 'beca12ab-b2e6-4523-93ef-c309e000c746'
G_LSS = '8141bf1d-a96f-4709-ba47-f233a8faab5f'
G_PSS = 'cda348c7-445d-4471-9cc9-e9885251c556'
G_PLOC = 'a8d35f2d-b30b-454d-abf7-d3d84834ab0c'
G_PLOC_TYPE = 'b04aefb7-d19e-4a81-b789-25b8e9445913'


def gb(s):
    return uuid.UUID(s).bytes_le


def parent_info(p):
    """親の現在のヘッダの DataWriteGuid と、仮想サイズ・論理/物理セクタサイズ・Page83 を読む。"""
    with open(p, 'rb') as f:
        def rd(o, n):
            f.seek(o)
            return f.read(n)
        hs = []
        for off in (64 * KB, 128 * KB):
            h = rd(off, 4096)
            if h[0:4] == b'head':
                hs.append((struct.unpack_from('<Q', h, 8)[0], h))
        h = max(hs)[1]
        if h[48:64] != bytes(16):
            raise ValueError('parent has a pending log: ' + p)
        dw = uuid.UUID(bytes_le=h[32:48])
        r = rd(192 * KB, 64 * KB)
        cnt = struct.unpack_from('<I', r, 8)[0]
        meta_off = None
        for k in range(cnt):
            e = r[16 + 32 * k:48 + 32 * k]
            if str(uuid.UUID(bytes_le=e[0:16])) == G_META:
                meta_off = struct.unpack_from('<Q', e, 16)[0]
        m = rd(meta_off, 64 * KB)
        n = struct.unpack_from('<H', m, 10)[0]
        items = {}
        for k in range(n):
            e = m[32 + 32 * k:64 + 32 * k]
            gid = str(uuid.UUID(bytes_le=e[0:16]))
            off, ln = struct.unpack_from('<II', e, 16)
            items[gid] = rd(meta_off + off, ln)
    return dict(data_write=dw, vsize=struct.unpack_from('<Q', items[G_VSIZE])[0], lss=struct.unpack_from('<I', items[G_LSS])[0],
                pss=struct.unpack_from('<I', items[G_PSS])[0], page83=items[G_PAGE83][:16])


def header(seq, fw, dw):
    h = bytearray(4096)
    h[0:4] = b'head'
    struct.pack_into('<Q', h, 8, seq)
    h[16:32] = fw.bytes_le
    h[32:48] = dw.bytes_le
    # LogGuid (48..63) は 0、LogVersion 0、Version 1、LogLength 1 MB、LogOffset 1 MB
    struct.pack_into('<HHIQ', h, 64, 0, 1, MB, MB)
    struct.pack_into('<I', h, 4, vhdxtool.crc32c(bytes(h)))
    return bytes(h)


def region_table(bat_off, bat_len):
    r = bytearray(64 * KB)
    r[0:4] = b'regi'
    struct.pack_into('<I', r, 8, 2)
    for i, (g, o, ln) in enumerate(((G_BAT, bat_off, bat_len), (G_META, 2 * MB, MB))):
        e = 16 + 32 * i
        r[e:e + 16] = gb(g)
        struct.pack_into('<QII', r, e + 16, o, ln, 1)
    struct.pack_into('<I', r, 4, vhdxtool.crc32c(bytes(r)))
    return bytes(r)


def locator(kv):
    hdr = bytearray(20)
    hdr[0:16] = gb(G_PLOC_TYPE)
    struct.pack_into('<HH', hdr, 16, 0, len(kv))
    ents = bytearray()
    data = bytearray()
    base = 20 + 12 * len(kv)
    for k, v in kv:
        kb = k.encode('utf-16-le')
        vb = v.encode('utf-16-le')
        ko = base + len(data)
        data += kb
        vo = base + len(data)
        data += vb
        ents += struct.pack('<IIHH', ko, vo, len(kb), len(vb))
    return bytes(hdr + ents + data)


def metadata(block_size, pi, parent_name):
    m = bytearray(MB)
    m[0:8] = b'metadata'
    items = [
        (G_FILEPARAM, struct.pack('<II', block_size, 2), 4),      # HasParent
        (G_VSIZE, struct.pack('<Q', pi['vsize']), 6),
        (G_LSS, struct.pack('<I', pi['lss']), 6),
        (G_PSS, struct.pack('<I', pi['pss']), 6),
        (G_PAGE83, pi['page83'], 6),
        (G_PLOC, locator([('parent_linkage', '{%s}' % pi['data_write']), ('relative_path', '.\\' + parent_name),
                          ('absolute_win32_path', 'E:\\VM\\VHD\\' + parent_name)]), 4),
    ]
    struct.pack_into('<H', m, 10, len(items))
    off = 64 * KB
    for i, (g, val, fl) in enumerate(items):
        e = 32 + 32 * i
        m[e:e + 16] = gb(g)
        struct.pack_into('<III', m, e + 16, off, len(val), fl)
        m[off:off + len(val)] = val
        off += (len(val) + 7) // 8 * 8
    return bytes(m)


def sector_data(layer_id, gsec, lss):
    return struct.pack('<QQ', layer_id, gsec) * (lss // 16)


def main():
    out, parent, bs, spec_path, layer_id = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4], int(sys.argv[5])
    spec = json.load(open(spec_path, encoding='utf-8'))
    pi = parent_info(parent)
    lss = pi['lss']
    vsize = pi['vsize']
    spb = bs // lss                      # ブロックあたりのセクタ数
    cr = (1 << 23) * lss // bs           # チャンク比
    nblocks = (vsize + bs - 1) // bs
    nchunks = (nblocks + cr - 1) // cr
    nent = nchunks * (cr + 1)            # 差分ディスクの BAT のエントリ数
    bat_len = (nent * 8 + MB - 1) // MB * MB
    bat_off = 3 * MB
    bat = {}                             # 0 以外の BAT エントリだけを持つ (巨大な仮想ディスクでもメモリを使わない。ファイル上は疎)
    blobs = []
    nxt = [bat_off + bat_len]

    def alloc(n):
        o = nxt[0]
        nxt[0] += (n + MB - 1) // MB * MB
        return o

    bitmaps = {}
    for key, d in sorted(spec.items(), key=lambda x: int(x[0])):
        b = int(key)
        t = d['type']
        if b >= nblocks:
            raise ValueError('block %d out of range' % b)
        idx = b + b // cr
        if t == 'full':
            o = alloc(bs)
            blobs.append((o, b''.join(sector_data(layer_id, b * spb + s, lss) for s in range(spb))))
            bat[idx] = 6 | ((o // MB) << 20)
        elif t == 'partial':
            o = alloc(bs)
            blob = bytearray(b'\xEE' * bs)
            bm = bitmaps.setdefault(b // cr, bytearray(MB))
            for a, z in d['sectors']:
                for s in range(a, z):
                    blob[s * lss:(s + 1) * lss] = sector_data(layer_id, b * spb + s, lss)
                    i = (b % cr) * spb + s
                    bm[i >> 3] |= 1 << (i & 7)
            blobs.append((o, bytes(blob)))
            bat[idx] = 7 | ((o // MB) << 20)
        elif t == 'zero':
            bat[idx] = 2
        elif t == 'undefined':
            bat[idx] = 1
        elif t == 'unmapped':
            bat[idx] = 3
        elif t == 'unmapped_stale':
            o = alloc(bs)
            blobs.append((o, b'\xDD' * bs))
            bat[idx] = 3 | ((o // MB) << 20)
        else:
            raise ValueError(t)
    for c, bm in sorted(bitmaps.items()):
        o = alloc(MB)
        blobs.append((o, bytes(bm)))
        bat[c * (cr + 1) + cr] = 6 | ((o // MB) << 20)
    fw, dw = uuid.uuid4(), uuid.uuid4()
    with open(out, 'xb') as f:
        ident = bytearray(64 * KB)
        ident[0:8] = b'vhdxfile'
        cre = 'mkdiff.py (test layer)'.encode('utf-16-le')
        ident[8:8 + len(cre)] = cre
        f.write(ident)
        f.write(header(1, fw, dw))
        f.seek(128 * KB)
        f.write(header(2, fw, dw))
        f.seek(192 * KB)
        f.write(region_table(bat_off, bat_len))
        f.seek(256 * KB)
        f.write(region_table(bat_off, bat_len))
        f.seek(2 * MB)
        f.write(metadata(bs, pi, os.path.basename(parent)))
        for idx, v in sorted(bat.items()):
            f.seek(bat_off + idx * 8)
            f.write(struct.pack('<Q', v))
        for o, blob in blobs:
            f.seek(o)
            f.write(blob)
        f.truncate(nxt[0])
    print(json.dumps(dict(out=os.path.basename(out), parent=os.path.basename(parent), block_size=bs, chunk_ratio=cr, entries=nent,
                          file_size=nxt[0], data_write=str(dw), blocks=len(spec)), ensure_ascii=False))


if __name__ == '__main__':
    main()
