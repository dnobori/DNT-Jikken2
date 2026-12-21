using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Win32;
using System.Windows.Forms;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;


internal class Program
{
    public const string AppTitle = "RDCMan Stub ツール";

    public static void Main(string[] args)
    {
        try
        {
            bool editMode = false;

            if (args.Length < 1)
            {
                MessageBox.Show("引数を指定してください。\r\n\r\n第一引数: rdg ファイル名\r\n第二引数 (オプション): [/edit]\r\n第三引数 (オプション): ユニークアプリ名\r\n第四引数 (オプション): アイコンファイル名およびインデックス", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (args.Length >= 2)
            {
                if (args[1].Equals("/edit", StringComparison.InvariantCultureIgnoreCase))
                {
                    editMode = true;
                }
            }

            string appName = "";

            if (args.Length >= 3)
            {
                appName = args[2].Trim();

                if (appName == "none")
                {
                    appName = "";
                }
            }

            string iconPath = "";
            int iconIndex = 0;

            if (args.Length >= 4)
            {
                iconPath = args[3].Trim();

                string[] tokens = iconPath.Split(',');

                if (tokens.Length >= 1)
                {
                    iconPath = tokens[0];
                }

                if (tokens.Length >= 2)
                {
                    try
                    {
                        iconIndex = int.Parse(tokens[1]);
                    }
                    catch { }
                }
            }

            if (iconPath != "" && File.Exists(iconPath) == false)
            {
                MessageBox.Show($"アイコンファイル \"{appName}\" が不存在です。");
            }

            bool appNameOk = true;

            foreach (char c in appName)
            {
                bool ok = false;
                if (c >= '0' && c <= '9') ok = true;
                if (c >= 'a' && c <= 'z') ok = true;
                if (c >= 'A' && c <= 'Z') ok = true;
                if (c == '_' || c == '-') ok = true;
                if (c == '.') ok = true;
                if (ok == false)
                {
                    appNameOk = false;
                }
            }

            if (appName.Trim() == ".." || appName.Trim() == ".")
            {
                appNameOk = false;
            }

            if (appNameOk == false)
            {
                MessageBox.Show($"アプリ名 \"{appName}\" が不正です。");
                return;
            }

            DateTime now = DateTime.Now;
            DateTime oldNow = now.AddMonths(-2);

            string myExePath = GetAppRealProcessExeFileNameInternal();
            string myExeDir = Path.GetDirectoryName(myExePath);
            string rdcManRealExePath = Path.Combine(myExeDir, "RDCManReal", "RDCMan.exe");

            string rdcManRealAppCooyDirPath = Path.Combine(Path.GetDirectoryName(rdcManRealExePath), "_AppCopy");

            if (File.Exists(rdcManRealExePath) == false)
            {
                throw new Exception($"File \"{rdcManRealExePath}\" not found.");
            }

            string rdgPath = args[0];

            if (rdgPath.IndexOf(".rdgcopy", StringComparison.InvariantCultureIgnoreCase) != -1)
            {
                throw new Exception(".rdgcopy ディレクトリ内のファイルは、指定できません。");
            }

            if (Directory.Exists(rdcManRealAppCooyDirPath) == false)
            {
                try
                {
                    Directory.CreateDirectory(rdcManRealAppCooyDirPath);
                }
                catch { }
            }

            if (appName != "")
            {
                string newExeFileName = Path.Combine(rdcManRealAppCooyDirPath, Path.GetFileNameWithoutExtension(rdcManRealExePath) + "_" + appName + ".exe");

                try
                {
                    File.Copy(rdcManRealExePath, newExeFileName, true);
                }
                catch { }

                rdcManRealExePath = newExeFileName;
            }

            if (editMode == false)
            {
                // 指定された rdg ファイルと同一のディレクトリにコピーディレクトリを作成
                string rdgDir = Path.GetDirectoryName(rdgPath);

                string copyDir = Path.Combine(rdgDir, ".rdgcopy");

                if (Directory.Exists(copyDir) == false)
                {
                    Directory.CreateDirectory(copyDir);
                }

                // ファイル名生成
                string copyFileName = ".copy." + Path.GetFileNameWithoutExtension(rdgPath) + "." + DateTimeToYymmddStr(now, yearTwoDigits: true) + "_" + DateTimeToHhmmssStr(now, millisecs: true) + Path.GetExtension(rdgPath);
                string copyFilePath = Path.Combine(copyDir, copyFileName);

                // コピー
                File.Copy(rdgPath, copyFilePath, true);
                File.SetLastWriteTime(copyFilePath, now);

                // 実行
                if (iconPath == "")
                {
                    Run(rdcManRealExePath, "\"" + copyFilePath + "\"");
                }
                else
                {
                    string linkDirPath = Path.Combine(rdcManRealAppCooyDirPath, "_links");
                    try
                    {
                        Directory.CreateDirectory(linkDirPath);
                    }
                    catch { }

                    string linkFullPath = Path.Combine(linkDirPath, Path.GetFileNameWithoutExtension(rdcManRealExePath) + "_link.lnk");

                    CreateLinkWithIcon(linkFullPath, rdcManRealExePath, "\"" + copyFilePath + "\"", Path.GetDirectoryName(copyFilePath), iconPath, iconIndex);

                    Run(linkFullPath, "");
                }

                // GC
                DirectoryInfo di = new DirectoryInfo(copyDir);

                string ext = Path.GetExtension(rdgPath);

                if (string.IsNullOrEmpty(ext) == false)
                {
                    foreach (var file in di.GetFileSystemInfos())
                    {
                        if (file.Attributes.HasFlag(FileAttributes.Directory) == false)
                        {
                            if (file.Name.StartsWith(".copy.", StringComparison.InvariantCultureIgnoreCase) && file.Name.EndsWith(ext))
                            {
                                if (file.LastWriteTime <= oldNow)
                                {
                                    try
                                    {
                                        File.Delete(file.FullName);
                                    }
                                    catch { }
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                // 実行
                if (iconPath == "")
                {
                    Run(rdcManRealExePath, "\"" + rdgPath + "\"");
                }
                else
                {
                    string linkDirPath = Path.Combine(rdcManRealAppCooyDirPath, "_links");
                    try
                    {
                        Directory.CreateDirectory(linkDirPath);
                    }
                    catch { }

                    string linkFullPath = Path.Combine(linkDirPath, Path.GetFileNameWithoutExtension(rdcManRealExePath) + "_link.lnk");

                    CreateLinkWithIcon(linkFullPath, rdcManRealExePath, "\"" + rdgPath + "\"", Path.GetDirectoryName(rdgPath), iconPath, iconIndex);

                    Run(linkFullPath, "");
                }

            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    static string GetAppRealProcessExeFileNameInternal()
    {
        try
        {
            Process myProcess = Process.GetCurrentProcess();

            Process myProcess2 = Process.GetProcessById(myProcess.Id);

            return myProcess2.MainModule.FileName;
        }
        catch
        {
            throw new SystemException("GetAppRealProcessExeFileNameInternal: Failed to obtain the path.");
        }
    }

    // プログラムを起動する
    public static Process Run(string exeName, string args, bool shellExecute = false)
    {
        Process p = new Process();
        p.StartInfo.FileName = exeName;
        p.StartInfo.Arguments = args;

        if (shellExecute)
        {
            p.StartInfo.UseShellExecute = true;
        }

        p.Start();

        return p;
    }

    public static string DateTimeToHhmmssStr(DateTime dt, string zeroValue = "", bool millisecs = false)
    {
        string ret = dt.ToString("HHmmss");

        if (millisecs)
        {
            long ticks = dt.Ticks % 10000000;
            if (ticks >= 9990000)
            {
                ticks = 9990000;
            }

            string msecStr = ((decimal)ticks / (decimal)10000000).ToString(".000");

            ret += msecStr;
        }

        return ret;
    }
    public static string DateTimeToYymmddStr(DateTime dt, string zeroValue = "", bool yearTwoDigits = false)
    {
        string ret = dt.ToString("yyyyMMdd");

        if (yearTwoDigits)
        {
            ret = ret.Substring(2);
        }

        return ret;
    }




    /// <summary>
    /// 指定された実行ファイルに対する Windows ショートカットを作成し、
    /// 起動引数、作業フォルダーおよびアイコンを設定する。
    ///
    /// 保存先のディレクトリが存在しない場合は自動的に作成する。
    /// 同名のショートカットが存在する場合は上書きする。
    /// </summary>
    /// <param name="lnkFullPath">
    /// 作成するショートカットファイルのフルパス。
    /// 拡張子は .lnk とする。
    /// </param>
    /// <param name="targetExePath">
    /// リンク先となる実行ファイルのフルパス。
    /// </param>
    /// <param name="arguments">
    /// 実行ファイルに渡すコマンドライン引数。
    /// 引数が不要な場合は null または空文字列を指定する。
    /// </param>
    /// <param name="workingDirPath">
    /// 実行時の作業フォルダーのパス。
    /// null、空文字列または空白のみの場合は、
    /// 実行ファイルが存在するフォルダーを使用する。
    /// </param>
    /// <param name="iconPath">
    /// アイコンを格納するファイルのフルパス。
    /// .ico、.exe、.dll ファイルなどを指定する。
    /// </param>
    /// <param name="iconIndex">
    /// アイコンのインデックス。
    /// 先頭のアイコンは 0 を指定する。
    /// 通常の .ico ファイルの場合は 0 を指定する。
    /// </param>
    /// <returns>
    /// 戻り値なし。正常終了した場合はショートカット作成完了。
    /// </returns>
    /// <exception cref="ArgumentException">
    /// 必須引数が未指定、または拡張子やパスが不正な場合。
    /// </exception>
    /// <exception cref="FileNotFoundException">
    /// 実行ファイルまたはアイコンファイルが存在しない場合。
    /// </exception>
    /// <exception cref="DirectoryNotFoundException">
    /// 指定された作業フォルダーが存在しない場合。
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">
    /// ファイルまたはディレクトリへのアクセス権限がない場合。
    /// </exception>
    /// <exception cref="IOException">
    /// ファイル入出力処理に失敗した場合。
    /// </exception>
    /// <exception cref="COMException">
    /// Windows シェルの COM 操作に失敗した場合。
    /// </exception>
    public static void CreateLinkWithIcon(
        string lnkFullPath,
        string targetExePath,
        string arguments,
        string workingDirPath,
        string iconPath,
        int iconIndex)
    {
        // ------------------------------------------------------------
        // 1. 必須引数の確認
        // ------------------------------------------------------------

        if (string.IsNullOrWhiteSpace(lnkFullPath))
        {
            throw new ArgumentException(
                "ショートカットファイルのパスが指定されていません。",
                "lnkFullPath");
        }

        if (string.IsNullOrWhiteSpace(targetExePath))
        {
            throw new ArgumentException(
                "実行ファイルのパスが指定されていません。",
                "targetExePath");
        }

        if (string.IsNullOrWhiteSpace(iconPath))
        {
            throw new ArgumentException(
                "アイコンファイルのパスが指定されていません。",
                "iconPath");
        }

        // コマンドライン引数に終端文字が含まれていると、
        // COM 側で文字列が途中までしか認識されないため拒否する。
        if (arguments != null && arguments.IndexOf('\0') >= 0)
        {
            throw new ArgumentException(
                "コマンドライン引数に無効な文字が含まれています。",
                "arguments");
        }

        // ------------------------------------------------------------
        // 2. パスの正規化
        // ------------------------------------------------------------

        lnkFullPath = Path.GetFullPath(lnkFullPath);
        targetExePath = Path.GetFullPath(targetExePath);
        iconPath = Path.GetFullPath(iconPath);

        // ショートカットの拡張子を確認する。
        if (!string.Equals(
            Path.GetExtension(lnkFullPath),
            ".lnk",
            StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "ショートカットの拡張子は .lnk を指定してください。",
                "lnkFullPath");
        }

        // ------------------------------------------------------------
        // 3. 実行ファイルの存在確認
        // ------------------------------------------------------------

        if (!File.Exists(targetExePath))
        {
            throw new FileNotFoundException(
                "指定された実行ファイルが存在しません。",
                targetExePath);
        }

        // ------------------------------------------------------------
        // 4. アイコンファイルの存在確認
        // ------------------------------------------------------------

        if (!File.Exists(iconPath))
        {
            throw new FileNotFoundException(
                "指定されたアイコンファイルが存在しません。",
                iconPath);
        }

        // ------------------------------------------------------------
        // 5. 作業フォルダーの設定
        // ------------------------------------------------------------

        if (string.IsNullOrWhiteSpace(workingDirPath))
        {
            // 作業フォルダーが未指定の場合は、
            // 実行ファイルが存在するフォルダーを使用する。
            workingDirPath = Path.GetDirectoryName(targetExePath);
        }
        else
        {
            workingDirPath = Path.GetFullPath(workingDirPath);
        }

        if (!Directory.Exists(workingDirPath))
        {
            throw new DirectoryNotFoundException(
                "指定された作業フォルダーが存在しません。"
                + Environment.NewLine
                + workingDirPath);
        }

        // ------------------------------------------------------------
        // 6. 保存先ディレクトリの作成
        // ------------------------------------------------------------

        string shortcutDirectory =
            Path.GetDirectoryName(lnkFullPath);

        if (string.IsNullOrEmpty(shortcutDirectory))
        {
            throw new ArgumentException(
                "ショートカットの保存先が不正です。",
                "lnkFullPath");
        }

        // 既に存在する場合も正常終了する。
        Directory.CreateDirectory(shortcutDirectory);

        // ------------------------------------------------------------
        // 7. Windows ショートカットの作成
        // ------------------------------------------------------------

        // COM オブジェクトの参照を保持する。
        object shellLinkObject = null;

        try
        {
            // Windows 標準の ShellLink COM オブジェクトを生成する。
            shellLinkObject = new ShellLink();

            // Unicode 対応のショートカット操作インターフェイスを取得する。
            IShellLinkW shellLink = (IShellLinkW)shellLinkObject;

            // リンク先の実行ファイルを設定する。
            // パスに空白が含まれていても二重引用符は不要。
            shellLink.SetPath(targetExePath);

            // コマンドライン引数を設定する。
            // null の場合は空文字列を設定する。
            shellLink.SetArguments(arguments ?? string.Empty);

            // 実行時の作業フォルダーを設定する。
            shellLink.SetWorkingDirectory(workingDirPath);

            // アイコンファイルとアイコンインデックスを設定する。
            // ファイルパスとインデックスは別々に指定する。
            shellLink.SetIconLocation(iconPath, iconIndex);

            // ショートカットの実行時ウィンドウ状態を通常表示にする。
            shellLink.SetShowCmd(ShowNormal);

            // ファイル保存用の COM インターフェイスを取得する。
            IPersistFile persistFile = (IPersistFile)shellLinkObject;

            // ショートカットをファイルとして保存する。
            // 第2引数の true は保存先を現在のファイルとして記憶する指定。
            persistFile.Save(lnkFullPath, true);
        }
        finally
        {
            // --------------------------------------------------------
            // 8. COM オブジェクトの解放
            // --------------------------------------------------------

            // IShellLinkW と IPersistFile は、
            // 同じ COM オブジェクトに対するインターフェイスである。
            //
            // 個別に解放すると二重解放の原因となるため、
            // このメソッド内で生成した元のオブジェクトを解放する。
            //
            // 例外が発生した場合も finally により解放される。

            if (shellLinkObject != null &&
                Marshal.IsComObject(shellLinkObject))
            {
                Marshal.FinalReleaseComObject(shellLinkObject);
            }
        }
    }


    /// <summary>
    /// ウィンドウを通常の状態で表示する。
    /// Windows API の SW_SHOWNORMAL に相当する。
    /// </summary>
    private const int ShowNormal = 1;

    /// <summary>
    /// Windows 標準の ShellLink COM クラス。
    ///
    /// Windows シェルが提供するショートカット操作オブジェクト。
    /// 実際の処理は Windows 側で実装されている。
    /// </summary>
    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    /// <summary>
    /// Windows ショートカットを操作する Unicode 対応インターフェイス。
    ///
    /// 重要事項
    /// COM インターフェイスではメソッドの宣言順序が重要である。
    /// Windows SDK の IShellLinkW と同じ順序で宣言する必要がある。
    ///
    /// 使用していないメソッドも削除したり並べ替えたりしてはならない。
    ///
    /// 各メソッドのネイティブ戻り値は HRESULT である。
    /// PreserveSig 属性を指定しないことで、失敗時には
    /// .NET Framework が HRESULT を例外へ変換する。
    /// </summary>
    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        /// <summary>
        /// リンク先のファイルパスを取得する。
        /// </summary>
        /// <param name="filePath">取得先文字列バッファー。</param>
        /// <param name="capacity">バッファーの文字数。</param>
        /// <param name="findData">
        /// WIN32_FIND_DATAW 構造体へのポインター。
        /// 不要な場合は IntPtr.Zero を指定する。
        /// </param>
        /// <param name="flags">取得条件を指定するフラグ。</param>
        void GetPath(
            [Out, MarshalAs(UnmanagedType.LPWStr)]
            StringBuilder filePath,
            int capacity,
            IntPtr findData,
            uint flags);

        /// <summary>
        /// リンク先の項目識別子リストを取得する。
        /// </summary>
        /// <param name="itemIdList">
        /// 項目識別子リストへのポインター。
        /// </param>
        void GetIDList(
            out IntPtr itemIdList);

        /// <summary>
        /// リンク先の項目識別子リストを設定する。
        /// </summary>
        /// <param name="itemIdList">
        /// 項目識別子リストへのポインター。
        /// </param>
        void SetIDList(
            IntPtr itemIdList);

        /// <summary>
        /// ショートカットの説明を取得する。
        /// </summary>
        /// <param name="description">説明の取得先。</param>
        /// <param name="capacity">バッファーの文字数。</param>
        void GetDescription(
            [Out, MarshalAs(UnmanagedType.LPWStr)]
            StringBuilder description,
            int capacity);

        /// <summary>
        /// ショートカットの説明を設定する。
        /// </summary>
        /// <param name="description">設定する説明。</param>
        void SetDescription(
            [MarshalAs(UnmanagedType.LPWStr)]
            string description);

        /// <summary>
        /// 作業フォルダーを取得する。
        /// </summary>
        /// <param name="directoryPath">作業フォルダーの取得先。</param>
        /// <param name="capacity">バッファーの文字数。</param>
        void GetWorkingDirectory(
            [Out, MarshalAs(UnmanagedType.LPWStr)]
            StringBuilder directoryPath,
            int capacity);

        /// <summary>
        /// 作業フォルダーを設定する。
        /// </summary>
        /// <param name="directoryPath">作業フォルダーのパス。</param>
        void SetWorkingDirectory(
            [MarshalAs(UnmanagedType.LPWStr)]
            string directoryPath);

        /// <summary>
        /// コマンドライン引数を取得する。
        /// </summary>
        /// <param name="arguments">引数の取得先。</param>
        /// <param name="capacity">バッファーの文字数。</param>
        void GetArguments(
            [Out, MarshalAs(UnmanagedType.LPWStr)]
            StringBuilder arguments,
            int capacity);

        /// <summary>
        /// コマンドライン引数を設定する。
        /// </summary>
        /// <param name="arguments">コマンドライン引数。</param>
        void SetArguments(
            [MarshalAs(UnmanagedType.LPWStr)]
            string arguments);

        /// <summary>
        /// ショートカットキーを取得する。
        /// </summary>
        /// <param name="hotKey">ショートカットキーの値。</param>
        void GetHotkey(
            out ushort hotKey);

        /// <summary>
        /// ショートカットキーを設定する。
        /// </summary>
        /// <param name="hotKey">ショートカットキーの値。</param>
        void SetHotkey(
            ushort hotKey);

        /// <summary>
        /// ウィンドウの表示状態を取得する。
        /// </summary>
        /// <param name="showCommand">ウィンドウの表示状態。</param>
        void GetShowCmd(
            out int showCommand);

        /// <summary>
        /// ウィンドウの表示状態を設定する。
        /// </summary>
        /// <param name="showCommand">
        /// 1 は通常表示、3 は最大化、7 は最小化。
        /// </param>
        void SetShowCmd(
            int showCommand);

        /// <summary>
        /// アイコンファイルのパスとインデックスを取得する。
        /// </summary>
        /// <param name="iconPath">アイコンファイルの取得先。</param>
        /// <param name="capacity">バッファーの文字数。</param>
        /// <param name="iconIndex">アイコンインデックス。</param>
        void GetIconLocation(
            [Out, MarshalAs(UnmanagedType.LPWStr)]
            StringBuilder iconPath,
            int capacity,
            out int iconIndex);

        /// <summary>
        /// アイコンファイルのパスとインデックスを設定する。
        /// </summary>
        /// <param name="iconPath">アイコンファイルのフルパス。</param>
        /// <param name="iconIndex">アイコンインデックス。</param>
        void SetIconLocation(
            [MarshalAs(UnmanagedType.LPWStr)]
            string iconPath,
            int iconIndex);

        /// <summary>
        /// リンク先を解決するための相対パスを設定する。
        /// </summary>
        /// <param name="relativePath">相対パス。</param>
        /// <param name="reserved">予約領域。0 を指定する。</param>
        void SetRelativePath(
            [MarshalAs(UnmanagedType.LPWStr)]
            string relativePath,
            uint reserved);

        /// <summary>
        /// 移動または名前変更されたリンク先を解決する。
        /// </summary>
        /// <param name="windowHandle">親ウィンドウのハンドル。</param>
        /// <param name="flags">解決処理のフラグ。</param>
        void Resolve(
            IntPtr windowHandle,
            uint flags);

        /// <summary>
        /// ショートカットのリンク先を設定する。
        /// </summary>
        /// <param name="filePath">リンク先のファイルパス。</param>
        void SetPath(
            [MarshalAs(UnmanagedType.LPWStr)]
            string filePath);
    }
}

