// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Config/ConfigNode.cs
// 目的: Hyper-V の VM 構成ファイル (旧形式 XML / 新形式 VMCX) を共通の木構造 (ConfigNode) として読み込む。
// 仕様・方針:
//   - XML (構成バージョン 5.0 以前): UTF-16 の XML。要素の type 属性 (string/integer/bool/bytes) で値の型を表す。
//   - VMCX (6.2 以降): 独自解析した HyperVStorage 形式 (format_analysis.md 参照)。ヘッダ 2 つのうちシーケンス番号の
//     大きい方を使い、キーテーブルは同じ番号の中で最新のものを使う。値が大きい場合はファイルオブジェクト参照。
//   - どちらも「configuration/...」で始まる同じキー木になるので、以降の処理は形式に依存しない。
//   - 同名の子 (例: Features/Id が複数) を許すため、子は順序付きリストで保持する。
// 注意: VMCX のリプレイログに未適用エントリがある場合は警告し、ログ適用前の状態で読む。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 12:55 JST (初版) / 2026-12-12 14:18 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// 構成値の種類。
    /// </summary>
    internal enum ConfigValueKind
    {
        /// <summary>子を持つノード。</summary>
        Node,
        /// <summary>文字列。</summary>
        String,
        /// <summary>整数。</summary>
        Integer,
        /// <summary>真偽値。</summary>
        Bool,
        /// <summary>バイト列。</summary>
        Bytes,
        /// <summary>実数。</summary>
        Double,
    }

    /// <summary>
    /// 構成ファイルの木構造のノード。
    /// </summary>
    internal sealed class ConfigNode
    {
        /// <summary>キー名。</summary>
        public string Name;
        /// <summary>値の種類。</summary>
        public ConfigValueKind Kind;
        /// <summary>文字列値。</summary>
        public string StringValue;
        /// <summary>整数値。</summary>
        public long IntValue;
        /// <summary>真偽値。</summary>
        public bool BoolValue;
        /// <summary>バイト列値。</summary>
        public byte[] BytesValue;
        /// <summary>実数値。</summary>
        public double DoubleValue;
        /// <summary>子ノード (出現順)。</summary>
        public readonly List<ConfigNode> Children = new List<ConfigNode>();

        /// <summary>名前が一致する最初の子 (大文字小文字を区別しない)。</summary>
        public ConfigNode Child(string name)
        {
            foreach (ConfigNode c in Children)
            {
                if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c;
            }
            return null;
        }

        /// <summary>名前が一致する全ての子。</summary>
        public List<ConfigNode> ChildrenNamed(string name)
        {
            var list = new List<ConfigNode>();
            foreach (ConfigNode c in Children)
            {
                if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) list.Add(c);
            }
            return list;
        }

        /// <summary>"a/b/c" 形式のパスで子孫を得る (無ければ null)。</summary>
        public ConfigNode Get(string path)
        {
            ConfigNode cur = this;
            foreach (string part in path.Split('/'))
            {
                if (part.Length == 0) continue;
                cur = cur.Child(part);
                if (cur == null) return null;
            }
            return cur;
        }

        /// <summary>文字列として取得 (無ければ既定値)。</summary>
        public string GetString(string path, string defaultValue = null)
        {
            ConfigNode n = Get(path);
            if (n == null) return defaultValue;
            return n.AsString();
        }

        /// <summary>整数として取得 (無い・変換不可なら null)。</summary>
        public long? GetInt(string path)
        {
            ConfigNode n = Get(path);
            if (n == null) return null;
            return n.AsInt();
        }

        /// <summary>真偽値として取得 (無い・変換不可なら null)。</summary>
        public bool? GetBool(string path)
        {
            ConfigNode n = Get(path);
            if (n == null) return null;
            return n.AsBool();
        }

        /// <summary>バイト列として取得 (無ければ null)。</summary>
        public byte[] GetBytes(string path)
        {
            ConfigNode n = Get(path);
            if (n == null) return null;
            if (n.Kind == ConfigValueKind.Bytes) return n.BytesValue;
            return null;
        }

        /// <summary>値を文字列化する。</summary>
        public string AsString()
        {
            switch (Kind)
            {
                case ConfigValueKind.String: return StringValue ?? "";
                case ConfigValueKind.Integer: return IntValue.ToString(CultureInfo.InvariantCulture);
                case ConfigValueKind.Bool: return BoolValue ? "True" : "False";
                case ConfigValueKind.Double: return DoubleValue.ToString(CultureInfo.InvariantCulture);
                case ConfigValueKind.Bytes: return BytesValue == null ? "" : BinaryUtil.ToHex(BytesValue, 0, BytesValue.Length);
                default: return "";
            }
        }

        /// <summary>値を整数化する (できなければ null)。</summary>
        public long? AsInt()
        {
            switch (Kind)
            {
                case ConfigValueKind.Integer: return IntValue;
                case ConfigValueKind.Bool: return BoolValue ? 1 : 0;
                case ConfigValueKind.Double: return (long)DoubleValue;
                case ConfigValueKind.String:
                    long v;
                    if (long.TryParse((StringValue ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
                    return null;
                default: return null;
            }
        }

        /// <summary>値を真偽値化する (できなければ null)。</summary>
        public bool? AsBool()
        {
            switch (Kind)
            {
                case ConfigValueKind.Bool: return BoolValue;
                case ConfigValueKind.Integer: return IntValue != 0;
                case ConfigValueKind.String:
                    string s = (StringValue ?? "").Trim();
                    if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1") return true;
                    if (s.Equals("false", StringComparison.OrdinalIgnoreCase) || s == "0") return false;
                    return null;
                default: return null;
            }
        }

        /// <summary>デバッグ用にツリーを文字列化する。</summary>
        public void Dump(StringBuilder sb, string prefix)
        {
            string path = prefix.Length == 0 ? Name : prefix + "/" + Name;
            if (Kind == ConfigValueKind.Node)
            {
                foreach (ConfigNode c in Children) c.Dump(sb, path);
            }
            else
            {
                sb.Append(path).Append(" = ").Append(AsString()).Append('\n');
            }
        }
    }

    /// <summary>
    /// 構成ファイルの読み込み (形式自動判定)。
    /// </summary>
    internal static class ConfigFileReader
    {
        /// <summary>
        /// 構成ファイル (.xml / .vmcx) を読み込み、ルート (configuration) ノードを返す。
        /// </summary>
        /// <param name="data">ファイル内容</param>
        /// <param name="name">表示名</param>
        public static ConfigNode Read(byte[] data, string name)
        {
            if (data.Length >= 4 && BinaryUtil.U32(data, 0) == VmcxReader.HeaderSignature) return VmcxReader.Parse(data, name);
            if (data.Length >= 0x1004 && BinaryUtil.U32(data, 0x1000) == VmcxReader.HeaderSignature) return VmcxReader.Parse(data, name);
            return XmlConfigReader.Parse(data, name);
        }
    }

    /// <summary>
    /// 旧形式 XML 構成ファイルの読み込み。
    /// </summary>
    internal static class XmlConfigReader
    {
        /// <summary>XML を解析する。</summary>
        public static ConfigNode Parse(byte[] data, string name)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true,
            };
            var doc = new XmlDocument();
            doc.XmlResolver = null;
            using (var ms = new MemoryStream(data))
            using (var xr = XmlReader.Create(ms, settings))
            {
                doc.Load(xr);
            }
            XmlElement root = doc.DocumentElement;
            if (root == null) throw new InvalidDataException(Lang.T("XML が空です: ", "Empty XML: ") + name);
            return Convert(root);
        }

        private static ConfigNode Convert(XmlElement e)
        {
            var n = new ConfigNode { Name = e.Name };
            string type = e.GetAttribute("type");
            if (string.IsNullOrEmpty(type))
            {
                n.Kind = ConfigValueKind.Node;
                foreach (XmlNode c in e.ChildNodes)
                {
                    var ce = c as XmlElement;
                    if (ce != null) n.Children.Add(Convert(ce));
                }
                return n;
            }
            string text = e.InnerText ?? "";
            switch (type.ToLowerInvariant())
            {
                case "integer":
                    {
                        n.Kind = ConfigValueKind.Integer;
                        long v;
                        if (!long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                        {
                            ulong uv;
                            if (ulong.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uv)) v = (long)uv;
                        }
                        n.IntValue = v;
                        break;
                    }
                case "bool":
                    n.Kind = ConfigValueKind.Bool;
                    n.BoolValue = text.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) || text.Trim() == "1";
                    break;
                case "bytes":
                    n.Kind = ConfigValueKind.Bytes;
                    try { n.BytesValue = System.Convert.FromBase64String(text.Trim()); }
                    catch (FormatException) { n.BytesValue = new byte[0]; }
                    break;
                default:
                    n.Kind = ConfigValueKind.String;
                    n.StringValue = text;
                    break;
            }
            return n;
        }
    }

    /// <summary>
    /// VMCX (HyperVStorage 形式) の読み込み。
    /// </summary>
    internal static class VmcxReader
    {
        /// <summary>ヘッダの署名。</summary>
        public const uint HeaderSignature = 0x01282014;
        private const uint ObjectTableSignature = 0x01110001;
        private const uint ReplayLogSignature = 0x01110003;

        private sealed class RawEntry
        {
            public int Type;
            public int Flags;
            public int ParentTable;
            public uint ParentOffset;
            public uint Insertion;
            public string Key;
            public byte[] Body;
            public int DataOffset;
            public readonly List<RawEntry> Children = new List<RawEntry>();
        }

        /// <summary>VMCX を解析する。</summary>
        public static ConfigNode Parse(byte[] data, string name)
        {
            // ヘッダ (0x0000 / 0x1000) のうち有効でシーケンス番号の大きい方
            int best = -1;
            int bestSeq = -1;
            foreach (int ho in new[] { 0, 0x1000 })
            {
                if (ho + 46 > data.Length) continue;
                if (BinaryUtil.U32(data, ho) != HeaderSignature) continue;
                int seq = BinaryUtil.U16(data, ho + 8);
                if (seq > bestSeq) { bestSeq = seq; best = ho; }
            }
            if (best < 0) throw new InvalidDataException(Lang.T("VMCX のヘッダがありません: ", "No VMCX header: ") + name);
            uint version = BinaryUtil.U32(data, best + 10);
            if (version != 0x400)
                Log.Warn(Lang.T("VMCX の形式バージョンが想定外です (0x", "Unexpected VMCX format version (0x") + version.ToString("X") + "): " + name);
            long replayOffset = BinaryUtil.I64(data, best + 26);
            if (replayOffset > 0 && replayOffset + 12 <= data.Length && BinaryUtil.U32(data, (int)replayOffset) == ReplayLogSignature)
            {
                uint num = BinaryUtil.U32(data, (int)replayOffset + 8);
                if (num != 0)
                    Log.Warn(Lang.T("VMCX に未適用のリプレイログがあります (適用前の内容で読みます): ", "VMCX has pending replay-log entries (reading the state before replay): ") + name);
            }

            // オブジェクトテーブル
            const int ot = 0x2000;
            if (ot + 8 > data.Length || BinaryUtil.U32(data, ot) != ObjectTableSignature)
                throw new InvalidDataException(Lang.T("VMCX のオブジェクトテーブルがありません: ", "No VMCX object table: ") + name);
            int count = (int)BinaryUtil.U32(data, ot + 4);
            if (count < 0 || ot + 8 + count * 18L > data.Length) throw new InvalidDataException("VMCX object table broken: " + name);
            // テーブル番号 → (シーケンス, オフセット, サイズ)
            var tables = new Dictionary<int, int[]>();
            for (int i = 0; i < count; i++)
            {
                int e = ot + 8 + i * 18;
                int type = data[e];
                long off = BinaryUtil.I64(data, e + 5);
                int size = (int)BinaryUtil.U32(data, e + 13);
                int alloc = data[e + 17];
                if (alloc == 0 || type != 2) continue;
                if (off < 0 || off + size > data.Length || size < 10) continue;
                int idx = BinaryUtil.U16(data, (int)off + 2);
                int seq = BinaryUtil.U16(data, (int)off + 4);
                int[] cur;
                if (!tables.TryGetValue(idx, out cur) || seq > cur[0]) tables[idx] = new[] { seq, (int)off, size };
            }

            var entries = new Dictionary<long, RawEntry>();
            foreach (var kv in tables)
            {
                int tableOff = kv.Value[1];
                int tableSize = kv.Value[2];
                int p = 10;
                while (p + 21 <= tableSize)
                {
                    int abs = tableOff + p;
                    int t = BinaryUtil.U16(data, abs);
                    int sz = (int)BinaryUtil.U32(data, abs + 2);
                    if (sz == 0) break;
                    if (sz < 21 || p + sz > tableSize) break;
                    var re = new RawEntry
                    {
                        Type = t & 0xFF,
                        Flags = t >> 8,
                        ParentTable = BinaryUtil.U16(data, abs + 6),
                        ParentOffset = BinaryUtil.U32(data, abs + 8),
                        Insertion = BinaryUtil.U32(data, abs + 16),
                        DataOffset = data[abs + 20],
                    };
                    re.Body = new byte[sz - 21];
                    Buffer.BlockCopy(data, abs + 21, re.Body, 0, re.Body.Length);
                    if (re.Type != 1) entries[((long)kv.Key << 32) | (uint)p] = re;
                    p += sz;
                }
            }

            var roots = new List<RawEntry>();
            foreach (RawEntry e in entries.Values)
            {
                int keyLen = Math.Max(0, Math.Min(e.DataOffset - 1, e.Body.Length));
                e.Key = Encoding.UTF8.GetString(e.Body, 0, keyLen);
                if (e.ParentTable == 0) { roots.Add(e); continue; }
                RawEntry parent;
                if (entries.TryGetValue(((long)e.ParentTable << 32) | e.ParentOffset, out parent)) parent.Children.Add(e);
                else Log.Detail("VMCX orphan key: " + e.Key + " (" + name + ")");
            }
            roots.Sort((a, b) => a.Insertion.CompareTo(b.Insertion));
            RawEntry config = roots.Find(r => r.Key == "configuration") ?? (roots.Count > 0 ? roots[0] : null);
            if (config == null) throw new InvalidDataException(Lang.T("VMCX にキーがありません: ", "No keys in VMCX: ") + name);
            return Build(config, data);
        }

        private static ConfigNode Build(RawEntry e, byte[] data)
        {
            var n = new ConfigNode { Name = e.Key };
            if (e.Type == 9)
            {
                n.Kind = ConfigValueKind.Node;
                e.Children.Sort((a, b) => a.Insertion.CompareTo(b.Insertion));
                foreach (RawEntry c in e.Children) n.Children.Add(Build(c, data));
                return n;
            }
            byte[] d;
            int dOff = e.DataOffset;
            byte[] body = e.Body;
            bool fileObject = (e.Flags & 1) != 0;
            if (fileObject)
            {
                // ファイルオブジェクト参照: u32 サイズ, u64 オフセット (ファイル先頭から)
                if (dOff + 12 > body.Length) { n.Kind = ConfigValueKind.String; n.StringValue = ""; return n; }
                int size = (int)BinaryUtil.U32(body, dOff);
                long off = BinaryUtil.I64(body, dOff + 4);
                if (off < 0 || size < 0 || off + size > data.Length) { n.Kind = ConfigValueKind.Bytes; n.BytesValue = new byte[0]; return n; }
                d = new byte[size];
                Buffer.BlockCopy(data, (int)off, d, 0, size);
                if (e.Type == 6)
                {
                    n.Kind = ConfigValueKind.String;
                    n.StringValue = Encoding.Unicode.GetString(d).TrimEnd('\0');
                }
                else
                {
                    n.Kind = ConfigValueKind.Bytes;
                    n.BytesValue = d;
                }
                return n;
            }
            int avail = body.Length - dOff;
            switch (e.Type)
            {
                case 3:
                    n.Kind = ConfigValueKind.Integer;
                    n.IntValue = avail >= 8 ? BinaryUtil.I64(body, dOff) : 0;
                    break;
                case 4:
                    n.Kind = ConfigValueKind.Integer;
                    n.IntValue = avail >= 8 ? (long)BinaryUtil.U64(body, dOff) : 0;
                    break;
                case 5:
                    n.Kind = ConfigValueKind.Double;
                    n.DoubleValue = avail >= 8 ? BitConverter.Int64BitsToDouble(BinaryUtil.I64(body, dOff)) : 0;
                    break;
                case 6:
                    {
                        n.Kind = ConfigValueKind.String;
                        int len = avail >= 4 ? (int)BinaryUtil.U32(body, dOff) : 0;
                        len = Math.Max(0, Math.Min(len, avail - 4));
                        n.StringValue = Encoding.Unicode.GetString(body, dOff + 4, len & ~1).TrimEnd('\0');
                        break;
                    }
                case 7:
                    {
                        n.Kind = ConfigValueKind.Bytes;
                        int len = avail >= 4 ? (int)BinaryUtil.U32(body, dOff) : 0;
                        len = Math.Max(0, Math.Min(len, avail - 4));
                        n.BytesValue = new byte[len];
                        Buffer.BlockCopy(body, dOff + 4, n.BytesValue, 0, len);
                        break;
                    }
                case 8:
                    n.Kind = ConfigValueKind.Bool;
                    n.BoolValue = avail >= 1 && body[dOff] != 0;
                    break;
                default:
                    n.Kind = ConfigValueKind.Bytes;
                    n.BytesValue = new byte[Math.Max(0, avail)];
                    if (avail > 0) Buffer.BlockCopy(body, dOff, n.BytesValue, 0, avail);
                    break;
            }
            return n;
        }
    }
}
