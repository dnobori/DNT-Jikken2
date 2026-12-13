#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (配布物の本体には含めない。開発時の検証記録として ai_logs に同梱):
# VHDX ファイルの構造の不変条件を、本体とは独立に確認する (読み取りのみ)。
#   - 2 つのヘッダの署名・CRC32C、現在のヘッダ (大きい SequenceNumber) の LogGuid が 0 (未再生のログが無い)、Version 1
#   - 2 つのリージョンテーブルの署名・CRC32C・内容の一致、BAT とメタデータのリージョン
#   - メタデータの必須項目、ブロックサイズ (1 MB〜256 MB の 2 のべき乗)、論理セクタサイズ (512 / 4096)、差分なら親ロケータ
#   - BAT: エントリ数、状態の値、データのあるブロック (FULL / PARTIAL / セクタビットマップ) の位置が 1 MB 単位でファイル内にあり、
#     互いにも、ヘッダ・ログ・メタデータ・BAT の領域とも重ならないこと、PARTIAL のブロックのチャンクにセクタビットマップがあること、
#     NOT_PRESENT / ZERO の FileOffsetMB が 0 であること
#   vhdxcheck.py FILE [FILE ...]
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


def crc_ok(buf, off):
    b = bytearray(buf)
    want = struct.unpack_from('<I', b, off)[0]
    struct.pack_into('<I', b, off, 0)
    return vhdxtool.crc32c(bytes(b)) == want


