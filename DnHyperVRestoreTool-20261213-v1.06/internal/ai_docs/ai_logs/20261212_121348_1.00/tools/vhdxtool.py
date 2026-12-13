#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用の独立した VHDX リーダー (DnHyperVRestoreTool 本体の C# 実装とは別系統で実装)。
# 元データは読み取り専用で開く (open(..., 'rb') のみ)。本体 (src/) には含めない。開発時の検証記録として ai_logs に同梱。
#
#   vhdxtool.py info FILE...
#   vhdxtool.py chain LEAF [--search DIR]...
#   vhdxtool.py cmp LEAF_A LEAF_B [--search-a DIR]... [--search-b DIR]...
#   vhdxtool.py export LEAF OUT.raw [--search DIR]...      (スパースな raw に書き出す)
#   vhdxtool.py layercmp FILE_A FILE_B                     (差分 1 層ずつの内容比較: 存在セクタとデータ)
import os
import struct
import sys
import uuid

MB = 1 << 20
BAT_GUID = uuid.UUID('2dc27766-f623-4200-9d64-115e9bfd4a08')
META_GUID = uuid.UUID('8b7ca206-4790-4b9a-b8fe-575f050f886e')
FILE_PARAMS = uuid.UUID('caa16737-fa36-4d43-b3b6-33f0aa44e76b')
VDISK_SIZE = uuid.UUID('2fa54224-cd1b-4876-b211-5dbed83bf4b8')
PAGE83 = uuid.UUID('beca12ab-b2e6-4523-93ef-c309e000c746')
LSS_GUID = uuid.UUID('8141bf1d-a96f-4709-ba47-f233a8faab5f')
PSS_GUID = uuid.UUID('cda348c7-445d-4471-9cc9-e9885251c556')
PARENT_LOC = uuid.UUID('a8d35f2d-b30b-454d-abf7-d3d84834ab0c')
ZERO_GUID = uuid.UUID(int=0)
# 差分 VHDX の UNDEFINED(1) / UNMAPPED(3) の読み取り結果。MS-VHDX 2.5.1.1 は「0 または以前の内容」のどちらも許す。
# 既定は Microsoft の実装 (openvmm: Zero/Unmapped/Undefined はゼロ) と同じ「ゼロ」。--unmapped-parent で親参照に切り替え。
UNMAPPED_AS_PARENT = False

# ---- CRC32C (Castagnoli) ----
_T = []
for _i in range(256):
    _c = _i
    for _ in range(8):
        _c = (_c >> 1) ^ 0x82F63B78 if _c & 1 else _c >> 1
    _T.append(_c)


def crc32c(data):
    c = 0xFFFFFFFF
    t = _T
    for b in data:
        c = t[(c ^ b) & 0xFF] ^ (c >> 8)
    return c ^ 0xFFFFFFFF


def g(b):
    return uuid.UUID(bytes_le=bytes(b))


