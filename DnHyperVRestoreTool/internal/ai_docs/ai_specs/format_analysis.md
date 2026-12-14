# 形式解析メモ (DnHyperVRestoreTool v1.00 開発時の調査結果。v1.06 で 4 章に wbadmin の Components.xml と自動回復の改名を追記、v1.07 で 1.3・5 章に合成 NIC の識別子を追記)

本ファイルは、サンプルデータ (Windows Server 2012 R2 世代のホストと Windows Server 2022 のホストで作成した Export-VM 出力と wbadmin 出力) を
検証用の Linux 環境上で解析して判明した事項をまとめたものです。実装 (src/) はこの内容に基づきます。

## 1. Hyper-V 構成ファイル

### 1.1 旧形式 XML (構成バージョン 5.0 以前, WS2012/2012R2)
- UTF-16LE の XML。ルート `<configuration>`。各要素は `type` 属性 (string / bool / integer / bytes(base64)) を持つ。
- 仮想マシン本体: `Virtual Machines/<VMGUID>.xml`、スナップショット: `Snapshots/<SNAPGUID>.xml`
  (保存状態は `<GUID>/<GUID>.bin` / `.vsv`)。

- **構成バージョン 5.0 の XML では、IDE コントローラ・フロッピー・COM・BIOS 等のエミュレートデバイスは `manifest` に記載されない**
  (デバイスのノード `_83f8638b-..._` 等だけが存在する)。manifest に無くてもノードがあればデバイスとして扱うこと。
  (v1.00 開発中に、manifest だけを見て IDE ディスクを見落とす不具合があり修正した。)

### 1.2 VMCX (構成バージョン 6.2 以降, WS2016+)
- バイナリのキー・バリュー・ストア (HyperVStorage, 形式 0x0400)。
- ヘッダ 2 つ (0x0000 / 0x1000)、シーケンス番号の大きい方を採用。
  ヘッダ (packed): sig u32=0x01282014 @0, checksum u32 @4, seq u16 @8, version u32 @10 (=0x400),
  unknown u64 @14, alignment u32 @22, replay_log_offset u64 @26, replay_log_size u64 @34, header_size u32 @42。
- リプレイログ: sig u32=0x01110003, num_entries u32 @8 (サンプルは全て 0)。
- オブジェクトテーブル @0x2000: sig u32=0x01110001, count u32, エントリ 18 byte
  (type u8, checksum u32, offset u64, size u32, allocated u8)。type 2=キーテーブル, 3=ファイルオブジェクト。
- キーテーブル: ヘッダ 10 byte (sig u16=2, index u16, seq u16, checksum u32)。
  同一 index が複数ある場合は seq 最大を採用。
- キーエントリ (ヘッダ 21 byte): type u16 (下位 8bit=型, 上位 8bit=フラグ), size u32, parent_table_idx u16,
  parent_offset u32 (親テーブル先頭からのオフセット), checksum u32, insertion_sequence u32, data_offset u8。
  続いてキー名 (UTF-8, NUL 終端, data_offset バイト) と値。
  型: 1=Free, 3=Int64, 4=UInt64, 5=Double, 6=String(u32 長 + UTF-16LE), 7=Array(u32 長 + bytes), 8=Bool(u32), 9=Node。
  フラグ 0x01: 値はファイルオブジェクト参照 (u32 size, u64 offset; ファイル先頭からの絶対位置)。
- キーツリー構造は旧 XML とほぼ同じ (`configuration/...`)。

### 1.3 主要キー (XML/VMCX 共通)
- `properties/name`, `global_id`, `parent_instance_id` (現在 or スナップショットの親スナップショット。ルートは無し/全0),
  `last_applied_instance_id`, `creation_time` (8byte FILETIME), `type_id` ("Virtual Machines"/"Snapshots"),
  `subtype` (0=Gen1, 1=Gen2), `version` (例 1280=5.0, 2560=10.0; major<<8|minor), `notes`。
- `settings/memory/bank`: dynamic_memory_enabled, size(MB), reservation(最小MB), limit(最大MB), priority, target_memory_buffer。
- `settings/processors`: count, limit(100000=100%), reservation, weight, features/limit (互換性), limit_cpuid。
- `global_settings/power/host_startup/action` (サンプル: 2 = 常に起動), `host_shutdown/action` (1 = 保存)。
- `global_settings/snapshots/enable_automatic` (自動チェックポイント), `user_type` (チェックポイント種類, 3=Production)。
- スナップショット構成の `global_settings/snapshots/type`: 2 = 通常, **32768 = バックアップ時の一時 (回復) チェックポイント**
  (名前例 "<VM名> - バックアップ - (2026/12/12 - 5:17:20)")。
