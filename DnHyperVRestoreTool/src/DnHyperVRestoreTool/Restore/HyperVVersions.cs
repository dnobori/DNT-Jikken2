// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Restore/HyperVVersions.cs
// 目的: 復元先 OS (TARGET_OS) と Hyper-V 構成バージョンの対応表、および復元先構成バージョンの選択ロジック。
// 仕様・方針:
//   - 対応表は Microsoft の公開資料 (Supported virtual machine configuration versions) と事前の互換性調査をもとに
//     事前にテーブル化したもの。
//       2012: 4.0 / 2012 R2: 5.0 / 2016: 5.0,6.2,7.0,7.1,8.0 / 2019: 5.0〜9.0 /
//       2022: 8.0〜10.0 / 2025: 8.0〜12.0
//   - 復元先構成バージョンは「復元元の構成バージョンに最も近く、かつ復元先 OS がサポートするもの」を選ぶ。
//     元と同じ版がサポートされていれば同じ版。元が新しすぎる場合は復元先の上限、古すぎる場合は復元先の下限。
//   - New-VM の -Version は 2016 以降のみ、-Generation は 2012 R2 以降のみ指定できる。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:13 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>復元先の想定 OS。</summary>
    internal enum TargetOs
    {
        /// <summary>未指定。</summary>
        None = 0,
        /// <summary>Windows Server 2012。</summary>
        Win2012 = 2012,
        /// <summary>Windows Server 2012 R2。</summary>
        Win2012R2 = 2013,
        /// <summary>Windows Server 2016。</summary>
        Win2016 = 2016,
        /// <summary>Windows Server 2019。</summary>
        Win2019 = 2019,
        /// <summary>Windows Server 2022。</summary>
        Win2022 = 2022,
        /// <summary>Windows Server 2025。</summary>
        Win2025 = 2025,
    }

    /// <summary>
    /// Hyper-V のバージョン関連の表と計算。
    /// </summary>
    internal static class HyperVVersions
    {
        /// <summary>構成バージョンの値 (major * 256 + minor)。</summary>
        public static int V(int major, int minor) { return major * 256 + minor; }

        /// <summary>構成バージョンを "X.Y" 形式にする (不明なら "?")。</summary>
        public static string VersionText(int v)
        {
            if (v <= 0) return Lang.T("不明", "unknown");
            return (v >> 8).ToString(CultureInfo.InvariantCulture) + "." + (v & 0xFF).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>各 OS がサポートする構成バージョン (昇順)。</summary>
        public static int[] SupportedVersions(TargetOs os)
        {
            switch (os)
            {
                case TargetOs.Win2012: return new[] { V(4, 0) };
                case TargetOs.Win2012R2: return new[] { V(5, 0) };
                case TargetOs.Win2016: return new[] { V(5, 0), V(6, 2), V(7, 0), V(7, 1), V(8, 0) };
                case TargetOs.Win2019: return new[] { V(5, 0), V(6, 2), V(7, 0), V(7, 1), V(8, 0), V(8, 1), V(8, 2), V(8, 3), V(9, 0) };
                case TargetOs.Win2022: return new[] { V(8, 0), V(8, 1), V(8, 2), V(8, 3), V(9, 0), V(9, 1), V(9, 2), V(9, 3), V(10, 0) };
                case TargetOs.Win2025: return new[] { V(8, 0), V(8, 1), V(8, 2), V(8, 3), V(9, 0), V(9, 1), V(9, 2), V(9, 3), V(10, 0), V(11, 0), V(12, 0) };
                default: return new int[0];
            }
        }

        /// <summary>OS の既定の構成バージョン (New-VM で -Version を省略した場合)。</summary>
        public static int DefaultVersion(TargetOs os)
        {
            switch (os)
            {
                case TargetOs.Win2012: return V(4, 0);
                case TargetOs.Win2012R2: return V(5, 0);
                case TargetOs.Win2016: return V(8, 0);
                case TargetOs.Win2019: return V(9, 0);
                case TargetOs.Win2022: return V(10, 0);
                case TargetOs.Win2025: return V(12, 0);
                default: return 0;
            }
        }

        /// <summary>OS の表示名。</summary>
        public static string OsName(TargetOs os)
        {
            switch (os)
            {
                case TargetOs.Win2012: return "Windows Server 2012";
                case TargetOs.Win2012R2: return "Windows Server 2012 R2";
                case TargetOs.Win2016: return "Windows Server 2016";
                case TargetOs.Win2019: return "Windows Server 2019";
                case TargetOs.Win2022: return "Windows Server 2022";
                case TargetOs.Win2025: return "Windows Server 2025";
                default: return Lang.T("(未指定)", "(not specified)");
            }
        }

        /// <summary>OS のコマンドライン表記 (WIN2012 等)。</summary>
        public static string OsKeyword(TargetOs os)
        {
            switch (os)
            {
                case TargetOs.Win2012: return "WIN2012";
                case TargetOs.Win2012R2: return "WIN2012R2";
                case TargetOs.Win2016: return "WIN2016";
                case TargetOs.Win2019: return "WIN2019";
                case TargetOs.Win2022: return "WIN2022";
                case TargetOs.Win2025: return "WIN2025";
                default: return "";
            }
        }

        /// <summary>TARGET_OS の文字列を解析する (大文字小文字無視, 失敗時 None)。</summary>
        public static TargetOs ParseTargetOs(string s)
        {
            string k = (s ?? "").Trim().ToUpperInvariant().Replace(" ", "").Replace("_", "");
            switch (k)
            {
                case "WIN2012": return TargetOs.Win2012;
                case "WIN2012R2": return TargetOs.Win2012R2;
                case "WIN2016": return TargetOs.Win2016;
                case "WIN2019": return TargetOs.Win2019;
                case "WIN2022": return TargetOs.Win2022;
                case "WIN2025": return TargetOs.Win2025;
                default: return TargetOs.None;
            }
        }

        /// <summary>New-VM で -Generation を指定できるか (2012 R2 以降)。</summary>
        public static bool SupportsGeneration(TargetOs os) { return os >= TargetOs.Win2012R2; }

        /// <summary>New-VM で -Version を指定できるか (2016 以降)。</summary>
        public static bool SupportsVersionParameter(TargetOs os) { return os >= TargetOs.Win2016; }

        /// <summary>チェックポイントの種類 (CheckpointType) を設定できるか (2016 以降)。</summary>
        public static bool SupportsCheckpointType(TargetOs os) { return os >= TargetOs.Win2016; }

        /// <summary>自動チェックポイント (AutomaticCheckpointsEnabled) を設定できるか (2019 以降)。</summary>
        public static bool SupportsAutomaticCheckpoints(TargetOs os) { return os >= TargetOs.Win2019; }

        /// <summary>セキュアブートテンプレートを指定できるか (2016 以降)。</summary>
        public static bool SupportsSecureBootTemplate(TargetOs os) { return os >= TargetOs.Win2016; }

        /// <summary>
        /// 構成バージョンが本来どの Windows で導入されたかの説明。
        /// </summary>
        public static string IntroducedText(int v)
        {
            switch (v)
            {
                case 0x0400: return "Windows Server 2012 / Windows 8";
                case 0x0500: return "Windows Server 2012 R2 / Windows 8.1";
                case 0x0602: return "Windows 10 1511 (Windows Server 2016 Technical Preview)";
                case 0x0700: return "Windows Server 2016 Technical Preview";
                case 0x0701: return "Windows Server 2016 Technical Preview";
                case 0x0800: return "Windows Server 2016 / Windows 10 1607";
                case 0x0801: return "Windows 10 1703";
                case 0x0802: return "Windows 10 1709";
                case 0x0803: return "Windows 10 1803";
                case 0x0900: return "Windows Server 2019 / Windows 10 1809";
                case 0x0901: return "Windows 10 1903";
                case 0x0902: return "Windows 10 1909";
                case 0x0903: return "Windows 10 2004";
                case 0x0A00: return "Windows Server 2022 / Windows 11 21H2";
                case 0x0B00: return "Windows 11 22H2";
                case 0x0C00: return "Windows Server 2025 / Windows 11 24H2";
                default:
                    if (v > 0x0C00) return Lang.T("本ツールの表より新しい Windows", "a Windows newer than this tool's table");
                    return Lang.T("不明な Windows", "unknown Windows");
            }
        }

        /// <summary>
        /// 構成バージョンをサポートする Windows Server の一覧の説明。
        /// </summary>
        public static string SupportingHostsText(int v)
        {
            var list = new List<string>();
            foreach (TargetOs os in AllTargets)
            {
                if (Array.IndexOf(SupportedVersions(os), v) >= 0) list.Add(OsName(os).Replace("Windows Server ", ""));
            }
            string intro = IntroducedText(v);
            if (list.Count == 0)
                return Lang.T("本来は ", "originally ") + intro + Lang.T(" で導入。Windows Server 2012〜2025 のいずれの既定対応表にも無い版です", " ; not in the support table of Windows Server 2012-2025");
            return Lang.T("本来は ", "originally ") + intro + Lang.T(" で導入。対応する Windows Server: ", " ; supported by Windows Server ") + string.Join(", ", list.ToArray());
        }

        /// <summary>全 TARGET_OS (古い順)。</summary>
        public static readonly TargetOs[] AllTargets = { TargetOs.Win2012, TargetOs.Win2012R2, TargetOs.Win2016, TargetOs.Win2019, TargetOs.Win2022, TargetOs.Win2025 };

        /// <summary>
        /// 復元先の構成バージョンを選択する。
        /// </summary>
        /// <param name="source">復元元の構成バージョン</param>
        /// <param name="os">復元先 OS</param>
        /// <param name="reason">選択理由 (表示用)</param>
        /// <returns>選択した構成バージョン</returns>
        public static int ChooseTargetVersion(int source, TargetOs os, out string reason)
        {
            int[] sup = SupportedVersions(os);
            if (sup.Length == 0)
            {
                reason = Lang.T("復元先 OS が不明です", "target OS unknown");
                return source;
            }
            int min = sup[0], max = sup[sup.Length - 1];
            if (source <= 0)
            {
                reason = Lang.T("復元元の構成バージョンが不明のため、", "Source configuration version unknown, so the default version of ") + OsName(os) + Lang.T(" の既定のバージョンを採用", " is used");
                return DefaultVersion(os);
            }
            if (Array.IndexOf(sup, source) >= 0)
            {
                reason = Lang.T("復元元の構成バージョンと同一の版が ", "The same version as the source is supported by ") + OsName(os) + Lang.T(" でサポートされているため、同一の版を採用 (最も忠実)", ", so the same version is used (most faithful)");
                return source;
            }
            if (source > max)
            {
                reason = string.Format(Lang.T(
                    "復元元の構成バージョン {0} は {1} がサポートする上限 {2} より新しいため、復元元に最も近い、{1} でサポートされている上限のバージョン {2} を採用",
                    "The source version {0} is newer than {2}, the newest version supported by {1}, so {2} (the closest version supported by {1}) is used"),
                    VersionText(source), OsName(os), VersionText(max));
                return max;
            }
            if (source < min)
            {
                reason = string.Format(Lang.T(
                    "復元元の構成バージョン {0} は {1} ではサポートされない古い版のため、{1} でサポートされている最も古い (復元元に最も近い) バージョン {2} を採用",
                    "The source version {0} is older than any version supported by {1}, so {2} (the oldest version supported by {1}, closest to the source) is used"),
                    VersionText(source), OsName(os), VersionText(min));
                return min;
            }
            // 範囲内だが一致しない (例: 6.0 等): 元以上で最も近いもの
            int best = max;
            foreach (int x in sup) { if (x >= source) { best = x; break; } }
            reason = string.Format(Lang.T(
                "復元元の構成バージョン {0} は {1} の対応表に無いため、それ以上で最も近いバージョン {2} を採用",
                "The source version {0} is not in the table of {1}, so the closest newer version {2} is used"),
                VersionText(source), OsName(os), VersionText(best));
            return best;
        }

        /// <summary>
        /// 互換性の注意事項を列挙する (復元元が復元先の構成バージョンより新しい場合など)。
        /// </summary>
        public static List<string> CompatibilityNotes(VmConfig c, TargetOs os, int targetVersion)
        {
            var notes = new List<string>();
            int src = c.ConfigVersion;
            if (src > 0 && targetVersion > 0 && src > targetVersion)
            {
                notes.Add(string.Format(Lang.T(
                    "復元元の構成バージョン {0} は復元先の想定構成バージョン {1} より新しい版です。{1} より後の構成バージョンで追加された機能・上限 (仮想プロセッサ数やメモリの上限、新しいデバイス・セキュリティ機能等) は再現されません。",
                    "The source configuration version {0} is newer than the target version {1}. Features and limits added after {1} (vCPU/memory limits, new devices, security features, etc.) are not reproduced."),
                    VersionText(src), VersionText(targetVersion)));
            }
            if (c.Generation == 2 && os == TargetOs.Win2012)
            {
                notes.Add(Lang.T(
                    "第 2 世代 (UEFI) VM ですが、Windows Server 2012 は第 2 世代 VM をサポートしません。第 1 世代として作成されるため、ゲスト OS は起動しない可能性が高いです (Windows Server 2012 R2 以降への復元を推奨)。",
                    "This is a Generation 2 (UEFI) VM, but Windows Server 2012 does not support Generation 2. It will be created as Generation 1 and the guest OS will most likely not boot (restore to Windows Server 2012 R2 or later is recommended)."));
            }
            if (c.Generation == 2 && c.SecureBoot == true && c.SecureBootTemplateId.Length > 0 && !SupportsSecureBootTemplate(os))
            {
                Guid t;
                if (Guid.TryParse(c.SecureBootTemplateId, out t) && t != SecureBootTemplates.MicrosoftWindows && t != Guid.Empty)
                    notes.Add(Lang.T("セキュアブートのテンプレート (", "The Secure Boot template (") + SecureBootTemplates.Name(t) +
                              Lang.T(") は ", ") cannot be selected on ") + OsName(os) + Lang.T(" では指定できません (Microsoft Windows テンプレートのみ)。Linux 等のゲストはセキュアブートを無効にしないと起動しない可能性があります。", " (Microsoft Windows template only). Linux guests etc. may require Secure Boot to be disabled."));
            }
            if (c.ExposeVirtualizationExtensions == true && (targetVersion < V(8, 0) || os < TargetOs.Win2016))
                notes.Add(Lang.T("入れ子になった仮想化 (ExposeVirtualizationExtensions) は復元先の構成バージョン/OS では使用できないため再現されません。", "Nested virtualization (ExposeVirtualizationExtensions) is not available on the target version/OS and is not reproduced."));
            if (c.HwThreadCountPerCore.HasValue && c.HwThreadCountPerCore.Value != 1 && (targetVersion < V(8, 0) || os < TargetOs.Win2016))
                notes.Add(Lang.T("コアあたりのハードウェアスレッド数 (HwThreadCountPerCore) は復元先の構成バージョン/OS では指定できないため再現されません。", "Hardware threads per core (HwThreadCountPerCore) cannot be set on the target version/OS and is not reproduced."));
            if (c.CheckpointUserType.HasValue && c.CheckpointUserType.Value != 5 && !SupportsCheckpointType(os))
                notes.Add(Lang.T("チェックポイントの種類 (", "The checkpoint type (") + CheckpointTypeName(c.CheckpointUserType.Value) + Lang.T(") は ", ") cannot be set on ") + OsName(os) + Lang.T(" では設定できません (標準チェックポイントのみ)。", " (standard checkpoints only)."));
            if (c.AutomaticCheckpoints == true && !SupportsAutomaticCheckpoints(os))
                notes.Add(Lang.T("自動チェックポイントは ", "Automatic checkpoints are not available on ") + OsName(os) + Lang.T(" には無い機能のため再現されません。", ", so they are not reproduced."));
            int maxCpu = os <= TargetOs.Win2012R2 ? 64 : (os <= TargetOs.Win2019 ? 240 : 1024);
            if (c.Generation == 1 && os >= TargetOs.Win2016) maxCpu = 64;
            if (c.ProcessorCount.HasValue && c.ProcessorCount.Value > maxCpu)
                notes.Add(string.Format(Lang.T("仮想プロセッサ数 {0} は復元先の上限 {1} を超えるため、{1} に減らして作成します。", "The vCPU count {0} exceeds the target limit {1}, so {1} is used."), c.ProcessorCount.Value, maxCpu));
            return notes;
        }

        /// <summary>チェックポイントの種類 (user_type) の名前。</summary>
        public static string CheckpointTypeName(long userType)
        {
            switch (userType)
            {
                case 2: return "Disabled";
                case 3: return "Production";
                case 4: return "ProductionOnly";
                case 5: return "Standard";
                default: return "Standard";
            }
        }
    }

    /// <summary>セキュアブートテンプレート。</summary>
    internal static class SecureBootTemplates
    {
        public static readonly Guid MicrosoftWindows = new Guid("1734c6e8-3154-4dda-ba5f-a874cc483422");
        public static readonly Guid MicrosoftUefiCa = new Guid("272e7447-90a4-4563-a4b9-8e4ab00526ce");
        public static readonly Guid OpenSourceShieldedVm = new Guid("4292ae2b-ee2c-42b5-a969-dd8c8463a7ef");

        /// <summary>テンプレート名。</summary>
        public static string Name(Guid g)
        {
            if (g == MicrosoftWindows) return "MicrosoftWindows";
            if (g == MicrosoftUefiCa) return "MicrosoftUEFICertificateAuthority";
            if (g == OpenSourceShieldedVm) return "OpenSourceShieldedVM";
            return g.ToString("D");
        }
    }
}
