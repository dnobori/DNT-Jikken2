#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (開発時の検証記録として ai_logs に同梱): 検証手順は ../02_verification.md の 3 章。論理セクタ 4096 バイト・仮想サイズ 63 TB のディスク (D) で、
# 統合の対象 (TARGET。元の現在のディスク。ブロック 2 MB、データもセクタビットマップも無い空の差分ディスク) の上に重ねる
# 3 つのテスト用の層 (L1: 1 MB / L2: 32 MB / L3: 8 MB ブロック) の内容を決めて JSON に書く。
# ねらい: 層の書き込みがすべて新規ブロック・新規セクタビットマップになる場合 (4096 バイトセクタの計算)、TARGET より小さい・大きい層のブロック、
#   親 (D.vhdx の 32 MB ブロック、中間の差分ディスクの PARTIAL ブロック) のデータの上の FULL / PARTIAL / ZERO / UNDEFINED / UNMAPPED、
#   上の層による下の層の書き込みの上書き・ゼロ化、2 MB の境界をまたぐ書き込み、ディスクの最後のセクタ、先頭から 40 TB の位置 (チャンク 1280)
#   synth_spec_d.py TARGET OUTDIR
import json
import os
import sys

# vhdxtool.py (v1.00 の ai_logs/20261212_121348_1.00/tools/ に同梱) を読み込む
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '20261212_121348_1.00', 'tools'))
import vhdxtool  # noqa: E402

tgt, outdir = sys.argv[1], sys.argv[2]
T = vhdxtool.Vhdx(tgt)
assert T.block_size == 2 * 1024 * 1024 and T.lss == 4096 and T.has_parent and T.vsize == 63 << 40, (T.block_size, T.lss, T.vsize)
assert all((e & 7) == 0 for e in T.bat()), 'target is expected to be empty'
MB = 1 << 20
L1 = {3072: {'type': 'full'}, 3073: {'type': 'partial', 'sectors': [[0, 1], [255, 256]]}, 2: {'type': 'partial', 'sectors': [[10, 20]]},
      64: {'type': 'zero'}, 66: {'type': 'undefined'}, 68: {'type': 'unmapped_stale'}, 10000: {'type': 'full'},
      (40 << 40) // MB: {'type': 'partial', 'sectors': [[100, 200]]}}
L2 = {0: {'type': 'partial', 'sectors': [[0, 8], [500, 525], [8190, 8192]]}, 3: {'type': 'full'}, 76: {'type': 'zero'},
      80: {'type': 'undefined'}, 78: {'type': 'unmapped'}}
L3 = {384: {'type': 'partial', 'sectors': [[256, 300]]}, 13: {'type': 'zero'}, 1250: {'type': 'full'}, 15: {'type': 'unmapped_stale'},
      (T.vsize // (8 * MB)) - 1: {'type': 'partial', 'sectors': [[2047, 2048]]}}
for n, d in (('DL1', L1), ('DL2', L2), ('DL3', L3)):
    with open(os.path.join(outdir, n + '.json'), 'w', encoding='utf-8') as f:
        json.dump({str(k): v for k, v in sorted(d.items())}, f, indent=1)
print('D target is empty as expected (blocks %d, lss %d)' % (T.nblocks, T.lss))
