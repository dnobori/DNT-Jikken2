#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# 検証専用 (本体には含めない。開発時の検証記録として ai_logs に同梱)。
# v1.06: wbadmin (Windows Server バックアップ) のバックアップのディレクトリ (WindowsImageBackup\<PC名>\Backup yyyy-MM-dd HHmmss) の
# <識別子>_Components.xml から、Hyper-V の VSS ライター {66841cd4-6ded-4f4b-8f17-fd23f8ddc3de} の各 VM (COMPONENT) の BACKUP_METADATA を
# 読み、オンラインバックアップの自動回復 (AutoRecovery) による改名 (renamed_files) の有無を表示する。読み取りのみ (何も書き込まない)。
# 本体の BackupScanner.ParseComponents / ParseHyperVBackupMetadata とは別に、Python の標準ライブラリだけで書いた独立の実装。
#
#   python3 -I wsb_components.py <バックアップのディレクトリ または *_Components.xml> [...]
#
# 表示: VM ID、BackupSpecs.xml の表示名 (Online\<VM名> / Offline\<VM名>)、backup_type、hot_backup、consistent_image_in_snapshot、
#       renamed_files の count と、元の名前 → 改名後の名前 (ファイル名のみ)。
import glob
import os
import re
import sys
import xml.etree.ElementTree as ET

HYPERV_WRITER = '66841cd4-6ded-4f4b-8f17-fd23f8ddc3de'


def read_text(path):
    """BOM の有無と UTF-16LE (BOM 無し) を判定して読む。"""
    b = open(path, 'rb').read()
    if b[:2] in (b'\xff\xfe', b'\xfe\xff'):
        return b.decode('utf-16')
    if b[:3] == b'\xef\xbb\xbf':
        return b[3:].decode('utf-8')
    if len(b) > 1 and b[1:2] == b'\x00':
        return b.decode('utf-16-le')
    return b.decode('utf-8', 'replace')


def local(tag):
    """名前空間を除いた要素名。"""
    return tag.rsplit('}', 1)[-1]


def parse_xml(text):
    """XML 宣言 (encoding="UTF-16" 等) を除いて解析する (文字列として渡すため)。
    wbadmin の Components.xml は末尾に NUL 文字 (文字列の終端) があるため、除く。"""
    text = text.rstrip('\x00')
    text = re.sub(r'^\s*<\?xml[^>]*\?>', '', text)
    return ET.fromstring(text)


def child_text(node, *names):
    """子要素を名前でたどった先の文字列。無ければ None。"""
    cur = node
    for n in names:
        nxt = None
        for c in cur:
            if local(c.tag) == n:
                nxt = c
                break
        if nxt is None:
            return None
        cur = nxt
    return (cur.text or '').strip()


def captions(backup_dir):
    """BackupSpecs.xml の Hyper-V の表示名 (Caption) の一覧。"""
    p = os.path.join(backup_dir, 'BackupSpecs.xml')
    if not os.path.exists(p):
        return []
    return re.findall(r'Caption="([^"]*)"', read_text(p))


def report(components_xml, caps):
    root = parse_xml(read_text(components_xml))
    found = 0
    for wc in root.iter():
        if local(wc.tag) != 'WRITER_COMPONENTS' or (wc.get('writerId') or '').lower() != HYPERV_WRITER:
            continue
        for comp in wc.iter():
            if local(comp.tag) != 'COMPONENT':
                continue
            meta = None
            for c in comp:
                if local(c.tag) == 'BACKUP_METADATA':
                    meta = c.get('metadata')
            found += 1
            vmid = comp.get('componentName')
            print('  VM ID: %s' % vmid)
            if meta is None:
                print('    BACKUP_METADATA がありません')
                continue
            cfg = parse_xml(meta)
            for key in ('backup_type', 'hot_backup', 'consistent_image_in_snapshot', 'version'):
                print('    %-29s: %s' % (key, child_text(cfg, key)))
            count = child_text(cfg, 'renamed_files', 'count')
            print('    %-29s: %s' % ('renamed_files/count', count))
            rf = None
            for c in cfg:
                if local(c.tag) == 'renamed_files':
                    rf = c
            n = 0
            if rf is not None:
                for f in rf:
                    if not re.match(r'^file\d+$', local(f.tag)):
                        continue
                    n += 1
                    o = child_text(f, 'original_file_name') or ''
                    r = child_text(f, 'renamed_file_name') or ''
                    print('      %s: %s  ->  %s' % (local(f.tag), o.replace('\\', '/').rsplit('/', 1)[-1], r.replace('\\', '/').rsplit('/', 1)[-1]))
            if count is not None and count.isdigit() and int(count) != n:
                print('    注意: count (%s) と fileN の数 (%d) が一致しません' % (count, n))
    if found == 0:
        print('  Hyper-V の VSS ライターのコンポーネントがありません')
    for c in caps:
        print('  BackupSpecs.xml の表示名: %s' % c)


def main(args):
    if not args:
        print('usage: wsb_components.py <backup dir | *_Components.xml> ...')
        return 1
    for a in args:
        if os.path.isdir(a):
            files = sorted(glob.glob(os.path.join(a, '*_Components.xml')))
            caps = captions(a)
        else:
            files = [a]
            caps = captions(os.path.dirname(a))
        if not files:
            print('%s: *_Components.xml がありません' % a)
            continue
        for f in files:
            print('%s' % f)
            try:
                report(f, caps)
            except Exception as e:  # 解析できないものは表示して続ける
                print('  解析できません: %s: %s' % (type(e).__name__, e))
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
