// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Restore/WindowsVersion.cs
// 目的: 実行中の Windows のバージョンを正確に取得し、TARGET_OS へ対応付ける。
// 仕様・方針:
//   - GetVersionEx はマニフェストが無いと Windows 8 (6.2) と偽装した値を返すため使わない。
//     ntdll.dll の RtlGetVersion (偽装されない) でメジャー/マイナー/ビルド番号と製品種別 (サーバー/クライアント) を得る。
//   - サーバー: ビルド 9200=2012, 9600=2012 R2, 14393=2016, 17763=2019, 20348=2022, 26100=2025。
//     それ以外の Server ビルド (半期チャネル等) はビルド番号の範囲で近いもの (下位互換側) に対応付ける。
//   - クライアント (Windows 8/10/11) は、その Hyper-V がサポートする構成バージョンの上限が収まる
//     Windows Server を保守的に選ぶ (クライアントで扱えない構成バージョンを選ばないため)。
//   - Windows 以外では使用しない (呼び出し側で判定)。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:13 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 実行中の Windows のバージョン情報。
    /// </summary>
    internal static class WindowsVersion
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OsVersionInfoEx
        {
            public int OSVersionInfoSize;
            public int MajorVersion;
            public int MinorVersion;
            public int BuildNumber;
            public int PlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string CSDVersion;
            public ushort ServicePackMajor;
            public ushort ServicePackMinor;
            public ushort SuiteMask;
            public byte ProductType;
            public byte Reserved;
        }

        [DllImport("ntdll.dll", CharSet = CharSet.Unicode)]
        private static extern int RtlGetVersion(ref OsVersionInfoEx versionInfo);

        /// <summary>実行環境が Windows か。</summary>
        public static bool IsWindows
        {
            get { return Path.DirectorySeparatorChar == '\\'; }
        }

        /// <summary>
        /// RtlGetVersion でバージョンを得る。
        /// </summary>
        /// <param name="major">メジャー</param>
        /// <param name="minor">マイナー</param>
        /// <param name="build">ビルド</param>
        /// <param name="isServer">サーバー製品 (ProductType が 2 または 3) なら true</param>
        /// <returns>成功なら true</returns>
        public static bool TryGet(out int major, out int minor, out int build, out bool isServer)
        {
            major = minor = build = 0;
            isServer = false;
            if (!IsWindows) return false;
            try
            {
                var v = new OsVersionInfoEx();
                v.OSVersionInfoSize = Marshal.SizeOf(typeof(OsVersionInfoEx));
                if (RtlGetVersion(ref v) != 0) return false;
                major = v.MajorVersion;
                minor = v.MinorVersion;
                build = v.BuildNumber;
                isServer = v.ProductType == 2 || v.ProductType == 3; // 1=Workstation, 2=DC, 3=Server
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 実行中の Windows を TARGET_OS に対応付ける。
        /// </summary>
        /// <param name="description">表示用の説明 (検出結果と対応付けの理由)</param>
        /// <returns>対応する TARGET_OS (対応できなければ None)</returns>
        public static TargetOs DetectTargetOs(out string description)
        {
            int major, minor, build;
            bool server;
            if (!TryGet(out major, out minor, out build, out server))
            {
                description = Lang.T("Windows のバージョンを取得できませんでした", "Could not obtain the Windows version");
                return TargetOs.None;
            }
            string ver = string.Format("{0}.{1}.{2} ({3})", major, minor, build, server ? "Server" : Lang.T("クライアント", "Client"));
            TargetOs os = TargetOs.None;
            string why;
            if (major < 6 || (major == 6 && minor < 2))
            {
                description = Lang.T("Windows ", "Windows ") + ver + Lang.T(" は Hyper-V (Windows Server 2012 以降) の復元先として対応していません", " is not supported as a Hyper-V restore target (Windows Server 2012 or later required)");
                return TargetOs.None;
            }
            if (server)
            {
                if (major == 6 && minor == 2) os = TargetOs.Win2012;
                else if (major == 6 && minor == 3) os = TargetOs.Win2012R2;
                else if (build >= 26100) os = TargetOs.Win2025;
                else if (build >= 20348) os = TargetOs.Win2022;
                else if (build >= 17763) os = TargetOs.Win2019;
                else os = TargetOs.Win2016;
                bool exact = build == 9200 || build == 9600 || build == 14393 || build == 17763 || build == 20348 || build == 26100;
                why = exact ? Lang.T("ビルド番号が一致", "build number matches")
                            : Lang.T("LTSC 以外の Server ビルドのため、ビルド番号の範囲で直近の LTSC に対応付け", "non-LTSC Server build, mapped to the nearest preceding LTSC by build number");
            }
            else
            {
                // クライアント Hyper-V: サポートする構成バージョンの上限を超えない Windows Server を選ぶ
                if (major == 6 && minor == 2) os = TargetOs.Win2012;         // Windows 8: 4.0
                else if (major == 6 && minor == 3) os = TargetOs.Win2012R2;  // Windows 8.1: 5.0
                else if (build >= 26100) os = TargetOs.Win2025;              // Windows 11 24H2: 〜12.0
                else if (build >= 22000) os = TargetOs.Win2022;              // Windows 11 21H2〜23H2: 〜10.0/11.0
                else if (build >= 17763) os = TargetOs.Win2019;              // Windows 10 1809〜22H2: 〜9.x
                else os = TargetOs.Win2016;                                  // Windows 10 1607 等
                why = Lang.T("クライアント Windows のため、この Hyper-V が扱える構成バージョンに収まる Windows Server に保守的に対応付け", "client Windows, conservatively mapped to a Windows Server whose configuration versions this Hyper-V can handle");
            }
            description = "Windows " + ver + " → " + HyperVVersions.OsName(os) + " (" + why + ")";
            return os;
        }
    }
}
