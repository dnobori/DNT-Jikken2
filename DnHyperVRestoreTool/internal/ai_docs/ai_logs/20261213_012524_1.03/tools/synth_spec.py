#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (開発時の検証記録として ai_logs に同梱): 検証手順は ../02_verification.md の 3 章。統合の対象 (TARGET。元の現在のディスク) のブロックの状態を確認し、
# 3 つのテスト用の層 (L1: 1 MB / L2: 4 MB / L3: 2 MB ブロック。L1 が TARGET の子、L3 が葉) の内容を決めて JSON に書く。
# ねらい (TARGET のブロック番号 t は 2 MB 単位。L1 のブロックは t の前半 2t / 後半 2t+1、L2 のブロック m は t = 2m, 2m+1 を覆う):
#   - TARGET が PARTIAL / NOT_PRESENT (親にデータあり / なし) / FULL (途中で FULL になったもの) / ZERO (途中で ZERO にしたもの) の各場合
#   - 層が FULL / PARTIAL (一部・全セクタ) / ZERO / UNDEFINED / UNMAPPED (古い内容を指す FileOffsetMB 付き) の各場合
#   - TARGET のブロックより小さい層のブロック (部分的なゼロ化・書き込み)、大きい層のブロック (TARGET の 2 ブロック分)、ブロック境界をまたぐ書き込み
#   - セクタビットマップの無いチャンクへの PARTIAL の書き込み (ビットマップの新規確保)
#   synth_spec.py TARGET OUTDIR
import json
import os
import sys

# vhdxtool.py (v1.00 の ai_logs/20261212_121348_1.00/tools/ に同梱) を読み込む
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '20261212_121348_1.00', 'tools'))
import vhdxtool  # noqa: E402

tgt, outdir = sys.argv[1], sys.argv[2]
T = vhdxtool.Vhdx(tgt)
assert T.block_size == 2 * 1024 * 1024 and T.lss == 512 and T.has_parent, (T.block_size, T.lss)
cr = (1 << 23) * T.lss // T.block_size


def st(b):
    return T.payload(b)[0]


def sb(c):
    return T.bat()[c * (cr + 1) + cr] & 7 == 6


need = {4: 7, 3076: 7, 3078: 7, 3080: 7, 3081: 7, 3094: 7, 3096: 7, 3146: 7,
        5: 0, 6: 0, 7: 0, 3073: 0, 3077: 0, 16: 0, 17: 0, 20: 0, 100: 0, 101: 0}
for b, s in need.items():
    assert st(b) == s, ('unexpected target state', b, st(b), s)
nosb_chunk = next(c for c in range((T.nblocks + cr - 1) // cr)
                  if not sb(c) and all(st(b) == 0 for b in range(c * cr, min(T.nblocks, (c + 1) * cr))))
NOSB = nosb_chunk * cr + 100
L1 = {2 * 3078: {'type': 'full'}, 2 * 20: {'type': 'full'}, 2 * 20 + 1: {'type': 'full'},
      2 * 6: {'type': 'partial', 'sectors': [[8, 16], [1000, 1032]]}, 2 * 3078 + 1: {'type': 'zero'},
      2 * 3094: {'type': 'unmapped_stale'}, 2 * 3073: {'type': 'undefined'},
      2 * 100 + 1: {'type': 'partial', 'sectors': [[0, 1], [2047, 2048]]}, 2 * NOSB: {'type': 'partial', 'sectors': [[0, 8]]}}
L2 = {1538: {'type': 'zero'}, 1540: {'type': 'undefined'}, 8: {'type': 'full'}, 2: {'type': 'partial', 'sectors': [[4090, 4106]]}}
L3 = {3077: {'type': 'partial', 'sectors': [[0, 64]]}, 16: {'type': 'partial', 'sectors': [[2048, 2056]]},
      3096: {'type': 'unmapped_stale'}, 101: {'type': 'full'}, 3146: {'type': 'zero'}, 7: {'type': 'partial', 'sectors': [[0, 4096]]}}
for n, d in (('L1', L1), ('L2', L2), ('L3', L3)):
    with open(os.path.join(outdir, n + '.json'), 'w', encoding='utf-8') as f:
        json.dump({str(k): v for k, v in sorted(d.items())}, f, indent=1)
print('target block states as expected; chunk without a sector bitmap: %d (target block %d)' % (nosb_chunk, NOSB))