- **チェックポイントの作成日時**: Export-VM の出力ではスナップショット構成の `properties/creation_time` に記録されるが、
  **稼働中の構成 (wbadmin バックアップ内の構成) には `creation_time` が無い**。Hyper-V は構成ファイル自体の作成日時
  (NTFS の $STANDARD_INFORMATION の作成日時) をチェックポイントの作成日時として扱っており、エクスポート時に書かれる値と秒単位で一致した。
  → 構成に無い場合は NTFS 上の構成ファイルの作成日時を用いる (Linux のローカルファイルでは作成日時が信頼できないので使わない)。
- `manifest/vdevNNN/{device,instance,name}`: デバイス種別と順序。セクションは `_<instance>_`。
- デバイス種別 GUID:
  - 83f8638b-8dca-4152-9eda-2ca8b33039b4 IDE (controller0/1, drive0/1: type VHD|ISO|NONE|..., pathname)
  - d422512d-2bf2-4752-809d-7b82b5fcb1b4 SCSI コントローラ (各インスタンス内は controller0/driveNN)。
    **コントローラ番号 = manifest 上の出現順**。ChannelInstanceGuid は UEFI 起動項目の照合に使う。
  - 2fc216b0-d2e2-4967-9b6d-b8a5c9ca2778 合成 NIC (FriendlyName, MacAddress "02-xx-xx-xx-xx-xx" (ハイフン区切り), MacAddressIsStatic,
    Connection/AltSwitchName=スイッチ名, Connection/Feature_<GUID>/Setting_<GUID>/Data, ChannelInstanceGuid)
    (v1.07) ChannelInstanceGuid ("{小文字の GUID}") は、WMI の Msvm_SyntheticEthernetPortSettingData.VirtualSystemIdentifiers[0] と同じ値で、
    ゲストから見た VMBus のデバイスのインスタンス ID (`VMBUS\{f8615163-df3e-46c5-913f-f2d2f965ed0e}\{識別子}`)。Windows のゲストは
    これでアダプターを区別する。旧形式 XML (`<_<instance>_><ChannelInstanceGuid type="string">`) と VMCX の両方にあり、サンプルの
    全 24 パターン (4 VM × Export 3 + wbadmin 3) で、同じ VM のアダプターの識別子は状態・バックアップの形式によらず同じだった。
  - 718032da-6efb-4ef4-8152-9a2fbda945bf レガシー NIC (ethernet_cardN: friendly_name, mac_address(6byte), mac_address_is_static,
    Connection/...)
  - 8e3a359f COM (port0/port1/connection), 8f0d2762 フロッピー (controller0/drive0 type VFD)
  - ac6b8dc1-3257-4a70-b1b2-a9c9215659ad BIOS/ファームウェア (bios_guid, bios_serial_number, base_board/serial_number,
    chassis/serial_number, chassis/asset_tag, boot/device0..3 (Gen1 起動順), num_lock, secure_boot_enabled,
    secure_boot_template_id, nvram/ (WS2012R2 Gen2 の UEFI 変数))
  - 統合サービス: 84eaae65 Heartbeat, 2a34b1c2 KVP, 9f8233ac Shutdown, 2497f4de TimeSync, 5ced1297 VSS,
    6c09bb55 Guest Service Interface (Enabled キー; 無い場合は既定値)
  - 917bd8cb Guest Runtime State (StateFilePath = .vmgs)
- NIC 機能 Data:
  - VLAN 952C5004-4465-451C-8CB8-FA9AB382B773: u32 mode@0 (1=Access,2=Trunk,3=Private), u16 access@4, u16 native@6,
    u32 pvlanMode@8 (1=Isolated,2=Community,3=Promiscuous), u16 primary@12, u16 secondary@14,
    u32 trunkCount@24, u32 trunkOffset@28, u32 secondaryCount@32, u32 secondaryOffset@36, u16 配列 (通常 @40)。
  - セキュリティ 776E0BA7-94A1-41C8-8F28-951F524251B5: u32@0 = 1 で MAC スプーフィング許可。

