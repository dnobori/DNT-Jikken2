# v1.07 作業履歴 (2026/12/14 JST)

DNNT 261212_ANJ2V2 / 全体統括: Claude Opus 5.5 (claude-opus-5-5, Anthropic) / 思考レベル: max / サブエージェント: なし

## 0. 依頼の要約

- 依頼 (08:05): v1.07 を作成する。利用者の報告 (テキスト 1 個) の不具合「復元した VM の Windows のゲストで、ネットワークアダプターが
  新しいアダプターとして認識され、設定が引き継がれない」について、添付の調査結果 (別の AI による。zip 1 個) では、PowerShell で NIC を
  作成する場合に VirtualSystemIdentifiers に元の値を指定する必要があるとされている。これが正しいか・これだけで足りるかを裏付けた上で、
  RestoreCommand の生成機能を改良する。復元先 OS の構成バージョンに注意し、インターネットを広く (英語その他の言語、公式以外の情報源も)
  調査して、確実に動作する方法にする。
- 作業場所: 開発・試験はすべてサンドボックス (Linux ホスト) 上。サンプルは読み取り専用。

## 1. 時系列

| 時刻 (JST) | 作業 |
|---|---|
| 08:05 | 依頼の受領。添付ファイル 2 個 (報告のテキスト、調査結果の zip) を取得し、空のディレクトリに置いて、読み取りだけで内容を確認 (zip の中は文書と参考資料のみ。実行しない)。サンドボックスで入れ子の仮想化 (Hyper-V の実行) ができないことを確認 |
| 08:09 | 報告と調査結果を読む: 報告は、v1.06 で復元した VM (Windows のゲスト) で、ネットワークアダプターが新しいアダプターとして認識され、元の IP アドレス等が使われなかったというもの。調査結果は、原因を合成 NIC の識別子 (VirtualSystemIdentifiers) の変化とし、WMI v2 で元の値を指定して作成する方法を提案していた |
| 08:11 | 既存のコード (構成の NIC の読み取り、(5) の生成) とサンプルの構成 (旧形式 XML) を確認: 合成 NIC の `ChannelInstanceGuid` は v1.00 から読んでいた (UEFI の起動項目の照合にだけ使用) |
| 08:12〜08:23 | インターネットの調査 (英語・日本語・ドイツ語・ロシア語・中国語。公式文書、ブログ、Q&A、フォーラム、オープンソースの実装)。主要な資料はサンドボックスに取得して原文を確認 (2 章) |
| 08:14〜08:18 | サンプルのゲストの確認: ゲストのレジストリで識別子とアダプターの対応を確かめるため、読み取り用のツール (hivex・sleuthkit) をサンドボックスに導入し、サンプルの仮想ディスクを読み取り専用で開いたが、サンプルのゲストは 4 VM とも Linux (ext4) で Windows のレジストリが無く、カーネルのログにも VMBus のデバイスのインスタンス ID は記録されていなかった (ゲスト側の照合はできない)。報告の VM の実際のバックアップ (利用者の共有) は、共有がマウントされていないため参照しなかった |
| 08:24〜08:33 | 設計: 方式 (WMI v2 の AddResourceSettings、作成時に識別子を指定、読み直しによる確認、再実行で重複しない、WMI が使えない場合の代替)、関数の形 ((14) と同じ 1 行の関数)、確認の行の位置 ((5) の最後と起動の前) を決める。PowerShell 7 のモックで `[wmi]` の型アクセラレーターを差し替えられることを確認 |
| 08:33〜08:36 | 実装 (`ScriptBuilder.cs` の (5)・関数・確認の行、`VmBackup.cs` の解析結果の識別子の表示、`AppInfo.cs`)。ビルド (警告 0・エラー 0)、旧ホストのサンプルの復元準備で生成を確認、PowerShell のパーサーで構文エラー 0 件 |
| 08:36〜08:39 | 新ホスト (VMCX) と旧ホスト (XML) の構成の識別子の記録を確認。Hyper-V モックに WMI によるネットワークアダプターの作成と注入を追加 (`hvmock.ps1`) |
| 08:39〜08:42 | モックでの実行: 成功・非同期・失敗・完了しない・例外・識別子の無視・表示の遅れ・Id の不一致・(5) の再実行・WMI なしの 12 通りで、関数が設計どおりに動くことを確認。期待値の作成 (`nic_expect.py`。本体とは別の実装で構成を読む) と照合 (`nic_check.py`) を作成 |
| 08:42〜08:51 | v1.06 の検証スクリプト一式を v1.07 用に変換し、NIC の照合と (5) の注入の 14 通りを組み込む。第 2 世代・新ホストのサンプルを WIN2012 指定で生成し、識別子の行を確認。照合スクリプトに誤りを入れた結果を与えて、すべて NG になることを確認 (9 通り)。wbadmin のイメージの検証用の読み取り専用マウントを作り直し、期待値に wbadmin のバックアップの中の構成も加える (4 VM とも、Export 3 個 + wbadmin 3 個の構成で識別子・MAC・接続先が一致) |
| 08:51 | ソースコードの確定 (リリース日時 2026/12/14 08:51 JST)。クリーンビルドで両ターゲットとも警告 0・エラー 0 |
| 08:52〜 | 確定版の全数検証 (`v107_all.sh`。4 系統を並行。02_verification.md)。並行して文書を更新 (README、HISTORY、設計仕様、形式解析、引き継ぎメモ、この作業履歴) |