def check(p):
    errs = []
    info = {}
    with open(p, 'rb') as f:
        size = f.seek(0, 2)

        def rd(o, n):
            f.seek(o)
            return f.read(n)
        if rd(0, 8) != b'vhdxfile':
            errs.append('file type identifier')
        hs = []
        for off in (64 * KB, 128 * KB):
            h = rd(off, 4096)
            if h[0:4] != b'head' or not crc_ok(h, 4):
                errs.append('header at %d invalid' % off)
                continue
            hs.append((struct.unpack_from('<Q', h, 8)[0], off, h))
        if not hs:
            return ['no valid header'], info
        seq, hoff, h = max(hs)
        if len(hs) == 2 and hs[0][0] == hs[1][0]:
            errs.append('both headers have the same sequence number')
        info['seq'] = seq
        if h[48:64] != bytes(16):
            errs.append('LogGuid is not zero (pending log)')
        lv, ver, loglen, logoff = struct.unpack_from('<HHIQ', h, 64)
        if ver != 1 or lv != 0:
            errs.append('version %d / log version %d' % (ver, lv))
        info['data_write'] = str(uuid.UUID(bytes_le=h[32:48]))
        rts = []
        for off in (192 * KB, 256 * KB):
            r = rd(off, 64 * KB)
            if r[0:4] != b'regi' or not crc_ok(r, 4):
                errs.append('region table at %d invalid' % off)
            rts.append(r)
        if rts[0] != rts[1]:
            errs.append('region tables differ')
        r = rts[0]
        regions = {}
        for k in range(struct.unpack_from('<I', r, 8)[0]):
            e = r[16 + 32 * k:48 + 32 * k]
            regions[str(uuid.UUID(bytes_le=e[0:16]))] = struct.unpack_from('<QI', e, 16)
        if G_BAT not in regions or G_META not in regions:
            return errs + ['BAT/metadata region missing'], info
        bat_off, bat_len = regions[G_BAT]
        meta_off, meta_len = regions[G_META]
        m = rd(meta_off, meta_len)
        if m[0:8] != b'metadata':
            errs.append('metadata signature')
        items = {}
        for k in range(struct.unpack_from('<H', m, 10)[0]):
            e = m[32 + 32 * k:64 + 32 * k]
            gid = str(uuid.UUID(bytes_le=e[0:16]))
            o, ln, fl = struct.unpack_from('<III', e, 16)
            items[gid] = m[o:o + ln]
        for g in (G_FILEPARAM, G_VSIZE, G_PAGE83, G_LSS, G_PSS):
            if g not in items:
                errs.append('metadata item missing: ' + g)
        bs, fpf = struct.unpack_from('<II', items[G_FILEPARAM])
        vsize = struct.unpack_from('<Q', items[G_VSIZE])[0]
        lss = struct.unpack_from('<I', items[G_LSS])[0]
        has_parent = bool(fpf & 2)
        if bs < MB or bs > 256 * MB or bs & (bs - 1):
            errs.append('block size %d' % bs)
        if lss not in (512, 4096):
            errs.append('logical sector size %d' % lss)
        if has_parent and G_PLOC not in items:
            errs.append('differencing disk without parent locator')
        info.update(block_size=bs, vsize=vsize, lss=lss, has_parent=has_parent, size=size)
        cr = (1 << 23) * lss // bs
        nblocks = (vsize + bs - 1) // bs
        nchunks = (nblocks + cr - 1) // cr
        nent = nchunks * (cr + 1) if has_parent else nblocks + (nblocks - 1) // cr
        if nent * 8 > bat_len:
            errs.append('BAT region too small (%d entries, %d bytes)' % (nent, bat_len))
        bat = struct.unpack('<%dQ' % nent, rd(bat_off, nent * 8))
        used = [(0, 64 * KB, 'ident'), (64 * KB, 64 * KB, 'header1'), (128 * KB, 64 * KB, 'header2'), (192 * KB, 64 * KB, 'region1'),
                (256 * KB, 64 * KB, 'region2'), (logoff, loglen, 'log'), (meta_off, meta_len, 'metadata'), (bat_off, bat_len, 'BAT')]
        counts = {}
        partial_chunks = set()
        sb_present = set()
        for i, e in enumerate(bat):
            st = e & 7
            fo = (e >> 20) * MB
            is_sb = (i % (cr + 1)) == cr
            if is_sb:
                if st not in (0, 6):
                    errs.append('sector bitmap entry %d state %d' % (i, st))
                if st == 6:
                    sb_present.add(i // (cr + 1))
                    used.append((fo, MB, 'SB %d' % (i // (cr + 1))))
                counts['SB%d' % st] = counts.get('SB%d' % st, 0) + 1
                continue
            b = i - i // (cr + 1)
            counts[st] = counts.get(st, 0) + 1
            if st not in (0, 1, 2, 3, 6, 7):
                errs.append('block %d state %d' % (b, st))
            if st in (6, 7):
                if fo == 0:
                    errs.append('block %d state %d with offset 0' % (b, st))
                used.append((fo, bs, 'block %d' % b))
                if st == 7:
                    if not has_parent:
                        errs.append('PARTIAL block %d in a non-differencing disk' % b)
                    partial_chunks.add(b // cr)
            elif st in (0, 2) and fo != 0:
                errs.append('block %d state %d with non-zero offset %d' % (b, st, fo))
        for c in sorted(partial_chunks - sb_present):
            errs.append('PARTIAL block(s) in chunk %d without a sector bitmap' % c)
        used.sort()
        for a, z in zip(used, used[1:]):
            if a[0] + a[1] > z[0]:
                errs.append('overlap: %s [%d,+%d) and %s [%d,+%d)' % (a[2], a[0], a[1], z[2], z[0], z[1]))
        for o, ln, nm in used:
            if o + ln > size:
                errs.append('%s beyond end of file (%d + %d > %d)' % (nm, o, ln, size))
            if nm.startswith(('block', 'SB')) and o % MB:
                errs.append('%s not 1 MB aligned' % nm)
        info['states'] = counts
    return errs, info


if __name__ == '__main__':
    bad = 0
    for p in sys.argv[1:]:
        errs, info = check(p)
        print('%s %s %s' % ('OK' if not errs else 'NG', p, info))
        for e in errs[:20]:
            print('    ' + e)
        bad += bool(errs)
    sys.exit(1 if bad else 0)