## 2. Gen2 の UEFI 起動順序
- WS2012R2: `_ac6b8dc1..._/nvram/_8BE4DF61-93CA-11D2-AA0D-00E098032B8CBootOrder/data` と `...Boot####/data`。
- WS2016+: `.vmgs` (固定 VHD + GPT, 区画 "Guest Runtime State Partition") 内。区画先頭 "GUESTRTS" v1 ヘッダ
  (+0x18 以降: 不明 u32 x2, その後エントリ 2 個 {u64 オフセット(512byte 単位, 区画先頭から), u64 割当, u64 有効バイト数, u64 0})。
  データは UTF-16LE JSON: `Devices/<ac6b8dc1...>/States/Nvram/Vendors/<8be4df61-...>/Variables/{BootOrder,Boot####}/Data` (10 進バイト配列)。
- Boot#### = EFI_LOAD_OPTION。デバイスパス VenHw(9b17e5a2-0891-42dd-b653-80b5c22809ba) のデータ 32byte = クラス GUID + インスタンス GUID。
  クラス f8615163-df3e-46c5-913f-f2d2f965ed0e = NIC, ba6163d9-04a1-4d29-b605-72e2ffb1dc7f = SCSI (続く Scsi(T,L) の L が location)。
  インスタンス GUID = 各デバイスの ChannelInstanceGuid。HD()/File() はゲスト OS の起動項目 (再現不可)。

## 3. VHDX
- 親ロケータ (type b04aefb7-d19e-4a81-b789-25b8e9445913): parent_linkage, parent_linkage2, relative_path (".\<file>"),
  volume_path ("\\?\Volume{GUID}\..."), absolute_win32_path。
- **差分ディスクの DataWriteGuid は親と同じ値のままのことが多い** (C.vhdx と C_xxxx.avhdx が同一)。
  よって親の特定はパス (relative_path のファイル名) で行い、parent_linkage == 親の DataWriteGuid を整合性検査に使う。
- Page83Data (仮想ディスク ID) はチェーン全体で同一 (Hyper-V 作成時)。
- WSB 内の現在ディスク (バックアップ時に作成された avhdx) は **ログ未適用 (LogGuid 非 0)** の場合がある → ログ再生が必須。
- 基本 VHDX: ブロック 32MB、差分: ブロック 2MB、状態 0(NOT_PRESENT)/2(ZERO)/3(UNMAPPED)/6(FULLY)/7(PARTIALLY)。
- **wbadmin 内の差分ディスク (バックアップ時の現在ディスク) で、ログ再生後の BAT に UNMAPPED(3) が多数現れる例があった**
  (ゲストの TRIM による)。差分 VHDX の UNMAPPED / UNDEFINED は「0 または以前の内容」のどちらも仕様上許される。
  本ツールは Microsoft の実装 (openvmm: Zero/Unmapped/Undefined はゼロ) と同じくゼロとして読む。
  親の内容を返す解釈と比べると、トリム済み (ゲストが使っていない) 領域だけが異なる (検証で確認済み)。

## 4. wbadmin (Windows Server バックアップ)
- `WindowsImageBackup/<PC名>/Backup YYYY-MM-DD HHMMSS/` に `BackupSpecs.xml`, `<ID>_Components.xml`,
  `<ID>_Writer<WriterId>.xml`, `<ボリュームGUID>.vhdx`。`Catalog/`, `MediaId`, `Logs/`, `SPPMetadataCache/` は上位。
- XML は UTF-16LE (**BOM 無しのことがある**。先頭バイトの 0x00 の位置で UTF-16LE/BE を判定してから解析すること)。BackupSpecs の ComponentSpec WriterId={66841cd4-6ded-4f4b-8f17-fd23f8ddc3de} (Hyper-V VSS Writer) が VM。
  ComponentName = VM GUID, Caption = "Offline\<VM名>" / "Online\<VM名>"。
