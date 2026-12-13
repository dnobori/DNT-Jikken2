// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Config/UefiNvram.cs
// 目的: 第 2 世代 VM の UEFI 変数 (起動順序 BootOrder / Boot####) を読み出し、起動デバイスを特定する。
// 仕様・方針:
//   - WS2012 R2 (構成 5.0): XML 構成の _ac6b8dc1..._/nvram/_<ベンダGUID><変数名>/data に格納。
//   - WS2016 以降: VM の .vmgs ファイル (固定 VHD + GPT の "Guest Runtime State Partition") 内の UTF-16 JSON。
//     区画先頭は "GUESTRTS" (v1) ヘッダ: +16 u32 更新番号, +32/+64 に 2 つのコピー {u64 位置(512B 単位), u64 割当, u64 有効バイト数, u64}。
//     2 つのコピーのうち解析できる方を使い、両方とも有効なら更新番号の偶奇で新しい方 (偶数→0, 奇数→1) を優先する
//     (サンプル解析からの推定。両者の起動情報が異なる場合は警告を出す)。
//   - Boot#### は EFI_LOAD_OPTION。Hyper-V のデバイスは VenHw(9b17e5a2-...) の 32 バイトのデータ
//     (クラス GUID + インスタンス GUID) で表され、インスタンス GUID は各デバイスの ChannelInstanceGuid に一致する。
//     SCSI はさらに Scsi(Target, Lun) ノードが続き、Lun がコントローラ上の位置 (location) になる。
// 注意: ゲスト OS が登録した起動項目 (HD()/File() 形式) は新しい VM では再現できないため、記録のみ行う。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:57 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>起動項目の種類。</summary>
    internal enum EfiBootKind
    {
        /// <summary>不明。</summary>
        Unknown,
        /// <summary>ネットワークアダプタ (PXE)。</summary>
        Network,
        /// <summary>SCSI 上のディスク/DVD。</summary>
        Scsi,
        /// <summary>ゲスト OS が登録したファイル (ブートローダ)。</summary>
        File,
    }

    /// <summary>
    /// UEFI の起動項目 (Boot####)。
    /// </summary>
    internal sealed class EfiBootEntry
    {
        /// <summary>番号 (#### の値)。</summary>
        public int Number;
        /// <summary>説明文字列。</summary>
        public string Description = "";
        /// <summary>属性 (bit0 = ACTIVE)。</summary>
        public uint Attributes;
        /// <summary>種類。</summary>
        public EfiBootKind Kind;
        /// <summary>VenHw のクラス GUID。</summary>
        public Guid DeviceClass;
        /// <summary>VenHw のインスタンス GUID (= ChannelInstanceGuid)。</summary>
        public Guid DeviceInstance;
        /// <summary>SCSI ターゲット。</summary>
        public int ScsiTarget = -1;
        /// <summary>SCSI LUN (= コントローラ上の位置)。</summary>
        public int ScsiLun = -1;
        /// <summary>ファイルパス (File 種別の場合)。</summary>
        public string FilePath = "";

        /// <summary>表示用文字列。</summary>
        public override string ToString()
        {
            string k;
            switch (Kind)
            {
                case EfiBootKind.Network: k = "Network(" + DeviceInstance.ToString("D") + ")"; break;
                case EfiBootKind.Scsi: k = "SCSI(" + DeviceInstance.ToString("D") + ",T" + ScsiTarget + ",L" + ScsiLun + ")"; break;
                case EfiBootKind.File: k = "File(" + FilePath + ")"; break;
                default: k = "Unknown"; break;
            }
            return string.Format("Boot{0:X4} \"{1}\" {2}", Number, Description, k);
        }
    }

    /// <summary>
    /// UEFI 変数 (EFI グローバル変数のみ) の集合。
    /// </summary>
    internal sealed class UefiNvram
    {
        /// <summary>EFI グローバル変数のベンダ GUID。</summary>
        public static readonly Guid EfiGlobalVariable = new Guid("8BE4DF61-93CA-11D2-AA0D-00E098032B8C");
        /// <summary>Hyper-V の VMBus デバイスを表す VenHw の GUID。</summary>
        public static readonly Guid HyperVVmbusVendor = new Guid("9B17E5A2-0891-42DD-B653-80B5C22809BA");
        /// <summary>VMBus クラス: ネットワーク。</summary>
        public static readonly Guid ClassNetwork = new Guid("F8615163-DF3E-46C5-913F-F2D2F965ED0E");
        /// <summary>VMBus クラス: SCSI。</summary>
        public static readonly Guid ClassScsi = new Guid("BA6163D9-04A1-4D29-B605-72E2FFB1DC7F");

        /// <summary>変数名 → データ。</summary>
        public readonly Dictionary<string, byte[]> Variables = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        /// <summary>読み取り元の説明。</summary>
        public string Source = "";

        /// <summary>
        /// XML 構成 (WS2012 R2) の BIOS ノードから読む。
        /// </summary>
        public static UefiNvram FromConfig(ConfigNode biosNode)
        {
            if (biosNode == null) return null;
            ConfigNode nv = biosNode.Child("nvram");
            if (nv == null) return null;
            var r = new UefiNvram { Source = "config nvram" };
            string prefix = "_" + EfiGlobalVariable.ToString("D").ToUpperInvariant();
            foreach (ConfigNode c in nv.Children)
            {
                if (!c.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string varName = c.Name.Substring(prefix.Length).TrimEnd('_');
                byte[] data = c.GetBytes("data");
                if (data != null) r.Variables[varName] = data;
            }
            return r.Variables.Count == 0 ? null : r;
        }

        /// <summary>
        /// .vmgs ファイルから読む。
        /// </summary>
        /// <param name="file">.vmgs の内容 (所有権は移さない)</param>
        /// <param name="name">表示名</param>
        /// <param name="warnings">警告の出力先</param>
        /// <returns>変数 (読めなければ null)</returns>
        public static UefiNvram FromVmgs(IRandomAccess file, string name, List<string> warnings)
        {
            IVirtualDiskImage img;
            try
            {
                img = VirtualDiskFactory.Open(new NonOwningRandomAccess(file));
            }
            catch (Exception ex)
            {
                warnings.Add(Lang.T("VMGS を仮想ディスクとして開けません: ", "Cannot open VMGS as a virtual disk: ") + name + " (" + ex.Message + ")");
                return null;
            }
            using (var chain = new VirtualDiskChain(new List<IVirtualDiskImage> { img }, true))
            {
                List<PartitionInfo> parts = PartitionTable.Read(chain, 512);
                PartitionInfo part = parts.Find(x => x.Name != null && x.Name.IndexOf("Guest Runtime State", StringComparison.OrdinalIgnoreCase) >= 0);
                if (part == null && parts.Count > 0) part = parts[0];
                if (part == null)
                {
                    warnings.Add(Lang.T("VMGS にパーティションがありません: ", "No partition in VMGS: ") + name);
                    return null;
                }
                byte[] h = chain.ReadBytes(part.Offset, 96);
                if (Encoding.ASCII.GetString(h, 0, 8) != "GUESTRTS")
                {
                    warnings.Add(Lang.T("VMGS の署名がありません: ", "VMGS signature not found: ") + name);
                    return null;
                }
                uint version = BinaryUtil.U32(h, 8);
                if (version != 0x00010000)
                {
                    warnings.Add(string.Format(Lang.T("未対応の VMGS 形式です (バージョン 0x{0:X8}): {1}", "Unsupported VMGS format (version 0x{0:X8}): {1}"), version, name));
                    return null;
                }
                uint seq = BinaryUtil.U32(h, 16);
                int preferred = (seq % 2 == 0) ? 0 : 1;
                var parsed = new UefiNvram[2];
                for (int i = 0; i < 2; i++)
                {
                    long off = BinaryUtil.I64(h, 32 + i * 32);
                    long valid = BinaryUtil.I64(h, 48 + i * 32);
                    if (off <= 0 || valid <= 0 || valid > 64L * 1024 * 1024 || off * 512 + valid > part.Length) continue;
                    try
                    {
                        byte[] blob = chain.ReadBytes(part.Offset + off * 512, (int)valid);
                        string json = Encoding.Unicode.GetString(blob).TrimEnd('\0');
                        object root = MiniJson.Parse(json);
                        parsed[i] = FromJson(root);
                        if (parsed[i] != null) parsed[i].Source = "vmgs copy " + i + " (seq " + seq + ")";
                    }
                    catch (Exception ex)
                    {
                        Log.Detail("VMGS copy " + i + " parse failed: " + name + " " + ex.Message);
                    }
                }
                UefiNvram chosen = parsed[preferred] ?? parsed[1 - preferred];
                if (parsed[0] != null && parsed[1] != null && !SameBootData(parsed[0], parsed[1]))
                {
                    warnings.Add(string.Format(Lang.T(
                        "VMGS の 2 つのコピーで起動順序の情報が異なります。更新番号 {0} から新しいと推定されるコピー {1} を使います: {2}",
                        "The two VMGS copies have different boot information. Using copy {1}, estimated newer from update number {0}: {2}"), seq, preferred, name));
                }
                return chosen;
            }
        }

        private static UefiNvram FromJson(object root)
        {
            object devices = MiniJson.GetPath(root, "Devices");
            var dd = devices as Dictionary<string, object>;
            if (dd == null) return null;
            var r = new UefiNvram();
            foreach (var kv in dd)
            {
                object vars = MiniJson.GetPath(kv.Value, "States", "Nvram", "Vendors", EfiGlobalVariable.ToString("D").ToLowerInvariant(), "Variables");
                var vd = vars as Dictionary<string, object>;
                if (vd == null) continue;
                foreach (var v in vd)
                {
                    var list = MiniJson.GetPath(v.Value, "Data") as List<object>;
                    if (list == null) continue;
                    byte[] b = new byte[list.Count];
                    for (int i = 0; i < list.Count; i++) b[i] = (byte)Convert.ToInt64(list[i]);
                    r.Variables[v.Key] = b;
                }
            }
            return r;
        }

        private static bool SameBootData(UefiNvram a, UefiNvram b)
        {
            foreach (var kv in a.Variables)
            {
                if (!kv.Key.StartsWith("Boot", StringComparison.OrdinalIgnoreCase)) continue;
                byte[] other;
                if (!b.Variables.TryGetValue(kv.Key, out other)) return false;
                if (other.Length != kv.Value.Length || !BinaryUtil.BytesEqual(other, 0, kv.Value, 0, other.Length)) return false;
            }
            foreach (var kv in b.Variables)
            {
                if (kv.Key.StartsWith("Boot", StringComparison.OrdinalIgnoreCase) && !a.Variables.ContainsKey(kv.Key)) return false;
            }
            return true;
        }

        /// <summary>
        /// BootOrder の順に起動項目を解読する。
        /// </summary>
        public List<EfiBootEntry> GetBootEntries()
        {
            var result = new List<EfiBootEntry>();
            byte[] order;
            if (!Variables.TryGetValue("BootOrder", out order)) return result;
            for (int i = 0; i + 1 < order.Length; i += 2)
            {
                int num = BinaryUtil.U16(order, i);
                byte[] opt;
                if (!Variables.TryGetValue("Boot" + num.ToString("X4"), out opt)) continue;
                EfiBootEntry e = DecodeLoadOption(opt);
                if (e == null) continue;
                e.Number = num;
                result.Add(e);
            }
            return result;
        }

        /// <summary>EFI_LOAD_OPTION を解読する。</summary>
        public static EfiBootEntry DecodeLoadOption(byte[] b)
        {
            if (b == null || b.Length < 8) return null;
            var e = new EfiBootEntry();
            e.Attributes = BinaryUtil.U32(b, 0);
            int fpLen = BinaryUtil.U16(b, 4);
            int p = 6;
            var sb = new StringBuilder();
            while (p + 1 < b.Length)
            {
                char c = (char)BinaryUtil.U16(b, p);
                p += 2;
                if (c == '\0') break;
                sb.Append(c);
            }
            e.Description = sb.ToString();
            int end = Math.Min(b.Length, p + fpLen);
            var files = new List<string>();
            while (p + 4 <= end)
            {
                int type = b[p];
                int sub = b[p + 1];
                int len = BinaryUtil.U16(b, p + 2);
                if (len < 4 || p + len > end) break;
                if (type == 0x7F) break;
                if (type == 1 && sub == 4 && len >= 20)
                {
                    Guid vendor = BinaryUtil.ReadGuid(b, p + 4);
                    if (vendor == HyperVVmbusVendor && len >= 52)
                    {
                        e.DeviceClass = BinaryUtil.ReadGuid(b, p + 20);
                        e.DeviceInstance = BinaryUtil.ReadGuid(b, p + 36);
                        if (e.DeviceClass == ClassNetwork) e.Kind = EfiBootKind.Network;
                        else if (e.DeviceClass == ClassScsi) e.Kind = EfiBootKind.Scsi;
                    }
                }
                else if (type == 3 && sub == 2 && len >= 8)
                {
                    e.ScsiTarget = BinaryUtil.U16(b, p + 4);
                    e.ScsiLun = BinaryUtil.U16(b, p + 6);
                }
                else if (type == 4 && sub == 4)
                {
                    files.Add(Encoding.Unicode.GetString(b, p + 4, len - 4).TrimEnd('\0'));
                    if (e.Kind == EfiBootKind.Unknown) e.Kind = EfiBootKind.File;
                }
                else if (type == 4 && sub == 1)
                {
                    if (e.Kind == EfiBootKind.Unknown) e.Kind = EfiBootKind.File;
                }
                p += len;
            }
            e.FilePath = string.Join("\\", files.ToArray());
            return e;
        }
    }

    /// <summary>
    /// 内側の IRandomAccess を Dispose しないラッパー。
    /// </summary>
    internal sealed class NonOwningRandomAccess : IRandomAccess
    {
        private readonly IRandomAccess inner;

        /// <summary>ラップする。</summary>
        public NonOwningRandomAccess(IRandomAccess inner) { this.inner = inner; }

        /// <inheritdoc/>
        public long Length { get { return inner.Length; } }

        /// <inheritdoc/>
        public string Name { get { return inner.Name; } }

        /// <inheritdoc/>
        public int ReadAt(long position, byte[] buffer, int offset, int count) { return inner.ReadAt(position, buffer, offset, count); }

        /// <inheritdoc/>
        public void Dispose() { }
    }
}