class Vhdx(object):
    def __init__(self, path):
        self.path = path
        self.name = os.path.basename(path)
        self.f = open(path, 'rb')
        self.flen = os.fstat(self.f.fileno()).st_size
        self.overlay = {}   # 4KB 境界のファイルオフセット -> 4096 バイト (ログ再生結果)
        if self._raw(0, 8) != b'vhdxfile':
            raise ValueError('not a VHDX: ' + path)
        hdrs = []
        for off in (64 * 1024, 128 * 1024):
            h = bytearray(self._raw(off, 4096))
            if h[:4] != b'head':
                continue
            crc = struct.unpack_from('<I', h, 4)[0]
            h2 = bytearray(h)
            h2[4:8] = b'\0\0\0\0'
            if crc32c(h2) != crc:
                continue
            hdrs.append((struct.unpack_from('<Q', h, 8)[0], bytes(h)))
        if not hdrs:
            raise ValueError('no valid header: ' + path)
        self.seq, h = max(hdrs)
        self.file_write_guid = g(h[16:32])
        self.data_write_guid = g(h[32:48])
        self.log_guid = g(h[48:64])
        self.log_version, self.version, self.log_length = struct.unpack_from('<HHI', h, 64)
        self.log_offset = struct.unpack_from('<Q', h, 72)[0]
        self.log_replayed = 0
        if self.log_guid != ZERO_GUID:
            self._replay_log()
        # region table
        rt = None
        for off in (192 * 1024, 256 * 1024):
            r = bytearray(self.pread(off, 64 * 1024))
            if r[:4] != b'regi':
                continue
            crc = struct.unpack_from('<I', r, 4)[0]
            r2 = bytearray(r)
            r2[4:8] = b'\0\0\0\0'
            if crc32c(r2) == crc:
                rt = r
                break
        if rt is None:
            raise ValueError('no valid region table')
        cnt = struct.unpack_from('<I', rt, 8)[0]
        self.regions = {}
        for i in range(cnt):
            e = rt[16 + i * 32: 48 + i * 32]
            self.regions[g(e[0:16])] = (struct.unpack_from('<Q', e, 16)[0], struct.unpack_from('<I', e, 24)[0])
        self.bat_off, self.bat_len = self.regions[BAT_GUID]
        self.meta_off, self.meta_len = self.regions[META_GUID]
        m = self.pread(self.meta_off, 64 * 1024)
        if m[:8] != b'metadata':
            raise ValueError('bad metadata table')
        n = struct.unpack_from('<H', m, 10)[0]
        self.meta = {}
        for i in range(n):
            e = m[32 + i * 32: 64 + i * 32]
            item = g(e[0:16])
            o, ln = struct.unpack_from('<II', e, 16)
            self.meta[item] = self.pread(self.meta_off + o, ln)
        fp = self.meta[FILE_PARAMS]
        self.block_size, flags = struct.unpack_from('<II', fp, 0)
        self.leave_alloc = bool(flags & 1)
        self.has_parent = bool(flags & 2)
        self.vsize = struct.unpack_from('<Q', self.meta[VDISK_SIZE], 0)[0]
        self.lss = struct.unpack_from('<I', self.meta[LSS_GUID], 0)[0]
        self.pss = struct.unpack_from('<I', self.meta[PSS_GUID], 0)[0]
        self.page83 = g(self.meta[PAGE83][:16]) if PAGE83 in self.meta else None
        self.chunk_ratio = ((1 << 23) * self.lss) // self.block_size
        self.nblocks = (self.vsize + self.block_size - 1) // self.block_size
        self.locator = {}
        if self.has_parent and PARENT_LOC in self.meta:
            pl = self.meta[PARENT_LOC]
            kvc = struct.unpack_from('<H', pl, 18)[0]
            for i in range(kvc):
                ko, vo, kl, vl = struct.unpack_from('<IIHH', pl, 20 + i * 12)
                k = pl[ko:ko + kl].decode('utf-16-le')
                v = pl[vo:vo + vl].decode('utf-16-le')
                self.locator[k] = v
        self._bat = None
        self._bm = {}

    # ---- 低レベル読み取り ----
    def _raw(self, off, n):
        self.f.seek(off)
        d = self.f.read(n)
        if len(d) < n:
            d += b'\0' * (n - len(d))
        return d

    def pread(self, off, n):
        if not self.overlay:
            return self._raw(off, n)
        d = bytearray(self._raw(off, n))
        a = off & ~4095
        while a < off + n:
            o = self.overlay.get(a)
            if o is not None:
                s = max(a, off)
                e = min(a + 4096, off + n)
                d[s - off:e - off] = o[s - a:e - a]
            a += 4096
        return bytes(d)

    # ---- ログ再生 (MS-VHDX 2.3) ----
    def _entry_at(self, pos):
        L = self.log_length
        hdr = self._raw(self.log_offset + pos, 4096)
        if hdr[:4] != b'loge':
            return None
        crc, elen, tail, seqn, dcnt = struct.unpack_from('<IIIQI', hdr, 4)
        lg = g(hdr[32:48])
        if lg != self.log_guid or elen < 4096 or elen % 4096 or elen > L or tail % 4096:
            return None
        if pos + elen <= L:
            body = bytearray(self._raw(self.log_offset + pos, elen))
        else:
            first = L - pos
            body = bytearray(self._raw(self.log_offset + pos, first) + self._raw(self.log_offset, elen - first))
        body2 = bytearray(body)
        body2[4:8] = b'\0\0\0\0'
        if crc32c(body2) != crc:
            return None
        flushed, last = struct.unpack_from('<QQ', body, 48)
        return dict(pos=pos, len=elen, tail=tail, seq=seqn, dcnt=dcnt, body=bytes(body), flushed=flushed, last=last)

    def _replay_log(self):
        L = self.log_length
        entries = {}
        for pos in range(0, L, 4096):
            e = self._entry_at(pos)
            if e:
                entries[pos] = e
        # 最大の連続列を探す
        best = None
        for pos, e in entries.items():
            seq = [e]
            cur = e
            while True:
                np_ = (cur['pos'] + cur['len']) % L
                nx = entries.get(np_)
                if nx is None or nx['seq'] != cur['seq'] + 1:
                    break
                seq.append(nx)
                cur = nx
                if len(seq) > len(entries):
                    break
            head = seq[-1]
            # tail までが列に含まれるか
            idx = [i for i, x in enumerate(seq) if x['pos'] == head['tail']]
            if not idx:
                continue
            active = seq[idx[0]:]
            if best is None or active[-1]['seq'] > best[-1]['seq']:
                best = active
        if not best:
            return
        for e in best:
            body = e['body']
            descs = []
            for i in range(e['dcnt']):
                d = body[64 + i * 32: 96 + i * 32]
                descs.append(d)
            ds_off = ((64 + 32 * e['dcnt'] + 4095) // 4096) * 4096
            di = 0
            for d in descs:
                sig = d[:4]
                if sig == b'zero':
                    zl, fo, sq = struct.unpack_from('<QQQ', d, 8)
                    a = fo
                    while a < fo + zl:
                        self.overlay[a] = b'\0' * 4096
                        a += 4096
                elif sig == b'desc':
                    trailing = d[4:8]
                    leading = d[8:16]
                    fo, sq = struct.unpack_from('<QQ', d, 16)
                    sec = body[ds_off + di * 4096: ds_off + (di + 1) * 4096]
                    di += 1
                    if sec[:4] != b'data':
                        raise ValueError('bad log data sector')
                    self.overlay[fo] = leading + sec[8:4092] + trailing
            self.log_replayed += 1

    # ---- BAT ----
    def bat(self):
        if self._bat is None:
            raw = self.pread(self.bat_off, self.bat_len)
            self._bat = struct.unpack('<%dQ' % (len(raw) // 8), raw)
        return self._bat

    def payload(self, b):
        e = self.bat()[b + b // self.chunk_ratio]
        return e & 7, (e >> 20) * MB

    def bitmap(self, chunk):
        bm = self._bm.get(chunk)
        if bm is None:
            e = self.bat()[chunk * (self.chunk_ratio + 1) + self.chunk_ratio]
            if e & 7 == 6:
                bm = self.pread((e >> 20) * MB, MB)
            else:
                bm = b''
            self._bm[chunk] = bm
        return bm

    def state_counts(self):
        c = {}
        for b in range(self.nblocks):
            s, _ = self.payload(b)
            c[s] = c.get(s, 0) + 1
        return c

    def sector_present(self, s):
        chunk = s >> 23
        bm = self.bitmap(chunk)
        if not bm:
            return False
        i = s - (chunk << 23)
        return (bm[i >> 3] >> (i & 7)) & 1 == 1

    def sector_runs(self, s0, s1):
        """[s0, s1) のセクタについて (start, end, present) の連続区間を返す。"""
        runs = []
        s = s0
        while s < s1:
            chunk = s >> 23
            bm = self.bitmap(chunk)
            cend = min(s1, (chunk + 1) << 23)
            if not bm:
                runs.append((s, cend, False))
                s = cend
                continue
            base = chunk << 23
            while s < cend:
                i = s - base
                # バイト単位の高速判定
                if (i & 7) == 0 and s + 8 <= cend:
                    byte = bm[i >> 3]
                    if byte == 0 or byte == 0xFF:
                        p = byte == 0xFF
                        j = i >> 3
                        lim = (cend - base) >> 3
                        while j < lim and bm[j] == byte:
                            j += 1
                        e = base + j * 8
                        if e > cend:
                            e = cend
                        _add(runs, s, e, p)
                        s = e
                        continue
                p = (bm[i >> 3] >> (i & 7)) & 1 == 1
                _add(runs, s, s + 1, p)
                s += 1
        return runs


def _add(runs, a, b, p):
    if runs and runs[-1][1] == a and runs[-1][2] == p:
        runs[-1] = (runs[-1][0], b, p)
    else:
        runs.append((a, b, p))


class Chain(object):
    def __init__(self, layers):
        self.layers = layers
        self.vsize = layers[0].vsize
        self.lss = layers[0].lss

    def read(self, off, n):
        out = bytearray(n)
        self._read(0, off, n, out, 0)
        return out

    def _read(self, li, off, n, out, op):
        if li >= len(self.layers) or n <= 0:
            return
        L = self.layers[li]
        diff = L.has_parent
        pos = off
        end = off + n
        bs = L.block_size
        while pos < end:
            b = pos // bs
            bend = min(end, (b + 1) * bs)
            st, fo = L.payload(b)
            if st == 6:
                out[op + pos - off: op + bend - off] = L.pread(fo + pos - b * bs, bend - pos)
            elif st == 7:
                lss = L.lss
                for (a, z, p) in L.sector_runs(pos // lss, (bend + lss - 1) // lss):
                    ra = max(pos, a * lss)
                    rz = min(bend, z * lss)
                    if ra >= rz:
                        continue
                    if p:
                        out[op + ra - off: op + rz - off] = L.pread(fo + ra - b * bs, rz - ra)
                    else:
                        self._read(li + 1, ra, rz - ra, out, op + ra - off)
            elif diff and (st == 0 or (UNMAPPED_AS_PARENT and st in (1, 3))):
                # 差分: NOT_PRESENT は親を参照
                self._read(li + 1, pos, bend - pos, out, op + pos - off)
            # それ以外 (ZERO 等) は 0
            pos = bend

    def data_ranges(self):
        """どれかの層にデータ (FULLY/PARTIALLY_PRESENT) があるバイト範囲の和集合。"""
        rs = []
        for L in self.layers:
            for b in range(L.nblocks):
                st, _ = L.payload(b)
                if st in (6, 7):
                    rs.append((b * L.block_size, min(L.vsize, (b + 1) * L.block_size)))
        rs.sort()
        merged = []
        for a, z in rs:
            if merged and a <= merged[-1][1]:
                if z > merged[-1][1]:
                    merged[-1] = (merged[-1][0], z)
            else:
                merged.append((a, z))
        return merged


def find_parent(child, search_dirs):
    """親ロケータ (relative_path, absolute_win32_path 等) のファイル名で候補を探し、
    parent_linkage (= 親の DataWriteGuid) が一致するものだけを親とする。"""
    link = child.locator.get('parent_linkage', '').strip('{}').lower()
    link2 = child.locator.get('parent_linkage2', '').strip('{}').lower()
    names = []
    for k in ('relative_path', 'volume_path', 'absolute_win32_path'):
        v = child.locator.get(k)
        if v:
            names.append(v.replace('\\', '/').split('/')[-1])
    dirs = [os.path.dirname(os.path.abspath(child.path))] + list(search_dirs)
    tried = []
    for d in dirs:
        for nm in names:
            p = os.path.join(d, nm)
            if p in tried or not os.path.isfile(p):
                continue
            tried.append(p)
            par = Vhdx(p)
            dw = str(par.data_write_guid).lower()
            if dw == link or (link2 and dw == link2):
                return par
            par.f.close()
    raise ValueError('parent not found for %s (names=%s, linkage=%s, tried=%s)' % (child.path, names, link, tried))


def open_chain(leaf, search_dirs):
    layers = [Vhdx(leaf)]
    while layers[-1].has_parent:
        layers.append(find_parent(layers[-1], search_dirs))
        if len(layers) > 64:
            raise ValueError('chain too long')
    return Chain(layers)


def cmd_info(paths):
    for p in paths:
        v = Vhdx(p)
        print('== %s' % p)
        print('  size=%d vsize=%d bs=%d lss=%d pss=%d parent=%s leave_alloc=%s' % (v.flen, v.vsize, v.block_size, v.lss, v.pss, v.has_parent, v.leave_alloc))
        print('  FileWrite=%s DataWrite=%s Log=%s replayed=%d page83=%s' % (v.file_write_guid, v.data_write_guid, v.log_guid, v.log_replayed, v.page83))
        if v.locator:
            for k in sorted(v.locator):
                print('  loc %s = %s' % (k, v.locator[k]))
        print('  states=%s' % sorted(v.state_counts().items()))


def cmd_chain(leaf, search):
    c = open_chain(leaf, search)
    for i, L in enumerate(c.layers):
        print('%s%s  DataWrite=%s states=%s replayed=%d' % ('  ' * i, L.name, L.data_write_guid, sorted(L.state_counts().items()), L.log_replayed))
    return c


def cmd_cmp(a, b, sa, sb):
    ca = open_chain(a, sa)
    cb = open_chain(b, sb)
    if ca.vsize != cb.vsize:
        print('VSIZE MISMATCH %d %d' % (ca.vsize, cb.vsize))
        return 1
    ra = ca.data_ranges()
    rb = cb.data_ranges()
    rs = sorted(ra + rb)
    merged = []
    for x, z in rs:
        if merged and x <= merged[-1][1]:
            if z > merged[-1][1]:
                merged[-1] = (merged[-1][0], z)
        else:
            merged.append((x, z))
    total = sum(z - x for x, z in merged)
    bad = 0
    nonzero = 0
    step = 4 * MB
    for x, z in merged:
        p = x
        while p < z:
            n = min(step, z - p)
            da = ca.read(p, n)
            db = cb.read(p, n)
            if da != db:
                bad += 1
                if bad <= 5:
                    # 最初の相違位置
                    for i in range(0, n, 512):
                        if da[i:i + 512] != db[i:i + 512]:
                            print('  MISMATCH at virtual offset %d' % (p + i))
                            break
            if da.count(0) != len(da):
                nonzero += n
            p += n
    print('compared %.1f MB (union of data ranges), chunks with nonzero data %.1f MB, mismatched chunks: %d  [A layers=%d B layers=%d]' % (total / MB, nonzero / MB, bad, len(ca.layers), len(cb.layers)))
    print('RESULT: %s' % ('IDENTICAL' if bad == 0 else 'DIFFERENT'))
    return 0 if bad == 0 else 1


def cmd_export(leaf, out, search):
    c = open_chain(leaf, search)
    fd = os.open(out, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o644)
    written = 0
    try:
        for x, z in c.data_ranges():
            p = x
            while p < z:
                n = min(4 * MB, z - p)
                d = c.read(p, n)
                if d.count(0) != len(d):
                    os.pwrite(fd, bytes(d), p)
                    written += n
                p += n
        os.ftruncate(fd, c.vsize)
    finally:
        os.close(fd)
    print('exported %s -> %s (vsize %d, written %.1f MB, lss %d, layers %d)' % (leaf, out, c.vsize, written / MB, c.lss, len(c.layers)))


def cmd_layercmp(a, b):
    """差分 1 層ずつの比較: 各セクタの「この層に存在するか」とその内容が一致するか。"""
    A = Vhdx(a)
    B = Vhdx(b)
    if A.vsize != B.vsize or A.lss != B.lss:
        print('GEOMETRY MISMATCH')
        return 1
    lss = A.lss
    bad = 0
    checked = 0

    def present_runs(V, off, n):
        res = []
        bs = V.block_size
        pos = off
        end = off + n
        while pos < end:
            b = pos // bs
            bend = min(end, (b + 1) * bs)
            st, fo = V.payload(b)
            if st == 6:
                res.append((pos, bend, True, fo + pos - b * bs))
            elif st == 7:
                for (s, e, p) in V.sector_runs(pos // lss, bend // lss):
                    res.append((s * lss, e * lss, p, fo + s * lss - b * bs))
            elif st in (1, 2, 3):
                res.append((pos, bend, 2, st))   # この層でゼロ等と定義済み (親を参照しない)
            else:
                res.append((pos, bend, False, 0))
            pos = bend
        return res

    blocks = set()
    for V in (A, B):
        for bi in range(V.nblocks):
            st, _ = V.payload(bi)
            if st in (1, 2, 3, 6, 7):
                blocks.add((bi * V.block_size, min(V.vsize, (bi + 1) * V.block_size)))
    for x, z in sorted(blocks):
        p = x
        while p < z:
            n = min(4 * MB, z - p)
            ra = present_runs(A, p, n)
            rb = present_runs(B, p, n)
            # セクタごとの存在マップを比較
            ma = bytearray(n // lss)
            mb = bytearray(n // lss)
            da = bytearray(n)
            db = bytearray(n)
            for (s, e, pr, fo) in ra:
                if pr is True:
                    ma[(s - p) // lss:(e - p) // lss] = b'\1' * ((e - s) // lss)
                    da[s - p:e - p] = A.pread(fo, e - s)
                elif pr == 2:
                    ma[(s - p) // lss:(e - p) // lss] = bytes([10 + fo]) * ((e - s) // lss)
            for (s, e, pr, fo) in rb:
                if pr is True:
                    mb[(s - p) // lss:(e - p) // lss] = b'\1' * ((e - s) // lss)
                    db[s - p:e - p] = B.pread(fo, e - s)
                elif pr == 2:
                    mb[(s - p) // lss:(e - p) // lss] = bytes([10 + fo]) * ((e - s) // lss)
            if ma != mb or da != db:
                bad += 1
                if bad <= 5:
                    print('  LAYER MISMATCH near %d (presence %s, data %s)' % (p, ma == mb, da == db))
            checked += n
            p += n
    print('layer compare %s vs %s: checked %.1f MB, mismatched chunks %d' % (os.path.basename(a), os.path.basename(b), checked / MB, bad))
    print('RESULT: %s' % ('IDENTICAL' if bad == 0 else 'DIFFERENT'))
    return 0 if bad == 0 else 1


def main(argv):
    if len(argv) < 2:
        print(__doc__)
        return 2
    cmd = argv[1]
    args = []
    opts = {'--search': [], '--search-a': [], '--search-b': []}
    i = 2
    global UNMAPPED_AS_PARENT
    while i < len(argv):
        if argv[i] == '--unmapped-parent':
            UNMAPPED_AS_PARENT = True
            i += 1
        elif argv[i] in opts:
            opts[argv[i]].append(argv[i + 1])
            i += 2
        else:
            args.append(argv[i])
            i += 1
    if cmd == 'info':
        cmd_info(args)
    elif cmd == 'chain':
        cmd_chain(args[0], opts['--search'])
    elif cmd == 'cmp':
        return cmd_cmp(args[0], args[1], opts['--search-a'] + opts['--search'], opts['--search-b'] + opts['--search'])
    elif cmd == 'export':
        cmd_export(args[0], args[1], opts['--search'])
    elif cmd == 'layercmp':
        return cmd_layercmp(args[0], args[1])
    else:
        print('unknown command')
        return 2
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv))
