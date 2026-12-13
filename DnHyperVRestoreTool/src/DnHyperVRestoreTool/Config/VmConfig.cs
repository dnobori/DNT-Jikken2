// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Config/VmConfig.cs
// 目的: 構成ファイルの木 (ConfigNode) から、VM / チェックポイントの設定を復元に必要な形で取り出す。
// 仕様・方針:
//   - VM 本体とチェックポイント (スナップショット) は同じ形式。type_id で区別する。
//   - SCSI コントローラ番号 = manifest 上の SCSI コントローラの出現順。合成 NIC の順序も manifest 順。
//     レガシー NIC は 1 つのデバイス内の ethernet_cardN の順。
//   - VLAN / MAC スプーフィングは NIC の Connection/Feature_<GUID>/Setting_<GUID>/Data のバイナリを解読する
//     (レイアウトは format_analysis.md 参照)。
//   - 統合サービスの Enabled キーが無い場合は既定値 (ゲストサービスインターフェイスのみ無効、他は有効) とする。
//   - 値が読めない項目は null (= 新しい VM の既定値のまま) として扱い、推測で値を作らない。
// 注意: 名前・パス等の文字列は元の値をそのまま保持する (エスケープは出力側で行う)。
//   - v1.06: バックアップ実行日時の検証に使う、VM の最後の起動・停止・状態変化の日時 (last_powered_on_time 等) を読む。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:59 JST (初版) / 2026-12-13 17:59 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>デバイス種別 GUID 等の定数。</summary>
    internal static class HvGuids
    {
        public static readonly Guid IdeController = new Guid("83f8638b-8dca-4152-9eda-2ca8b33039b4");
        public static readonly Guid ScsiController = new Guid("d422512d-2bf2-4752-809d-7b82b5fcb1b4");
        public static readonly Guid SyntheticNic = new Guid("2fc216b0-d2e2-4967-9b6d-b8a5c9ca2778");
        public static readonly Guid LegacyNic = new Guid("718032da-6efb-4ef4-8152-9a2fbda945bf");
        public static readonly Guid ComPorts = new Guid("8e3a359f-559a-4b6a-98a9-1690a6100ed7");
        public static readonly Guid Floppy = new Guid("8f0d2762-0b00-4e04-af4f-19010527cb93");
        public static readonly Guid Bios = new Guid("ac6b8dc1-3257-4a70-b1b2-a9c9215659ad");
        public static readonly Guid GuestRuntimeState = new Guid("917bd8cb-3bb6-4124-9383-b7d21ac07f79");
        public static readonly Guid Heartbeat = new Guid("84eaae65-2f2e-45f5-9bb5-0e857dc8eb47");
        public static readonly Guid Kvp = new Guid("2a34b1c2-fd73-4043-8a5b-dd2159bc743f");
        public static readonly Guid Shutdown = new Guid("9f8233ac-be49-4c79-8ee3-e7e1985b2077");
        public static readonly Guid TimeSync = new Guid("2497f4de-e9fa-4204-80e4-4b75c46419c0");
        public static readonly Guid Vss = new Guid("5ced1297-4598-4915-a5fc-ad21bb4d02a4");
        public static readonly Guid GuestService = new Guid("6c09bb55-d683-4da0-8931-c9bf705f6480");
        public static readonly Guid FeatureVlan = new Guid("952C5004-4465-451C-8CB8-FA9AB382B773");
        public static readonly Guid FeatureSecurity = new Guid("776E0BA7-94A1-41C8-8F28-951F524251B5");

        /// <summary>統合サービス (GUID, 英語名, 日本語名, 既定で有効か)。</summary>
        public static readonly IntegrationServiceInfo[] IntegrationServices = new[]
        {
            new IntegrationServiceInfo(GuestService, "Guest Service Interface", "ゲスト サービス インターフェイス", false),
            new IntegrationServiceInfo(Heartbeat, "Heartbeat", "ハートビート", true),
            new IntegrationServiceInfo(Kvp, "Key-Value Pair Exchange", "キー値ペア交換", true),
            new IntegrationServiceInfo(Shutdown, "Shutdown", "オペレーティング システムのシャットダウン", true),
            new IntegrationServiceInfo(TimeSync, "Time Synchronization", "時刻の同期", true),
            new IntegrationServiceInfo(Vss, "VSS", "バックアップ (ボリューム シャドウ コピー)", true),
        };
    }

    /// <summary>統合サービスの情報。</summary>
    internal sealed class IntegrationServiceInfo
    {
        public readonly Guid Id;
        public readonly string NameEn;
        public readonly string NameJa;
        public readonly bool DefaultEnabled;
        public IntegrationServiceInfo(Guid id, string en, string ja, bool def) { Id = id; NameEn = en; NameJa = ja; DefaultEnabled = def; }
    }

    /// <summary>ドライブ (IDE / SCSI 上のディスクまたは DVD)。</summary>
    internal sealed class VmDrive
    {
        /// <summary>"IDE" または "SCSI"。</summary>
        public string ControllerType;
        /// <summary>コントローラ番号。</summary>
        public int ControllerNumber;
        /// <summary>コントローラ上の位置。</summary>
        public int ControllerLocation;
        /// <summary>構成上の種別 (VHD / ISO / PHYSICAL など)。</summary>
        public string DriveType;
        /// <summary>元のパス。</summary>
        public string PathName = "";
        /// <summary>仮想ハードディスクなら true。</summary>
        public bool IsHardDisk { get { return string.Equals(DriveType, "VHD", StringComparison.OrdinalIgnoreCase); } }
        /// <summary>DVD ドライブなら true。</summary>
        public bool IsDvd { get { return string.Equals(DriveType, "ISO", StringComparison.OrdinalIgnoreCase) || string.Equals(DriveType, "DVD", StringComparison.OrdinalIgnoreCase); } }
        /// <summary>物理ディスク (パススルー) なら true。</summary>
        public bool IsPhysical { get { return string.Equals(DriveType, "PHYSICAL", StringComparison.OrdinalIgnoreCase) || string.Equals(DriveType, "PASSTHROUGH", StringComparison.OrdinalIgnoreCase); } }
        /// <summary>IOPS 上限 (0 = 無制限)。</summary>
        public long IopsLimit;
        /// <summary>IOPS 予約。</summary>
        public long IopsReservation;
        /// <summary>表示用の位置。</summary>
        public string LocationText { get { return ControllerType + " " + ControllerNumber + ":" + ControllerLocation; } }
    }

    /// <summary>SCSI コントローラ。</summary>
    internal sealed class VmScsiController
    {
        public int Number;
        public string InstanceId;
        public Guid ChannelInstanceGuid;
        public readonly List<VmDrive> Drives = new List<VmDrive>();
    }

    /// <summary>VLAN 設定。</summary>
    internal sealed class VmVlan
    {
        /// <summary>0=未設定(Untagged), 1=Access, 2=Trunk, 3=Private。</summary>
        public int Mode;
        public int AccessId;
        public int NativeId;
        public List<int> AllowedIds = new List<int>();
        /// <summary>1=Isolated, 2=Community, 3=Promiscuous。</summary>
        public int PrivateMode;
        public int PrimaryId;
        public int SecondaryId;
        public List<int> SecondaryIds = new List<int>();

        /// <summary>ID のリストを "1-4094" や "10,20-30" の形式にする。</summary>
        public static string ToRangeText(List<int> ids)
        {
            if (ids == null || ids.Count == 0) return "";
            var sorted = new List<int>(ids);
            sorted.Sort();
            var sb = new StringBuilder();
            int start = sorted[0], prev = sorted[0];
            for (int i = 1; i <= sorted.Count; i++)
            {
                if (i < sorted.Count && sorted[i] == prev + 1) { prev = sorted[i]; continue; }
                if (i < sorted.Count && sorted[i] == prev) continue;
                if (sb.Length > 0) sb.Append(',');
                sb.Append(start == prev ? start.ToString(CultureInfo.InvariantCulture) : start + "-" + prev);
                if (i < sorted.Count) { start = sorted[i]; prev = sorted[i]; }
            }
            return sb.ToString();
        }

        /// <summary>表示用。</summary>
        public override string ToString()
        {
            switch (Mode)
            {
                case 1: return "Access VLAN " + AccessId;
                case 2: return "Trunk native " + NativeId + " allowed " + ToRangeText(AllowedIds);
                case 3:
                    string pm = PrivateMode == 1 ? "Isolated" : PrivateMode == 2 ? "Community" : PrivateMode == 3 ? "Promiscuous" : "?" + PrivateMode;
                    return "Private " + pm + " primary " + PrimaryId + (PrivateMode == 3 ? " secondary " + ToRangeText(SecondaryIds) : " secondary " + SecondaryId);
                default: return "Untagged";
            }
        }
    }

    /// <summary>ネットワークアダプタ。</summary>
    internal sealed class VmNic
    {
        public bool IsLegacy;
        public string Name = "";
        /// <summary>MAC アドレス (12 桁の 16 進, 区切り無し, 大文字)。</summary>
        public string MacAddress = "";
        public bool StaticMac;
        public string SwitchName = "";
        public bool Connected;
        public string InstanceId = "";
        public Guid ChannelInstanceGuid;
        public bool MacSpoofing;
        public bool DeviceNaming;
        public VmVlan Vlan;
        /// <summary>MAC を "00-15-5D-..." 形式にする。</summary>
        public string MacDisplay
        {
            get
            {
                if (MacAddress.Length != 12) return MacAddress;
                var sb = new StringBuilder();
                for (int i = 0; i < 12; i += 2) { if (i > 0) sb.Append('-'); sb.Append(MacAddress, i, 2); }
                return sb.ToString();
            }
        }
    }

    /// <summary>
    /// VM またはチェックポイントの構成。
    /// </summary>
    internal sealed class VmConfig
    {
        // ---- 基本 ----
        public string Name = "";
        public Guid Id;
        public Guid LogicalId;
        public string TypeId = "";
        public bool IsSnapshot { get { return string.Equals(TypeId, "Snapshots", StringComparison.OrdinalIgnoreCase); } }
        public Guid ParentInstanceId;
        public Guid LastAppliedInstanceId;
        public DateTime? CreationTimeUtc;
        /// <summary>作成日時を構成ファイル自体の作成日時から得た場合 true (構成内に記録が無い場合)。</summary>
        public bool CreationTimeFromFile;
        /// <summary>v1.06: 最後に電源を切った日時 (properties/last_powered_off_time。無ければ null)。</summary>
        public DateTime? LastPoweredOffUtc;
        /// <summary>v1.06: 最後に起動した日時 (properties/last_powered_on_time。無ければ null)。</summary>
        public DateTime? LastPoweredOnUtc;
        /// <summary>v1.06: 最後に状態が変化した日時 (properties/last_state_change_time。無ければ null)。</summary>
        public DateTime? LastStateChangeUtc;
        public int Generation = 1;
        /// <summary>構成バージョン (major*256+minor)。</summary>
        public int ConfigVersion;
        public string Notes = "";
        /// <summary>チェックポイントの種別 (2=通常, 32768=バックアップ時の回復チェックポイント)。</summary>
        public long SnapshotType;
        public List<Guid> SnapshotList = new List<Guid>();
        public string SavedStateType = "";
        public string SavedStateMemLocation = "";

        // ---- メモリ ----
        public long? MemoryStartupMb;
        public bool? DynamicMemory;
        public long? MemoryMinimumMb;
        public long? MemoryMaximumMb;
        public long? MemoryBufferPercent;
        /// <summary>メモリの重み (構成値。Set-VMMemory -Priority = 値/100)。</summary>
        public long? MemoryPriority;

        // ---- プロセッサ ----
        public long? ProcessorCount;
        public long? ProcessorLimit;
        public long? ProcessorReservation;
        public long? ProcessorWeight;
        public bool? ProcessorCompatibilityForMigration;
        public bool? ProcessorCompatibilityForOlderOs;
        public bool? ExposeVirtualizationExtensions;
        public long? HwThreadCountPerCore;

        // ---- ストレージ ----
        public readonly List<VmDrive> IdeDrives = new List<VmDrive>();
        public readonly List<VmScsiController> ScsiControllers = new List<VmScsiController>();
        public bool HasFloppy;
        public string FloppyPath = "";

        // ---- その他デバイス ----
        public readonly List<VmNic> Nics = new List<VmNic>();
        public string Com1 = "";
        public string Com2 = "";
        public bool HasComDevice;

        // ---- BIOS / ファームウェア ----
        public List<string> BiosBootOrder = new List<string>();
        public bool? NumLock;
        public string BiosGuid = "";
        public string BiosSerialNumber = "";
        public string BaseBoardSerialNumber = "";
        public string ChassisSerialNumber = "";
        public string ChassisAssetTag = "";
        public bool? SecureBoot;
        public string SecureBootTemplateId = "";
        public bool? PauseAfterBootFailure;
        public long? PxePreferredProtocol;
        public UefiNvram ConfigNvram;
        public string GuestStateFilePath = "";

        // ---- 統合サービス・電源・チェックポイント ----
        public readonly Dictionary<Guid, bool> IntegrationServices = new Dictionary<Guid, bool>();
        public long? StartupAction;
        public long? StartupDelaySeconds;
        public long? ShutdownAction;
        public bool? AutomaticCheckpoints;
        public long? CheckpointUserType;

        /// <summary>元の構成ファイルの木。</summary>
        public ConfigNode Root;

        /// <summary>構成ファイルのパス (表示用)。</summary>
        public string SourcePath = "";

        /// <summary>全てのハードディスク (IDE → SCSI の順)。</summary>
        public List<VmDrive> AllHardDisks
        {
            get
            {
                var list = new List<VmDrive>();
                foreach (VmDrive d in IdeDrives) if (d.IsHardDisk) list.Add(d);
                foreach (VmScsiController c in ScsiControllers) foreach (VmDrive d in c.Drives) if (d.IsHardDisk) list.Add(d);
                return list;
            }
        }

        /// <summary>構成バージョンの表示 ("10.0" 等)。</summary>
        public string ConfigVersionText { get { return HyperVVersions.VersionText(ConfigVersion); } }

        /// <summary>
        /// 構成ファイルの木から読み取る。
        /// </summary>
        /// <param name="root">ルート (configuration)</param>
        /// <param name="sourcePath">表示用のパス</param>
        public static VmConfig FromConfig(ConfigNode root, string sourcePath)
        {
            var c = new VmConfig { Root = root, SourcePath = sourcePath };
            c.Name = root.GetString("properties/name", "");
            c.Id = ParseGuid(root.GetString("properties/global_id", ""));
            c.LogicalId = ParseGuid(root.GetString("settings/global/logical_id", ""));
            if (c.LogicalId == Guid.Empty) c.LogicalId = c.Id;
            c.TypeId = root.GetString("properties/type_id", "");
            c.ParentInstanceId = ParseGuid(root.GetString("properties/parent_instance_id", ""));
            c.LastAppliedInstanceId = ParseGuid(root.GetString("properties/last_applied_instance_id", ""));
            byte[] ct = root.GetBytes("properties/creation_time");
            if (ct != null && ct.Length >= 8) c.CreationTimeUtc = BinaryUtil.FileTimeToUtc(BinaryUtil.I64(ct, 0));
            else
            {
                long? cti = root.GetInt("properties/creation_time");
                if (cti.HasValue) c.CreationTimeUtc = BinaryUtil.FileTimeToUtc(cti.Value);
            }
            // v1.06: VM の状態変化の日時 (同名の VM のバックアップのうち最新のものを選ぶ際の検証に使う)
            c.LastPoweredOffUtc = FileTimeOrNull(root.GetInt("properties/last_powered_off_time"));
            c.LastPoweredOnUtc = FileTimeOrNull(root.GetInt("properties/last_powered_on_time"));
            c.LastStateChangeUtc = FileTimeOrNull(root.GetInt("properties/last_state_change_time"));
            long subtype = root.GetInt("properties/subtype") ?? 0;
            c.Generation = subtype == 1 ? 2 : 1;
            c.ConfigVersion = (int)(root.GetInt("properties/version") ?? 0);
            c.Notes = root.GetString("properties/notes", "");
            c.SnapshotType = root.GetInt("global_settings/snapshots/type") ?? 0;
            ConfigNode slist = root.Get("global_settings/snapshots/list");
            if (slist != null)
            {
                foreach (ConfigNode n in slist.Children)
                {
                    string g = n.GetString("guid", null);
                    if (g != null) { Guid gg = ParseGuid(g); if (gg != Guid.Empty) c.SnapshotList.Add(gg); }
                }
            }
            c.SavedStateType = root.GetString("savedstate/type", "");
            c.SavedStateMemLocation = root.GetString("savedstate/memlocation", "");

            // メモリ
            c.MemoryStartupMb = root.GetInt("settings/memory/bank/size");
            c.DynamicMemory = root.GetBool("settings/memory/bank/dynamic_memory_enabled");
            c.MemoryMinimumMb = root.GetInt("settings/memory/bank/reservation");
            c.MemoryMaximumMb = root.GetInt("settings/memory/bank/limit");
            c.MemoryBufferPercent = root.GetInt("settings/memory/bank/target_memory_buffer");
            c.MemoryPriority = root.GetInt("settings/memory/bank/priority");

            // プロセッサ
            c.ProcessorCount = root.GetInt("settings/processors/count");
            c.ProcessorLimit = root.GetInt("settings/processors/limit");
            c.ProcessorReservation = root.GetInt("settings/processors/reservation");
            c.ProcessorWeight = root.GetInt("settings/processors/weight");
            c.ProcessorCompatibilityForMigration = root.GetBool("settings/processors/features/limit");
            c.ProcessorCompatibilityForOlderOs = root.GetBool("settings/processors/limit_cpuid");
            c.ExposeVirtualizationExtensions = root.GetBool("settings/processors/nested_virtualization/enabled");
            c.HwThreadCountPerCore = root.GetInt("settings/processors/hwthreads");

            // 電源・チェックポイント
            c.StartupAction = root.GetInt("global_settings/power/host_startup/action");
            c.StartupDelaySeconds = root.GetInt("global_settings/power/host_startup/delay");
            c.ShutdownAction = root.GetInt("global_settings/power/host_shutdown/action");
            c.AutomaticCheckpoints = root.GetBool("global_settings/snapshots/enable_automatic");
            c.CheckpointUserType = root.GetInt("global_settings/snapshots/user_type");

            // manifest に従ってデバイスを読む
            var manifest = new List<KeyValuePair<Guid, string>>();
            ConfigNode man = root.Child("manifest");
            if (man != null)
            {
                foreach (ConfigNode v in man.Children)
                {
                    if (!v.Name.StartsWith("vdev", StringComparison.OrdinalIgnoreCase)) continue;
                    Guid dev = ParseGuid(v.GetString("device", ""));
                    string inst = v.GetString("instance", "");
                    manifest.Add(new KeyValuePair<Guid, string>(dev, inst));
                }
            }
            bool hasLegacy = false, hasIde = false;
            foreach (var m in manifest)
            {
                ConfigNode dn = DeviceNode(root, m.Value);
                if (m.Key == HvGuids.IdeController) hasIde = true;
                else if (m.Key == HvGuids.ScsiController)
                {
                    var sc = new VmScsiController { Number = c.ScsiControllers.Count, InstanceId = m.Value };
                    if (dn != null)
                    {
                        sc.ChannelInstanceGuid = ParseGuid(dn.GetString("ChannelInstanceGuid", ""));
                        ReadDrives(dn, "SCSI", sc.Number, sc.Drives, true);
                    }
                    c.ScsiControllers.Add(sc);
                }
                else if (m.Key == HvGuids.SyntheticNic)
                {
                    if (dn != null) c.Nics.Add(ReadSyntheticNic(dn, m.Value));
                }
                else if (m.Key == HvGuids.LegacyNic) hasLegacy = true;
                else if (m.Key == HvGuids.Floppy) c.HasFloppy = true;
                else if (m.Key == HvGuids.ComPorts) c.HasComDevice = true;
            }
            // 構成バージョン 5.0 以前の XML 構成では、IDE コントローラ等のエミュレートデバイスは manifest に
            // 記載されない (デバイスのノードだけが存在する) ため、ノードの存在でも判断する
            if (DeviceNode(root, HvGuids.IdeController.ToString("D")) != null) hasIde = true;
            if (DeviceNode(root, HvGuids.LegacyNic.ToString("D")) != null) hasLegacy = true;
            if (hasIde)
            {
                ConfigNode ide = DeviceNode(root, HvGuids.IdeController.ToString("D"));
                if (ide != null)
                {
                    for (int ctl = 0; ctl < 2; ctl++)
                    {
                        ConfigNode cn = ide.Child("controller" + ctl);
                        if (cn == null) continue;
                        for (int dr = 0; dr < 2; dr++)
                        {
                            ConfigNode d = cn.Child("drive" + dr);
                            if (d == null) continue;
                            string type = d.GetString("type", "NONE");
                            if (string.Equals(type, "NONE", StringComparison.OrdinalIgnoreCase)) continue;
                            c.IdeDrives.Add(new VmDrive { ControllerType = "IDE", ControllerNumber = ctl, ControllerLocation = dr, DriveType = type, PathName = d.GetString("pathname", "") ?? "", IopsLimit = d.GetInt("iops_limit") ?? 0, IopsReservation = d.GetInt("iops_reservation") ?? 0 });
                        }
                    }
                }
            }
            if (hasLegacy)
            {
                ConfigNode ln = DeviceNode(root, HvGuids.LegacyNic.ToString("D"));
                if (ln != null)
                {
                    for (int i = 0; i < 16; i++)
                    {
                        ConfigNode card = ln.Child("ethernet_card" + i);
                        if (card == null) continue;
                        c.Nics.Add(ReadLegacyNic(card, i));
                    }
                }
            }
            ConfigNode fl = DeviceNode(root, HvGuids.Floppy.ToString("D"));
            if (fl != null)
            {
                c.HasFloppy = true;
                c.FloppyPath = fl.GetString("controller0/drive0/pathname", "") ?? "";
            }
            ConfigNode com = DeviceNode(root, HvGuids.ComPorts.ToString("D"));
            if (com != null)
            {
                c.HasComDevice = true;
                c.Com1 = com.GetString("port0/connection", "") ?? "";
                c.Com2 = com.GetString("port1/connection", "") ?? "";
            }

            // BIOS / ファームウェア
            ConfigNode bios = DeviceNode(root, HvGuids.Bios.ToString("D"));
            if (bios != null)
            {
                for (int i = 0; i < 8; i++)
                {
                    string dev = bios.GetString("boot/device" + i, null);
                    if (dev != null) c.BiosBootOrder.Add(dev);
                }
                c.NumLock = bios.GetBool("num_lock");
                c.BiosGuid = bios.GetString("bios_guid", "") ?? "";
                c.BiosSerialNumber = bios.GetString("bios_serial_number", "") ?? "";
                c.BaseBoardSerialNumber = bios.GetString("base_board/serial_number", "") ?? "";
                c.ChassisSerialNumber = bios.GetString("chassis/serial_number", "") ?? "";
                c.ChassisAssetTag = bios.GetString("chassis/asset_tag", "") ?? "";
                c.SecureBoot = bios.GetBool("secure_boot_enabled");
                c.SecureBootTemplateId = bios.GetString("secure_boot_template_id", "") ?? "";
                c.PauseAfterBootFailure = bios.GetBool("pause_after_boot_failure");
                c.PxePreferredProtocol = bios.GetInt("pxe_preferred_protocol");
                c.ConfigNvram = UefiNvram.FromConfig(bios);
            }
            ConfigNode grs = DeviceNode(root, HvGuids.GuestRuntimeState.ToString("D"));
            if (grs != null) c.GuestStateFilePath = grs.GetString("StateFilePath", "") ?? "";

            // 統合サービス (manifest にあるものだけ)
            foreach (IntegrationServiceInfo isi in HvGuids.IntegrationServices)
            {
                bool present = manifest.Count == 0 || manifest.Exists(m => m.Key == isi.Id);
                if (!present) continue;
                ConfigNode n = DeviceNode(root, isi.Id.ToString("D"));
                bool? en = n == null ? null : n.GetBool("Enabled");
                c.IntegrationServices[isi.Id] = en ?? isi.DefaultEnabled;
            }
            return c;
        }

        /// <summary>v1.06: FILETIME (整数) を UTC の日時にする (値が無い・0 以下・範囲外なら null)。</summary>
        private static DateTime? FileTimeOrNull(long? ft)
        {
            if (!ft.HasValue) return null;
            return BinaryUtil.FileTimeToUtc(ft.Value);
        }

        /// <summary>デバイスのノード (_instance_) を得る。</summary>
        private static ConfigNode DeviceNode(ConfigNode root, string instance)
        {
            if (string.IsNullOrEmpty(instance)) return null;
            string key = "_" + instance.Trim('{', '}') + "_";
            return root.Child(key);
        }

        private static void ReadDrives(ConfigNode dn, string type, int number, List<VmDrive> list, bool scsi)
        {
            ConfigNode ctl = dn.Child("controller0");
            if (ctl == null) return;
            foreach (ConfigNode d in ctl.Children)
            {
                if (!d.Name.StartsWith("drive", StringComparison.OrdinalIgnoreCase)) continue;
                int loc;
                if (!int.TryParse(d.Name.Substring(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out loc)) continue;
                string dtype = d.GetString("type", "NONE");
                if (string.Equals(dtype, "NONE", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new VmDrive { ControllerType = type, ControllerNumber = number, ControllerLocation = loc, DriveType = dtype, PathName = d.GetString("pathname", "") ?? "", IopsLimit = d.GetInt("iops_limit") ?? 0, IopsReservation = d.GetInt("iops_reservation") ?? 0 });
            }
            list.Sort((a, b) => a.ControllerLocation.CompareTo(b.ControllerLocation));
        }

        private static VmNic ReadSyntheticNic(ConfigNode dn, string instance)
        {
            var n = new VmNic { IsLegacy = false, InstanceId = instance };
            n.Name = dn.GetString("FriendlyName", "") ?? "";
            n.MacAddress = NormalizeMac(dn.GetString("MacAddress", ""));
            n.StaticMac = dn.GetBool("MacAddressIsStatic") ?? false;
            n.Connected = dn.GetBool("IsConnected") ?? true;
            n.ChannelInstanceGuid = ParseGuid(dn.GetString("ChannelInstanceGuid", ""));
            n.DeviceNaming = dn.GetBool("DeviceNamingEnabled") ?? false;
            ReadConnection(dn.Child("Connection"), n);
            return n;
        }

        private static VmNic ReadLegacyNic(ConfigNode card, int index)
        {
            var n = new VmNic { IsLegacy = true, InstanceId = "ethernet_card" + index };
            n.Name = card.GetString("friendly_name", "") ?? "";
            byte[] mac = card.GetBytes("mac_address");
            if (mac != null && mac.Length == 6) n.MacAddress = BinaryUtil.ToHex(mac, 0, 6).ToUpperInvariant();
            else n.MacAddress = NormalizeMac(card.GetString("mac_address", ""));
            n.StaticMac = card.GetBool("mac_address_is_static") ?? false;
            n.Connected = card.GetBool("IsConnected") ?? true;
            ReadConnection(card.Child("Connection"), n);
            return n;
        }

        private static void ReadConnection(ConfigNode conn, VmNic n)
        {
            if (conn == null) { n.Connected = false; return; }
            n.SwitchName = conn.GetString("AltSwitchName", "") ?? "";
            foreach (ConfigNode f in conn.Children)
            {
                if (!f.Name.StartsWith("Feature_", StringComparison.OrdinalIgnoreCase)) continue;
                Guid fid = ParseGuid(f.Name.Substring(8));
                byte[] data = null;
                foreach (ConfigNode s in f.Children)
                {
                    if (s.Name.StartsWith("Setting_", StringComparison.OrdinalIgnoreCase)) { data = s.GetBytes("Data"); if (data != null) break; }
                }
                if (data == null) continue;
                if (fid == HvGuids.FeatureVlan) n.Vlan = DecodeVlan(data);
                else if (fid == HvGuids.FeatureSecurity && data.Length >= 4) n.MacSpoofing = BinaryUtil.U32(data, 0) == 1;
            }
            if (n.SwitchName.Length == 0) n.Connected = false;
        }

        /// <summary>VLAN 設定のバイナリを解読する。</summary>
        public static VmVlan DecodeVlan(byte[] d)
        {
            if (d == null || d.Length < 40) return null;
            var v = new VmVlan();
            v.Mode = (int)BinaryUtil.U32(d, 0);
            v.AccessId = BinaryUtil.U16(d, 4);
            v.NativeId = BinaryUtil.U16(d, 6);
            v.PrivateMode = (int)BinaryUtil.U32(d, 8);
            v.PrimaryId = BinaryUtil.U16(d, 12);
            v.SecondaryId = BinaryUtil.U16(d, 14);
            uint trunkCount = BinaryUtil.U32(d, 24);
            uint trunkOffset = BinaryUtil.U32(d, 28);
            uint secCount = BinaryUtil.U32(d, 32);
            uint secOffset = BinaryUtil.U32(d, 36);
            for (uint i = 0; i < trunkCount && trunkOffset + i * 2 + 2 <= d.Length; i++) v.AllowedIds.Add(BinaryUtil.U16(d, (int)(trunkOffset + i * 2)));
            for (uint i = 0; i < secCount && secOffset + i * 2 + 2 <= d.Length; i++) v.SecondaryIds.Add(BinaryUtil.U16(d, (int)(secOffset + i * 2)));
            return v;
        }

        /// <summary>MAC 文字列を 12 桁の大文字 16 進に正規化する。</summary>
        public static string NormalizeMac(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder();
            foreach (char ch in s)
            {
                if (Uri.IsHexDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
            }
            return sb.ToString();
        }

        /// <summary>GUID 文字列を解析する (失敗時は Guid.Empty)。</summary>
        public static Guid ParseGuid(string s)
        {
            if (string.IsNullOrEmpty(s)) return Guid.Empty;
            Guid g;
            if (Guid.TryParse(s.Trim(), out g)) return g;
            return Guid.Empty;
        }
    }
}