- `_Components.xml` の BACKUP_METADATA に vm_id, store_root, version 等。
- `_Writer66841cd4-...xml` の FILE_GROUP (componentName=VM GUID) の FILE_LIST に構成・ディスク等の元パス (例 `D:\<フォルダ>\VHD\`)。
  ※ Writer XML はホスト上の全 VM を列挙するので、BackupSpecs の対象のみ扱う。
- `_Writerbe000cbe-...xml` (ASR Writer) の FILE_GROUP componentName="Volume{GUID}" caption に "(D:)" のようにドライブ文字。
- 外側 VHDX 名 = 元ボリュームの GUID。中身は GPT (MSR + 基本データ) の NTFS、対象ファイルのみ実体あり。
  例: 仮想サイズ 7.25TiB、割当 約 3.5GB (対象 VM のファイルのみ実体あり)。
- 内部には元のパス構成 (例 `\<フォルダ>\VM\Virtual Machines`, `\<フォルダ>\VM\Snapshots`, `\<フォルダ>\VHD`) がそのまま入る。
- 内部の VM 構成の現在ディスク = バックアップ時一時チェックポイント作成時の avhdx。その親は一時チェックポイントのディスク。
- Windows Server 2012 R2 世代のホストの wbadmin バックアップでも、バックアップ時の一時チェックポイント (種別 32768) が存在した。
- (v1.06 で追加) `_Components.xml` は BOM 無しの UTF-16LE で、末尾に NUL 文字があることがある。構造は
  `BACKUP_COMPONENTS (xmlns="x-schema:#VssComponentMetadata") / WRITER_COMPONENTS (writerId) / COMPONENT (componentName = VM GUID) /
  BACKUP_METADATA (metadata 属性)`。metadata 属性の値は、実体参照でエスケープされた Hyper-V の構成ファイル形式の XML
  (`<?xml version="1.0" encoding="UTF-16" standalone="yes"?><configuration>…`。CRLF) で、項目は `backup_type` (integer。5)、
  `consistent_image_in_snapshot` (integer)、`hot_backup` (bool)、`properties/global_id`・`properties/type_id` ("Snapshots")、
  `renamed_files/count` (integer) と `renamed_files/file<N>/original_file_name`・`renamed_file_name` (string。元ホストの絶対パス)、
  `store_root`、`type` ("Virtual Machines")、`version` (1280)、`vm_id`。
- (v1.06 で追加) 稼働中の VM のバックアップ (Caption = "Online\<VM名>") で `consistent_image_in_snapshot` = 0 のものは、Hyper-V の VSS ライターが
  シャドウコピーの中で VM の自動回復 (AutoRecovery) を行い、現在の状態の差分ディスクを `<親のディスク名 (拡張子無し)>-AutoRecovery.avhdx` という
  名前で保存している (実際のバックアップで確認: WS2012 R2 のホスト。改名は葉の 1 個。中身は通常の差分 VHDX で、親ロケータ・parent_linkage は
  改名前と同じく親を指す)。VM 構成と一時チェックポイントの構成は元の名前 (`<VM名>_<GUID>.avhdx`) を参照する。対応は `renamed_files` にだけ
  記録される (BackupSpecs.xml・ライターの XML には無い)。`Online` でも `consistent_image_in_snapshot` = 1 で改名の無いもの、`Offline` (停止中。
  hot_backup = False、consistent_image_in_snapshot = 1、改名 0) もある。開発に使ったサンプルの wbadmin のバックアップは、すべて `Offline` だった。
- (v1.06 で追加) wbadmin のバックアップのディレクトリ名 `Backup YYYY-MM-DD HHMMSS` の日時は UTC (バックアップの開始時刻)。ディレクトリ内の
  BackupSpecs.xml・`_Components.xml` の更新日時は、それより後 (バックアップの終了時) になる (サンプル 12 個で 35〜161 秒後)。
  v1.06 の選定は、更新日時がディレクトリ名の日時より 10 分を超えて前なら、ディレクトリ名が変えられた可能性として扱う。

## 5. 公開資料の調査結果 (実装方針に反映)
- VHDX 親ロケータ: 探索順は relative_path → volume_path → absolute_win32_path (MS-VHDX)。parent_linkage 必須、
  パス系は少なくとも 1 つ必須。親を開く際、親ヘッダの DataWriteGuid が parent_linkage / parent_linkage2 のどちらかと一致すること。
  Windows 実装は parent_linkage2 を全 0 GUID で書くことがある (親の特定には使わない)。relative_path は子ファイルの位置からの相対 (".\parent.vhdx")。
  → 復元コピーでは relative_path を ".\<親ファイル名>" に、volume_path は削除 (元ホストの元ファイルへ誤って繋がる危険があるため)、
     absolute_win32_path は最終配置先が確定している場合 (Windows 上で --target_os 省略) のみその絶対パス、それ以外は削除。
- BAT 状態: NOT_PRESENT は差分なら親参照・非差分は 0。UNDEFINED/UNMAPPED/ZERO は全形式で 0 (親を参照しない)。
  PARTIALLY_PRESENT は差分のみ (ビット 1=このファイル, 0=親)。FULLY_PRESENT はビットマップを見ない。
- ログ: LogGuid が 0 なら再生しない。有効なエントリ連鎖のうち head の Tail が連鎖内にあり head のシーケンス番号最大のものを
  tail→head の順に再生。ファイル長 < FlushedFileOffset なら切り詰め破損。最後に LastFileOffset まで拡張。
- チェックポイント名・VM 名: 最大 100 文字。
- 統合サービス: Get-VMIntegrationService の Id = "Microsoft:<VMId>\<GUID>" (言語非依存)。名前はローカライズされる。
  Enable-/Disable-VMIntegrationService はパイプライン入力可 (2012/2012R2 含む)。
- 構成ファイルの host_startup/action: 0=Nothing, 1=StartIfRunning(既定), 2=Start。host_shutdown/action: 0=TurnOff, 1=Save(既定), 2=ShutDown。
- チェックポイント種類 (user_type, WMI UserSnapshotType と同値と推定): 2=Disabled, 3=Production(既定), 4=ProductionOnly, 5=Standard。
- New-VM: 2012 は -Generation/-Version 無し、2012R2 は -Generation のみ、2016 以降は両方。
- Set-VMNetworkAdapterVlan (-Access/-Trunk/-Promiscuous/-Isolated/-Community/-Untagged) と -MacAddressSpoofing は 2012 から存在。
- 回復チェックポイント (バックアップ用) は VirtualSystemType "Microsoft:Hyper-V:Snapshot:Recovery"、作成時の種別値 32768。
- (v1.07) 合成ネットワークアダプターの識別子 (調査の要点。出典の詳細は ai_logs/20261214_080533_1.07/01_worklog.md):
  - Windows のゲストのデバイス インスタンス パスは `VMBUS\{F8615163-DF3E-46C5-913F-F2D2F965ED0E}\{VirtualSystemIdentifiers の GUID}`。
    ドライバーのキー (Class\{4d36e972-…}\NNNN) の NetCfgInstanceId に TCP/IP の設定 (Tcpip\Parameters\Interfaces\{NetCfgInstanceId}) と
    接続名が結び付く。識別子が変わると新しいデバイスとして登録され、元のデバイスは存在しないデバイス (phantom) として設定とともに残る。
  - WMI v2: `Msvm_SyntheticEthernetPortSettingData.VirtualSystemIdentifiers` (string[]) はドキュメント上 読み取り専用 (作成後に変更できない)。
    v1 (root\virtualization) では ModifyVirtualSystemResources で変更可能と書かれていたが、v1 は 2012 R2 で廃止。v2 で識別子を指定するには、
    `AddResourceSettings(AffectedConfiguration = VM の Realized の VSSD, ResourceSettings = @(埋め込みインスタンス))` の埋め込みインスタンスに含める
    (既定の設定は `InstanceID LIKE '%Default'`。CloudStack は 1 個であることを確認している)。戻り値 0 = 完了、4096 = ジョブ
    (`Job` の参照。CIM_ConcreteJob の JobState: 2 New / 3 Starting / 4 Running / 7 Completed / 8〜10 異常終了)。
  - Get-VMNetworkAdapter の Id は "Microsoft:<VM の ID>\<GUID>" で、WMI の InstanceID と同じ形 (末尾の GUID は構成のデバイスのインスタンスで、
    識別子と同じとは限らない。本ツールは両者の関係を仮定せず、WMI の InstanceID → 作成前に無かった Id → MAC アドレスの順で対応付ける)。
  - 識別子は VM の中で一意であればよく、VM 間で同じ値でもよい (Citrix Provisioning の手順は、全 VM のアダプターに同じ固定値を指定する)。
  - レガシー NIC (ethernet_cardN) は VMBus を使わず、ゲストからは PCI デバイス (位置で区別)。識別子は無い。
