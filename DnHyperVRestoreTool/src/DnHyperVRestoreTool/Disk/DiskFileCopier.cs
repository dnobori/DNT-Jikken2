// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Disk/DiskFileCopier.cs
// 目的: 仮想ディスクファイルを復元先へコピーし、必要に応じて (1) VHDX の未適用ログを適用、
//       (2) 差分ディスクの親ロケータを復元先のファイル名に書き換える。チェーン統合 (マージ) 出力もここで行う。
// 仕様・方針:
//   - コピーはストリーミング (4MB 単位)。元データの CRC32C を計算し、書き込み後に復元先を読み直して照合する。
//   - 親ロケータの書き換えはツール自身が行う (Set-VHD は使わない)。書き換え前に「親ファイルの DataWriteGuid
//     (VHD は UniqueId) が子の parent_linkage と一致すること」を必ず検証し、一致しなければ例外 (= その VM はエラー) とする。
//   - VHDX: relative_path を ".\<親ファイル名>" にし、volume_path は削除 (元ホスト上の元ファイルに誤って
//     接続される危険を避けるため)、absolute_win32_path は最終配置パスが確定している時だけ設定し、それ以外は削除する。
//     parent_linkage / parent_linkage2 はそのまま。DataWriteGuid は変えず、FileWriteGuid のみ新しくする。
//   - VHD: W2ru (相対) を ".\<親ファイル名>" に、W2ku (絶対) は確定パスがあれば設定し無ければ無効化する。
//   - 書き換え後に復元先ファイルを開き直し、構造 (BAT・セクタビットマップ・メタデータ) が元と一致することを検証する。
//   - マージ: VirtualDiskChain を読み、全 0 のブロックは書かずに新しい可変 VHDX を作る (巨大な一時ファイル不要)。
// 注意: 元データ (src) は読み取り専用で開く。復元先ファイルは新規作成のみ (既存ファイルは上書きしない)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:52 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 仮想ディスクファイルのコピー・修正・統合。
    /// </summary>
    internal static class DiskFileCopier
    {
        private const int CopyBufferSize = 4 * 1024 * 1024;

        /// <summary>
        /// ファイルをそのままコピーし、読み直して CRC32C を照合する。
        /// </summary>
        /// <param name="src">コピー元 (読み取り専用)</param>
        /// <param name="dstPath">コピー先 (新規作成)</param>
        /// <returns>コピーした内容の CRC32C</returns>
        public static uint CopyRawVerified(IRandomAccess src, string dstPath)
        {
            var progress = ProgressReporter.Current;
            long length = src.Length;
            var crc = new Crc32C();
            byte[] buf = new byte[CopyBufferSize];
            using (var dst = new FileStream(dstPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16))
            {
                dst.SetLength(length);
                dst.Position = 0;
                long pos = 0;
                while (pos < length)
                {
                    int n = (int)Math.Min(buf.Length, length - pos);
                    src.ReadExactly(pos, buf, 0, n);
                    crc.Update(buf, 0, n);
                    if (BinaryUtil.IsAllZero(buf, 0, n))
                    {
                        // 0 の領域はシークで飛ばす (疎ファイルとなり書き込み量が減る。SetLength 済みなので内容は 0)
                        dst.Seek(n, SeekOrigin.Current);
                    }
                    else
                    {
                        dst.Write(buf, 0, n);
                    }
                    pos += n;
                    progress.Add(n);
                    progress.MaybePrint(false);
                }
                dst.Flush(true);
            }
            // 読み直して照合
            uint expected = crc.Value;
            var crc2 = new Crc32C();
            using (var check = new FileStream(dstPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                if (check.Length != length)
                    throw new IOException(Lang.T("コピー先のサイズが一致しません: ", "Copied file size mismatch: ") + dstPath);
                int n;
                while ((n = check.Read(buf, 0, buf.Length)) > 0)
                {
                    crc2.Update(buf, 0, n);
                    progress.MaybePrint(false);
                }
            }
            if (crc2.Value != expected)
                throw new IOException(Lang.T("コピー後の検証で内容が一致しません (CRC32C): ", "Verification after copy failed (CRC32C mismatch): ") + dstPath);
            Log.Detail(Lang.T("  コピー検証 OK (CRC32C=", "  Copy verified (CRC32C=") + expected.ToString("X8") + "): " + dstPath);
            return expected;
        }

        // ============================================================
        // VHDX
        // ============================================================

        /// <summary>
        /// VHDX をコピーし、未適用ログの適用と (差分なら) 親ロケータの書き換えを行う。
        /// </summary>
        /// <param name="src">コピー元イメージ (ログ再生済みオーバーレイを持つ)</param>
        /// <param name="dstPath">コピー先パス</param>
        /// <param name="parentFileName">差分の場合の親ファイル名 (復元先での名前)。非差分は null</param>
        /// <param name="parentAbsolutePath">親の最終的な絶対パス (確定している場合のみ。それ以外は null)</param>
        /// <param name="parentDstPath">復元先に作成済みの親ファイルのパス (識別子の検証用)。非差分は null</param>
        public static void CopyVhdx(VhdxImage src, string dstPath, string parentFileName, string parentAbsolutePath, string parentDstPath)
        {
            bool needLog = src.HadPendingLog;
            bool needLocator = src.IsDifferencing;
            if (needLocator)
            {
                // 親の同一性を先に検証する (リンクを強制しない)
                VerifyVhdxParentIdentity(src, parentDstPath);
            }
            CopyRawVerified(src.RawFile, dstPath);
            if (!needLog && !needLocator) return;

            using (var fs = new FileStream(dstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 16))
            {
                if (needLog) ApplyLogToCopy(src, fs);
                byte[] newMeta = null;
                if (needLocator)
                {
                    var entries = new List<KeyValuePair<string, string>>();
                    entries.Add(new KeyValuePair<string, string>("parent_linkage", FindLocatorValue(src, "parent_linkage")));
                    string link2 = FindLocatorValue(src, "parent_linkage2");
                    if (link2 != null) entries.Add(new KeyValuePair<string, string>("parent_linkage2", link2));
                    entries.Add(new KeyValuePair<string, string>("relative_path", ".\\" + parentFileName));
                    if (!string.IsNullOrEmpty(parentAbsolutePath))
                        entries.Add(new KeyValuePair<string, string>("absolute_win32_path", parentAbsolutePath));
                    // その他の未知のキーはそのまま残す (パス系の 3 キー以外)
                    foreach (var kv in src.ParentLocatorEntries)
                    {
                        string k = kv.Key;
                        if (k == "parent_linkage" || k == "parent_linkage2" || k == "relative_path" || k == "volume_path" || k == "absolute_win32_path") continue;
                        entries.Add(kv);
                    }
                    newMeta = BuildMetadataRegion(src, BuildParentLocatorItem(entries));
                    fs.Position = src.MetadataOffset;
                    fs.Write(newMeta, 0, newMeta.Length);
                }
                // ヘッダを 2 つとも更新する (ログ無し, FileWriteGuid 更新, DataWriteGuid 維持)
                ulong seq = src.Header.SequenceNumber;
                Guid fileWrite = Guid.NewGuid();
                byte[] h1 = VhdxWriter.BuildHeader(seq + 1, fileWrite, src.Header.DataWriteGuid, Guid.Empty, src.Header.LogLength, (long)src.Header.LogOffset);
                byte[] h2 = VhdxWriter.BuildHeader(seq + 2, fileWrite, src.Header.DataWriteGuid, Guid.Empty, src.Header.LogLength, (long)src.Header.LogOffset);
                // 現在の (シーケンス番号が大きい) ヘッダでない方から書く
                long first = src.Header.FileOffset == VhdxConst.HeaderOffset1 ? VhdxConst.HeaderOffset2 : VhdxConst.HeaderOffset1;
                long second = first == VhdxConst.HeaderOffset1 ? VhdxConst.HeaderOffset2 : VhdxConst.HeaderOffset1;
                fs.Position = first; fs.Write(h1, 0, h1.Length);
                fs.Flush(true);
                fs.Position = second; fs.Write(h2, 0, h2.Length);
                fs.Flush(true);
            }
            VerifyVhdxCopy(src, dstPath, parentFileName, parentAbsolutePath);
        }

        private static string FindLocatorValue(VhdxImage img, string key)
        {
            foreach (var kv in img.ParentLocatorEntries) if (kv.Key == key) return kv.Value;
            return null;
        }

        /// <summary>
        /// 差分 VHDX の parent_linkage と、復元先の親ファイルの DataWriteGuid の一致を検証する。
        /// </summary>
        public static void VerifyVhdxParentIdentity(VhdxImage child, string parentPath)
        {
            if (parentPath == null) throw new InvalidOperationException("parent path is required for differencing disk: " + child.Name);
            using (IVirtualDiskImage parent = VirtualDiskFactory.Open(new FileRandomAccess(parentPath)))
            {
                var px = parent as VhdxImage;
                if (px == null)
                    throw new InvalidDataException(Lang.T("差分 VHDX の親が VHDX ではありません: ", "Parent of a differencing VHDX is not a VHDX: ") + parentPath);
                Guid link1 = child.ParentIdentityGuid;
                Guid link2 = child.ParentIdentityGuid2;
                Guid actual = px.Header.DataWriteGuid;
                bool ok = (link1 != Guid.Empty && link1 == actual) || (link2 != Guid.Empty && link2 == actual);
                if (!ok)
                {
                    throw new InvalidDataException(string.Format(Lang.T(
                        "親子関係の検証に失敗しました (親の DataWriteGuid {0} が子の parent_linkage {1} と一致しません)。子={2} 親={3}",
                        "Parent-child verification failed (parent DataWriteGuid {0} does not match the child's parent_linkage {1}). child={2} parent={3}"),
                        actual.ToString("B"), link1.ToString("B"), child.Name, parentPath));
                }
                if (px.VirtualSize != child.VirtualSize)
                    throw new InvalidDataException(Lang.T("親子で仮想サイズが異なります: ", "Virtual size differs between parent and child: ") + child.Name);
                if (px.LogicalSectorSize != child.LogicalSectorSize)
                    throw new InvalidDataException(Lang.T("親子で論理セクタサイズが異なります: ", "Logical sector size differs between parent and child: ") + child.Name);
            }
        }

        /// <summary>未適用ログのオーバーレイをコピー先へ書き込む。</summary>
        private static void ApplyLogToCopy(VhdxImage src, FileStream fs)
        {
            long newLength = Math.Max(fs.Length, src.EffectiveFileLength);
            if (newLength > fs.Length) fs.SetLength(newLength);
            byte[] zero = new byte[4096];
            foreach (long[] r in src.LogZeroRanges)
            {
                for (long p = r[0]; p < r[1]; p += 4096)
                {
                    byte[] page;
                    if (src.LogOverlayPages.TryGetValue(p, out page)) continue; // 後から書かれたページが優先
                    fs.Position = p;
                    fs.Write(zero, 0, (int)Math.Min(4096, r[1] - p));
                }
            }
            foreach (var kv in src.LogOverlayPages)
            {
                fs.Position = kv.Key;
                fs.Write(kv.Value, 0, kv.Value.Length);
            }
            fs.Flush(true);
            Log.Detail(string.Format(Lang.T("  VHDX ログを適用しました ({0} エントリ, {1} ページ): {2}", "  Applied VHDX log ({0} entries, {1} pages): {2}"),
                src.ReplayedLogEntries, src.LogOverlayPages.Count, src.Name));
        }

        /// <summary>親ロケータのメタデータ項目を作る。</summary>
        private static byte[] BuildParentLocatorItem(List<KeyValuePair<string, string>> entries)
        {
            int count = entries.Count;
            int headerLen = 20 + 12 * count;
            var ms = new MemoryStream();
            ms.Write(new byte[headerLen], 0, headerLen);
            var offsets = new List<int[]>();
            foreach (var kv in entries)
            {
                byte[] k = Encoding.Unicode.GetBytes(kv.Key);
                byte[] v = Encoding.Unicode.GetBytes(kv.Value ?? "");
                int ko = (int)ms.Position; ms.Write(k, 0, k.Length);
                int vo = (int)ms.Position; ms.Write(v, 0, v.Length);
                offsets.Add(new[] { ko, vo, k.Length, v.Length });
            }
            byte[] item = ms.ToArray();
            BinaryUtil.PutGuid(item, 0, VhdxConst.ParentLocatorType);
            BinaryUtil.PutU16(item, 16, 0);
            BinaryUtil.PutU16(item, 18, (ushort)count);
            for (int i = 0; i < count; i++)
            {
                int o = 20 + i * 12;
                BinaryUtil.PutU32(item, o, (uint)offsets[i][0]);
                BinaryUtil.PutU32(item, o + 4, (uint)offsets[i][1]);
                BinaryUtil.PutU16(item, o + 8, (ushort)offsets[i][2]);
                BinaryUtil.PutU16(item, o + 10, (ushort)offsets[i][3]);
            }
            return item;
        }

        /// <summary>
        /// メタデータ領域全体を作り直す (親ロケータ以外の項目は内容をそのまま引き継ぐ)。
        /// </summary>
        private static byte[] BuildMetadataRegion(VhdxImage src, byte[] newLocator)
        {
            long regionLen = src.MetadataLength;
            if (regionLen < 128 * 1024 || regionLen > 64L * 1024 * 1024)
                throw new InvalidDataException("VHDX metadata region size unexpected: " + src.Name);
            byte[] region = new byte[regionLen];
            Encoding.ASCII.GetBytes("metadata", 0, 8, region, 0);
            var entries = src.MetadataEntries;
            BinaryUtil.PutU16(region, 10, (ushort)entries.Count);
            int dataPos = 64 * 1024;
            for (int i = 0; i < entries.Count; i++)
            {
                VhdxMetadataEntry e = entries[i];
                byte[] item;
                if (e.ItemId == VhdxConst.ParentLocator) item = newLocator;
                else
                {
                    item = new byte[e.Length];
                    if (e.Length > 0) src.ReadRaw(src.MetadataOffset + e.Offset, item, 0, item.Length);
                }
                int o = 32 + i * 32;
                BinaryUtil.PutGuid(region, o, e.ItemId);
                if (item.Length == 0)
                {
                    BinaryUtil.PutU32(region, o + 16, 0);
                    BinaryUtil.PutU32(region, o + 20, 0);
                }
                else
                {
                    if (dataPos + item.Length > regionLen)
                        throw new InvalidDataException(Lang.T("VHDX メタデータ領域に収まりません: ", "Metadata does not fit in the VHDX metadata region: ") + src.Name);
                    Buffer.BlockCopy(item, 0, region, dataPos, item.Length);
                    BinaryUtil.PutU32(region, o + 16, (uint)dataPos);
                    BinaryUtil.PutU32(region, o + 20, (uint)item.Length);
                    // 各項目は 8 バイト境界に揃える
                    dataPos = (int)BinaryUtil.RoundUp(dataPos + item.Length, 8);
                }
                BinaryUtil.PutU32(region, o + 24, e.Flags);
            }
            return region;
        }

        /// <summary>
        /// コピー先 VHDX を開き直し、元 (ログ適用後) と構造が一致することを検証する。
        /// </summary>
        private static void VerifyVhdxCopy(VhdxImage src, string dstPath, string parentFileName, string parentAbsolutePath)
        {
            using (var dst = new VhdxImage(new FileRandomAccess(dstPath)))
            {
                string err = null;
                if (dst.HadPendingLog) err = "log still pending";
                else if (dst.Header.DataWriteGuid != src.Header.DataWriteGuid) err = "DataWriteGuid changed";
                else if (dst.VirtualSize != src.VirtualSize) err = "VirtualSize";
                else if (dst.BlockSize != src.BlockSize) err = "BlockSize";
                else if (dst.LogicalSectorSize != src.LogicalSectorSize) err = "LogicalSectorSize";
                else if (dst.PhysicalSectorSize != src.PhysicalSectorSize) err = "PhysicalSectorSize";
                else if (dst.VirtualDiskId != src.VirtualDiskId) err = "Page83Data";
                else if (dst.IsDifferencing != src.IsDifferencing) err = "HasParent";
                else if (dst.BatOffset != src.BatOffset || dst.BatLength != src.BatLength) err = "BAT region";
                else if (src.IsDifferencing)
                {
                    if (dst.ParentIdentityGuid != src.ParentIdentityGuid) err = "parent_linkage";
                    else if (dst.GetParentLocatorValue("relative_path") != ".\\" + parentFileName) err = "relative_path";
                    else if (dst.GetParentLocatorValue("volume_path") != null) err = "volume_path remains";
                    else if (!string.IsNullOrEmpty(parentAbsolutePath) && dst.GetParentLocatorValue("absolute_win32_path") != parentAbsolutePath) err = "absolute_win32_path";
                }
                if (err == null)
                {
                    long entries = src.BatLength / 8;
                    for (long i = 0; i < entries; i++)
                    {
                        if (src.GetBatEntry(i) != dst.GetBatEntry(i)) { err = "BAT entry " + i; break; }
                    }
                }
                if (err == null && src.IsDifferencing)
                {
                    // セクタビットマップブロックの内容を比較する
                    long chunks = (src.PayloadBlockCount + src.ChunkRatio - 1) / src.ChunkRatio;
                    byte[] a = new byte[VhdxConst.OneMb], b = new byte[VhdxConst.OneMb];
                    for (long c = 0; c < chunks && err == null; c++)
                    {
                        ulong e = src.GetSectorBitmapEntry(c);
                        if ((int)(e & 7) != VhdxConst.SectorBitmapPresent) continue;
                        long off = (long)(e >> 20) * VhdxConst.OneMb;
                        src.ReadRaw(off, a, 0, a.Length);
                        dst.ReadRaw(off, b, 0, b.Length);
                        if (!BinaryUtil.BytesEqual(a, 0, b, 0, a.Length)) err = "sector bitmap " + c;
                    }
                }
                if (err == null)
                {
                    // ログで更新されたページがコピー先に反映されていることを確認する
                    byte[] page = new byte[4096];
                    foreach (var kv in src.LogOverlayPages)
                    {
                        if (kv.Key < VhdxConst.OneMb) continue; // ヘッダ領域は書き直している
                        if (kv.Key >= src.MetadataOffset && kv.Key < src.MetadataOffset + src.MetadataLength) continue;
                        dst.ReadRaw(kv.Key, page, 0, 4096);
                        if (!BinaryUtil.BytesEqual(page, 0, kv.Value, 0, 4096)) { err = "log page @" + kv.Key; break; }
                    }
                }
                if (err != null)
                    throw new InvalidDataException(Lang.T("書き換え後の VHDX の検証に失敗しました (", "Verification of the modified VHDX failed (") + err + "): " + dstPath);
            }
            Log.Detail(Lang.T("  VHDX 修正後の構造検証 OK: ", "  Structure of the modified VHDX verified: ") + dstPath);
        }

        // ============================================================
        // VHD
        // ============================================================

        /// <summary>
        /// VHD をコピーし、差分なら親ロケータを書き換える。
        /// </summary>
        public static void CopyVhd(VhdImage src, string dstPath, string parentFileName, string parentAbsolutePath, string parentDstPath)
        {
            if (!src.IsDifferencing)
            {
                CopyRawVerified(src.RawFile, dstPath);
                return;
            }
            // 親の同一性検証 (UniqueId)
            using (IVirtualDiskImage parent = VirtualDiskFactory.Open(new FileRandomAccess(parentDstPath)))
            {
                var pv = parent as VhdImage;
                if (pv == null) throw new InvalidDataException(Lang.T("差分 VHD の親が VHD ではありません: ", "Parent of a differencing VHD is not a VHD: ") + parentDstPath);
                if (pv.IdentityGuid != src.ParentIdentityGuid)
                    throw new InvalidDataException(string.Format(Lang.T(
                        "親子関係の検証に失敗しました (親の UniqueId {0} が子の ParentUniqueId {1} と一致しません)。子={2} 親={3}",
                        "Parent-child verification failed (parent UniqueId {0} does not match the child's ParentUniqueId {1}). child={2} parent={3}"),
                        pv.IdentityGuid.ToString("B"), src.ParentIdentityGuid.ToString("B"), src.Name, parentDstPath));
                if (pv.TimeStamp != src.ParentTimeStamp)
                    Log.Warn(Lang.T("差分 VHD の親タイムスタンプが親ファイルと一致しません (UniqueId は一致): ", "Parent timestamp of a differencing VHD does not match (UniqueId matches): ") + src.Name);
                if (pv.VirtualSize != src.VirtualSize)
                    throw new InvalidDataException(Lang.T("親子で仮想サイズが異なります: ", "Virtual size differs between parent and child: ") + src.Name);
            }
            CopyRawVerified(src.RawFile, dstPath);
            byte[] dh = (byte[])src.DynamicHeader.Clone();
            string rel = ".\\" + parentFileName;
            using (var fs = new FileStream(dstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                bool relWritten = false;
                foreach (VhdParentLocator pl in src.ParentLocators)
                {
                    int o = 576 + pl.Index * 24;
                    long space = pl.PlatformDataSpace < 512 ? pl.PlatformDataSpace * 512L : pl.PlatformDataSpace;
                    string value = null;
                    if (pl.PlatformCode == "W2ru") value = rel;
                    else if (pl.PlatformCode == "W2ku" && !string.IsNullOrEmpty(parentAbsolutePath)) value = parentAbsolutePath;
                    byte[] v = value == null ? null : Encoding.Unicode.GetBytes(value);
                    if (v == null || v.Length > space)
                    {
                        // 無効化する (元ホストのパスへ誤って接続されないように)
                        Array.Clear(dh, o, 24);
                        continue;
                    }
                    byte[] area = new byte[space];
                    Buffer.BlockCopy(v, 0, area, 0, v.Length);
                    fs.Position = pl.PlatformDataOffset;
                    fs.Write(area, 0, area.Length);
                    BinaryUtil.PutBeU32(dh, o + 8, (uint)v.Length);
                    if (pl.PlatformCode == "W2ru") relWritten = true;
                }
                if (!relWritten)
                    throw new InvalidDataException(Lang.T("差分 VHD に相対パスの親ロケータ (W2ru) を書けませんでした: ", "Could not write the relative parent locator (W2ru) of a differencing VHD: ") + src.Name);
                // ParentUnicodeName (UTF-16BE, 512 バイト) に親ファイル名を設定
                Array.Clear(dh, 64, 512);
                byte[] pn = Encoding.BigEndianUnicode.GetBytes(parentFileName);
                Buffer.BlockCopy(pn, 0, dh, 64, Math.Min(pn.Length, 510));
                BinaryUtil.PutBeU32(dh, 36, 0);
                BinaryUtil.PutBeU32(dh, 36, VhdImage.ComputeChecksum(dh, 0, dh.Length, 36));
                fs.Position = src.DynamicHeaderOffset;
                fs.Write(dh, 0, dh.Length);
                fs.Flush(true);
            }
            // 検証: 開き直して親ロケータとビットマップ/BAT が同じであること
            using (var dst = new VhdImage(new FileRandomAccess(dstPath)))
            {
                string err = null;
                if (dst.ParentIdentityGuid != src.ParentIdentityGuid) err = "ParentUniqueId";
                else if (dst.IdentityGuid != src.IdentityGuid) err = "UniqueId";
                else if (dst.BatEntryCount != src.BatEntryCount) err = "BAT";
                else
                {
                    bool relOk = false;
                    foreach (var pl in dst.ParentLocators) if (pl.PlatformCode == "W2ru" && pl.Value == rel) relOk = true;
                    if (!relOk) err = "W2ru";
                    for (int i = 0; i < src.BatEntryCount && err == null; i++)
                        if (src.GetBatEntry(i) != dst.GetBatEntry(i)) err = "BAT entry " + i;
                }
                if (err != null)
                    throw new InvalidDataException(Lang.T("書き換え後の VHD の検証に失敗しました (", "Verification of the modified VHD failed (") + err + "): " + dstPath);
            }
        }

        // ============================================================
        // マージ (差分チェーンを 1 つの可変 VHDX に統合)
        // ============================================================

        /// <summary>
        /// 差分チェーンの最終状態を新しい可変 VHDX に書き出す。
        /// </summary>
        /// <param name="chain">チェーン (先頭が葉)</param>
        /// <param name="dstPath">出力先 (新規作成)</param>
        /// <returns>書き込んだデータブロック数</returns>
        public static long MergeChainToVhdx(VirtualDiskChain chain, string dstPath)
        {
            var progress = ProgressReporter.Current;
            IVirtualDiskImage leaf = chain.Leaf;
            IVirtualDiskImage baseImg = chain.Base;
            int blockSize = baseImg.Format == VirtualDiskFormat.Vhdx ? baseImg.BlockSize : 32 * 1024 * 1024;
            if (blockSize < VhdxConst.OneMb || blockSize > 256 * VhdxConst.OneMb || (blockSize & (blockSize - 1)) != 0) blockSize = 32 * 1024 * 1024;
            long virtualSize = leaf.VirtualSize;
            int lss = leaf.LogicalSectorSize;
            int pss = leaf.PhysicalSectorSize;
            // VHD の仮想サイズは 512 の倍数。VHDX (4K 論理セクタ) へは変換しないので 512 のまま
            if (virtualSize % lss != 0) virtualSize = BinaryUtil.RoundUp(virtualSize, lss);
            Guid diskId = leaf.VirtualDiskId;
            long written;
            using (var w = new VhdxWriter(dstPath, virtualSize, blockSize, lss, pss, diskId))
            {
                byte[] buf = new byte[blockSize];
                for (long b = 0; b < w.PayloadBlocks; b++)
                {
                    long pos = b * blockSize;
                    int len = (int)Math.Min(blockSize, virtualSize - pos);
                    if (chain.HasAnyData(pos, len))
                    {
                        chain.ReadExactlyAllowShort(pos, buf, len);
                        if (!BinaryUtil.IsAllZero(buf, 0, len)) w.WriteBlock(b, buf, len);
                        progress.Add(len); // 進捗はデータのあるブロックだけを数える
                    }
                    else if ((b & 4095) == 0)
                    {
                        progress.MaybePrint(false); // データの無い領域が長く続く場合も定期的に表示する
                    }
                }
                w.Finish();
                written = w.WrittenBlocks;
            }
            VerifyMergedVhdx(chain, dstPath);
            return written;
        }

        /// <summary>チェーンから読む (仮想サイズを超える部分は 0)。</summary>
        private static void ReadExactlyAllowShort(this VirtualDiskChain chain, long pos, byte[] buf, int len)
        {
            int done = 0;
            while (done < len)
            {
                int n = chain.ReadAt(pos + done, buf, done, len - done);
                if (n <= 0) { Array.Clear(buf, done, len - done); break; }
                done += n;
            }
        }

        /// <summary>
        /// 統合した VHDX を検証する: 構造を開き直して確認し、データの一部 (先頭・末尾・ランダムなブロック) を元のチェーンと比較する。
        /// (全量比較は MergeChainToVhdx の読み取りと同等のコストになるため、オプション指定時のみ行う)
        /// </summary>
        private static void VerifyMergedVhdx(VirtualDiskChain chain, string dstPath)
        {
            using (var img = new VhdxImage(new FileRandomAccess(dstPath)))
            {
                if (img.VirtualSize < chain.Length || img.IsDifferencing || img.HadPendingLog)
                    throw new InvalidDataException(Lang.T("統合した VHDX の構造検証に失敗しました: ", "Structure verification of the merged VHDX failed: ") + dstPath);
                var outChain = new VirtualDiskChain(new List<IVirtualDiskImage> { img }, false);
                long blocks = (chain.Length + img.BlockSize - 1) / img.BlockSize;
                var sample = new List<long> { 0, blocks - 1 };
                var rnd = new Random(12345);
                for (int i = 0; i < 16 && blocks > 2; i++) sample.Add((long)(rnd.NextDouble() * blocks));
                int chunk = 1024 * 1024;
                byte[] a = new byte[chunk], b = new byte[chunk];
                foreach (long blk in sample)
                {
                    long pos = blk * img.BlockSize + (long)(rnd.NextDouble() * Math.Max(1, img.BlockSize - chunk)) / 4096 * 4096;
                    if (pos >= chain.Length) continue;
                    int len = (int)Math.Min(chunk, chain.Length - pos);
                    chain.ReadExactlyAllowShort(pos, a, len);
                    outChain.ReadExactlyAllowShort(pos, b, len);
                    if (!BinaryUtil.BytesEqual(a, 0, b, 0, len))
                        throw new InvalidDataException(Lang.T("統合した VHDX の内容検証に失敗しました (位置 ", "Content verification of the merged VHDX failed (offset ") + pos + "): " + dstPath);
                }
            }
            Log.Detail(Lang.T("  統合 VHDX の検証 OK (構造 + 抜き取り比較): ", "  Merged VHDX verified (structure + sampled comparison): ") + dstPath);
        }

        /// <summary>
        /// 統合した VHDX を元チェーンと全量比較する (時間がかかる。テスト・検証用)。
        /// </summary>
        public static void FullCompare(VirtualDiskChain chain, string dstPath)
        {
            using (var img = new VhdxImage(new FileRandomAccess(dstPath)))
            {
                var outChain = new VirtualDiskChain(new List<IVirtualDiskImage> { img }, false);
                int chunk = 4 * 1024 * 1024;
                byte[] a = new byte[chunk], b = new byte[chunk];
                for (long pos = 0; pos < chain.Length; pos += chunk)
                {
                    int len = (int)Math.Min(chunk, chain.Length - pos);
                    bool any = chain.HasAnyData(pos, len) || outChain.HasAnyData(pos, len);
                    if (!any) continue;
                    chain.ReadExactlyAllowShort(pos, a, len);
                    outChain.ReadExactlyAllowShort(pos, b, len);
                    if (!BinaryUtil.BytesEqual(a, 0, b, 0, len))
                        throw new InvalidDataException("Full compare mismatch at " + pos + ": " + dstPath);
                }
            }
        }
    }
}