## 2. 調査の結果 (裏付け)

### 2.1 原因 (識別子とゲストのデバイスの対応)

- Microsoft の Hyper-V チームのブログ (John Howard, 2008) は、VHD をコピーして新しい VM に付けるとネットワークの設定がリセットされる理由を、
  合成ネットワークアダプターごとの識別子がゲストのデバイスのインスタンス ID になるためと説明し、WMI でこの識別子 (VirtualSystemIdentifiers)
  を元の値にして作成する方法を示している。
  <https://learn.microsoft.com/en-us/archive/blogs/jhoward/hyper-v-why-is-networking-reset-in-my-vm-when-i-copy-a-vhd>
- Windows のゲストのデバイス インスタンス パスは `VMBUS\{F8615163-DF3E-46C5-913F-F2D2F965ED0E}\{識別子}` (F8615163-… は合成ネットワーク
  アダプターのクラス)。ドライバーのキーの NetCfgInstanceId に TCP/IP の設定・接続名が結び付く。識別子が変わると新しいデバイスとして登録され、
  元のデバイスは存在しないデバイスとして設定とともに残る (下の記事・Q&A と同じ現象)。
  - AwakeCoding (2025、Hyper-V のネットワークアダプターの掃除と IP の移行の自動化): <https://awakecoding.com/posts/automating-hyper-v-network-adapter-cleanup-migration/>
  - Microsoft のブログ (古いネットワークアダプターの削除): <https://learn.microsoft.com/en-us/archive/blogs/jjameson/removing-stale-network-adapters-in-hyper-v-vm>
  - Microsoft Q&A (復元した VM の Hyper-V ネットワーク アダプター): <https://learn.microsoft.com/en-us/answers/questions/75297/restored-vm-missing-microsoft-hyper-v-network-adap>
  - 4sysops (VM の仮想 NIC の識別): <https://4sysops.com/archives/how-to-identify-virtual-nics-in-hyper-v-virtual-machines/>
  - Citrix CTX128750 (新しいターゲットで合成 NIC が再初期化される): <https://support.citrix.com/external/article/CTX128750/hyperv-synthetic-network-interface-card.html>
  - HCS (Hyper-V のコンピューティング サービス) で、起動ごとに NIC の識別子が変わり、ゲストに毎回新しいアダプターが現れる問題の報告:
    <https://github.com/discobox-ai/vm/issues/176>
  - Linux のカーネルの VMBus の文書 (デバイスは VMBus のチャネルのインスタンス GUID で識別される): <https://www.kernel.org/doc/html/latest/virt/hyperv/vmbus.html>
  - ドイツ語・ロシア語・中国語・日本語の検索でも、同じ現象 (VM を作り直すと IP の設定が消える、非表示のアダプター) の報告と、上の Microsoft の
    ブログへの言及が見つかった (例: <https://qna.habr.com/q/113845>)。

### 2.2 識別子を指定して作成する方法 (WMI v2)

- `Msvm_SyntheticEthernetPortSettingData` (v2): `VirtualSystemIdentifiers` は読み取り専用と記載。v1 (2012 R2 で廃止された root\virtualization) の文書では
  ModifyVirtualSystemResources で変更可能と記載。v2 の `Msvm_ResourceAllocationSettingData` の文書は、VirtualSystemIdentifiers の変更は
  SCSI コントローラだけとする。→ 作成後の変更はできず、作成時 (AddResourceSettings の埋め込みインスタンス) に指定する。
  - <https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-syntheticethernetportsettingdata>
  - <https://learn.microsoft.com/en-us/previous-versions/windows/desktop/virtual/msvm-syntheticethernetportsettingdata>
  - <https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-resourceallocationsettingdata>
  - Microsoft Q&A (WMI による VirtualSystemIdentifier の変更): <https://learn.microsoft.com/en-us/answers/questions/160624/change-virtualsystemidentifier-using-wmi>
- `AddResourceSettings` (戻り値 0 = 完了、4096 = ジョブ。`ResultingResourceSettings`)、`Msvm_ConcreteJob` (JobState 7 = Completed):
  - <https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/addresourcesettings-msvm-virtualsystemmanagementservice>
  - <https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-concretejob>
- Microsoft のプログラム マネージャー (Taylor Brown, 2013) の、WMI v2 でネットワークアダプターを追加・削除する PowerShell のサンプル
  (既定の設定 `InstanceID LIKE '%Default'`、`GetText(1)`、`AddResourceSettings`、`GetRelated('Msvm_SyntheticEthernetPortSettingData')`):
  - <https://learn.microsoft.com/en-us/archive/blogs/taylorb/adding-a-network-adapter-to-a-vm-using-the-hyper-v-wmi-v2-namespace>
  - <https://learn.microsoft.com/en-us/archive/blogs/taylorb/removing-a-network-adapter-to-a-vm-using-the-hyper-v-wmi-v2-namespace>
- 識別子を指定して作成する、公式の手順と実装:
  - Citrix CTX216823 (Provisioning の第 2 世代のターゲットを手動で作成する公式の手順。全 VM の合成 NIC を固定の VirtualSystemIdentifiers で作成):
    <https://support.citrix.com/external/article/CTX216823/how-to-manually-create-hyperv-gen2-provi.html>
  - Apache CloudStack の Hyper-V 対応 (WmiCallsV2.cs。既定の設定が 1 個であることの確認、Address・StaticMacAddress・VirtualSystemIdentifiers の設定):
    <https://github.com/apache/cloudstack/blob/main/plugins/hypervisors/hyperv/DotNet/ServerResource/HypervResource/WmiCallsV2.cs>
  - libvirt の Hyper-V ドライバー (hyperv_driver.c。識別子 `{GUID}`、区切りなしの MAC、StaticMacAddress、作成後に接続の設定を別に追加):
    <https://github.com/libvirt/libvirt/blob/master/src/hyperv/hyperv_driver.c> / <https://listman.redhat.com/archives/libvir-list/2021-January/214529.html>
  - Microsoft の fsharplu (ManagementHypervisor.fs): <https://github.com/microsoft/fsharplu/blob/main/FSharpLu.Windows/ManagementHypervisor.fs>
  - コミュニティのスクリプト (Provisioning の第 2 世代、`GetText(1)`):
    <https://github.com/haavarstein/Automation-Framework-Community-Edition/blob/master/Examples/Hyper-V/G2/WS16PVS-G2.ps1> /
    <https://github.com/Trentent/WorkInProgress/blob/master/MDT_CreateBLD-SCVMM.ps1>
  - GMO の技術ブログ (日本語。WMI v2 による NIC の追加): <https://developers.gmo.jp/technology/7092/>
  - go-wsman の issue (日本語、2026。CIM で追加した NIC に PowerShell の Connect-VMNetworkAdapter で接続できる。本ツールと同じ組み合わせ):
    <https://github.com/r4sd/go-wsman/issues/114>

### 2.3 足りるかどうか

- Windows のゲストがアダプターを区別するのは識別子だけ (MAC アドレスでは区別しない) → 識別子を元に戻せば元のアダプターとして認識される。
- Linux 等のゲストは主に MAC アドレスで区別する (udev の永続的な名前、netplan / NetworkManager の照合。例: Dell の KB 000053868 は、
  Hyper-V の仮想アプライアンスで MAC が変わるとネットワークの設定が失われる問題)。MAC は v1.00 から元の値 (静的) で作成している。
  <https://www.dell.com/support/kbdoc/en-us/000053868/network-interface-configuration-is-lost-after-rebooting-an-avamar-virtual-edition-ave-deployed-on-microsoft-hyper-v>
- 仮想スイッチへの接続・VLAN・MAC スプーフィング・デバイスの名前付けは、作成後の設定として v1.06 から再現している (識別子とは無関係)。
- レガシーネットワークアダプターは VMBus を使わず (PCI のエミュレーション)、識別子が無い。ゲストからは PCI の位置で区別される → 元の順に作成 (従来どおり)。
- 構成バージョン: 識別子は旧形式 XML (5.0 以前) と VMCX (6.2 以降) の両方に `ChannelInstanceGuid` として記録されており (サンプルで確認)、
  WMI v2 は 2012〜2025 のすべてにある。識別子とゲストのデバイスの対応は構成バージョンによらない。→ 復元先 OS・構成バージョンで分岐しない。
- 識別子の重複: VM 間で同じでもよい (Citrix の手順は全 VM に同じ値)。同じ VM の中では一意 (本ツールは重複していれば従来の方法にする)。
- 結論: 添付の調査結果の「VirtualSystemIdentifiers に元の値を指定して作成する」は正しく、MAC アドレス (従来から再現) と合わせて足りる。
  ただし作成後に変更できないため、作成の時点で指定し、作成後に WMI で確認する形にした。

## 3. 設計の要点 (詳細は ai_specs/design_spec.md の 3.11)

- (5) の冒頭に 1 行の関数を 4 個定義し、各合成アダプターを `$nicN = Add-RestoreNetworkAdapter -Name … -Id '{識別子}' -Mac '…'` の 1 行で作る。
  続く接続・VLAN 等の行は v1.06 と同じ (関数は Get-VMNetworkAdapter のオブジェクトを返す)。
- 同じ識別子のアダプターが既にあれば作らない (再実行で重複しない)。作成後に WMI で読み直して識別子を確認する。
- WMI が使えない・失敗した場合は、警告して従来の Add-VMNetworkAdapter で作る (識別子は新しい値)。作成が完了しない場合は、重複を避けて作らない。
- (5) の最後と起動の前に、識別子・MAC・数を確認する (`Test-RestoreNetworkAdapterId`)。
- 解析結果に識別子を表示する (v1.06 以前で復元した VM を直すときに使う。README 11.2)。

## 4. 確定後の全数の検証 (08:52〜09:29)

- 確定版のバイナリで、全数の検証を 4 系統で並行実行した (`v107_all.sh` 相当。結果は 02_verification.md)。すべて想定どおりの結果だった (自動回復の改名の合成テストの統合モードの独立検証だけは、検証の手順の誤りで最初に NG になり、修正した手順でやり直して OK。5 章)。
    - D: v1.06 のバイナリで、全 24 パターンのバックアップごとの復元準備 (v1.07 との比較用)。
    - A: 全 24 パターンのバックアップごとの復元準備 → 独立検証 48 件 → v1.06 との比較 → 全 VM のモック (38 通り + ネットワークアダプターの
      照合、統合モードの全 24 VM で (5) の注入の 14 通り) → 統合したファイルの構造 → wbadmin と Export-VM の比較。
    - B: オプションを指定した復元準備 → 全 OS 指定の構文検査とモック → 全 OS 指定のモック 38 + 14 通り → 英語環境 → データのある層の統合。
    - C: 自動回復の改名の合成テスト (v1.06 / v1.07) → v1.06 の新機能の試験 → 全 24 パターンの選定。
- 報告の VM の実際のバックアップのコピー (v1.06 で使用) は v1.06 の後片付けで削除済みで、共有もマウントされていないため、v1.06 の「報告の VM の
  コピーの復元準備」に相当する検証は行っていない (v1.07 の変更は (5) の作成の方法で、VM によらない)。

## 5. 確定後に見つけた検証環境の問題

- 自動回復の改名の合成テスト (v1.06 で作成) を v1.06 の最初の版のスクリプトから変換したため、統合モードの独立検証が「改名後の名前のファイルが
  見つからない」で NG になった (検証用のマウントが元のサンプルのイメージだった)。v1.06 でも同じことがあり、修正版 (モードごとにマウントする
  イメージを替える) で検証し直していた。v1.07 も修正版 (`sar107_fixed.sh`) で検証し直した (本体の問題ではない)。

## 6. 文書・配布物 (08:52〜)

- 全数の検証と並行して、README (変更点の概要、10 章、11.1 合成ネットワークアダプターの識別子、11.2 v1.06 以前で復元した VM の修復、
  13〜15 章、18 章の v1.07 の検証、19 章の FAQ、20 章)、HISTORY、設計仕様 (3.11 章ほか)、形式解析メモ (合成 NIC の識別子)、
  引き継ぎメモ、本書、02_verification.md、索引、files.txt を更新した。README の (5) の出力の例と実行したときの表示の例は、確定版の
  生成テキストとモックでの実行結果の形と照合した (名前・識別子・MAC アドレスは例示用の値)。
- 同梱の検証ツール (`tools/` の 5 個) は、検証に使ったものから、サンドボックスのパスの既定値を除いた形にした。期待値の作成に使う
  VMCX の表示ツール (`vmcx_dump.py`。v1.00 から検証に使っている独立実装) も同梱した。配布物の zip の中の配置のまま、展開した
  ディレクトリから動作を確認した。検証に使ったその他のスクリプト (全数の検証の一式) は、サンドボックスのパス・サンプルの名前を
  含むため、同梱していない。
