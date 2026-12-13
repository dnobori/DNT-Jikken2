// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Backup/SourceFileSystem.cs
// 目的: 復元元ファイルの置き場所を抽象化する。通常のディレクトリ (ローカル/NFS/SMB) と、
//       wbadmin バックアップの外側仮想ディスク内の NTFS ボリュームを同じ操作で扱えるようにする。
// 仕様・方針:
//   - パスは各ファイルシステム固有の表記 (ローカル: OS のフルパス, NTFS: "\dir\file") で扱う。
//   - 名前の比較は大文字小文字を区別しない (Windows 由来のデータのため)。
//   - ローカルファイルは必ず読み取り専用 (FileAccess.Read) で開く。元データへの書き込みは一切行わない。
// 注意: NTFS 側は外側の仮想ディスクチェーンを所有し、Dispose で閉じる。
//   - v1.06: ディレクトリの列挙・ファイル情報の取得の失敗を ScanIssues に記録し、直前の列挙の失敗 (LastListError) を呼び出し元へ示す。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:02 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// ファイルまたはディレクトリのエントリ。
    /// </summary>
    internal sealed class SourceEntry
    {
        /// <summary>所属するファイルシステム。</summary>
        public SourceFileSystem Fs;
        /// <summary>ファイルシステム内のパス。</summary>
        public string Path;
        /// <summary>名前。</summary>
        public string Name;
        /// <summary>ディレクトリなら true。</summary>
        public bool IsDirectory;
        /// <summary>サイズ (ファイルのみ)。</summary>
        public long Length;
        /// <summary>NTFS の MFT レコード番号 (NTFS のみ)。</summary>
        public long Record;

        /// <summary>表示用のフルパス。</summary>
        public string DisplayPath { get { return Fs.DisplayPath(Path); } }

        /// <summary>読み取り用に開く。</summary>
        public IRandomAccess Open() { return Fs.OpenFile(this); }

        /// <summary>全内容を読む (小さなファイル用)。</summary>
        public byte[] ReadAll(long maxBytes)
        {
            using (IRandomAccess ra = Open())
            {
                if (ra.Length > maxBytes) throw new IOException(Lang.T("ファイルが大きすぎます: ", "File too large: ") + DisplayPath);
                return ra.ReadBytes(0, (int)ra.Length);
            }
        }
    }

    /// <summary>
    /// 復元元のファイルシステム。
    /// </summary>
    internal abstract class SourceFileSystem : IDisposable
    {
        /// <summary>説明 (表示用)。</summary>
        public abstract string Description { get; }

        /// <summary>ディレクトリの一覧 (読めなければ空)。</summary>
        public abstract List<SourceEntry> ListDirectory(string path);

        /// <summary>パスのエントリ (無ければ null)。</summary>
        public abstract SourceEntry GetEntry(string path);

        /// <summary>ファイルを開く。</summary>
        public abstract IRandomAccess OpenFile(SourceEntry entry);

        /// <summary>パスを結合する。</summary>
        public abstract string Combine(string dir, string name);

        /// <summary>親ディレクトリのパス。</summary>
        public abstract string GetDirectory(string path);

        /// <summary>表示用のフルパス。</summary>
        public abstract string DisplayPath(string path);

        /// <summary>ディレクトリの区切り文字。</summary>
        public abstract char Separator { get; }

        /// <summary>
        /// ファイルの作成日時 (UTC) を得る。得られない (信頼できない) 場合は null。
        /// </summary>
        /// <param name="entry">対象のエントリ</param>
        /// <returns>作成日時 (UTC) または null</returns>
        public virtual DateTime? GetCreationTimeUtc(SourceEntry entry) { return null; }

        /// <summary>
        /// ディレクトリ内の名前でエントリを探す (大文字小文字を区別しない)。
        /// </summary>
        public SourceEntry FindChild(string dir, string name)
        {
            foreach (SourceEntry e in ListDirectory(dir))
            {
                if (string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) return e;
            }
            return null;
        }

        /// <summary>
        /// ディレクトリ以下を再帰的に探してファイル名が一致するものを返す (深さ制限付き)。
        /// </summary>
        public SourceEntry FindFileRecursive(string dir, string name, int maxDepth)
        {
            SourceEntry direct = FindChild(dir, name);
            if (direct != null && !direct.IsDirectory) return direct;
            if (maxDepth <= 0) return null;
            foreach (SourceEntry e in ListDirectory(dir))
            {
                if (!e.IsDirectory) continue;
                SourceEntry r = FindFileRecursive(e.Path, name, maxDepth - 1);
                if (r != null) return r;
            }
            return null;
        }

        /// <inheritdoc/>
        public virtual void Dispose() { }
    }

    /// <summary>
    /// OS のファイルシステム (ローカルディスク・NFS・SMB 等)。
    /// </summary>
    internal sealed class LocalFileSystem : SourceFileSystem
    {
        /// <summary>共有インスタンス。</summary>
        public static readonly LocalFileSystem Instance = new LocalFileSystem();

        /// <inheritdoc/>
        public override string Description { get { return Lang.T("通常のファイル", "regular files"); } }

        /// <inheritdoc/>
        public override char Separator { get { return System.IO.Path.DirectorySeparatorChar; } }

        /// <summary>v1.06: 直前の ListDirectory で列挙に失敗した場合の理由 (成功なら null)。走査は 1 スレッドで行うため、直後に参照する。</summary>
        public string LastListError { get; private set; }

        /// <inheritdoc/>
        public override List<SourceEntry> ListDirectory(string path)
        {
            var list = new List<SourceEntry>();
            LastListError = null;
            try
            {
                var di = new DirectoryInfo(path);
                foreach (FileSystemInfo fi in di.EnumerateFileSystemInfos())
                {
                    try
                    {
                        bool isDir = (fi.Attributes & FileAttributes.Directory) != 0;
                        // シンボリックリンク/ジャンクションのディレクトリは無限ループ防止のため辿らない
                        if (isDir && (fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        list.Add(new SourceEntry
                        {
                            Fs = this,
                            Path = fi.FullName,
                            Name = fi.Name,
                            IsDirectory = isDir,
                            Length = isDir ? 0 : ((FileInfo)fi).Length,
                        });
                    }
                    catch (Exception ex)
                    {
                        Log.Detail("skip entry: " + fi.FullName + " " + ex.Message);
                        ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("ディレクトリ内の項目の情報を読めません: ", "Cannot read the information of a directory entry: ") + fi.FullName + " (" + ex.Message + ")", null,
                                       Lang.T("この項目は無いものとして扱われます", "this entry is treated as absent"));
                    }
                }
            }
            catch (Exception ex)
            {
                LastListError = ex.Message;
                Log.Detail(Lang.T("ディレクトリを読めません: ", "Cannot read directory: ") + path + " (" + ex.Message + ")");
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("ディレクトリを列挙できません: ", "Cannot enumerate a directory: ") + path + " (" + ex.Message + ")", null,
                               Lang.T("このディレクトリの中は走査・参照できません (バックアップがあっても検出できません)", "this directory cannot be scanned or referenced (backups in it cannot be detected)"));
            }
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        /// <inheritdoc/>
        public override SourceEntry GetEntry(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    return new SourceEntry { Fs = this, Path = fi.FullName, Name = fi.Name, Length = fi.Length };
                }
                if (Directory.Exists(path))
                {
                    var di = new DirectoryInfo(path);
                    return new SourceEntry { Fs = this, Path = di.FullName, Name = di.Name, IsDirectory = true };
                }
            }
            catch (Exception ex)
            {
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("ファイルの情報を読めません: ", "Cannot read the information of a file: ") + path + " (" + ex.Message + ")", null, null);
            }
            return null;
        }

        /// <inheritdoc/>
        public override IRandomAccess OpenFile(SourceEntry entry) { return new FileRandomAccess(entry.Path); }

        /// <inheritdoc/>
        public override DateTime? GetCreationTimeUtc(SourceEntry entry)
        {
            // Windows 以外のファイルシステムでは作成日時 (birth time) が得られない・コピーで変わることが多いため使わない
            if (!WindowsVersion.IsWindows) return null;
            try { return File.GetCreationTimeUtc(entry.Path); } catch (Exception) { return null; }
        }

        /// <inheritdoc/>
        public override string Combine(string dir, string name) { return System.IO.Path.Combine(dir, name); }

        /// <inheritdoc/>
        public override string GetDirectory(string path) { return System.IO.Path.GetDirectoryName(path) ?? path; }

        /// <inheritdoc/>
        public override string DisplayPath(string path) { return path; }
    }

    /// <summary>
    /// 仮想ディスク内の NTFS ボリューム。
    /// </summary>
    internal sealed class NtfsFileSystem : SourceFileSystem
    {
        private readonly NtfsVolume volume;
        private readonly string imageDisplay;
        private readonly string partitionLabel;

        /// <summary>ボリュームの元になった外側イメージのファイル名 (拡張子無し)。WSB ではボリューム GUID。</summary>
        public string ImageBaseName { get; private set; }

        /// <summary>NTFS ボリューム。</summary>
        public NtfsVolume Volume { get { return volume; } }

        /// <summary>
        /// NTFS ファイルシステムを作る。
        /// </summary>
        /// <param name="vol">ボリューム (所有権を移す)</param>
        /// <param name="imageDisplay">外側イメージの表示用パス</param>
        /// <param name="partitionLabel">パーティションの表示用ラベル</param>
        public NtfsFileSystem(NtfsVolume vol, string imageDisplay, string partitionLabel)
        {
            volume = vol;
            this.imageDisplay = imageDisplay;
            this.partitionLabel = partitionLabel;
            ImageBaseName = System.IO.Path.GetFileNameWithoutExtension(imageDisplay.Replace('\\', '/').Substring(imageDisplay.Replace('\\', '/').LastIndexOf('/') + 1));
        }

        /// <inheritdoc/>
        public override string Description
        {
            get { return Lang.T("仮想ディスク内の NTFS (", "NTFS inside virtual disk (") + imageDisplay + " " + partitionLabel + ")"; }
        }

        /// <inheritdoc/>
        public override char Separator { get { return '\\'; } }

        /// <inheritdoc/>
        public override List<SourceEntry> ListDirectory(string path)
        {
            var list = new List<SourceEntry>();
            try
            {
                NtfsDirEntry d = volume.Lookup(path);
                if (d == null || !d.IsDirectory) return list;
                foreach (NtfsDirEntry e in volume.ListDirectory(d.RecordNumber))
                {
                    if (e.RecordNumber < 24 && path.Trim('\\').Length == 0 && e.Name.StartsWith("$")) continue; // メタファイル
                    list.Add(new SourceEntry
                    {
                        Fs = this,
                        Path = Combine(path, e.Name),
                        Name = e.Name,
                        IsDirectory = e.IsDirectory,
                        Length = e.Size,
                        Record = e.RecordNumber,
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Detail("NTFS list failed: " + DisplayPath(path) + " " + ex.Message);
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("仮想ディスク内の NTFS のディレクトリを列挙できません: ", "Cannot enumerate a directory of NTFS inside a virtual disk: ") + DisplayPath(path) + " (" + ex.Message + ")", null, null);
            }
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        /// <inheritdoc/>
        public override SourceEntry GetEntry(string path)
        {
            try
            {
                NtfsDirEntry d = volume.Lookup(path);
                if (d == null) return null;
                string norm = "\\" + string.Join("\\", path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries));
                var e = new SourceEntry { Fs = this, Path = norm, Name = d.Name, IsDirectory = d.IsDirectory, Record = d.RecordNumber };
                if (!d.IsDirectory) e.Length = volume.GetFileSize(d.RecordNumber);
                return e;
            }
            catch (Exception ex)
            {
                Log.Detail("NTFS lookup failed: " + DisplayPath(path) + " " + ex.Message);
                ScanIssues.Add(ScanIssues.KindOf(ex), Lang.T("仮想ディスク内の NTFS のパスを参照できません: ", "Cannot look up a path of NTFS inside a virtual disk: ") + DisplayPath(path) + " (" + ex.Message + ")", null, null);
                return null;
            }
        }

        /// <inheritdoc/>
        public override IRandomAccess OpenFile(SourceEntry entry)
        {
            return volume.OpenFile(entry.Record, DisplayPath(entry.Path));
        }

        /// <inheritdoc/>
        public override DateTime? GetCreationTimeUtc(SourceEntry entry)
        {
            try { return volume.GetCreationTimeUtc(entry.Record); } catch (Exception) { return null; }
        }

        /// <inheritdoc/>
        public override string Combine(string dir, string name)
        {
            if (dir.EndsWith("\\")) return dir + name;
            return dir + "\\" + name;
        }

        /// <inheritdoc/>
        public override string GetDirectory(string path)
        {
            int i = path.TrimEnd('\\').LastIndexOf('\\');
            return i <= 0 ? "\\" : path.Substring(0, i);
        }

        /// <inheritdoc/>
        public override string DisplayPath(string path)
        {
            return imageDisplay + " [" + partitionLabel + "]" + (path.StartsWith("\\") ? path : "\\" + path);
        }

        /// <inheritdoc/>
        public override void Dispose()
        {
            volume.Dispose();
        }
    }
}
