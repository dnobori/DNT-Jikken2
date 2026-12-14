// DNNT 261212_ANJ2V2 backup hyper-v restore tool DnHyperVRestoreTool の開発 
// ファイル名: Restore/ScriptBuilder.cs
// 目的: RestoreCommand テキストの「3. 復元作業のコマンド列」(cmd / PowerShell のコマンド群) を生成する。
// 仕様・方針:
//   - インポート (Import-VM) や復元機能は一切使わず、New-VM と後続の設定コマンドだけで VM を再作成する。
//   - 管理者が上から 1 行ずつコピー & ペーストして実行する前提のため、すべてのコマンドは 1 行で完結させる。
//   - 名前・パスはすべて PowerShell の単一引用符 '...' で囲む (中の ' と ‘ ’ ‚ ‛ は 2 つ重ねる)。
//     -VMName 等のワイルドカード解釈を避けるため、New-VM の戻り値 $vm を -VM $vm で渡す。
//   - 復元先 OS (TARGET_OS) と構成バージョンで使用できないコマンド・パラメータは出力せず、注意事項に記録する。
//       New-VM -Generation: 2012 R2 以降 / -Version: 2016 以降 / CheckpointType: 2016 以降 /
//       AutomaticCheckpointsEnabled: 2019 以降 / SecureBootTemplateId: 2016 以降 / -DeviceNaming: 2016 以降
//   - 統合サービスは言語に依存しないよう、Id の末尾の GUID で特定する。
//   - BIOS の UUID 等は WMI (root\virtualization\v2 の Msvm_VirtualSystemSettingData) の ModifySystemSettings で設定する。
//   - チェックポイントの再現 (RESTORE_SNAPSHOT) は「New-VM + チェックポイント再作成」方式:
//       VM を構成した後、元のチェックポイントの木を作成日時順に深さ優先でたどり、
//       各チェックポイントについて (必要なら親へ戻ってから)、そのチェックポイントが参照していた
//       元のディスクに差し替えて Checkpoint-VM を実行する。最後に「現在」のディスクを接続する。
//       BIOS の UUID 等はチェックポイントにも記録されるため、チェックポイントの再作成は全設定の後 (最後) に行う。
//   - v1.01: チェックポイントは作成時に Checkpoint-VM -Passthru で受け取ったオブジェクトを番号で管理し、名前では探さない
//       (Hyper-V は同名のチェックポイントを許すため、名前で探すと複数が返り Restore-VMSnapshot が失敗しうる)。
//       作成 (New-RestoreCheckpoint)・現在の状態 (Set-RestoreCurrentState) は各 1 行の関数呼び出しとし、関数側で次を保証する。
//       (a) 同名が既にあれば作らない (行の再実行で重複しない)。
//       (b) 各行は自分で位置を整える: VM の現在の位置が必要な親でなければ、先にその親へ戻ってから
//           (Enter-RestorePosition → Restore-RestoreCheckpoint) 作成・接続する。戻れなければ作成しない。したがって行の順序・
//           再実行・途中の失敗に関係なく、チェックポイントは必ず元と同じ親の下に作られ、(14) の再実行で必ず完成する
//           (旧方式の「戻る行」は位置を前提にしていたため、失敗後の再実行で完成しない木があった)。
//           (v1.03 までは位置を Get-VM の ParentSnapshotId で判断していた。v1.04 で変更。下記)
//       (c) 戻るときに復元済みのディスクが現在の状態として接続されていれば、先に VM から外す (破棄防止。ファイルは削除せず、
//           後の行で接続し直す)。
//       (d) 作成・接続の各行では、メモリと CPU 数も毎回設定する (途中で失敗した行の設定が残っていても影響しない)。
//       (e) VM が停止していなければ (起動中・保存状態など)、何も変更せずに中止する。
//       最後に Test-RestoreCheckpointTree で個数・親子関係・参照ディスクを確認する。
//       一時的な差分ディスクの削除対象は .avhdx と .avhd (VHD 形式の親に対して Hyper-V が作るもの)。
//   - v1.02: (5) ネットワークの接続先の仮想スイッチ名は、--nwreplace の置換規則 (ScriptContext.SwitchRules) で読み替えてから出力する
//       (一致しない名前はそのまま)。置き換えた場合はコメントに元の名前と規則を記載する。
//   - v1.03: チェックポイントの再現では、(7) で各ディスクの差分チェーンの根 (親の無い .vhdx / .vhd) を接続し、現在の状態のディスクは
//       (14) の最後 (Set-RestoreCurrentState) で接続する。チェックポイントが 1 つも無い VM に差分ディスク (.avhdx) を接続した状態を
//       作らないため (v1.02 では、この状態の VM で Hyper-V が「ディスク結合が保留中」として最初のディスクの差し替えを拒否した事例があった)。
//       これにより最初のチェックポイントは (7) で接続した根のまま作成され (Switch-RestoreDisk は同じパスなら何もしない)、
//       復元した差分ディスクへの差し替えは、常にチェックポイントが 1 つ以上ある状態で行われる。
//       また Test-RestoreCheckpointTree は、現在の状態の各ドライブのファイルが想定どおりかも確認する。
//   - v1.04: (14) では、VM の現在の位置を Get-VM の ParentSnapshotId で判断しない。実機 (Windows Server 2022) では Restore-VMSnapshot の
//       直後の Get-VM の ParentSnapshotId が新しい位置を示さず (戻る操作自体は成功していた)、v1.01〜v1.03 の「戻った後の位置の確認」が
//       誤って作成・接続を中止し、チェックポイントの木が完成しなかった (チェックポイントの作成直後の値は正しく、チェックポイント側の
//       ParentSnapshotId も常に正しかった)。v1.04 では次のようにする。
//       (f) 位置は (14) の中で自分で記録する ($RestorePosition.Index: 直前に作成した、または戻ったチェックポイントの番号。(14) の開始時と
//           失敗時は不明 = -1)。必要な親の位置でなければ (不明を含む) 必ず親へ戻ってから作成・接続する (戻る操作は何度行っても安全)。
//           最初の根の作成時は、Get-VMSnapshot でチェックポイントが 1 つも無いことを確かめる。
//       (g) 作成したチェックポイントの親は、チェックポイント側の情報 (Checkpoint-VM -Passthru / Get-VMSnapshot の ParentSnapshotId) で確認する。
//       (h) 戻った後は、Get-VM の表示が新しい位置になるまで最大 30 秒待つ (後続の操作の前の同期。かかった秒数を参考として表示する)。
//           Get-VM の表示が戻る前から戻り先の位置だった場合 (再実行で既にいる位置へ戻る場合) は、位置では更新を判断できないため、
//           ディスクの表示が戻る前と変わる (戻ると Hyper-V が新しい差分ディスクを作る) まで最大 30 秒待つ。
//       (i) 最後の Test-RestoreCheckpointTree は、現在の状態の派生元を Get-VM の表示が追いつくまで最大 30 秒待って確認し、それでも
//           確認できなければ WMI (root\virtualization\v2 の Msvm_VirtualSystemSettingData の VM 本体の設定の Parent) で確認する。
//   - v1.05: (14) では、Get-VMSnapshot の一覧を 1 回の読み取りで信用しない。実機 (Windows Server 2022、第 1 世代の VM) では、チェックポイント 2 の
//       作成の直後に、作成済みのチェックポイント 1 を一覧から ID で 1 個に特定できず、チェックポイント 1 へ戻る操作が「見つかりません」で中止され、
//       以後の木が作成されなかった (最後の確認では見つかった = 一時的な一覧の乱れ。欠けたのか重複したのかは不明)。v1.05 では次のようにする。
//       (j) 一覧は Get-RestoreSnapshotList で取得する (ID で重複を除き、一覧が整合する (この (14) の中で作成済みとして記録したチェックポイント、
//           一覧の各チェックポイントの親、Get-VM の ParentSnapshotId が示す現在の位置が、すべて一覧にある) まで最大 30 秒待つ)。
//       (k) 作成したチェックポイントは Checkpoint-VM -Passthru の結果ではなく、作成前の一覧に無かったもので名前が一致するものとして一覧から
//           特定し (最大 30 秒待つ)、ID と名前 (文字列) だけを記録する (Hyper-V のオブジェクトをそのまま保持しない)。名前が一致しないものは、
//           作成前の一覧に一時的に表示されなかった既存のチェックポイントの可能性があるため、使わない (特定できなければ中止する)。
//       (l) 作成後の親の確認は、一覧の ParentSnapshotId が想定になるまで最大 30 秒待つ。値が無い場合は WMI (チェックポイントの設定の Parent) で
//           確認し、確認できなくても参考として表示して続ける (別のチェックポイントを示す場合は従来どおりエラー)。
//       (m) 同じ名前のチェックポイントが一覧に無くても WMI で見つかる場合は作成せず、一覧に現れるまで待ってから作成済みとして扱う (重複の防止)。
//       (n) Test-RestoreCheckpointTree は、一覧が想定どおりになるまで最大 30 秒待ってから確認する。親の値が無い場合は WMI で確認する。
//   - v1.05: 冒頭の手順は (1) cmd を起動 → (2) PowerShell を起動 → (3) ディレクトリに移動 の順とし、(3) は PowerShell で実行する
//       ドライブの切り替え (例: E:) と cd "パス" にする (cd /d は使わない。CdLines)。
//   - v1.06: コメントに示すファイル名を DiskImageInfo.OutputName にする (改名されたファイル以外は従来と同じ)。
//   - v1.07: (5) の合成ネットワークアダプターは、元の構成の ChannelInstanceGuid を識別子 (Msvm_SyntheticEthernetPortSettingData の
//       VirtualSystemIdentifiers) に指定して、WMI v2 の AddResourceSettings で作成する (Add-RestoreNetworkAdapter)。
//       Windows のゲストはネットワークアダプターを MAC アドレスではなく、この識別子 (VMBus のチャネルのインスタンス ID。ゲストの PnP の
//       インスタンス ID VMBUS\{F8615163-DF3E-46C5-913F-F2D2F965ED0E}\{識別子}) で区別するため、v1.06 までの Add-VMNetworkAdapter
//       (識別子は新しい値になる) では、Windows のゲストが別のアダプターと認識し、IP アドレス・接続名などの設定が引き継がれなかった
//       (元の設定は非表示の元のアダプターに残る)。識別子は作成時にだけ指定でき (既存のアダプターの変更は文書化されていない)、
//       構成バージョンに関係なく同じ (WMI v2 は復元先として扱う Windows Server 2012 以降のすべてにある)。作成後は WMI で読み直して確認し、
//       (5) の最後と全体の最後に Test-RestoreNetworkAdapterId で、識別子・MAC アドレス・合成アダプターの数を確認する。
//       WMI を使用できない場合は警告を表示して Add-VMNetworkAdapter で作成する。レガシーネットワークアダプターは VMBus を使用しない
//       (ゲストからは PCI の位置で区別される) ため、従来どおり Add-VMNetworkAdapter -IsLegacy で元の順に作成する。
// 本ファイルは AI により生成されました。AI: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max
// セッション開始日時: 2026-12-12 12:14 JST
// 応答日時 (本ファイル生成): 2026-12-12 13:19 JST (初版) / 2026-12-14 08:51 JST (最終更新)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DnHyperVRestoreTool
{
    /// <summary>
    /// コマンド列生成の入力。
    /// </summary>
    internal sealed class ScriptContext
    {
        /// <summary>復元元。</summary>
        public VmBackup Backup;
        /// <summary>復元先の VM 名。</summary>
        public string VmName = "";
        /// <summary>復元先の想定 OS。</summary>
        public TargetOs Os;
        /// <summary>復元先の構成バージョン。</summary>
        public int TargetVersion;
        /// <summary>チェックポイントを再現するか。</summary>
        public bool SnapshotMode;
        /// <summary>(3) で移動するディレクトリ (null なら案内文)。</summary>
        public string CdDirectory;
        /// <summary>RestoreCommand テキストのファイル名 (ディレクトリ確認用)。</summary>
        public string TxtFileName = "";
        /// <summary>ディスク (葉) → 復元先のファイル名。</summary>
        public Func<DiskImageInfo, string> DstFileOf;
        /// <summary>復元したファイル名の一覧。</summary>
        public readonly List<string> RestoredFiles = new List<string>();
        /// <summary>差分ディスクのファイル名 (Test-VHD で親チェーンも検査されるため、根から順)。</summary>
        public readonly List<string> FilesToTest = new List<string>();
        /// <summary>忠実に再現できない事項 (互換注意事項へ記載)。</summary>
        public readonly List<string> Limitations = new List<string>();
        /// <summary>仮想スイッチ名の置換規則 (--nwreplace)。</summary>
        public SwitchNameRules SwitchRules = new SwitchNameRules();
    }

    /// <summary>
    /// PowerShell コマンド列の生成。
    /// </summary>
    internal sealed class ScriptBuilder
    {
        private readonly ScriptContext ctx;
        private readonly VmConfig c;
        private readonly List<string> o = new List<string>();
        private readonly Dictionary<string, string> driveVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<VmNic, string> nicVars = new Dictionary<VmNic, string>();
        /// <summary>v1.07: 合成ネットワークアダプターの識別子の確認の行 ((5) と最後に出力。元の識別子で作成するアダプターが無ければ null)。</summary>
        private string nicTestLine;
        private int generation;

        /// <summary>生成器を作る。</summary>
        public ScriptBuilder(ScriptContext context)
        {
            ctx = context;
            c = context.Backup.Config;
        }

        // ============================================================
        // 文字列化の補助
        // ============================================================

        /// <summary>PowerShell の単一引用符文字列にする。</summary>
        public static string Q(string s)
        {
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('\'');
            foreach (char ch in s ?? "")
            {
                // PowerShell は ' に加えて ‘ ’ ‚ ‛ も単一引用符として扱うため、いずれも重ねてエスケープする
                if (ch == '\'' || ch == '‘' || ch == '’' || ch == '‚' || ch == '‛') sb.Append(ch);
                sb.Append(ch);
            }
            sb.Append('\'');
            return sb.ToString();
        }

        /// <summary>改行を含みうる文字列を PowerShell の式にする ('a' + "`r`n" + 'b')。</summary>
        public static string QMultiline(string s)
        {
            string[] lines = (s ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var parts = new List<string>();
            foreach (string l in lines) parts.Add(Q(l));
            if (parts.Count == 1) return parts[0];
            return "(" + string.Join(" + \"`r`n\" + ", parts.ToArray()) + ")";
        }

        private static string B(bool v) { return v ? "$true" : "$false"; }

        private static string OnOff(bool v) { return v ? "On" : "Off"; }

        private static string Mb(long mb) { return mb.ToString(CultureInfo.InvariantCulture) + "MB"; }

        private static string I(long v) { return v.ToString(CultureInfo.InvariantCulture); }

        private static string DiskPathExpr(string file) { return "(Join-Path $RestoreDir " + Q(file) + ")"; }

        private void Line(string s) { o.Add(s); }

        private void Comment(string ja, string en) { o.Add("# " + Lang.T(ja, en)); }

        private void Blank() { o.Add(""); }

        private void Header(string number, string ja, string en)
        {
            Blank();
            Blank();
            o.Add("# (" + number + ") " + Lang.T(ja, en));
            Blank();
        }

        private bool Os(TargetOs atLeast) { return ctx.Os >= atLeast; }

        private void Limit(string ja, string en)
        {
            string s = Lang.T(ja, en);
            if (!ctx.Limitations.Contains(s)) ctx.Limitations.Add(s);
        }

        // ============================================================
        // 生成
        // ============================================================

        /// <summary>
        /// コマンド列を生成する。
        /// </summary>
        /// <returns>行の一覧</returns>
        public List<string> Build()
        {
            generation = c.Generation;
            if (generation == 2 && !HyperVVersions.SupportsGeneration(ctx.Os)) generation = 1;

            Comment("対象となる Hyper-V マシンの cmd (コマンドプロンプト) で以下を実行してください。", "Run the following in cmd (Command Prompt) on the target Hyper-V host.");
            Comment("(3) 以降は、同じ PowerShell ウインドウで、上から 1 行ずつ順にコピー & ペーストして実行してください。", "From (3) on, copy & paste and run the lines one by one, from top to bottom, in the same PowerShell window.");
            Comment("(変数 $vm, $RestoreDir 等を後続の行で使用するため、途中で PowerShell を閉じないでください。)", "(Variables such as $vm and $RestoreDir are used by later lines, so do not close PowerShell midway.)");

            Header("1", "コマンドプロンプト (cmd) を起動", "Start the Command Prompt (cmd)");
            Comment("「ファイル名を指定して実行」で以下を入力", "Enter the following in the \"Run\" dialog");
            Blank();
            Line("cmd");

            // v1.05: 先に PowerShell を起動し、(3) で (PowerShell の中で) ドライブを切り替えてからディレクトリに移動する (cd /d は使わない)
            Header("2", "PowerShell を起動", "Start PowerShell");
            Line("powershell");

            Header("3", "ディレクトリに移動", "Change to the directory");
            foreach (string l in CdLines(ctx.CdDirectory)) Line(l);

            BuildCreateVm();
            BuildNetwork();
            BuildDiskCheck();
            BuildDisks();
            BuildFirmware();
            BuildOtherDevices();
            BuildIntegrationServices();
            BuildCheckpointSettings();
            BuildStartup();
            BuildBiosIdentity();
            if (ctx.SnapshotMode) BuildSnapshotTree();
            BuildFinish();
            return o;
        }

        /// <summary>
        /// v1.05: (3)「ディレクトリに移動」の行 (PowerShell で実行する)。ドライブ文字で始まるパスなら、先にドライブを切り替える行 ("E:") を出力し、
        /// 続けて cd "パス" を出力する (UNC パスではドライブの行は出力しない)。PowerShell の二重引用符の中で特別な意味を持つ文字 ($ ` と “ ” „) や、
        /// cd (Set-Location -Path) でワイルドカードとして解釈される文字 ([ ]) を含むパスは、cd -LiteralPath '...' (単一引用符) とする。
        /// dir が null (最終的な配置場所が分からない) なら、ドライブとフルパスを指定する案内の 2 行を出力する。
        /// </summary>
        /// <param name="dir">移動するディレクトリ (末尾に区切り文字付き) または null</param>
        /// <returns>出力する行</returns>
        internal static List<string> CdLines(string dir)
        {
            var r = new List<string>();
            if (dir == null)
            {
                r.Add(Lang.T("※ ここに復元作業時における vhdx ファイル等のあるディレクトリのドライブ名 (例: E:) を指定", "* Specify here the drive of the directory that contains the vhdx files etc. at restore time (e.g. E:)"));
                r.Add("cd \"" + Lang.T("※ ここに復元作業時における vhdx ファイル等のあるディレクトリのフルパスを指定", "* Specify here the full path of the directory that contains the vhdx files etc. at restore time") + "\"");
                return r;
            }
            char d = dir.Length >= 3 ? dir[0] : '\0';
            if (((d >= 'A' && d <= 'Z') || (d >= 'a' && d <= 'z')) && dir[1] == ':' && (dir[2] == '\\' || dir[2] == '/'))
                r.Add(char.ToUpperInvariant(d) + ":");
            if (dir.IndexOfAny(new[] { '$', '`', '[', ']', '“', '”', '„' }) >= 0)
                r.Add("cd -LiteralPath " + Q(dir));
            else
                r.Add("cd \"" + dir + "\"");
            return r;
        }

        private string VmNameForNewVm()
        {
            string name = ctx.VmName;
            if (name.Length > 100)
            {
                name = name.Substring(0, 100);
                Limit("VM 名が 100 文字を超えるため、先頭 100 文字に切り詰めました: " + name, "The VM name exceeds 100 characters and was truncated: " + name);
            }
            return name;
        }

        // (4) VM の作成
        private void BuildCreateVm()
        {
            Header("4", "VM の作成", "Create the VM");
            string name = VmNameForNewVm();
            Line("$RestoreDir = (Get-Location).ProviderPath");
            Line("if (-not (Test-Path -LiteralPath (Join-Path $RestoreDir " + Q(ctx.TxtFileName) + "))) { Write-Warning " +
                 Q(Lang.T("カレントディレクトリが復元先ディレクトリではありません。(3) を正しく実行してから、(4) を最初からもう一度実行してください。", "The current directory is not the restore directory. Run (3) correctly, then run (4) again from the beginning.")) + " }");
            Line("if (Get-VM | Where-Object { $_.Name -eq " + Q(name) + " }) { Write-Warning " +
                 Q(Lang.T("同じ名前の VM が既に存在します。続行すると同名の VM が 2 つになります。", "A VM with the same name already exists. Continuing will create a second VM with the same name.")) + " }");
            long startup = c.MemoryStartupMb ?? 1024;
            if (startup < 32) startup = 32;
            if (startup % 2 != 0) startup++;
            var sb = new StringBuilder();
            sb.Append("$vm = New-VM -Name ").Append(Q(name)).Append(" -MemoryStartupBytes ").Append(Mb(startup));
            if (HyperVVersions.SupportsGeneration(ctx.Os)) sb.Append(" -Generation ").Append(generation);
            if (HyperVVersions.SupportsVersionParameter(ctx.Os) && ctx.TargetVersion > 0) sb.Append(" -Version ").Append(HyperVVersions.VersionText(ctx.TargetVersion));
            sb.Append(" -NoVHD");
            Line(sb.ToString());
            Comment("New-VM が既定で作成するネットワークアダプター・DVD ドライブを削除します (以降で元の構成どおりに追加します)。", "Remove the network adapter / DVD drive that New-VM creates by default (they are added back as in the original configuration below).");
            Line("Get-VMNetworkAdapter -VM $vm | Remove-VMNetworkAdapter");
            Line("Get-VMDvdDrive -VM $vm | Remove-VMDvdDrive");
            EmitMemory(c, startup, true);
            EmitProcessor(c, true);
            if (!string.IsNullOrEmpty(c.Notes)) Line("Set-VM -VM $vm -Notes " + QMultiline(c.Notes));
        }

        /// <summary>メモリ設定の行を出力する。</summary>
        private void EmitMemory(VmConfig cfg, long startup, bool full)
        {
            if (cfg.DynamicMemory == true)
            {
                long min = cfg.MemoryMinimumMb ?? startup;
                long max = cfg.MemoryMaximumMb ?? startup;
                if (min > startup) min = startup;
                if (max < startup) max = startup;
                var sb = new StringBuilder("Set-VMMemory -VM $vm -DynamicMemoryEnabled $true -MinimumBytes " + Mb(min) + " -StartupBytes " + Mb(startup) + " -MaximumBytes " + Mb(max));
                if (cfg.MemoryBufferPercent.HasValue) sb.Append(" -Buffer ").Append(I(Math.Max(5, Math.Min(2000, cfg.MemoryBufferPercent.Value))));
                Line(sb.ToString());
            }
            else
            {
                Line("Set-VMMemory -VM $vm -DynamicMemoryEnabled $false -StartupBytes " + Mb(startup));
            }
            if (full && cfg.MemoryPriority.HasValue)
            {
                long p = cfg.MemoryPriority.Value / 100;
                Line("Set-VMMemory -VM $vm -Priority " + I(Math.Max(0, Math.Min(100, p))));
            }
        }

        /// <summary>プロセッサ設定の行を出力する。</summary>
        private void EmitProcessor(VmConfig cfg, bool full)
        {
            long count = cfg.ProcessorCount ?? 1;
            int maxCpu = ctx.Os <= TargetOs.Win2012R2 ? 64 : (ctx.Os <= TargetOs.Win2019 ? 240 : 1024);
            if (generation == 1 && ctx.Os >= TargetOs.Win2016) maxCpu = 64;
            if (count > maxCpu) count = maxCpu;
            if (count < 1) count = 1;
            var sb = new StringBuilder("Set-VMProcessor -VM $vm -Count " + I(count));
            if (full)
            {
                if (cfg.ProcessorReservation.HasValue) sb.Append(" -Reserve ").Append(I(Math.Max(0, Math.Min(100, cfg.ProcessorReservation.Value / 1000))));
                if (cfg.ProcessorLimit.HasValue) sb.Append(" -Maximum ").Append(I(Math.Max(0, Math.Min(100, cfg.ProcessorLimit.Value / 1000))));
                if (cfg.ProcessorWeight.HasValue) sb.Append(" -RelativeWeight ").Append(I(Math.Max(0, Math.Min(10000, cfg.ProcessorWeight.Value))));
                if (cfg.ProcessorCompatibilityForMigration.HasValue) sb.Append(" -CompatibilityForMigrationEnabled ").Append(B(cfg.ProcessorCompatibilityForMigration.Value));
                if (cfg.ProcessorCompatibilityForOlderOs.HasValue) sb.Append(" -CompatibilityForOlderOperatingSystemsEnabled ").Append(B(cfg.ProcessorCompatibilityForOlderOs.Value));
            }
            Line(sb.ToString());
            if (!full) return;
            bool v8 = ctx.Os >= TargetOs.Win2016 && ctx.TargetVersion >= HyperVVersions.V(8, 0);
            if (cfg.ExposeVirtualizationExtensions.HasValue)
            {
                if (v8) { if (cfg.ExposeVirtualizationExtensions.Value) Line("Set-VMProcessor -VM $vm -ExposeVirtualizationExtensions $true"); }
                else if (cfg.ExposeVirtualizationExtensions.Value) Limit("入れ子になった仮想化 (ExposeVirtualizationExtensions) は復元先では設定できません。", "Nested virtualization (ExposeVirtualizationExtensions) cannot be set on the target.");
            }
            if (cfg.HwThreadCountPerCore.HasValue)
            {
                long hw = cfg.HwThreadCountPerCore.Value;
                if (v8 && (hw >= 1 || ctx.Os >= TargetOs.Win2019)) Line("Set-VMProcessor -VM $vm -HwThreadCountPerCore " + I(hw));
                else if (hw > 1) Limit("コアあたりのハードウェアスレッド数 (HwThreadCountPerCore) は復元先では設定できません。", "HwThreadCountPerCore cannot be set on the target.");
            }
        }

        // (5) ネットワーク
        private void BuildNetwork()
        {
            Header("5", "ネットワークの設定", "Network settings");
            if (c.Nics.Count == 0)
            {
                Comment("(元の VM にネットワークアダプターはありません)", "(The original VM has no network adapters)");
                return;
            }
            SwitchNameRules rules = ctx.SwitchRules ?? new SwitchNameRules();
            var switches = new List<string>();
            var replaced = new List<string>();
            foreach (VmNic n in c.Nics)
            {
                if (n.SwitchName.Length == 0) continue;
                SwitchNameRule rule;
                string sw = rules.Map(n.SwitchName, out rule);
                if (!switches.Contains(sw)) switches.Add(sw);
                if (rule != null)
                {
                    string t = "'" + n.SwitchName + Lang.T("' → '", "' -> '") + sw + "'";
                    if (!replaced.Contains(t)) replaced.Add(t);
                }
            }
            if (switches.Count > 0)
            {
                Comment("接続先の仮想スイッチ: " + string.Join(", ", switches.ToArray()), "Virtual switches used: " + string.Join(", ", switches.ToArray()));
                if (replaced.Count > 0)
                    Comment("※ --nwreplace の指定により、元の仮想スイッチ名を置き換えています: " + string.Join(", ", replaced.ToArray()), "* The original virtual switch names are replaced by --nwreplace: " + string.Join(", ", replaced.ToArray()));
                Comment("※ 復元先のホストに同名の仮想スイッチが無い場合は、事前に New-VMSwitch 等で作成してください (無い場合は接続の行だけが失敗します)。", "* If the target host has no virtual switch with the same name, create it beforehand (e.g. New-VMSwitch); otherwise only the connect line fails.");
                if (replaced.Count == 0)
                    Comment("※ 別の名前の仮想スイッチに接続する場合は、本ツールの --nwreplace オプションで名前を置き換えて復元準備をやり直せます。", "* To connect to a virtual switch with another name, redo the restore preparation with this tool's --nwreplace option.");
                Blank();
            }
            // v1.07: 合成ネットワークアダプターは、元の構成の ChannelInstanceGuid を識別子 (VirtualSystemIdentifiers) に指定して WMI で作成する
            // (Add-VMNetworkAdapter では識別子を指定できず、新しい値になるため、Windows のゲストが別のアダプターと認識して設定が引き継がれない)
            var withId = new List<VmNic>();
            var seenIds = new List<Guid>();
            int synthetic = 0;
            bool anyLegacy = false;
            foreach (VmNic n in c.Nics)
            {
                if (n.IsLegacy) { if (generation == 1) anyLegacy = true; continue; }
                synthetic++;
                if (n.ChannelInstanceGuid == Guid.Empty || seenIds.Contains(n.ChannelInstanceGuid)) continue;
                seenIds.Add(n.ChannelInstanceGuid);
                withId.Add(n);
            }
            if (withId.Count > 0)
            {
                Comment("合成ネットワークアダプターは、元の VM と同じ識別子 (VirtualSystemIdentifiers。ゲストに見える VMBus のデバイスのインスタンス ID) で作成します。",
                        "Synthetic network adapters are created with the same identifier as in the original VM (VirtualSystemIdentifiers: the instance ID of the VMBus device seen by the guest).");
                Comment("Windows のゲストは、ネットワークアダプターを MAC アドレスではなくこの識別子で区別します。識別子が変わると別のアダプター (「ローカル エリア接続 2」等) として認識され、",
                        "Windows guests tell network adapters apart by this identifier, not by the MAC address. If it changes, the adapter is recognized as a different one (\"Local Area Connection 2\" etc.),");
                Comment("IP アドレス・接続名などの設定が引き継がれません (元の設定は、非表示になった元のアダプターに残ります)。",
                        "and settings such as the IP addresses and the connection name are not carried over (the original settings stay with the original adapter, which becomes hidden).");
                Comment("Add-VMNetworkAdapter では識別子を指定できないため、次の 4 行の関数で、WMI (root\\virtualization\\v2 の Msvm_VirtualSystemManagementService の AddResourceSettings) を使って",
                        "Add-VMNetworkAdapter cannot specify the identifier, so the functions in the next 4 lines create the adapters with WMI (AddResourceSettings of Msvm_VirtualSystemManagementService in root\\virtualization\\v2)");
                Comment("識別子を指定して作成し、設定されたことを確認します。WMI を使用できない場合は、警告を表示してから Add-VMNetworkAdapter で作成します (識別子は新しい値になります)。",
                        "with the identifier and check that it was set. If WMI cannot be used, a warning is shown and Add-VMNetworkAdapter is used instead (the identifier becomes a new value).");
                foreach (string fn in NetworkFunctionLines()) Line(fn);
                Blank();
            }
            if (anyLegacy)
            {
                Comment("※ レガシーネットワークアダプターは VMBus を使用しないため、この識別子はありません (ゲストからは PCI の位置で区別されます)。元の構成の順に作成します。",
                        "* Legacy network adapters do not use VMBus and have no such identifier (the guest tells them apart by their PCI location). They are created in the order of the original configuration.");
                Blank();
            }
            int idx = 0;
            foreach (VmNic n in c.Nics)
            {
                idx++;
                string v = "$nic" + idx;
                nicVars[n] = v;
                if (n.IsLegacy && generation == 2)
                {
                    Limit("レガシーネットワークアダプター '" + n.Name + "' は第 2 世代 VM では作成できません。", "Legacy network adapter '" + n.Name + "' cannot be created in a Generation 2 VM.");
                    continue;
                }
                string nicName = n.Name.Length > 0 ? n.Name : "Network Adapter";
                bool useId = withId.Contains(n);
                bool macKnown = n.MacAddress.Length == 12 && n.MacAddress != "000000000000";
                Comment("ネットワークアダプター " + idx + ": " + (n.IsLegacy ? "[レガシー] " : "") + n.Name + "  MAC " + n.MacDisplay + (n.StaticMac ? " (静的)" : " (動的)") + (useId ? "  識別子 " + NicIdText(n) : ""),
                        "Network adapter " + idx + ": " + (n.IsLegacy ? "[legacy] " : "") + n.Name + "  MAC " + n.MacDisplay + (n.StaticMac ? " (static)" : " (dynamic)") + (useId ? "  identifier " + NicIdText(n) : ""));
                if (macKnown && !n.StaticMac)
                    Comment("※ 元は動的 MAC ですが、バックアップ時点の MAC アドレスに戻すため静的 MAC として設定します。", "* The MAC was dynamic originally; it is set as a static MAC to return to the MAC address at backup time.");
                if (!macKnown)
                    Comment("※ 元の MAC アドレスが記録されていない (一度も起動していない等) ため、動的 MAC のままとします。", "* The original MAC address is not recorded (e.g. never started), so the MAC stays dynamic.");
                if (useId)
                {
                    Line(v + " = Add-RestoreNetworkAdapter -Name " + Q(nicName) + " -Id " + Q(NicIdText(n)) + " -Mac " + Q(macKnown ? n.MacAddress : ""));
                    if (n.DeviceNaming && Os(TargetOs.Win2016)) Line("Set-VMNetworkAdapter -VMNetworkAdapter " + v + " -DeviceNaming On");
                }
                else
                {
                    if (!n.IsLegacy)
                    {
                        if (n.ChannelInstanceGuid == Guid.Empty)
                        {
                            Comment("※ 元の構成に識別子 (ChannelInstanceGuid) が記録されていないため、Add-VMNetworkAdapter で作成します (識別子は新しい値になり、Windows のゲストからは新しいアダプターに見えます)。",
                                    "* The identifier (ChannelInstanceGuid) is not recorded in the original configuration, so Add-VMNetworkAdapter is used (the identifier becomes a new value, and Windows guests see a new adapter).");
                            Limit("ネットワークアダプター '" + n.Name + "' は、元の構成に識別子 (ChannelInstanceGuid) が無いため、新しい識別子で作成されます (Windows のゲストからは新しいアダプターに見えます)。",
                                  "Network adapter '" + n.Name + "' has no identifier (ChannelInstanceGuid) in the original configuration, so it is created with a new identifier (Windows guests see a new adapter).");
                        }
                        else
                        {
                            Comment("※ 元の構成で、この識別子 " + NicIdText(n) + " が他のネットワークアダプターと重複しているため、Add-VMNetworkAdapter で作成します (識別子は新しい値になります)。",
                                    "* In the original configuration, this identifier " + NicIdText(n) + " is the same as that of another network adapter, so Add-VMNetworkAdapter is used (the identifier becomes a new value).");
                            Limit("ネットワークアダプター '" + n.Name + "' は、元の構成の識別子が他のアダプターと重複しているため、新しい識別子で作成されます。",
                                  "Network adapter '" + n.Name + "' has the same identifier as another adapter in the original configuration, so it is created with a new identifier.");
                        }
                    }
                    var sb = new StringBuilder(v + " = Add-VMNetworkAdapter -VM $vm -Name " + Q(nicName));
                    if (n.IsLegacy) sb.Append(" -IsLegacy $true");
                    if (macKnown) sb.Append(" -StaticMacAddress ").Append(Q(n.MacAddress));
                    if (n.DeviceNaming && Os(TargetOs.Win2016)) sb.Append(" -DeviceNaming On");
                    sb.Append(" -Passthru");
                    Line(sb.ToString());
                }
                if (n.DeviceNaming && !Os(TargetOs.Win2016)) Limit("デバイスの名前付け (DeviceNaming) は復元先 OS では設定できません。", "Device naming (DeviceNaming) cannot be set on the target OS.");
                if (n.SwitchName.Length > 0 && n.Connected)
                {
                    SwitchNameRule rule;
                    string sw = rules.Map(n.SwitchName, out rule);
                    if (rule != null)
                        Comment("※ 元の接続先 '" + n.SwitchName + "' を、--nwreplace の規則 " + rule.Number + " (" + rule.Text + ") により '" + sw + "' に置き換えています。",
                                "* The original switch '" + n.SwitchName + "' is replaced with '" + sw + "' by rule " + rule.Number + " of --nwreplace (" + rule.Text + ").");
                    Line("Connect-VMNetworkAdapter -VMNetworkAdapter " + v + " -SwitchName " + Q(sw));
                }
                else Comment("(仮想スイッチに接続されていません)", "(Not connected to a virtual switch)");
                if (n.MacSpoofing) Line("Set-VMNetworkAdapter -VMNetworkAdapter " + v + " -MacAddressSpoofing On");
                EmitVlan(n, v);
                Blank();
            }
            if (withId.Count > 0)
            {
                Comment("合成ネットワークアダプターが元の識別子と MAC アドレスで作成されたことを確認します (想定どおりであれば OK と表示されます)。",
                        "Check that the synthetic network adapters were created with the original identifiers and MAC addresses (OK is shown if everything is as expected).");
                nicTestLine = NicTestLine(withId, synthetic);
                Line(nicTestLine);
            }
        }

        /// <summary>v1.07: ネットワークアダプターの識別子の表記 ({小文字の GUID}。元の構成と同じ表記)。</summary>
        private static string NicIdText(VmNic n) { return n.ChannelInstanceGuid.ToString("B"); }

        /// <summary>v1.07: 合成ネットワークアダプターの識別子と MAC アドレスの確認の行 (Test-RestoreNetworkAdapterId)。</summary>
        private static string NicTestLine(List<VmNic> withId, int synthetic)
        {
            var parts = new List<string>();
            foreach (VmNic n in withId)
            {
                bool macKnown = n.MacAddress.Length == 12 && n.MacAddress != "000000000000";
                parts.Add(Q(NicIdText(n)) + " = " + Q(macKnown ? n.MacAddress : ""));
            }
            return "Test-RestoreNetworkAdapterId -Expected @{ " + string.Join("; ", parts.ToArray()) + " } -Count " + synthetic.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// v1.07: (5) で使う PowerShell の関数定義 (各 1 行)。メッセージは表示言語で埋め込む。
        /// 合成ネットワークアダプターを、元の識別子 (VirtualSystemIdentifiers) を指定して WMI v2 の AddResourceSettings で作成する
        /// (既定の設定 (InstanceID が Default で終わる Msvm_SyntheticEthernetPortSettingData) を複製して、名前・識別子・静的 MAC を設定)。
        /// 戻り値 4096 (非同期) はジョブ (Msvm_ConcreteJob) の完了を最大 120 秒待つ。作成後は、VM の設定 (Realized) に関連付けられた
        /// Msvm_SyntheticEthernetPortSettingData に識別子があることを WMI で読み直して確認し、続く行 (仮想スイッチへの接続・VLAN 等) で使う
        /// Get-VMNetworkAdapter のオブジェクト (WMI の InstanceID と同じ Id → 作成前に無かったもの → MAC の順で特定) を返す。
        /// 同じ識別子のアダプターが既にあれば作成しない (行の再実行で重複しない)。WMI を使用できない (Get-WmiObject が無い・権限が無い等)・
        /// 作成が失敗した場合は、警告を表示して Add-VMNetworkAdapter で作成する (識別子は新しい値になる)。作成が完了しない場合 (ジョブが
        /// 120 秒以内に終わらない) は、重複を避けるため代わりの作成をせず、警告だけを表示する。
        /// </summary>
        private IEnumerable<string> NetworkFunctionLines()
        {
            yield return "function Get-RestoreVmWmi { $s = @(Get-WmiObject -Namespace root\\virtualization\\v2 -Class Msvm_VirtualSystemSettingData -ErrorAction Stop | Where-Object { $_.VirtualSystemIdentifier -eq $vm.Id.ToString() -and $_.VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' }); if ($s.Count -ne 1) { throw ('Msvm_VirtualSystemSettingData (Realized): ' + $s.Count) }; $s[0] }";
            yield return "function Get-RestoreNicWmi { param($Vs, [string]$G) @($Vs.GetRelated('Msvm_SyntheticEthernetPortSettingData') | Where-Object { -not $G -or ((@($_.VirtualSystemIdentifiers) -join ',') -match [regex]::Escape($G)) }) }";
            yield return "function Add-RestoreNetworkAdapter { param([string]$Name, [string]$Id, [string]$Mac) $g = $Id.Trim('{', '}'); $label = " +
                M("ネットワークアダプター '", "Network adapter '") + " + $Name + " + M("' (識別子 ", "' (identifier ") + " + $Id + ')'; " +
                "$before = @(Get-VMNetworkAdapter -VM $vm | ForEach-Object { [string]$_.Id }); $w = @(); $made = $false; $pending = $false; $why = ''; " +
                "try { $vs = Get-RestoreVmWmi; $w = @(Get-RestoreNicWmi $vs $g); if ($w.Count -eq 0) { " +
                "$t = @(Get-WmiObject -Namespace root\\virtualization\\v2 -Class Msvm_SyntheticEthernetPortSettingData -Filter \"InstanceID LIKE '%Default'\" -ErrorAction Stop); " +
                "$svc = @(Get-WmiObject -Namespace root\\virtualization\\v2 -Class Msvm_VirtualSystemManagementService -ErrorAction Stop); " +
                "if ($t.Count -lt 1 -or $svc.Count -lt 1) { throw 'Msvm_SyntheticEthernetPortSettingData (Default) / Msvm_VirtualSystemManagementService' }; " +
                "$t = $t[0]; $t.ElementName = $Name; $t.VirtualSystemIdentifiers = @('{' + $g + '}'); if ($Mac) { $t.StaticMacAddress = $true; $t.Address = $Mac } else { $t.StaticMacAddress = $false }; " +
                "$r = $svc[0].AddResourceSettings($vs, $t.GetText(1)); if ($r.ReturnValue -eq 4096) { $j = [wmi]$r.Job; for ($k = 0; $k -lt 600 -and @(2, 3, 4) -contains [int]$j.JobState; $k++) { Start-Sleep -Milliseconds 200; $j = [wmi]$r.Job }; " +
                "if (@(2, 3, 4) -contains [int]$j.JobState) { $pending = $true; throw ('AddResourceSettings: JobState ' + $j.JobState + ' (120 s)') }; if ([int]$j.JobState -ne 7) { throw ('AddResourceSettings: JobState ' + $j.JobState + ' ' + $j.ErrorDescription) } } " +
                "elseif ($r.ReturnValue -ne 0) { throw ('AddResourceSettings: ReturnValue ' + $r.ReturnValue) }; $made = $true; $w = @(Get-RestoreNicWmi $vs $g); if ($w.Count -ne 1) { $why = " +
                M("作成後に WMI で読み直した、元の識別子を持つアダプターの数: ", "number of adapters with the original identifier read back with WMI after creation: ") + " + $w.Count } } } catch { $why = [string]$_ }; " +
                "$n = $null; for ($k = 0; $k -lt 10; $k++) { if ($k -gt 0) { Start-Sleep -Seconds 1 }; $all = @(Get-VMNetworkAdapter -VM $vm | Where-Object { -not $_.IsLegacy }); $c = @(); " +
                "if ($w.Count -eq 1) { $c = @($all | Where-Object { [string]$_.Id -eq [string]$w[0].InstanceID }) }; if ($c.Count -ne 1) { $c = @($all | Where-Object { $before -notcontains [string]$_.Id }) }; " +
                "if ($c.Count -ne 1 -and $Mac) { $c = @($all | Where-Object { $_.MacAddress -eq $Mac }) }; if ($c.Count -eq 1) { $n = $c[0]; break }; if (-not $made -and $w.Count -eq 0) { break } }; " +
                "if ($n -and $w.Count -eq 1) { if ($made) { Write-Host ($label + " + M(" を、元の識別子で作成しました。", " was created with the original identifier.") + ") } else { Write-Host ($label + " +
                M(" は作成済みです (重複して作成しません)。", " already exists (it is not created again).") + ") }; return $n }; " +
                "if ($n) { Write-Warning ($label + " + M(" を作成しましたが、元の識別子が設定されたことを確認できません (", " was created, but it cannot be confirmed that the original identifier was set (") + " + $why + " +
                M(")。Windows のゲストからは新しいアダプターに見え、IP アドレス等の設定が引き継がれない可能性があります。VM を起動する前に、この (5) の最後の確認の結果を確認してください。",
                  "). Windows guests may see it as a new adapter, and settings such as the IP addresses may not be carried over. Check the result of the last check of this step (5) before starting the VM.") + "); return $n }; " +
                "if ($pending -or $made -or $w.Count -gt 0) { Write-Warning ($label + " + M(" を Get-VMNetworkAdapter で特定できません (", " could not be identified with Get-VMNetworkAdapter (") + " + $why + " +
                M(")。Hyper-V マネージャーでネットワークアダプターを確認してください。", "). Check the network adapters in Hyper-V Manager.") + "); return }; " +
                "Write-Warning ($label + " + M(" を、元の識別子を指定して作成できませんでした (", " could not be created with the original identifier (") + " + $why + " +
                M(")。代わりに Add-VMNetworkAdapter で作成します。この場合、識別子は新しい値になり、Windows のゲストからは新しいアダプターに見えます (IP アドレス等の設定は引き継がれません)。VM を起動する前に、原因を取り除いてから (WMI は、管理者として実行した Windows PowerShell (powershell.exe) で使用できます)、このアダプターを削除して (Remove-VMNetworkAdapter)、この行と、続く接続・VLAN 等の行を再実行してください。",
                  "). It is created with Add-VMNetworkAdapter instead. In this case the identifier is a new value, and Windows guests see a new adapter (settings such as the IP addresses are not carried over). Before starting the VM, remove the cause (WMI can be used in Windows PowerShell (powershell.exe) run as administrator), remove this adapter (Remove-VMNetworkAdapter), and run this line and the following connect / VLAN lines again.") + "); " +
                "if ($Mac) { Add-VMNetworkAdapter -VM $vm -Name $Name -StaticMacAddress $Mac -Passthru } else { Add-VMNetworkAdapter -VM $vm -Name $Name -Passthru } }";
            yield return "function Test-RestoreNetworkAdapterId { param([hashtable]$Expected, [int]$Count) try { $all = @(Get-RestoreNicWmi (Get-RestoreVmWmi) '') } catch { Write-Warning (" +
                M("ネットワークアダプターの識別子を WMI で確認できません: ", "The identifiers of the network adapters cannot be checked with WMI: ") + " + $_); return }; $ng = 0; " +
                "foreach ($k in @($Expected.Keys | Sort-Object)) { $f = @($all | Where-Object { (@($_.VirtualSystemIdentifiers) -join ',') -match [regex]::Escape($k.Trim('{', '}')) }); if ($f.Count -ne 1) { Write-Warning (" +
                M("識別子 ", "Network adapters with identifier ") + " + $k + " + M(" のネットワークアダプターが ", ": ") + " + $f.Count + " + M(" 個あります (想定: 1 個)。", " (expected: 1).") + "); $ng++; continue }; " +
                "$m = [string]$Expected[$k]; if ($m -and (([string]$f[0].Address -ne $m) -or -not $f[0].StaticMacAddress)) { Write-Warning (" +
                M("ネットワークアダプター '", "The MAC address of network adapter '") + " + $f[0].ElementName + " + M("' (識別子 ", "' (identifier ") + " + $k + " +
                M(") の MAC アドレスが想定と異なります: ", ") is not the expected one: ") + " + $f[0].Address + " + M(" (想定: 静的 MAC ", " (expected: static MAC ") + " + $m + ')'); $ng++ } }; " +
                "if ($all.Count -ne $Count) { Write-Warning (" + M("合成ネットワークアダプターの数が ", "The number of synthetic network adapters is ") + " + $all.Count + " +
                M(" 個です (想定: ", " (expected: ") + " + $Count + ')'); $ng++ }; if ($ng -eq 0) { Write-Host (" +
                M("OK: 元の識別子を指定した ", "OK: the ") + " + $Expected.Count + " + M(" 個のネットワークアダプターは、元の識別子と MAC アドレスで作成されています。", " network adapter(s) are created with the original identifiers and MAC addresses.") +
                ") } else { Write-Warning (" + M("NG: 問題が ", "NG: ") + " + $ng + " +
                M(" 件あります。上の警告を確認してください。識別子が元と異なるアダプターは、Windows のゲストからは新しいアダプターに見えます (IP アドレス等の設定が引き継がれません)。VM を起動する前に対処してください。",
                  " problem(s) found. Check the warnings above. An adapter whose identifier differs from the original is seen by Windows guests as a new adapter (settings such as the IP addresses are not carried over). Fix this before starting the VM.") + ") } }";
        }

        private void EmitVlan(VmNic n, string v)
        {
            VmVlan vl = n.Vlan;
            if (vl == null || vl.Mode == 0) return;
            string head = "Set-VMNetworkAdapterVlan -VMNetworkAdapter " + v;
            if (vl.Mode == 1)
            {
                Comment("VLAN: アクセスモード (タグなしで VLAN " + vl.AccessId + " に所属)", "VLAN: access mode (untagged member of VLAN " + vl.AccessId + ")");
                Line(head + " -Access -VlanId " + I(vl.AccessId));
            }
            else if (vl.Mode == 2)
            {
                string allowed = VmVlan.ToRangeText(vl.AllowedIds);
                if (allowed.Length == 0) allowed = I(vl.NativeId);
                Comment("VLAN: トランクモード (タグ付きで疎通させる VLAN: " + allowed + " / ネイティブ (タグなし) VLAN: " + vl.NativeId + ")", "VLAN: trunk mode (tagged VLANs allowed: " + allowed + " / native (untagged) VLAN: " + vl.NativeId + ")");
                Line(head + " -Trunk -AllowedVlanIdList " + Q(allowed) + " -NativeVlanId " + I(vl.NativeId));
            }
            else if (vl.Mode == 3)
            {
                if (vl.PrivateMode == 1)
                {
                    Comment("VLAN: プライベート VLAN (Isolated) プライマリ " + vl.PrimaryId + " / セカンダリ " + vl.SecondaryId, "VLAN: private VLAN (isolated) primary " + vl.PrimaryId + " / secondary " + vl.SecondaryId);
                    Line(head + " -Isolated -PrimaryVlanId " + I(vl.PrimaryId) + " -SecondaryVlanId " + I(vl.SecondaryId));
                }
                else if (vl.PrivateMode == 2)
                {
                    Comment("VLAN: プライベート VLAN (Community) プライマリ " + vl.PrimaryId + " / セカンダリ " + vl.SecondaryId, "VLAN: private VLAN (community) primary " + vl.PrimaryId + " / secondary " + vl.SecondaryId);
                    Line(head + " -Community -PrimaryVlanId " + I(vl.PrimaryId) + " -SecondaryVlanId " + I(vl.SecondaryId));
                }
                else
                {
                    string sec = VmVlan.ToRangeText(vl.SecondaryIds);
                    if (sec.Length == 0) sec = I(vl.SecondaryId);
                    Comment("VLAN: プライベート VLAN (Promiscuous) プライマリ " + vl.PrimaryId + " / セカンダリ " + sec, "VLAN: private VLAN (promiscuous) primary " + vl.PrimaryId + " / secondary " + sec);
                    Line(head + " -Promiscuous -PrimaryVlanId " + I(vl.PrimaryId) + " -SecondaryVlanIdList " + Q(sec));
                }
            }
        }

        // (6) 仮想ディスクの確認
        private void BuildDiskCheck()
        {
            Header("6", "仮想ディスクファイルの確認", "Check the virtual disk files");
            Comment("復元された仮想ディスクが正常に読めること (差分ディスクは親とのつながりも) を確認します。いずれも True と表示されることを確認してください。", "Checks that the restored virtual disks are readable (and, for differencing disks, linked to their parents). Make sure every line shows True.");
            foreach (string f in ctx.FilesToTest) Line("Test-VHD -Path " + DiskPathExpr(f));
            Blank();
            Comment("(参考) 仮想ディスクの詳細の表示", "(Reference) Show details of the virtual disks");
            foreach (string f in ctx.FilesToTest)
                Line("Get-VHD -Path " + DiskPathExpr(f) + " | Format-List Path, VhdFormat, VhdType, Size, FileSize, LogicalSectorSize, PhysicalSectorSize, ParentPath");
        }

        /// <summary>全状態 (現在 + チェックポイント) で必要な SCSI コントローラ数。</summary>
        private int RequiredScsiControllers()
        {
            int n = c.ScsiControllers.Count;
            if (ctx.SnapshotMode)
            {
                foreach (SnapshotNode s in ctx.Backup.AllSnapshots)
                {
                    if (s.IsBackupCheckpoint) continue;
                    n = Math.Max(n, s.Config.ScsiControllers.Count);
                }
            }
            return n;
        }

        // (7) 仮想ディスク・コントローラ
        private void BuildDisks()
        {
            Header("7", "仮想ディスク、IDE または SCSI コントローラ等の追加", "Add virtual disks, IDE or SCSI controllers, etc.");
            int scsiNeeded = RequiredScsiControllers();
            if (scsiNeeded > 0)
            {
                if (scsiNeeded > 4) { Limit("SCSI コントローラは最大 4 個までです。", "At most 4 SCSI controllers are supported."); scsiNeeded = 4; }
                Comment("SCSI コントローラを " + scsiNeeded + " 個にします (第 2 世代 VM は最初から 1 個あります)。", "Make the number of SCSI controllers " + scsiNeeded + " (a Generation 2 VM already has one).");
                Line("while (@(Get-VMScsiController -VM $vm).Count -lt " + scsiNeeded + ") { Add-VMScsiController -VM $vm }");
                Blank();
            }
            if (ctx.SnapshotMode && ctx.Backup.CurrentDisks.Exists(x => x.Disk != null && x.Disk.Parent != null))
            {
                Comment("チェックポイントを再現するため、ここでは各ディスクの差分チェーンの根 (親の無い仮想ディスク) を接続します。現在の状態のディスクは (14) の最後に接続します。",
                        "To reproduce the checkpoints, the root of each differencing chain (the virtual disk without a parent) is attached here. The disks of the current state are attached at the end of (14).");
                Comment("(チェックポイントが 1 つも無い VM に差分ディスク (.avhdx) を接続した状態を作らないためです。その状態では、Hyper-V が「ディスク結合が保留中」としてディスクの変更を拒否する場合があります。)",
                        "(This avoids attaching a differencing disk (.avhdx) to a VM that has no checkpoints; in that state Hyper-V may refuse disk changes, reporting that a disk merge is pending.)");
                Comment("※ (14) が最後まで完了するまで、VM を起動しないでください。根のディスクに書き込まれると、そこから派生した差分ディスクが使えなくなります。",
                        "* Do not start the VM until (14) has completed. If the root disks are written to, the differencing disks derived from them become unusable.");
                Blank();
            }
            foreach (DriveDisk dd in ctx.Backup.CurrentDisks)
            {
                VmDrive d = dd.Drive;
                if (dd.Disk == null) continue;
                string file = ctx.DstFileOf(dd.Disk);
                string attach = AttachFileInStep7(dd);
                string ctl = d.ControllerType.ToUpperInvariant() == "IDE" ? "IDE" : "SCSI";
                if (ctl == "IDE" && generation == 2) { Limit("IDE ディスクは第 2 世代 VM では使用できません: " + d.LocationText, "IDE disks cannot be used in a Generation 2 VM: " + d.LocationText); continue; }
                string v = "$hdd_" + ctl + "_" + d.ControllerNumber + "_" + d.ControllerLocation;
                driveVars[ctl + "_" + d.ControllerNumber + "_" + d.ControllerLocation] = v;
                if (attach != file)
                {
                    bool folded = ctx.Backup.FoldOf(dd) != null;
                    Comment("ハードディスク " + ctl + " " + d.ControllerNumber + ":" + d.ControllerLocation + " ← " + attach + "  (差分チェーンの根。現在の状態のディスク " + file + (folded ? " (統合済み)" : "") + " は (14) の最後に接続します。元: " + d.PathName + ")",
                            "Hard disk " + ctl + " " + d.ControllerNumber + ":" + d.ControllerLocation + " <- " + attach + "  (root of the differencing chain; the current-state disk " + file + (folded ? " (folded)" : "") + " is attached at the end of (14). Original: " + d.PathName + ")");
                }
                else
                {
                    Comment("ハードディスク " + ctl + " " + d.ControllerNumber + ":" + d.ControllerLocation + " ← " + file + "  (元: " + d.PathName + ")", "Hard disk " + ctl + " " + d.ControllerNumber + ":" + d.ControllerLocation + " <- " + file + "  (original: " + d.PathName + ")");
                }
                Line(v + " = Add-VMHardDiskDrive -VM $vm -ControllerType " + ctl + " -ControllerNumber " + d.ControllerNumber + " -ControllerLocation " + d.ControllerLocation + " -Path " + DiskPathExpr(attach) + " -Passthru");
                if ((d.IopsLimit > 0 || d.IopsReservation > 0))
                {
                    if (Os(TargetOs.Win2012R2)) Line("Set-VMHardDiskDrive -VMHardDiskDrive " + v + " -MinimumIOPS " + I(d.IopsReservation) + " -MaximumIOPS " + I(d.IopsLimit));
                    else Limit("記憶域 QoS (IOPS の制限) は Windows Server 2012 では設定できません。", "Storage QoS (IOPS limits) cannot be set on Windows Server 2012.");
                }
            }
            var dvds = new List<VmDrive>();
            foreach (VmDrive d in c.IdeDrives) if (d.IsDvd) dvds.Add(d);
            foreach (VmScsiController sc in c.ScsiControllers) foreach (VmDrive d in sc.Drives) if (d.IsDvd) dvds.Add(d);
            if (dvds.Count > 0) Blank();
            foreach (VmDrive d in dvds)
            {
                string ctl = d.ControllerType.ToUpperInvariant() == "IDE" ? "IDE" : "SCSI";
                if (ctl == "IDE" && generation == 2) continue;
                string v = "$dvd_" + ctl + "_" + d.ControllerNumber + "_" + d.ControllerLocation;
                driveVars[ctl + "_" + d.ControllerNumber + "_" + d.ControllerLocation] = v;
                Comment("DVD ドライブ " + ctl + " " + d.ControllerNumber + ":" + d.ControllerLocation + " (メディア (iso) は接続しません" + (d.PathName.Length > 0 ? "。元のメディア: " + d.PathName : "") + ")",
                        "DVD drive " + ctl + " " + d.ControllerNumber + ":" + d.ControllerLocation + " (no media (iso) is inserted" + (d.PathName.Length > 0 ? "; original media: " + d.PathName : "") + ")");
                Line(v + " = Add-VMDvdDrive -VM $vm -ControllerNumber " + d.ControllerNumber + " -ControllerLocation " + d.ControllerLocation + " -Passthru");
            }
            foreach (VmDrive d in c.IdeDrives) if (d.IsPhysical) Comment("※ 物理ディスク (パススルー) " + d.LocationText + " は復元できません。", "* Physical (pass-through) disk " + d.LocationText + " cannot be restored.");
            foreach (VmScsiController sc in c.ScsiControllers) foreach (VmDrive d in sc.Drives) if (d.IsPhysical) Comment("※ 物理ディスク (パススルー) " + d.LocationText + " は復元できません。", "* Physical (pass-through) disk " + d.LocationText + " cannot be restored.");
        }

        /// <summary>
        /// (7) で接続するファイル。チェックポイントの再現では差分チェーンの根 (現在の状態のディスクは (14) の最後に接続する)、
        /// それ以外は現在の状態のディスク (統合後のファイル)。
        /// </summary>
        private string AttachFileInStep7(DriveDisk dd)
        {
            if (!ctx.SnapshotMode) return ctx.DstFileOf(dd.Disk);
            List<DiskImageInfo> chain = dd.Disk.Chain;
            return ctx.DstFileOf(chain[chain.Count - 1]);
        }

        // (8) 起動順序・ファームウェア
        private void BuildFirmware()
        {
            Header("8", "起動順序・BIOS・UEFI 等の設定", "Boot order, BIOS, UEFI, etc.");
            if (generation == 1)
            {
                var order = new List<string>();
                foreach (string dev in c.BiosBootOrder)
                {
                    string m = MapBiosDevice(dev);
                    if (m != null && !order.Contains(m)) order.Add(m);
                }
                foreach (string def in new[] { "CD", "IDE", "LegacyNetworkAdapter", "Floppy" }) if (!order.Contains(def)) order.Add(def);
                Comment("BIOS の起動順序 (元: " + (c.BiosBootOrder.Count > 0 ? string.Join(", ", c.BiosBootOrder.ToArray()) : "不明") + ")", "BIOS boot order (original: " + (c.BiosBootOrder.Count > 0 ? string.Join(", ", c.BiosBootOrder.ToArray()) : "unknown") + ")");
                var q = new List<string>();
                foreach (string s in order) q.Add(Q(s));
                Line("Set-VMBios -VM $vm -StartupOrder @(" + string.Join(", ", q.ToArray()) + ")");
                if (c.NumLock.HasValue) Line("Set-VMBios -VM $vm " + (c.NumLock.Value ? "-EnableNumLock" : "-DisableNumLock"));
                if (c.Generation == 2) Limit("第 2 世代 VM を第 1 世代として作成するため、UEFI の設定は再現されません。", "The Generation 2 VM is created as Generation 1, so the UEFI settings are not reproduced.");
                return;
            }
            // 第 2 世代
            var boot = new List<string>();
            var desc = new List<string>();
            UefiNvram nv = ctx.Backup.Nvram;
            int skippedFiles = 0;
            if (nv != null)
            {
                foreach (EfiBootEntry e in nv.GetBootEntries())
                {
                    string v = null;
                    if (e.Kind == EfiBootKind.Scsi)
                    {
                        VmScsiController sc = c.ScsiControllers.Find(x => x.ChannelInstanceGuid == e.DeviceInstance);
                        if (sc != null && e.ScsiLun >= 0) driveVars.TryGetValue("SCSI_" + sc.Number + "_" + e.ScsiLun, out v);
                    }
                    else if (e.Kind == EfiBootKind.Network)
                    {
                        VmNic n = c.Nics.Find(x => x.ChannelInstanceGuid == e.DeviceInstance);
                        if (n != null) nicVars.TryGetValue(n, out v);
                    }
                    else if (e.Kind == EfiBootKind.File)
                    {
                        skippedFiles++;
                        desc.Add(e.Description + Lang.T(" (ゲスト OS のブートローダー: 省略)", " (guest OS boot loader: omitted)"));
                        continue;
                    }
                    if (v == null)
                    {
                        desc.Add(e.Description + Lang.T(" (対応するデバイスが無いため省略)", " (no matching device, omitted)"));
                        continue;
                    }
                    if (!boot.Contains(v)) { boot.Add(v); desc.Add(e.Description + " → " + v); }
                }
            }
            if (boot.Count == 0)
            {
                // NVRAM が無い場合: ハードディスク → DVD → ネットワークの順 (推定)
                foreach (var kv in driveVars) if (kv.Value.StartsWith("$hdd_")) boot.Add(kv.Value);
                foreach (var kv in driveVars) if (kv.Value.StartsWith("$dvd_")) boot.Add(kv.Value);
                foreach (var kv in nicVars) boot.Add(kv.Value);
                Comment("UEFI の起動順序の情報が無いため、ハードディスク → DVD → ネットワークの順に設定します (推定)。", "No UEFI boot order information is available, so hard disk -> DVD -> network is used (estimated).");
            }
            else
            {
                Comment("UEFI の起動順序 (元の NVRAM の BootOrder (" + (nv != null ? nv.Source : "") + ") より):", "UEFI boot order (from the BootOrder of the original NVRAM (" + (nv != null ? nv.Source : "") + ")):");
                foreach (string d in desc) o.Add("#   " + d);
                if (skippedFiles > 0)
                    Comment("※ ゲスト OS が登録したブートエントリ (Windows Boot Manager 等) は新しい VM には引き継がれません。ディスクからの起動時に既定のブートローダー (\\EFI\\BOOT\\BOOTX64.EFI) が使われます。",
                            "* Boot entries registered by the guest OS (Windows Boot Manager etc.) are not carried over to the new VM. Booting from the disk uses the default boot loader (\\EFI\\BOOT\\BOOTX64.EFI).");
            }
            if (boot.Count > 0) Line("Set-VMFirmware -VM $vm -BootOrder " + string.Join(", ", boot.ToArray()));
            if (c.SecureBoot.HasValue)
            {
                Guid tid;
                bool hasTemplate = Guid.TryParse(c.SecureBootTemplateId, out tid) && tid != Guid.Empty;
                if (HyperVVersions.SupportsSecureBootTemplate(ctx.Os) && hasTemplate)
                {
                    Comment("セキュアブート: " + OnOff(c.SecureBoot.Value) + "  テンプレート: " + SecureBootTemplates.Name(tid), "Secure Boot: " + OnOff(c.SecureBoot.Value) + "  template: " + SecureBootTemplates.Name(tid));
                    Line("Set-VMFirmware -VM $vm -EnableSecureBoot " + OnOff(c.SecureBoot.Value) + " -SecureBootTemplateId ([Guid]" + Q(tid.ToString("D")) + ")");
                }
                else
                {
                    Line("Set-VMFirmware -VM $vm -EnableSecureBoot " + OnOff(c.SecureBoot.Value));
                    if (hasTemplate && tid != SecureBootTemplates.MicrosoftWindows && !HyperVVersions.SupportsSecureBootTemplate(ctx.Os))
                        Limit("セキュアブートのテンプレート (" + SecureBootTemplates.Name(tid) + ") は復元先 OS では指定できません。", "The Secure Boot template (" + SecureBootTemplates.Name(tid) + ") cannot be selected on the target OS.");
                }
            }
            if (c.PxePreferredProtocol.HasValue && (c.PxePreferredProtocol.Value == 4 || c.PxePreferredProtocol.Value == 6))
                Line("Set-VMFirmware -VM $vm -PreferredNetworkBootProtocol " + (c.PxePreferredProtocol.Value == 6 ? "IPv6" : "IPv4"));
            if (c.PauseAfterBootFailure.HasValue && Os(TargetOs.Win2016))
                Line("Set-VMFirmware -VM $vm -PauseAfterBootFailure " + OnOff(c.PauseAfterBootFailure.Value));
        }

        private static string MapBiosDevice(string dev)
        {
            switch ((dev ?? "").Trim().ToUpperInvariant())
            {
                case "HARDDRIVE": case "IDE": return "IDE";
                case "OPTICAL": case "CD": case "DVD": return "CD";
                case "NETWORK": case "LEGACYNETWORKADAPTER": return "LegacyNetworkAdapter";
                case "FLOPPY": return "Floppy";
                default: return null;
            }
        }

        // (9) その他のデバイス
        private void BuildOtherDevices()
        {
            Header("9", "その他のデバイス (COM ポート・フロッピー等) の設定", "Other devices (COM ports, floppy, etc.)");
            bool any = false;
            if (c.Com1.Length > 0) { Line("Set-VMComPort -VM $vm -Number 1 -Path " + Q(c.Com1)); any = true; }
            if (c.Com2.Length > 0) { Line("Set-VMComPort -VM $vm -Number 2 -Path " + Q(c.Com2)); any = true; }
            if (!any) Comment("(COM ポートの接続設定はありません)", "(No COM port connections)");
            if (generation == 1)
            {
                Comment("フロッピードライブ: 第 1 世代 VM には常に 1 台あります (仮想フロッピー (vfd) は接続しません" + (c.FloppyPath.Length > 0 ? "。元のメディア: " + c.FloppyPath : "") + ")。",
                        "Floppy drive: a Generation 1 VM always has one (no virtual floppy (vfd) is inserted" + (c.FloppyPath.Length > 0 ? "; original media: " + c.FloppyPath : "") + ").");
                Line("Set-VMFloppyDiskDrive -VM $vm -Path $null");
            }
            ConfigNode man = c.Root.Child("manifest");
            if (man != null)
            {
                foreach (ConfigNode v in man.Children)
                {
                    string nm = v.GetString("name", "") ?? "";
                    if (nm.IndexOf("TPM", StringComparison.OrdinalIgnoreCase) >= 0 || nm.IndexOf("Key Storage", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Comment("※ 元の VM には " + nm + " がありました。鍵保護 (Set-VMKeyProtector / Enable-VMTPM) は元の鍵を復元できないため、本コマンド列では設定しません。", "* The original VM had " + nm + ". Key protection (Set-VMKeyProtector / Enable-VMTPM) cannot restore the original keys, so it is not configured here.");
                        Limit("仮想 TPM / キー記憶域ドライブの鍵は復元できません (必要なら新しい鍵で有効化し、BitLocker 等は回復キーで解除してください)。", "Virtual TPM / key storage drive keys cannot be restored (enable them with new keys if needed and unlock BitLocker etc. with recovery keys).");
                    }
                }
            }
        }

        // (10) 統合サービス
        private void BuildIntegrationServices()
        {
            Header("10", "統合サービスの有効 / 無効の設定", "Enable / disable integration services");
            Comment("統合サービスは表示名が OS の言語で異なるため、Id の末尾の GUID で特定します。", "Integration services are identified by the GUID at the end of their Id, because display names depend on the OS language.");
            if (c.IntegrationServices.Count == 0)
            {
                Comment("(構成に統合サービスの情報がありません。既定のままとします)", "(No integration service information in the configuration; defaults are kept)");
                return;
            }
            foreach (IntegrationServiceInfo isi in HvGuids.IntegrationServices)
            {
                bool en;
                if (!c.IntegrationServices.TryGetValue(isi.Id, out en)) continue;
                string g = isi.Id.ToString("D").ToUpperInvariant();
                string verb = en ? "Enable-VMIntegrationService" : "Disable-VMIntegrationService";
                Comment(Lang.T(isi.NameJa, isi.NameEn) + ": " + (en ? "有効" : "無効"), isi.NameEn + ": " + (en ? "enabled" : "disabled"));
                Line("$is = Get-VMIntegrationService -VM $vm | Where-Object { $_.Id -like " + Q("*\\" + g) + " }; if ($is) { $is | " + verb + " } else { Write-Warning " +
                     Q(Lang.T("統合サービス '" + isi.NameJa + "' はこのホストにありません", "Integration service '" + isi.NameEn + "' does not exist on this host")) + " }");
            }
        }

        // (11) チェックポイント機能
        private void BuildCheckpointSettings()
        {
            Header("11", "チェックポイント機能に関する設定", "Checkpoint settings");
            bool any = false;
            if (c.CheckpointUserType.HasValue)
            {
                string t = HyperVVersions.CheckpointTypeName(c.CheckpointUserType.Value);
                if (HyperVVersions.SupportsCheckpointType(ctx.Os))
                {
                    if (ctx.SnapshotMode && t == "Disabled")
                    {
                        Comment("元はチェックポイント無効 (Disabled) ですが、(14) でチェックポイントを再作成するため、いったん Standard にします ((14) の最後で Disabled に戻します)。", "Checkpoints were disabled originally, but they are re-created in (14), so Standard is set for now (set back to Disabled at the end of (14)).");
                        Line("Set-VM -VM $vm -CheckpointType Standard");
                    }
                    else Line("Set-VM -VM $vm -CheckpointType " + t);
                    any = true;
                }
                else if (t != "Standard") Limit("チェックポイントの種類 (" + t + ") は復元先 OS では設定できません。", "The checkpoint type (" + t + ") cannot be set on the target OS.");
            }
            if (c.AutomaticCheckpoints.HasValue)
            {
                if (HyperVVersions.SupportsAutomaticCheckpoints(ctx.Os)) { Line("Set-VM -VM $vm -AutomaticCheckpointsEnabled " + B(c.AutomaticCheckpoints.Value)); any = true; }
                else if (c.AutomaticCheckpoints.Value) Limit("自動チェックポイントは復元先 OS には無い機能です。", "Automatic checkpoints are not available on the target OS.");
            }
            if (!any) Comment("(復元先 OS で設定できる項目はありません。既定のままとします)", "(Nothing to set on the target OS; defaults are kept)");
        }

        // (12) スタートアップ
        private void BuildStartup()
        {
            Header("12", "スタートアップ設定 (自動開始 / 自動停止アクション)", "Startup settings (automatic start / stop actions)");
            var sb = new StringBuilder("Set-VM -VM $vm");
            bool any = false;
            if (c.StartupAction.HasValue)
            {
                string a = c.StartupAction.Value == 0 ? "Nothing" : (c.StartupAction.Value == 2 ? "Start" : "StartIfRunning");
                sb.Append(" -AutomaticStartAction ").Append(a);
                any = true;
            }
            if (c.StartupDelaySeconds.HasValue) { sb.Append(" -AutomaticStartDelay ").Append(I(Math.Max(0, c.StartupDelaySeconds.Value))); any = true; }
            if (c.ShutdownAction.HasValue)
            {
                string a = c.ShutdownAction.Value == 0 ? "TurnOff" : (c.ShutdownAction.Value == 2 ? "ShutDown" : "Save");
                sb.Append(" -AutomaticStopAction ").Append(a);
                any = true;
            }
            if (any) Line(sb.ToString());
            else Comment("(構成に情報がありません。既定のままとします)", "(No information in the configuration; defaults are kept)");
        }

        // (13) BIOS の UUID 等
        private void BuildBiosIdentity()
        {
            Header("13", "BIOS の UUID 等の復元", "Restore the BIOS UUID etc.");
            string find = "$v = Get-WmiObject -Namespace root\\virtualization\\v2 -Class Msvm_VirtualSystemSettingData | Where-Object { $_.VirtualSystemIdentifier -eq $vm.Id.ToString() -and $_.VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' }; ";
            string modify = "; (Get-WmiObject -Namespace root\\virtualization\\v2 -Class Msvm_VirtualSystemManagementService).ModifySystemSettings($v.GetText(1))";
            bool any = false;
            Action<string, string, string, string> emit = (prop, value, ja, en) =>
            {
                if (string.IsNullOrEmpty(value)) return;
                Comment(prop + " (" + ja + ") の復元", "Restore " + prop + " (" + en + ")");
                Line(find + "$v." + prop + " = " + Q(value) + modify);
                Blank();
                any = true;
            };
            string guid = c.BiosGuid.Trim();
            Guid g;
            if (Guid.TryParse(guid, out g)) guid = g.ToString("B").ToUpperInvariant();
            emit("BIOSGUID", guid, "SMBIOS UUID", "SMBIOS UUID");
            emit("BIOSSerialNumber", c.BiosSerialNumber, "BIOS シリアル番号", "BIOS serial number");
            emit("BaseBoardSerialNumber", c.BaseBoardSerialNumber, "マザーボードシリアル番号", "baseboard serial number");
            emit("ChassisSerialNumber", c.ChassisSerialNumber, "筐体シリアル番号", "chassis serial number");
            emit("ChassisAssetTag", c.ChassisAssetTag, "資産管理タグ", "chassis asset tag");
            if (!any) Comment("(構成に BIOS の UUID 等の情報がありません)", "(No BIOS UUID etc. in the configuration)");
            else Comment("※ ModifySystemSettings の結果の ReturnValue が 0 であれば成功です。", "* ReturnValue 0 in the result of ModifySystemSettings means success.");
        }

        // ============================================================
        // (14) チェックポイントの木の再作成 (New-VM + チェックポイント再作成方式)
        // ============================================================

        private sealed class SimState
        {
            public long MemStartup;
            public bool Dynamic;
            public long MemMin, MemMax;
            public long Cpu;
            public Dictionary<string, string> Disks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // "SCSI_0_0" → file (or "(auto)")

            public SimState Clone()
            {
                var s = (SimState)MemberwiseClone();
                s.Disks = new Dictionary<string, string>(Disks, StringComparer.OrdinalIgnoreCase);
                return s;
            }
        }

        private readonly Dictionary<SnapshotNode, SimState> snapState = new Dictionary<SnapshotNode, SimState>();
        private readonly Dictionary<SnapshotNode, string> snapName = new Dictionary<SnapshotNode, string>();
        /// <summary>チェックポイント → コマンド列の中での番号 (作成順, 1 起点)。PowerShell 側でもこの番号で管理し、名前では探さない。</summary>
        private readonly Dictionary<SnapshotNode, int> snapIndex = new Dictionary<SnapshotNode, int>();
        /// <summary>番号 → 作成するときの親の番号 (0 = 親なし)。最後の確認コマンド (Test-RestoreCheckpointTree) に渡す。</summary>
        private readonly SortedDictionary<int, int> expectedParent = new SortedDictionary<int, int>();
        private SimState sim;
        /// <summary>VM の現在の状態がどのチェックポイントの下にあるか (Hyper-V の「現在の位置」のシミュレーション)。</summary>
        private SnapshotNode position;
        private int snapCounter;

        private SimState StateOf(VmConfig cfg, List<DriveDisk> disks)
        {
            var s = new SimState();
            s.MemStartup = cfg.MemoryStartupMb ?? (c.MemoryStartupMb ?? 1024);
            if (s.MemStartup % 2 != 0) s.MemStartup++;
            s.Dynamic = cfg.DynamicMemory == true;
            s.MemMin = cfg.MemoryMinimumMb ?? s.MemStartup;
            s.MemMax = cfg.MemoryMaximumMb ?? s.MemStartup;
            s.Cpu = cfg.ProcessorCount ?? 1;
            foreach (DriveDisk dd in disks)
            {
                if (dd.Disk == null) continue;
                string ctl = dd.Drive.ControllerType.ToUpperInvariant() == "IDE" ? "IDE" : "SCSI";
                s.Disks[ctl + "_" + dd.Drive.ControllerNumber + "_" + dd.Drive.ControllerLocation] = ctx.DstFileOf(dd.Disk);
            }
            return s;
        }

        /// <summary>チェックポイント名 ("YYYY/MM/DD HH:MM:SS - 元の名前", 100 文字以内, 重複回避)。</summary>
        private string MakeSnapshotName(SnapshotNode n)
        {
            string t = n.Config.CreationTimeUtc.HasValue
                ? n.Config.CreationTimeUtc.Value.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture)
                : "0000/00/00 00:00:00";
            string name = t + " - " + n.Config.Name;
            if (name.Length > 100) name = name.Substring(0, 100);
            string baseName = name;
            int k = 2;
            while (snapName.ContainsValue(name))
            {
                string suffix = " (" + k++ + ")";
                name = (baseName.Length + suffix.Length > 100 ? baseName.Substring(0, 100 - suffix.Length) : baseName) + suffix;
            }
            snapName[n] = name;
            return name;
        }

        /// <summary>
        /// シミュレーション上の現在の状態 (sim) から target の状態にするコマンドの一覧を返し、sim を更新する。
        /// コマンドは New-RestoreCheckpoint 等に渡すスクリプトブロックの中に並べる。
        /// full = true のときは、差分に関係なくメモリ・CPU 数・全ディスクを設定する (実際の VM の状態がシミュレーションと
        /// 異なっていても、その行だけで目的の状態になるように。途中で失敗した行の設定が残っている場合への備え)。
        /// </summary>
        private List<string> TransitionCommands(SimState target, bool full)
        {
            var cmds = new List<string>();
            if (full || target.MemStartup != sim.MemStartup || target.Dynamic != sim.Dynamic || target.MemMin != sim.MemMin || target.MemMax != sim.MemMax)
            {
                if (target.Dynamic)
                {
                    long min = Math.Min(target.MemMin, target.MemStartup), max = Math.Max(target.MemMax, target.MemStartup);
                    cmds.Add("Set-VMMemory -VM $vm -DynamicMemoryEnabled $true -MinimumBytes " + Mb(min) + " -StartupBytes " + Mb(target.MemStartup) + " -MaximumBytes " + Mb(max));
                }
                else cmds.Add("Set-VMMemory -VM $vm -DynamicMemoryEnabled $false -StartupBytes " + Mb(target.MemStartup));
            }
            if (full || target.Cpu != sim.Cpu) cmds.Add("Set-VMProcessor -VM $vm -Count " + I(Math.Max(1, target.Cpu)));
            foreach (var kv in target.Disks)
            {
                string cur;
                if (full || !sim.Disks.TryGetValue(kv.Key, out cur) || cur != kv.Value)
                {
                    string[] p = kv.Key.Split('_');
                    cmds.Add("Switch-RestoreDisk " + p[0] + " " + p[1] + " " + p[2] + " " + Q(kv.Value));
                }
            }
            foreach (var kv in sim.Disks)
            {
                if (target.Disks.ContainsKey(kv.Key)) continue;
                string[] p = kv.Key.Split('_');
                cmds.Add("Remove-RestoreDisk " + p[0] + " " + p[1] + " " + p[2]);
            }
            sim = target.Clone();
            return cmds;
        }

        /// <summary>コマンドの一覧を 1 行のスクリプトブロック "{ a; b }" にする。</summary>
        private static string Block(List<string> cmds)
        {
            return cmds.Count == 0 ? "{ }" : "{ " + string.Join("; ", cmds.ToArray()) + " }";
        }

        /// <summary>番号付きのチェックポイントの表記 ("チェックポイント 3 (名前)")。</summary>
        private string SnapRef(SnapshotNode n)
        {
            return Lang.T("チェックポイント ", "checkpoint ") + snapIndex[n] + " (" + snapName[n] + ")";
        }

        /// <summary>PowerShell の単一引用符文字列 (表示言語で選んだメッセージ)。</summary>
        private static string M(string ja, string en) { return Q(Lang.T(ja, en)); }

        /// <summary>
        /// チェックポイント n を作成する行を出力し、子を作成日時順に深さ優先でたどる。
        /// back = true は、直前に作成したチェックポイントが n の親ではない (分岐) ため、作成の行が先に親へ戻ることを表す。
        /// </summary>
        private void VisitSnapshot(SnapshotNode n, int total, bool back)
        {
            snapCounter++;
            int idx = snapCounter;
            snapIndex[n] = idx;
            string name = MakeSnapshotName(n);
            // 作成時に VM がいるべき位置 (親): 通常は元の親。2 つ目以降の根は、Hyper-V では根を新たに作れないため、
            // 直前の位置 (最後に作成したチェックポイント) の子になる。
            int parentIdx = n.Parent != null ? snapIndex[n.Parent] : (position != null ? snapIndex[position] : 0);
            expectedParent[idx] = parentIdx;
            Blank();
            Comment("--- チェックポイント " + idx + "/" + total + ": " + name + "  (元の ID: " + n.Id.ToString("D").ToUpperInvariant() + ", 親: " + (n.Parent != null ? "チェックポイント " + snapIndex[n.Parent] : "なし") + ")",
                    "--- Checkpoint " + idx + "/" + total + ": " + name + "  (original ID: " + n.Id.ToString("D").ToUpperInvariant() + ", parent: " + (n.Parent != null ? "checkpoint " + snapIndex[n.Parent] : "none") + ")");
            if (n.Parent == null && parentIdx > 0)
                Comment("※ 元は親の無いチェックポイント (根) ですが、Hyper-V では根を新たに作れないため、" + SnapRef(position) + " の子として作成します。",
                        "* Originally a root checkpoint, but Hyper-V cannot create a new root, so it is created as a child of " + SnapRef(position) + ".");
            if (n.HasMemoryState) Comment("※ 元のチェックポイントはメモリ状態を含みますが、再作成したチェックポイントはディスク状態のみです。", "* The original checkpoint includes memory state, but the re-created one contains disk state only.");
            if (back)
                Comment("この行は、先に親のチェックポイント " + parentIdx + " へ戻ってから作成します (直前に作成したチェックポイントの子ではないため)。",
                        "This line first goes back to the parent checkpoint " + parentIdx + ", then creates it (it is not a child of the checkpoint created just before).");
            SimState target = StateOf(n.Config, n.Disks);
            Line("New-RestoreCheckpoint " + idx + " " + Q(name) + " " + parentIdx + " " + Block(TransitionCommands(target, true)));
            // 作成後: 現在 (Now) はこのチェックポイントの子 (自動作成の差分ディスク)
            var after = target.Clone();
            var keys = new List<string>(after.Disks.Keys);
            foreach (string k in keys) after.Disks[k] = "(auto)";
            snapState[n] = target.Clone();
            sim = after;
            position = n;
            foreach (SnapshotNode child in n.Children)
            {
                bool backToN = position != n;
                if (backToN) SimulateRestore(n);
                VisitSnapshot(child, total, backToN);
            }
        }

        /// <summary>
        /// チェックポイント n へ戻った後の状態をシミュレーションに反映する (コマンドは出力しない。実際に戻るのは、
        /// 次の New-RestoreCheckpoint / Set-RestoreCurrentState の行の中の Enter-RestorePosition)。
        /// </summary>
        private void SimulateRestore(SnapshotNode n)
        {
            var s = snapState[n].Clone();
            var keys = new List<string>(s.Disks.Keys);
            foreach (string k in keys) s.Disks[k] = "(auto)";
            sim = s;
            position = n;
        }

        /// <summary>
        /// (14) で使う PowerShell の関数定義 (各 1 行)。メッセージは表示言語で埋め込む。
        /// </summary>
        private IEnumerable<string> CheckpointFunctionLines()
        {
            // 既に同じファイルが接続されていれば何もしない (v1.03: (7) で接続した根のまま最初のチェックポイントを作る場合など)
            yield return "function Switch-RestoreDisk { param($Type, $Number, $Location, $File) $d = Get-VMHardDiskDrive -VM $vm -ControllerType $Type -ControllerNumber $Number -ControllerLocation $Location; $new = Join-Path $RestoreDir $File; $old = $null; if ($d) { $old = $d.Path; if ($old -eq $new) { return }; Set-VMHardDiskDrive -VMHardDiskDrive $d -Path $new -ErrorAction Stop } else { Add-VMHardDiskDrive -VM $vm -ControllerType $Type -ControllerNumber $Number -ControllerLocation $Location -Path $new -ErrorAction Stop }; Remove-RestoreTempDisk $old $new }";
            yield return "function Remove-RestoreDisk { param($Type, $Number, $Location) $d = Get-VMHardDiskDrive -VM $vm -ControllerType $Type -ControllerNumber $Number -ControllerLocation $Location; if ($d) { $old = $d.Path; Remove-VMHardDiskDrive -VMHardDiskDrive $d -ErrorAction Stop; Remove-RestoreTempDisk $old $null } }";
            yield return "function Remove-RestoreTempDisk { param($Old, $New) if ($Old -and ($Old -ne $New) -and (@('.avhdx', '.avhd') -contains [IO.Path]::GetExtension($Old)) -and ($RestoredFiles -notcontains [IO.Path]::GetFileName($Old)) -and -not (@(Get-RestoreSnapshotList | Get-VMHardDiskDrive | ForEach-Object { $_.Path }) -contains $Old)) { Remove-Item -LiteralPath $Old -ErrorAction SilentlyContinue } }";
            // v1.05: Get-VMSnapshot の一覧 (ID で重複を除いたもの)。一覧が整合する (次のチェックポイントがすべて一覧にある) まで最大 Seconds 秒
            // (既定 30 秒) 待つ: この (14) の中で作成済みとして記録したチェックポイント ($RestoreCheckpoints)、一覧の各チェックポイントの親
            // (ParentSnapshotId)、VM の現在の位置 (Get-VM の ParentSnapshotId)。実機 (Windows Server 2022) では、チェックポイントの作成の直後に、
            // 作成済みのチェックポイントを一覧から ID で 1 個に特定できないことがあった (一時的な一覧の乱れ。最後の確認では見つかった) ため、
            // (14) の一覧はすべてこの関数で取得する。VM のオブジェクトは毎回 Get-VM で取り直す。待った場合は参考として秒数を表示する
            // (Seconds 0 は 1 回だけ読み取り、何も表示しない)。
            yield return "function Get-RestoreSnapshotList { param([int]$Seconds = 30) for ($t = 0; ; $t++) { if ($t -gt 0) { Start-Sleep -Seconds 1 }; $g = Get-VM -Id $vm.Id; if (-not $g) { $g = $vm }; $seen = @{}; $r = @(); foreach ($x in @(Get-VMSnapshot -VM $g)) { $k = [string]$x.Id; if ($k -and -not $seen.ContainsKey($k)) { $seen[$k] = 1; $r += $x } }; $ok = $true; foreach ($c in @($RestoreCheckpoints.Values)) { if (-not $seen.ContainsKey([string]$c.Id)) { $ok = $false } }; $need = @($r | ForEach-Object { [string]$_.ParentSnapshotId }); if ($g.PSObject.Properties['ParentSnapshotId']) { $need += [string]$g.ParentSnapshotId }; foreach ($q in $need) { if ($q -match '[1-9a-f]' -and -not $seen.ContainsKey($q)) { $ok = $false } }; if ($ok -or $t -ge $Seconds) { if ($t -gt 0 -and $ok) { Write-Host (" +
                M("参考: Get-VMSnapshot の一覧に、VM のチェックポイントがすべて表示されるまで約 ", "Note: waited about ") + " + $t + " +
                M(" 秒待ちました。", " seconds until the Get-VMSnapshot list showed all checkpoints of the VM.") +
                ") } elseif ($t -gt 0) { Write-Host (" +
                M("参考: Get-VMSnapshot の一覧には、", "Note: the Get-VMSnapshot list still did not show all checkpoints of the VM after ") + " + $t + " +
                M(" 秒待っても、VM のチェックポイントの一部が表示されませんでした。", " seconds.") +
                ") }; return $r } } }";
            // v1.05: 作成済みとして記録したチェックポイント Index を一覧から探す (一覧がそろうまで最大 30 秒待つ。見つからなければ何も返さない)。
            yield return "function Find-RestoreSnapshot { param([int]$Index) $id = [string]$RestoreCheckpoints[$Index].Id; @(Get-RestoreSnapshotList) | Where-Object { [string]$_.Id -eq $id } }";
            // v1.05: WMI (root\virtualization\v2 の Msvm_VirtualSystemSettingData) のうち、この VM のチェックポイントの設定 (Snapshot:Realized。
            // InstanceID = Microsoft:<チェックポイントの ID>、ElementName = 名前、Parent = 親のチェックポイントの設定のパス)。取得できなければ何も返さない。
            yield return "function Get-RestoreSnapshotWmi { try { @(Get-WmiObject -Namespace root\\virtualization\\v2 -Class Msvm_VirtualSystemSettingData -ErrorAction Stop) | Where-Object { $_.VirtualSystemIdentifier -eq $vm.Id.ToString() -and $_.VirtualSystemType -eq 'Microsoft:Hyper-V:Snapshot:Realized' } } catch { } }";
            // v1.05: チェックポイント Index の親がチェックポイント ParentIndex であることを WMI で確かめる (Get-VMSnapshot の ParentSnapshotId に
            // 値が無い場合の確認)。一致を確認できたときだけ $true。
            yield return "function Test-RestoreSnapshotParentWmi { param([int]$Index, [int]$ParentIndex) if (-not $RestoreCheckpoints.ContainsKey($Index) -or -not $RestoreCheckpoints.ContainsKey($ParentIndex)) { return $false }; $id = ([string]$RestoreCheckpoints[$Index].Id).ToUpperInvariant(); $want = ([string]$RestoreCheckpoints[$ParentIndex].Id).ToUpperInvariant(); $w = @(Get-RestoreSnapshotWmi | Where-Object { ([string]$_.InstanceID).ToUpperInvariant().Contains($id) }); return ($w.Count -eq 1 -and ([string]$w[0].Parent).ToUpperInvariant().Contains($want)) }";
            // v1.04: Get-VM の表示 (ParentSnapshotId = VM の現在の位置) が、チェックポイント Index (0 は親なし) を示すまで最大 Seconds 秒待つ。
            // 実機では Restore-VMSnapshot の直後にこの表示が新しい位置を示さないことがあったため、位置の判断には使わず、戻った後の同期
            // (表示が追いつくのを待ってから次の操作を行う) と最後の確認にだけ使う。戻り値: 待った秒数 / -1 (ParentSnapshotId を取得できない) / -2 (時間切れ)。
            yield return "function Wait-RestorePosition { param([int]$Index, [int]$Seconds) $want = ''; if ($Index -gt 0) { $want = [string]$RestoreCheckpoints[$Index].Id }; for ($t = 0; $t -le $Seconds; $t++) { if ($t -gt 0) { Start-Sleep -Seconds 1 }; $g = Get-VM -Id $vm.Id; if (-not $g.PSObject.Properties['ParentSnapshotId']) { return -1 }; if ([string]$g.ParentSnapshotId -eq $want) { return $t } }; return -2 }";
            // v1.04: WMI (root\virtualization\v2 の Msvm_VirtualSystemSettingData のうち VM 本体の設定 (Realized) の Parent = 派生元のチェックポイント) で、
            // VM の現在の位置がチェックポイント Index であることを確かめる。一致を確認できたときだけ $true (取得できない・一致しないときは $false)。
            yield return "function Test-RestorePositionWmi { param([int]$Index) if ($Index -le 0 -or -not $RestoreCheckpoints.ContainsKey($Index)) { return $false }; $want = ([string]$RestoreCheckpoints[$Index].Id).ToUpperInvariant(); try { $w = @(Get-WmiObject -Namespace root\\virtualization\\v2 -Class Msvm_VirtualSystemSettingData -ErrorAction Stop | Where-Object { $_.VirtualSystemIdentifier -eq $vm.Id.ToString() -and $_.VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' }) } catch { return $false }; return ($w.Count -eq 1 -and ([string]$w[0].Parent).ToUpperInvariant().Contains($want)) }";
            // VM の位置を ParentIndex (作成・接続の前にいるべきチェックポイント) にする。VM が停止していない・親が未作成なら何も変更せずに中止する。
            // v1.04: 位置は Get-VM では判断せず、この (14) の中で記録した位置 ($RestorePosition.Index: 直前に作成した、または戻ったチェックポイント) が
            // ParentIndex でなければ (不明 (-1) を含む)、必ず先にそのチェックポイントへ戻る (戻る操作は何度行っても安全)。戻れなければ中止する。
            // 最初の根 (ParentIndex 0) は、VM にチェックポイントが 1 つも無いことを Get-VMSnapshot で確かめる (v1.05: Get-RestoreSnapshotList で)。
            yield return "function Enter-RestorePosition { param([int]$ParentIndex, [string]$What) $g = Get-VM -Id $vm.Id; if ($g.PSObject.Properties['State'] -and ([string]$g.State -ne 'Off')) { throw (" +
                M("", "Aborted ") + " + $What + " + M("を中止しました (何も変更していません): VM が停止していません (状態: ", " (nothing was changed): the VM is not turned off (state: ") + " + $g.State + " +
                M(")。(14) は VM を停止した状態で実行してください (Stop-VM -VM $vm)。", "). Run (14) while the VM is turned off (Stop-VM -VM $vm).") +
                ") }; if ($ParentIndex -le 0) { if (@(Get-RestoreSnapshotList).Count -gt 0) { throw (" +
                M("", "Aborted ") + " + $What + " + M("を中止しました (何も変更していません): VM に想定外のチェックポイントがあります (最初のチェックポイントを作成する時点では、チェックポイントは無いはずです)。", " (nothing was changed): the VM has an unexpected checkpoint (it should have no checkpoint when the first checkpoint is created).") +
                ") }; return }; if (-not $RestoreCheckpoints.ContainsKey($ParentIndex)) { throw (" +
                M("", "Aborted ") + " + $What + " + M("を中止しました (何も変更していません): チェックポイント ", " (nothing was changed): checkpoint ") + " + $ParentIndex + " +
                M(" がまだ作成されていません。前の行がエラーになっていないか確認してください。", " has not been created yet. Check whether a previous line failed.") +
                ") }; if ($RestorePosition.Index -eq $ParentIndex) { return }; try { Restore-RestoreCheckpoint $ParentIndex } catch { throw (" +
                M("", "Aborted ") + " + $What + " + M("を中止しました: チェックポイント ", ": could not go back to checkpoint ") + " + $ParentIndex + " + M(" へ戻れませんでした: ", ": ") +
                " + $_.Exception.Message) } }";
            // チェックポイントの作成。同じ名前のものが既にあれば作らない (再実行しても重複しない)。作成したものは番号で記録する。
            // v1.04: 準備・作成が失敗した場合は、位置を不明 (-1) にする (次の作成・接続の行は必ず親へ戻ってから行う)。
            // v1.05: Get-VMSnapshot の一覧は一時的に正しくないことがあるため、次のようにする。
            //   - この番号のチェックポイントを既に記録していれば、一覧に現れるまで待ってから「作成済み」として飛ばす (現れなければ何も変更せずに中止)。
            //   - 同じ名前のチェックポイントが一覧に無くても WMI で見つかる場合は、作成せずに一覧に現れるまで待ち、作成済みとして記録する (重複の防止)。
            //   - 作成したチェックポイントは、Checkpoint-VM -Passthru の結果 (Hyper-V のオブジェクト) ではなく、作成前の一覧に無かったもので名前が
            //     一致するものとして一覧から特定し (最大 30 秒待つ)、その ID と名前 (文字列) だけを記録する。名前が一致しないものは使わない
            //     (作成前の一覧に一時的に表示されなかった既存のチェックポイント (再実行時の、後の番号のもの等) を取り違えないため)。
            //   - 親は、一覧の ParentSnapshotId が想定のチェックポイントになるまで最大 30 秒待って確認する。別のチェックポイントを示す場合はエラー。
            //     値が無い場合は WMI で確認し、確認できなくても参考として表示して続ける (最後の Test-RestoreCheckpointTree で改めて確認する)。
            yield return "function New-RestoreCheckpoint { param([int]$Index, [string]$Name, [int]$ParentIndex, [scriptblock]$Prepare) $label = (" +
                M("チェックポイント ", "Checkpoint ") + " + $Index + ' (' + $Name + ')'); $exists = " +
                M(" は既に作成済みのため、作り直しません (同じ行を再実行しても重複しません)。", " already exists, so it is not created again (running the same line again does not create a duplicate).") +
                "; if ($RestoreCheckpoints.ContainsKey($Index)) { if (@(Find-RestoreSnapshot $Index).Count -gt 0) { Write-Warning ($label + $exists); return }; throw ($label + " +
                M(" は作成済みのはずですが、30 秒待っても Get-VMSnapshot の一覧に表示されません (何も変更していません)。Hyper-V マネージャーで確認してから、(14) を最初からもう一度実行してください。", " should already exist, but it is still not shown in the Get-VMSnapshot list after 30 seconds (nothing was changed). Check it in Hyper-V Manager, then run (14) again from the beginning.") +
                ") }; $known = @{}; foreach ($c in @($RestoreCheckpoints.Values)) { $known[[string]$c.Id] = 1 }; $dup = @(Get-RestoreSnapshotList | Where-Object { $_.Name -eq $Name -and -not $known.ContainsKey([string]$_.Id) }); if ($dup.Count -eq 0 -and @(Get-RestoreSnapshotWmi | Where-Object { $_.ElementName -eq $Name -and -not $known.ContainsKey((([string]$_.InstanceID) -replace '^Microsoft:', '')) }).Count -gt 0) { for ($t = 1; $t -le 30 -and $dup.Count -eq 0; $t++) { Start-Sleep -Seconds 1; $dup = @(Get-RestoreSnapshotList 0 | Where-Object { $_.Name -eq $Name -and -not $known.ContainsKey([string]$_.Id) }) }; if ($dup.Count -eq 0) { throw ($label + " +
                M(" と同じ名前のチェックポイントが WMI では見つかりますが、30 秒待っても Get-VMSnapshot の一覧に表示されないため、作成しませんでした (重複を防ぐため。何も変更していません)。しばらく待ってから、この行をもう一度実行してください。", ": a checkpoint with the same name is found with WMI but is still not shown in the Get-VMSnapshot list after 30 seconds, so it was not created (to avoid a duplicate; nothing was changed). Wait a while, then run this line again.") +
                ") } }; if ($dup.Count -gt 0) { $dup = @($dup | Sort-Object CreationTime); $RestoreCheckpoints[$Index] = [pscustomobject]@{ Id = [string]$dup[$dup.Count - 1].Id; Name = [string]$dup[$dup.Count - 1].Name }; Write-Warning ($label + $exists); return }; Enter-RestorePosition $ParentIndex (" + M("チェックポイント ", "creating checkpoint ") + " + $Index + ' (' + $Name + ')' + " + M(" の作成", "") +
                "); foreach ($x in @(Get-RestoreSnapshotList)) { $known[[string]$x.Id] = 1 }; try { & $Prepare | Out-Null; Checkpoint-VM -VM $vm -SnapshotName $Name -ErrorAction Stop | Out-Null } catch { $RestorePosition.Index = -1; throw }; $RestorePosition.Index = -1; $s = $null; for ($t = 0; $t -le 30; $t++) { if ($t -gt 0) { Start-Sleep -Seconds 1 }; $f = @(Get-RestoreSnapshotList 0 | Where-Object { -not $known.ContainsKey([string]$_.Id) -and $_.Name -eq $Name }); if ($f.Count -eq 1) { $s = $f[0]; break } }; if (-not $s) { throw ($label + " +
                M(" を作成しましたが、30 秒待っても Get-VMSnapshot の一覧で特定できませんでした。しばらく待ってから、(14) を最初からもう一度実行してください (作成済みのチェックポイントは作り直しません)。", " was created, but it could not be identified in the Get-VMSnapshot list within 30 seconds. Wait a while, then run (14) again from the beginning (checkpoints already created are not created again).") +
                ") }; $RestoreCheckpoints[$Index] = [pscustomobject]@{ Id = [string]$s.Id; Name = [string]$s.Name }; $RestorePosition.Index = $Index; $m = ''; if ($t -gt 0) { $m += " +
                M(" (参考: 作成したチェックポイントが Get-VMSnapshot の一覧に表示されるまで約 ", " (note: waited about ") + " + [Math]::Min($t, 30) + " +
                M(" 秒待ちました)", " seconds until the created checkpoint was shown in the Get-VMSnapshot list)") +
                " }; $want = ''; if ($ParentIndex -gt 0) { $want = [string]$RestoreCheckpoints[$ParentIndex].Id }; $ps = [string]$s.ParentSnapshotId; for ($u = 0; $ps -ne $want -and $u -lt 30; $u++) { Start-Sleep -Seconds 1; $f = @(Get-RestoreSnapshotList 0 | Where-Object { [string]$_.Id -eq [string]$RestoreCheckpoints[$Index].Id }); if ($f.Count -gt 0) { $ps = [string]$f[0].ParentSnapshotId } }; if ($ps -and $ps -ne $want) { throw ($label + " +
                M(" を作成しましたが、親のチェックポイントが想定と異なります。最後の Test-RestoreCheckpointTree の結果を確認してください。", " was created, but its parent checkpoint is not the expected one. Check the result of Test-RestoreCheckpointTree at the end.") +
                ") }; if ($ps -ne $want) { if (Test-RestoreSnapshotParentWmi $Index $ParentIndex) { $m += " +
                M(" (参考: Get-VMSnapshot では 30 秒待っても親が表示されなかったため、WMI で親を確認しました)", " (note: Get-VMSnapshot still showed no parent after 30 seconds, so the parent was confirmed with WMI)") +
                " } else { $m += " +
                M(" (参考: Get-VMSnapshot では 30 秒待っても親が表示されず、WMI でも親を確認できませんでした。最後の Test-RestoreCheckpointTree の結果を確認してください)", " (note: Get-VMSnapshot still showed no parent after 30 seconds, and the parent could not be confirmed with WMI either; check the result of Test-RestoreCheckpointTree at the end)") +
                " } } elseif ($u -gt 0) { $m += " +
                M(" (参考: Get-VMSnapshot の親の表示が正しくなるまで約 ", " (note: waited about ") + " + $u + " +
                M(" 秒待ちました)", " seconds until Get-VMSnapshot showed the correct parent)") +
                " }; Write-Host ($label + " + M(" を作成しました。", " was created.") + " + $m) }";
            // 作成済みのチェックポイントへ (番号で) 戻る。現在の状態として復元したディスクが接続されていれば、戻る操作で破棄されないよう
            // 先に VM から外す (ファイルは削除しない。必要なものは後の行の Switch-RestoreDisk で接続し直される)。
            // v1.04: 戻った後は位置を記録し、Get-VM の表示が新しい位置になるまで最大 30 秒待つ (かかった秒数・確認できなかったことを参考として表示する)。
            // Get-VM の表示が戻る前から戻り先の位置だった場合 ((14) の再実行などで、既にいる位置へ戻る場合) は、表示の更新を位置では
            // 判断できないため、ディスクの表示 (戻ると Hyper-V が新しい差分ディスクを作るため、戻る前と変わる) が新しくなるまで最大 30 秒待つ。
            // v1.05: 戻り先は Find-RestoreSnapshot で探す (Get-VMSnapshot の一覧に現れるまで最大 30 秒待つ。v1.04 は 1 回の読み取りで探していたため、
            // 実機で作成の直後に「見つかりません」となり、以後の木が作成されなかった)。
            yield return "function Restore-RestoreCheckpoint { param([int]$Index) if (-not $RestoreCheckpoints.ContainsKey($Index)) { throw (" +
                M("チェックポイント ", "Checkpoint ") + " + $Index + " + M(" はまだ作成されていないため、戻れません。前の行がエラーになっていないか確認してください。", " has not been created yet, so the VM cannot go back to it. Check whether a previous line failed.") +
                ") }; $s = @(Find-RestoreSnapshot $Index); if ($s.Count -ne 1) { throw (" +
                M("チェックポイント ", "Checkpoint ") + " + $Index + " + M(" が、30 秒待っても Get-VMSnapshot の一覧に表示されません。", " is still not shown in the Get-VMSnapshot list after 30 seconds.") +
                ") }; $RestorePosition.Index = -1; $p0 = $null; $g = Get-VM -Id $vm.Id; if ($g.PSObject.Properties['ParentSnapshotId']) { $p0 = [string]$g.ParentSnapshotId }; $busy = @(Get-VMHardDiskDrive -VM $vm | Where-Object { $RestoredFiles -contains [IO.Path]::GetFileName($_.Path) }); foreach ($d in $busy) { Remove-VMHardDiskDrive -VMHardDiskDrive $d -ErrorAction Stop }; if ($busy.Count -gt 0) { Write-Host (" +
                M("復元したディスク (", "Detached the restored disks (") + " + (($busy | ForEach-Object { [IO.Path]::GetFileName($_.Path) }) -join ', ') + " +
                M(") を、戻る操作で破棄されないよう、いったん VM から外しました (ファイルは削除していません。後の行で接続し直します)。", ") from the VM so that going back does not discard them (the files are not deleted; a later line attaches them again).") +
                ") }; $d0 = (@(Get-VMHardDiskDrive -VM $vm | ForEach-Object { [string]$_.Path }) -join '|'); Restore-VMSnapshot -VMSnapshot $s[0] -Confirm:$false -ErrorAction Stop; $RestorePosition.Index = $Index; $t = Wait-RestorePosition $Index 30; $m = ''; if ($t -eq 0 -and $p0 -eq [string]$s[0].Id -and @(Get-VMHardDiskDrive -VMSnapshot $s[0]).Count -gt 0) { $u = 0; while ($u -lt 30 -and ((@(Get-VMHardDiskDrive -VM $vm | ForEach-Object { [string]$_.Path }) -join '|') -eq $d0)) { Start-Sleep -Seconds 1; $u++ }; if ($u -ge 30) { $m = " +
                M(" (参考: Get-VM の表示が戻る前から同じ位置だったため、ディスクの表示が新しくなるまで待ちましたが、30 秒待っても変わりませんでした。戻る操作自体はエラーなく完了しています)", " (note: Get-VM showed the same position before going back, so the script waited for the disks shown to be updated, but they did not change within 30 seconds; the operation itself completed without errors)") +
                " } elseif ($u -gt 0) { $m = " +
                M(" (参考: Get-VM の表示が戻る前から同じ位置だったため、ディスクの表示が新しくなるまで約 ", " (note: Get-VM showed the same position before going back, so the script waited about ") + " + $u + " +
                M(" 秒待ちました)", " seconds until the disks shown were updated)") +
                " } } elseif ($t -gt 0) { $m = " +
                M(" (参考: Get-VM の表示が新しい位置になるまで約 ", " (note: Get-VM showed the new position after about ") + " + $t + " + M(" 秒かかりました)", " seconds)") +
                " } elseif ($t -eq -2) { if (Test-RestorePositionWmi $Index) { $m = " +
                M(" (参考: Get-VM の表示 (ParentSnapshotId) は 30 秒待っても新しい位置になりませんでしたが、WMI で新しい位置を確認しました)", " (note: Get-VM (ParentSnapshotId) still did not show the new position after 30 seconds, but WMI confirmed it)") +
                " } else { $m = " +
                M(" (参考: Get-VM の表示 (ParentSnapshotId) は 30 秒待っても新しい位置になりませんでした。戻る操作自体はエラーなく完了しています)", " (note: Get-VM (ParentSnapshotId) still did not show the new position after 30 seconds; the operation itself completed without errors)") +
                " } }; Write-Host (" + M("チェックポイント ", "Went back to checkpoint ") + " + $Index + ' (' + $s[0].Name + ')' + " + M(" へ戻しました。", ".") + " + $m) }";
            // 最後に「現在」の状態のディスクを接続する (派生元のチェックポイントの位置にいなければ、先にそこへ戻ってから)。
            // v1.04: 準備 (ディスクの接続など) が失敗した場合は、位置を不明 (-1) にする (再実行では必ず派生元へ戻ってから接続し直す)。
            yield return "function Set-RestoreCurrentState { param([int]$ParentIndex, [scriptblock]$Prepare) Enter-RestorePosition $ParentIndex " +
                M("現在の状態の再現", "restoring the current state") + "; try { & $Prepare | Out-Null } catch { $RestorePosition.Index = -1; throw }; Write-Host " + M("現在の状態のディスクを接続しました。", "The disks of the current state have been attached.") + " }";
            // 結果の確認: 個数、各チェックポイントの親・ディスク、現在の状態の派生元・ディスク (v1.03: 各ドライブのファイル名も確認)。
            // v1.04: 各チェックポイントの親はチェックポイント側の ParentSnapshotId で確認する (従来どおり)。現在の状態の派生元は、記録した位置が
            // 派生元 (または不明) なら Get-VM の表示が追いつくまで最大 30 秒待って確認し、確認できなければ WMI で確認する。
            // v1.05: 最初に、Get-VMSnapshot の一覧が想定どおり (記録したチェックポイントがすべて 1 個ずつあり、親も想定どおり) になるまで最大 30 秒待つ。
            // チェックポイントの親が一覧で値なしの場合は、WMI で確認できれば問題としない (参考として件数を表示する)。
            yield return "function Test-RestoreCheckpointTree { param([hashtable]$Parents, [int]$CurrentParent, [hashtable]$CurrentDisks) $ng = 0; $nw = 0; for ($t = 0; ; $t++) { if ($t -gt 0) { Start-Sleep -Seconds 1 }; $all = @(Get-RestoreSnapshotList 0); $ok = ($all.Count -eq $RestoreCheckpoints.Count); foreach ($i in @($RestoreCheckpoints.Keys)) { $f = @($all | Where-Object { [string]$_.Id -eq [string]$RestoreCheckpoints[$i].Id }); $want = ''; if ($Parents[$i] -gt 0 -and $RestoreCheckpoints.ContainsKey($Parents[$i])) { $want = [string]$RestoreCheckpoints[$Parents[$i]].Id }; if ($f.Count -ne 1 -or [string]$f[0].ParentSnapshotId -ne $want) { $ok = $false } }; if ($ok -or $t -ge 30) { break } }; if ($t -gt 0 -and $ok) { Write-Host (" +
                M("参考: Get-VMSnapshot の一覧が想定どおりになるまで約 ", "Note: waited about ") + " + $t + " + M(" 秒待ちました。", " seconds until the Get-VMSnapshot list was as expected.") +
                ") } elseif ($t -gt 0) { Write-Host " +
                M("参考: Get-VMSnapshot の一覧は 30 秒待っても想定どおりになりませんでした (以下は最後に取得した一覧で確認します)。", "Note: the Get-VMSnapshot list was still not as expected after 30 seconds (the checks below use the last list).") +
                " }; if ($all.Count -ne $Parents.Count) { Write-Warning (" +
                M("チェックポイントの数が ", "There are ") + " + $all.Count + " + M(" 個です (想定: ", " checkpoints (expected: ") + " + $Parents.Count + " + M(" 個)。", ").") +
                "); $ng++ }; foreach ($i in @($Parents.Keys | Sort-Object)) { if (-not $RestoreCheckpoints.ContainsKey($i)) { Write-Warning (" +
                M("チェックポイント ", "Checkpoint ") + " + $i + " + M(" が作成されていません。", " has not been created.") +
                "); $ng++; continue }; $f = @($all | Where-Object { [string]$_.Id -eq [string]$RestoreCheckpoints[$i].Id }); if ($f.Count -ne 1) { Write-Warning (" +
                M("チェックポイント ", "Checkpoint ") + " + $i + " + M(" がこの VM に見つかりません。", " was not found in this VM.") +
                "); $ng++; continue }; $want = ''; if ($Parents[$i] -gt 0 -and $RestoreCheckpoints.ContainsKey($Parents[$i])) { $want = [string]$RestoreCheckpoints[$Parents[$i]].Id }; $ps = [string]$f[0].ParentSnapshotId; if ($ps -ne $want -and -not $ps -and $want) { if (Test-RestoreSnapshotParentWmi $i $Parents[$i]) { $nw++ } else { Write-Warning (" +
                M("チェックポイント ", "Checkpoint ") + " + $i + ' (' + $f[0].Name + ')' + " + M(" の親を確認できません (Get-VMSnapshot に親が表示されず、WMI でも確認できませんでした)。", ": its parent cannot be confirmed (Get-VMSnapshot shows no parent, and it could not be confirmed with WMI either).") +
                "); $ng++ } } elseif ($ps -ne $want) { Write-Warning (" +
                M("チェックポイント ", "Checkpoint ") + " + $i + ' (' + $f[0].Name + ')' + " + M(" の親が想定と異なります。", " has an unexpected parent.") +
                "); $ng++ }; foreach ($p in @(Get-VMHardDiskDrive -VMSnapshot $f[0] | ForEach-Object { [IO.Path]::GetFileName($_.Path) })) { if ($RestoredFiles -notcontains $p) { Write-Warning (" +
                M("チェックポイント ", "Checkpoint ") + " + $i + ' (' + $f[0].Name + ')' + " + M(" が、復元したファイル以外のディスクを参照しています: ", " refers to a disk that is not a restored file: ") +
                " + $p); $ng++ } } }; if ($CurrentParent -gt 0 -and -not $RestoreCheckpoints.ContainsKey($CurrentParent)) { Write-Warning (" +
                M("現在の状態の派生元のチェックポイント ", "Checkpoint ") + " + $CurrentParent + " + M(" が作成されていません。", ", from which the current state derives, has not been created.") +
                "); $ng++ } else { $t = -2; if ($RestorePosition.Index -eq $CurrentParent -or $RestorePosition.Index -lt 0) { $t = Wait-RestorePosition $CurrentParent 30 }; if ($t -eq -2) { if (Test-RestorePositionWmi $CurrentParent) { Write-Host " +
                M("参考: 現在の状態の派生元は WMI で確認しました (Get-VM の表示 (ParentSnapshotId) は 30 秒待っても更新されませんでした)。", "Note: the checkpoint from which the current state derives was confirmed with WMI (Get-VM (ParentSnapshotId) was still not updated after 30 seconds).") +
                " } else { $g = Get-VM -Id $vm.Id; Write-Warning (" +
                M("現在の状態の派生元が、想定のチェックポイント ", "It cannot be confirmed that the current state derives from the expected checkpoint ") + " + $CurrentParent + " +
                M(" であることを確認できません (Get-VM の表示: ", " (Get-VM shows: ") + " + [string]$g.ParentSnapshotName + " +
                M(")。Hyper-V マネージャーで、「現在」がこのチェックポイントの下にあるか確認してください。", "). Check in Hyper-V Manager that \"Now\" is under this checkpoint.") +
                "); $ng++ } } }; foreach ($p in @(Get-VMHardDiskDrive -VM $vm | ForEach-Object { [IO.Path]::GetFileName($_.Path) })) { if ($RestoredFiles -notcontains $p) { Write-Warning (" +
                M("現在の状態が、復元したファイル以外のディスクを使用しています: ", "The current state uses a disk that is not a restored file: ") +
                " + $p); $ng++ } }; if ($CurrentDisks) { foreach ($k in @($CurrentDisks.Keys | Sort-Object)) { $q = $k.Split('_'); $d = @(Get-VMHardDiskDrive -VM $vm -ControllerType $q[0] -ControllerNumber $q[1] -ControllerLocation $q[2]); $f = ''; if ($d.Count -gt 0) { $f = [IO.Path]::GetFileName($d[0].Path) }; if ($f -ne $CurrentDisks[$k]) { Write-Warning (" +
                M("現在の状態の ", "The current-state disk at ") + " + $q[0] + ' ' + $q[1] + ':' + $q[2] + " + M(" のディスクが想定と異なります: ", " is not the expected one: ") + " + $f + " +
                M(" (想定: ", " (expected: ") + " + $CurrentDisks[$k] + ')'); $ng++ } } }; if ($nw -gt 0) { Write-Host (" +
                M("参考: ", "Note: the parent of ") + " + $nw + " + M(" 個のチェックポイントの親は、Get-VMSnapshot に表示されないため、WMI で確認しました。", " checkpoint(s) was not shown by Get-VMSnapshot, so it was confirmed with WMI.") +
                ") }; if ($ng -eq 0) { Write-Host (" +
                M("OK: チェックポイント ", "OK: the tree of ") + " + $Parents.Count + " + M(" 個の木構造、各チェックポイントのディスク、現在の状態は想定どおりです。", " checkpoints, the disks of each checkpoint and the current state are as expected.") +
                ") } else { Write-Warning (" + M("NG: 問題が ", "NG: ") + " + $ng + " + M(" 件あります。上の警告を確認してください。", " problem(s) found. Check the warnings above.") + ") } }";
        }

        private void BuildSnapshotTree()
        {
            VmBackup b = ctx.Backup;
            int total = b.UserSnapshotCount;
            Header("14", "チェックポイント (スナップショット) の木の再作成", "Re-create the checkpoint (snapshot) tree");
            Comment("New-VM で作成した VM 上でチェックポイントを作り直す方式 (擬似的な復元) で、元のチェックポイントの木構造と「現在」の状態を再現します。",
                    "Reproduces the original checkpoint tree and the current state by re-creating the checkpoints on the VM created by New-VM (pseudo restore).");
            Comment("各チェックポイントは New-RestoreCheckpoint の 1 行で作成します。この行は、元のチェックポイントが参照していたディスク (復元済みの差分ディスク) に差し替えてから Checkpoint-VM を実行します。",
                    "Each checkpoint is created by one New-RestoreCheckpoint line, which switches to the disks the original checkpoint referenced (restored differencing disks) and then runs Checkpoint-VM.");
            Comment("作成したチェックポイントは番号 (1, 2, ...) で管理し、名前では探しません (Hyper-V では同じ名前のチェックポイントを複数作れるため)。",
                    "Created checkpoints are managed by number (1, 2, ...), never looked up by name (Hyper-V allows several checkpoints with the same name).");
            Comment("各行は、この (14) の中で直前に作成した (または戻った) チェックポイントが必要な親でなければ、先にその親のチェックポイントへ戻ってから (Restore-VMSnapshot) 作成・接続します。そのため、チェックポイントは必ず元と同じ親の下に作られます (作成した直後に、チェックポイントの親も確認します)。",
                    "If the checkpoint created (or gone back to) last in this (14) is not the required parent, each line first goes back to the parent checkpoint (Restore-VMSnapshot) and then creates or attaches, so every checkpoint is always created under the same parent as the original (the parent of each checkpoint is also checked right after it is created).");
            Comment("VM の位置は、Get-VM の表示 (ParentSnapshotId) では判断しません (戻る操作の直後は、この表示が新しい位置になっていない場合があるため)。$RestorePosition に記録し、(14) を最初から実行し直したときは「不明」に戻るため、次の作成・接続の行は必ず親へ戻ってから実行します。",
                    "The position of the VM is not judged from Get-VM (ParentSnapshotId), because right after going back it may not show the new position yet. It is recorded in $RestorePosition, which becomes \"unknown\" when this (14) is run again from the beginning, so the next line that creates or attaches always goes back to the parent first.");
            Comment("戻る操作の後は、Get-VM の表示が新しい位置になるまで最大 30 秒待ちます (表示の更新に時間がかかった場合は、参考としてその秒数を表示します)。既にいる位置へ戻る場合 (再実行など) は、ディスクの表示が新しくなるまで最大 30 秒待ちます。",
                    "After going back, the script waits up to 30 seconds until Get-VM shows the new position (if that took some time, the number of seconds is shown for reference). When going back to the position the VM is already at (e.g. when running again), it waits up to 30 seconds until the disks shown are updated.");
            Comment("作成したチェックポイントは、作成前の Get-VMSnapshot の一覧に無かったもの (名前も一致するもの) として一覧から特定し、その ID を記録します。Get-VMSnapshot の一覧は、作成・戻る操作の直後に一時的に正しくない (作成済みのチェックポイントが表示されない・重複して表示されるなど) 場合があるため、作成済みのチェックポイントがすべて表示されるまで最大 30 秒待ちます (待った場合は、参考としてその秒数を表示します)。",
                    "Each created checkpoint is identified in the Get-VMSnapshot list as the one that was not there before creation (with the same name), and its ID is recorded. Right after creating or going back, the Get-VMSnapshot list may temporarily be incorrect (e.g. a checkpoint already created is missing or shown twice), so the script waits up to 30 seconds until all checkpoints already created are shown (if it waited, the number of seconds is shown for reference).");
            Comment("戻るときに、復元したディスクが現在の状態として接続されている場合は、破棄されないよう先に VM から外します (ファイルは削除しません。後の行で接続し直します)。",
                    "When going back, restored disks attached as the current state are detached first so that they are not discarded (the files are not deleted; a later line attaches them again).");
            Comment("同じ行をもう一度実行しても、チェックポイントを重複して作成しません (作成済みのものは警告を表示して飛ばします)。",
                    "Running the same line again does not create a duplicate checkpoint (existing ones are skipped with a warning).");
            Comment("途中でエラーになった場合は、原因を取り除いてから、この (14) を最初 (下の $RestoredFiles の行) からもう一度実行してください。作成済みのチェックポイントは作り直さずに、続きから作成します。",
                    "If a line fails, remove the cause and run this (14) again from the beginning (the $RestoredFiles line below). Checkpoints already created are kept, and the rest is created.");
            string nameForGetVm = ctx.VmName.Length > 100 ? ctx.VmName.Substring(0, 100) : ctx.VmName;
            Comment("PowerShell を閉じてしまった場合は、(2) と (3) を実行し直し、$RestoreDir = (Get-Location).ProviderPath と $vm = Get-VM -Name " + Q(nameForGetVm) + " を実行してから、(14) を最初からもう一度実行してください (同じ名前の VM が複数ある場合は、Get-VM で Id を確かめて $vm = Get-VM -Id <Id> としてください)。",
                    "If you closed PowerShell, run (2) and (3) again, then run $RestoreDir = (Get-Location).ProviderPath and $vm = Get-VM -Name " + Q(nameForGetVm) + ", and run (14) again from the beginning (if several VMs have the same name, check the Id with Get-VM and use $vm = Get-VM -Id <Id>).");
            Comment("チェックポイント名は「元の作成日時 (ローカル時刻) - 元の名前」です (作成日時そのものは Checkpoint-VM では指定できないため)。",
                    "Checkpoint names are \"original creation time (local time) - original name\" (the creation time itself cannot be specified with Checkpoint-VM).");
            Comment("途中で自動作成される一時的な差分ディスク (*.avhdx / *.avhd) は、差し替え時に不要になったものだけを削除します (復元したファイルは削除しません)。",
                    "Temporary differencing disks (*.avhdx / *.avhd) created automatically on the way are deleted only when they become unused after a switch (restored files are never deleted).");
            Comment("ディスクの接続の順序: 上の (7) では各ディスクの差分チェーンの根を接続しています。復元した差分ディスクへの差し替えは、最初のチェックポイントを作成した後に行い、現在の状態のディスクは最後の Set-RestoreCurrentState の行で接続します。",
                    "Order of disk attachment: step (7) above attached the root of each differencing chain. Restored differencing disks are switched in only after the first checkpoint has been created, and the disks of the current state are attached by the last Set-RestoreCurrentState line.");
            Comment("「ディスクを変更できません。ディスク結合が保留中です」のエラーになった場合は、この VM を削除 (Remove-VM) し、復元先ディレクトリのファイルもすべて削除してから、本ツールで復元し直してください (Hyper-V が復元したディスクを結合 (変更) している場合があるため)。",
                    "If the error \"The disk cannot be modified ... a disk merge is pending\" occurs, delete this VM (Remove-VM) and all files in the restore directory, then restore again with this tool (Hyper-V may be merging (modifying) the restored disks).");
            Comment("その場合の原因は、イベント ビューアーの「アプリケーションとサービス ログ > Microsoft > Windows > Hyper-V-VMMS > Admin」で確認できます。",
                    "The cause can then be checked in Event Viewer under \"Applications and Services Logs > Microsoft > Windows > Hyper-V-VMMS > Admin\".");
            Comment("元の木構造:", "Original tree:");
            var treeLines = new List<string>();
            foreach (SnapshotNode r in b.Roots) DescribeTree(r, "", treeLines);
            foreach (string l in treeLines) o.Add("#   " + l);
            if (b.Roots.Count > 1)
                Comment("※ 根が複数あるため、2 つ目以降の根は直前に作成したチェックポイントの子として作成されます (Hyper-V の制約)。", "* There are multiple roots, so the second and later roots are created as children of the previously created checkpoint (Hyper-V limitation).");
            Blank();
            var q = new List<string>();
            foreach (string f in ctx.RestoredFiles) q.Add(Q(f));
            Line("$RestoredFiles = @(" + string.Join(", ", q.ToArray()) + ")");
            Line("$RestoreCheckpoints = @{}; $RestorePosition = @{ Index = -1 }");
            foreach (string fn in CheckpointFunctionLines()) Line(fn);

            sim = StateOf(c, b.CurrentDisks);
            // (7) で接続したのは各ディスクの差分チェーンの根
            foreach (DriveDisk dd in b.CurrentDisks)
            {
                if (dd.Disk == null) continue;
                string ctl = dd.Drive.ControllerType.ToUpperInvariant() == "IDE" ? "IDE" : "SCSI";
                string key = ctl + "_" + dd.Drive.ControllerNumber + "_" + dd.Drive.ControllerLocation;
                if (sim.Disks.ContainsKey(key)) sim.Disks[key] = AttachFileInStep7(dd);
            }
            long st = c.MemoryStartupMb ?? 1024; if (st % 2 != 0) st++;
            sim.MemStartup = st;
            snapCounter = 0;
            position = null;
            foreach (SnapshotNode r in b.Roots) VisitSnapshot(r, total, false);

            Blank();
            Comment("--- 現在の状態 (バックアップ / エクスポート時点で VM が使用していたディスク) に戻します", "--- Return to the current state (the disks the VM used at backup / export time)");
            int curParent = 0;
            if (b.CurrentParent != null)
            {
                Comment("現在の状態は、" + SnapRef(b.CurrentParent) + " から派生しています。", "The current state derives from " + SnapRef(b.CurrentParent) + ".");
                if (position != b.CurrentParent)
                {
                    Comment("次の行が、先にチェックポイント " + snapIndex[b.CurrentParent] + " へ戻ってから、現在の状態のディスクを接続します。",
                            "The next line first goes back to checkpoint " + snapIndex[b.CurrentParent] + ", then attaches the disks of the current state.");
                    SimulateRestore(b.CurrentParent);
                }
                curParent = snapIndex[b.CurrentParent];
            }
            else if (total > 0)
            {
                Limit("現在の状態がどのチェックポイントからも派生していない (親が無い) ため、最後に作成したチェックポイントの子として再現されます。", "The current state does not derive from any checkpoint, so it is reproduced as a child of the last created checkpoint.");
                if (position != null)
                {
                    Comment("※ 現在の状態には派生元のチェックポイントがありませんが、Hyper-V の制約により、" + SnapRef(position) + " の子として再現します。",
                            "* The current state has no parent checkpoint, but because of a Hyper-V limitation it is reproduced as a child of " + SnapRef(position) + ".");
                    curParent = snapIndex[position];
                }
            }
            foreach (DriveDisk dd in b.CurrentDisks)
            {
                CurrentDiskFold f = dd.Disk != null ? b.FoldOf(dd) : null;
                if (f == null) continue;
                Comment("※ " + dd.Drive.LocationText + " の現在の状態のディスクは " + ctx.DstFileOf(dd.Disk) + " です (元の構成が参照していた " + f.Drive.Disk.OutputName + " は、どのチェックポイントからも参照されない中間のディスクと共に、このファイルに統合済み)。",
                        "* The current-state disk at " + dd.Drive.LocationText + " is " + ctx.DstFileOf(dd.Disk) + " (" + f.Drive.Disk.OutputName + ", referenced by the original configuration, has been folded into this file together with the intermediate disk(s) not referenced by any checkpoint).");
            }
            SimState cur = StateOf(c, b.CurrentDisks);
            cur.MemStartup = st;
            var curDisks = new List<string>();
            foreach (var kv in cur.Disks) curDisks.Add(Q(kv.Key) + " = " + Q(kv.Value));
            curDisks.Sort(StringComparer.Ordinal);
            Line("Set-RestoreCurrentState " + curParent + " " + Block(TransitionCommands(cur, true)));
            if (c.CheckpointUserType.HasValue && HyperVVersions.SupportsCheckpointType(ctx.Os) && HyperVVersions.CheckpointTypeName(c.CheckpointUserType.Value) == "Disabled")
                Line("Set-VM -VM $vm -CheckpointType Disabled");
            Blank();
            Comment("再作成したチェックポイントの木と現在の状態を確認します (想定どおりであれば OK と表示されます)。", "Check the re-created checkpoint tree and the current state (OK is shown if everything is as expected).");
            var parents = new List<string>();
            foreach (var kv in expectedParent) parents.Add(kv.Key + " = " + kv.Value);
            Line("Test-RestoreCheckpointTree @{ " + string.Join("; ", parents.ToArray()) + " } " + curParent + " @{ " + string.Join("; ", curDisks.ToArray()) + " }");
            Line("Get-VMSnapshot -VM $vm | Format-Table Name, ParentSnapshotName, CreationTime -AutoSize");
            Line("Get-VMHardDiskDrive -VM $vm | Format-Table ControllerType, ControllerNumber, ControllerLocation, Path -AutoSize");
        }

        private void DescribeTree(SnapshotNode n, string indent, List<string> lines)
        {
            string t = n.Config.CreationTimeUtc.HasValue ? n.Config.CreationTimeUtc.Value.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture) : "?";
            lines.Add(indent + "+- [" + t + "] " + n.Config.Name + (ctx.Backup.CurrentParent == n ? Lang.T("   <- 現在の状態はここから派生", "   <- current state derives from here") : ""));
            foreach (SnapshotNode ch in n.Children) DescribeTree(ch, indent + "|  ", lines);
        }

        // 最後
        private void BuildFinish()
        {
            Blank();
            Blank();
            Comment("以上で VM の再作成は完了です。設定を確認してから起動してください。", "The VM has been re-created. Check the settings before starting it.");
            Line("Get-VM -Id $vm.Id | Format-List Name, Generation, Version, State, ProcessorCount, MemoryStartup, DynamicMemoryEnabled, AutomaticStartAction, AutomaticStopAction");
            Line("Get-VMNetworkAdapter -VM $vm | Format-Table Name, IsLegacy, MacAddress, DynamicMacAddressEnabled, SwitchName -AutoSize");
            if (nicTestLine != null)
            {
                Comment("合成ネットワークアダプターの識別子と MAC アドレスを、起動する前にもう一度確認します (OK と表示されることを確認してください)。",
                        "Check the identifiers and MAC addresses of the synthetic network adapters once more before starting the VM (make sure OK is shown).");
                Line(nicTestLine);
            }
            Comment("起動するには: Start-VM -VM $vm", "To start: Start-VM -VM $vm");
        }
    }
}
