#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (本体には含めない。開発時の検証記録として ai_logs に同梱)。
# v1.06: 停止中の VM の wbadmin のバックアップの「コピー」から、稼働中のバックアップの自動回復 (AutoRecovery) で現在の状態の差分ディスクが
# 改名された形のバックアップを合成するための、<識別子>_Components.xml の書き換え。
#
# 合成の手順 (v1.06 の合成テストで行ったもの。すべてコピーに対して行うこと。元のバックアップは決して変更しない):
#   1. バックアップのディレクトリをコピーし (外側の VHDX を除く)、外側の VHDX を raw に書き出したもののコピーを、書き込み可能でマウントする。
#   2. NTFS の中の、現在の状態の差分ディスク (葉) を「<親のディスクの名前 (拡張子無し)>-AutoRecovery.avhdx」に改名する。
#   3. raw を VHDX に戻し (qemu-img convert -O vhdx -o subformat=dynamic)、コピーしたディレクトリの外側の VHDX と置き換える。
#   4. 本スクリプトで、コピーしたディレクトリの *_Components.xml の BACKUP_METADATA を、hot_backup = True、
#      consistent_image_in_snapshot = 0、renamed_files = 指定した対応、に書き換える。
#
#   python3 -I wsb_autorecovery_patch.py <コピーの *_Components.xml> <対応の TSV> [--write]
#
#   対応の TSV: 1 行に「元のパス<TAB>改名後のパス」(VM 構成が参照する元ホストの絶対パスと、改名後の絶対パス。例:
#               E:\Hyper-V\vm1\VHD\vm1 C_xxxx.avhdx<TAB>E:\Hyper-V\vm1\VHD\vm1 C_yyyy-AutoRecovery.avhdx)
#   --write を付けない場合は、書き換え後の BACKUP_METADATA を表示するだけ (何も書き込まない)。
#   Hyper-V の VSS ライターのコンポーネント (VM) が 1 個の Components.xml だけを扱う。
import html
import re
import sys


def main(args):
    write = '--write' in args
    args = [a for a in args if a != '--write']
    if len(args) != 2:
        print('usage: wsb_autorecovery_patch.py <copy of *_Components.xml> <pairs.tsv> [--write]')
        return 1
    comp, tsv = args
    pairs = [l.rstrip('\r\n').split('\t') for l in open(tsv, encoding='utf-8') if l.strip()]
    if not pairs or any(len(p) != 2 for p in pairs):
        print('対応の TSV の形式が違います (1 行に「元のパス<TAB>改名後のパス」)')
        return 1
    raw = open(comp, 'rb').read()
    if raw[:2] in (b'\xff\xfe', b'\xfe\xff') or not (len(raw) > 1 and raw[1:2] == b'\x00'):
        print('BOM 無しの UTF-16LE ではありません (wbadmin の Components.xml ではない可能性があります)')
        return 1
    text = raw.decode('utf-16-le')
    ms = list(re.finditer(r'metadata="([^"]*)"', text))
    if len(ms) != 1:
        print('BACKUP_METADATA の metadata 属性が 1 個ではありません (%d 個)' % len(ms))
        return 1
    m = ms[0]
    inner = html.unescape(m.group(1))
    new = inner.replace('<consistent_image_in_snapshot type="integer">1<', '<consistent_image_in_snapshot type="integer">0<')
    new = new.replace('<hot_backup type="bool">False<', '<hot_backup type="bool">True<')
    items = ''.join('\r\n    <file%d>\r\n      <original_file_name type="string">%s</original_file_name>'
                    '\r\n      <renamed_file_name type="string">%s</renamed_file_name>\r\n    </file%d>'
                    % (i, html.escape(o, quote=False), html.escape(r, quote=False), i) for i, (o, r) in enumerate(pairs))
    new, n = re.subn(r'<renamed_files>\s*<count type="integer">0</count>\s*</renamed_files>',
                     lambda _: '<renamed_files>\r\n    <count type="integer">%d</count>%s\r\n  </renamed_files>' % (len(pairs), items), new)
    if n != 1:
        print('renamed_files (count = 0) が見つかりません (既に改名の記録があるか、形式が違います)')
        return 1
    print(new)
    if not write:
        print('(--write が無いため、書き込みません)')
        return 0
    esc = new.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;').replace('"', '&quot;')
    out = text[:m.start(1)] + esc + text[m.end(1):]
    open(comp, 'wb').write(out.encode('utf-16-le'))
    print('書き換えました: renamed_files %d 個' % len(pairs))
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
