# 検証記録 v1.02

DNNT 261212_ANJ2V2 / 対象: DnHyperVRestoreTool v1.02 (2026/12/12 23:25 JST 版)

## 1. 検証環境

- v1.01 と同じ検証用の Linux ホスト (Ubuntu 24.04)。.NET SDK 11.0.101、PowerShell 7.7.1、Python 3.12。
- 入力: サンプルデータ 24 パターン (v1.00 と同じ) の読み取り専用のコピー。元のサンプルデータは読み取りのみ (4 章で確認)。
- 実際の Hyper-V ホスト・Windows は無い。生成したコマンド列は PowerShell のパーサーによる構文検査と Hyper-V モック (v1.01 の
  `ai_logs/20261212_195527_1.01/tools/hvmock.ps1`) で確認した。Windows のコマンドプロンプト・Windows PowerShell 5.1 での引数の渡り方は、
  届く引数の形を直接与えて模擬した (2.1 の 04・30)。
- 本書では、サンプルデータの VM 名・仮想スイッチ名を伏せるため、構造 (空白・記号の位置、ほかの名前との包含関係) を保った別の名前で記載する:
  - 仮想スイッチ名 (3 種類): `OPEN_NET` (英大文字と `_`)、`NET` (英大文字だけ。`OPEN_NET` の末尾と同じ文字列)、
    `テスト スイッチ サンプル♪` (空白と記号を含む日本語の名前)。
  - VM 名 (4 種類、各 6 個のバックアップ。いずれも空白を含む): `vm bios1 サンプル♪`、`vm uefi1 サンプル♪`、`vm2 bios1 サンプル♪`、`vm2 uefi1 サンプル♪`。

## 2. v1.02 で追加した検証

### 2.1 オプションの解釈 (44 通り、解析のみ)

`dst_dir` を省略した解析だけの実行で、終了コード・検出数・対象外の数と、表示 (解釈した規則・対象・警告・致命的エラーの詳細) を確認した。
「検出 / 対象外」は、検出した VM バックアップの数と、そのうち `--include` / `--exclude` で対象外になった数 (書式の誤りでは走査の前に中断するため 0 / 0)。

| # | 内容 | 指定 (引数 1 つずつを `` ` `` で囲む。src_dir と --target_os:WIN2022 は共通のため省略) | 終了コード | 検出 / 対象外 | 結果 |
|---|---|---|---|---|---|
| 01 | nwreplace カンマ区切り + ワイルドカード | `--nwreplace:OPEN_*=NEKO1,NET=NEKO2` | 0 (期待 0) | 24 / 0 | OK |
| 02 | nwreplace セミコロン区切り | `--nwreplace:OPEN_NET=NEKO1;NET=NEKO2` | 0 (期待 0) | 24 / 0 | OK |
| 03 | nwreplace 空白区切り ("" で囲んだ値 = シェルが外した後) | `--nwreplace:OPEN_NET=NEKO1 NET=NEKO2` | 0 (期待 0) | 24 / 0 | OK |
| 04 | nwreplace '' 全体 (cmd.exe で空白により 2 引数に分かれた形) | `--nwreplace:'OPEN_NET=NEKO1` `NET=NEKO2'` | 0 (期待 0) | 24 / 0 | OK |
| 05 | nwreplace '' 全体 (1 引数のまま) | `--nwreplace:'OPEN_NET=NEKO1 NET=NEKO2'` | 0 (期待 0) | 24 / 0 | OK |
| 06 | nwreplace 空白を含む名前を '' で囲む | `--nwreplace:'テスト スイッチ*'='新 スイッチ' OPEN_NET=NEKO1` | 0 (期待 0) | 24 / 0 | OK |
| 07 | nwreplace 空白を含む名前を "" で囲む | `--nwreplace:"テスト スイッチ サンプル♪"="New SW"` | 0 (期待 0) | 24 / 0 | OK |
| 08 | nwreplace = の前後に空白、; の前後に空白 | `--nwreplace:OPEN_NET = NEKO1 ; NET= NEKO2` | 0 (期待 0) | 24 / 0 | OK |
| 09 | nwreplace 大文字小文字の違い + ? | `--nwreplace:open_ne?=NEKO1` | 0 (期待 0) | 24 / 0 | OK |
| 10 | nwreplace 2 回指定 (規則を追加) | `--nwreplace:OPEN_NET=NEKO1` `--nwreplace=NET=NEKO2` | 0 (期待 0) | 24 / 0 | OK |
| 11 | nwreplace どれにも一致しない規則 (警告) | `--nwreplace:NOSUCH*=X,NET=NEKO2` | 0 (期待 0) | 24 / 0 | OK |
| 12 | nwreplace 最初に一致した規則を使う | `--nwreplace:*NET=FIRST,OPEN_NET=SECOND` | 0 (期待 0) | 24 / 0 | OK |
| 13 | nwreplace 同じ規則の重複 (同じ置換先は許容) | `--nwreplace:NET=X,net=X` | 0 (期待 0) | 24 / 0 | OK |
| 14 | nwreplace 値が空 | `--nwreplace:` | 1 (期待 1) | 0 / 0 | OK |
| 15 | nwreplace 値なし | `--nwreplace` | 1 (期待 1) | 0 / 0 | OK |
| 16 | nwreplace = が無い | `--nwreplace:VSW1` | 1 (期待 1) | 0 / 0 | OK |
| 17 | nwreplace = が 2 個 | `--nwreplace:A=B=C` | 1 (期待 1) | 0 / 0 | OK |
| 18 | nwreplace 旧名が空 | `--nwreplace:=X` | 1 (期待 1) | 0 / 0 | OK |
| 19 | nwreplace 新名が空 | `--nwreplace:A=` | 1 (期待 1) | 0 / 0 | OK |
| 20 | nwreplace 新名にワイルドカード | `--nwreplace:A*=B*` | 1 (期待 1) | 0 / 0 | OK |
| 21 | nwreplace 引用符が閉じていない | `--nwreplace:'A=B` | 1 (期待 1) | 0 / 0 | OK |
| 22 | nwreplace 同じ旧名に異なる新名 | `--nwreplace:VSW1=A,vsw1=B` | 1 (期待 1) | 0 / 0 | OK |
| 23 | nwreplace 2 回目の指定が誤り | `--nwreplace:A=B` `--nwreplace:C` | 1 (期待 1) | 0 / 0 | OK |
| 24 | nwreplace 区切りだけ | `--nwreplace:,;` | 1 (期待 1) | 0 / 0 | OK |
| 25 | include ワイルドカード | `--include:vm2*` | 0 (期待 0) | 24 / 12 | OK |
| 26 | include 大文字小文字の違い | `--include:VM2*` | 0 (期待 0) | 24 / 12 | OK |
| 27 | include 空白を含む名前を '' で囲む | `--include:'vm bios1 サンプル♪'` | 0 (期待 0) | 24 / 18 | OK |
| 28 | include 空白を含む名前を "" で囲む + カンマ | `--include:"vm bios1 サンプル♪",'vm2 uefi1 サンプル♪'` | 0 (期待 0) | 24 / 12 | OK |
| 29 | include ? で空白に一致 | `--include:vm?bios1?サンプル♪` | 0 (期待 0) | 24 / 18 | OK |
| 30 | include cmd.exe で '' が分かれた形 | `--include:'vm` `bios1` `サンプル♪'` | 0 (期待 0) | 24 / 18 | OK |
| 31 | exclude ワイルドカード | `--exclude:*uefi*` | 0 (期待 0) | 24 / 12 | OK |
| 32 | include + exclude (exclude 優先) | `--include:vm*` `--exclude:vm2*` | 0 (期待 0) | 24 / 12 | OK |
| 33 | include 複数指定 (空白区切り) と 2 回指定 | `--include:vm2?bios1* vm?uefi1*` `--include:vm2?bios1*` | 0 (期待 0) | 24 / 12 | OK |
| 34 | include どれにも一致しない (対象なし) | `--include:nosuch*` | 3 (期待 3) | 24 / 24 | OK |
| 35 | include 囲まずに空白入りの名前 (空白で分かれ一致なし) | `--include:vm bios1 サンプル♪` | 3 (期待 3) | 24 / 24 | OK |
| 36 | exclude どれにも一致しない (警告、全 VM が対象) | `--exclude:nosuch` | 0 (期待 0) | 24 / 0 | OK |
| 37 | exclude すべて (対象なし) | `--exclude:*` | 3 (期待 3) | 24 / 24 | OK |
| 38 | include 値が空 | `--include:` | 1 (期待 1) | 0 / 0 | OK |
| 39 | exclude 値が空 | `--exclude` | 1 (期待 1) | 0 / 0 | OK |
| 40 | include 空の名前 ('') | `--include:''` | 1 (期待 1) | 0 / 0 | OK |
| 41 | include 引用符が閉じていない | `--include:"abc` | 1 (期待 1) | 0 / 0 | OK |
| 42 | include + nwreplace + 複数 src_dir | `<samples>/<Export のフォルダー>;<samples>/<wbadmin のフォルダー>` `--include:*bios1*` `--nwreplace:NET=NEKO2` | 0 (期待 0) | 12 / 6 | OK |
| 43 | English: nwreplace + include | `--nwreplace:OPEN_*=NEKO1` `--include:vm2*` `--exclude:*uefi*` | 0 (期待 0) | 24 / 18 | OK |
| 44 | English: parse error | `--nwreplace:A=B=C` | 1 (期待 1) | 0 / 0 | OK |

表示の確認 (抜粋):

- 01: 起動時に `1. 'OPEN_*' → 'NEKO1'  (ワイルドカード)` / `2. 'NET' → 'NEKO2'`、一覧の後に `規則 1: 'OPEN_NET' → 'NEKO1'  (VM 12 個)` /
  `規則 2: 'NET' → 'NEKO2'  (VM 12 個)`。解析結果の NIC の行に `スイッチ: NET → NEKO2 (--nwreplace の規則 2)`。
- 12: `NET` と `OPEN_NET` の両方が規則 1 (`*NET`) で置き換えられ、規則 2 には `--nwreplace の規則 2 (...) で置き換えられる仮想スイッチは、
  復元の対象の VM にありません。` の警告。
- 14〜24・38〜41・44: `[エラー] 致命的エラー: --nwreplace の REPLACE_RULE の書式を解釈できません: 'VSW1' に「=」がありません。` のように
  理由を表示し、続けて `指定された値: [...]`、書式の説明、`処理を中断します。`。走査は行わない (検出 0)。英語環境 (44) でも同様。
- 25: 対象外の VM は検出時に `→ 復元の対象外です (--include のどの指定にも一致しません)。解析結果の表示は省略します。` だけを表示。
  一覧の見出しは `検出結果の一覧 (復元の対象、vm_name 順)`、その後に `復元の対象外 (--include / --exclude の指定による): 12 個` と各 VM の理由・場所。
  件数の行は `合計 24 個の VM バックアップを検出。復元の対象 12 個 (復元可能 12 個)、対象外 12 個。`
- 35: 囲まずに書いた空白を含む VM 名は 3 つの名前として解釈され (`'vm', 'bios1', 'サンプル♪'`)、それぞれに「一致する VM バックアップは
  ありません」の警告、対象 0 個で終了コード 3。
- オプションを指定しない実行 (回帰の解析) では、一覧の見出し・件数の行は v1.01 と同じ。

### 2.2 PowerShell による引数の渡り方 (サンドボックスの pwsh 7.7、外部プログラムに渡る引数を表示して確認)

| PowerShell での書き方 | プログラムに届く引数 |
|---|---|
| `--nwreplace:VSW1=NEKO1,VSW2=NEKO2` | `--nwreplace:VSW1=NEKO1,VSW2=NEKO2` (1 個) |
| `--nwreplace:"VSW1=NEKO1 VSW2=NEKO2"` | `--nwreplace:VSW1=NEKO1 VSW2=NEKO2` (1 個) |
| `--nwreplace:'VSW1=NEKO1 VSW2=NEKO2'` | `--nwreplace:VSW1=NEKO1 VSW2=NEKO2` (1 個) |
| `--include:"'a b','c d'"` | `--include:'a b','c d'` (1 個) |
| `--nwreplace:'a b'='c d'` | `--nwreplace:a b=c d` (1 個。引用符が消えるため、本ツールでは書式の誤りになる) |
| `--include:vm2*,*uefi*` | `--include:vm2*,*uefi*` (1 個) |
| `--nwreplace:VSW1=NEKO1;VSW2=NEKO2` | `;` で文が終わる (エスケープするか引用符で囲む必要がある) |

→ README 5.3 で「値全体を `"`、空白を含む名前を `'` で囲む」書き方を推奨した。

### 2.3 オプションを指定した実際の復元準備 (確定版のバイナリ)

| 実行 | 指定 | 対象 | 結果 |
|---|---|---|---|
| A | `--restore_snapshot:true --target_os:WIN2022` `--include:'vm2 bios1 サンプル♪'` `--nwreplace:'テスト スイッチ*'='新 スイッチ' OPEN_NET=NEKO1` (日本語) | 6 VM (対象外 18) | 終了コード 0、6/6 成功、76 秒 |
| B | `--target_os:WIN2019` `--include:vm?uefi1*` `--exclude:*2*` `--nwreplace:OPEN_*=NEKO1,NET=NEKO2` (英語) | 6 VM (対象外 18) | 終了コード 0、6/6 成功、50 秒 |

- 生成した 12 個の RestoreCommand テキストを PowerShell のパーサーで構文検査: エラー 0 (検査した行 A: 64〜102 行、B: 各 47 行)。
- (5) の `Connect-VMNetworkAdapter -SwitchName` が置き換え後の名前 (A: `'NEKO1'` / `'新 スイッチ'`、B: `'NEKO2'`) になり、規則に一致しない
  スイッチ (B の `テスト スイッチ サンプル♪`) は元の名前のままであること。各 NIC の直前のコメントに元の名前と規則
  (`※ 元の接続先 'OPEN_NET' を、--nwreplace の規則 2 ('OPEN_NET' → 'NEKO1') により 'NEKO1' に置き換えています。`)、
  `接続先の仮想スイッチ` の行に置き換え後の名前と置き換えの一覧、「1. 概要」に `仮想スイッチ名の置換 (--nwreplace): ...` があること。
- A のチェックポイントのある 5 VM の (14) をモック (normal) で実行: 5 件とも元の木と一致 (MOCK OK)。
- B の英語の表示は `Rule 2: 'NET' -> 'NEKO2'  (6 VM(s))`、`24 VM backup(s) detected: 6 restore target(s) (6 restorable), 18 not targeted.`、
  規則 1 (`OPEN_*`、対象の 6 VM に該当なし) の警告。
- 出力先の名前 (`<VM名>(N)`) の番号は対象の VM だけで決まる (A: `vm2 bios1 サンプル♪`〜`(6)`)。

## 3. 回帰 (オプションを指定しない動作が v1.01 と変わらないこと。確定版のバイナリ)

### 3.1 ビルド (2026/12/12 23:25 JST のソース)

| ターゲット | 結果 | 出力 |
|---|---|---|
| net11.0 (DnHyperVRestoreTool_Net) | 警告 0・エラー 0 | DnHyperVRestoreTool.dll 302,592 バイト |
| .NET Framework 4.5 (DnHyperVRestoreTool_NetFx45) | 警告 0・エラー 0 | DnHyperVRestoreTool.exe 302,080 バイト |

- 起動時の表示: `DnHyperVRestoreTool バージョン 1.02  (リリース日時: 2026/12/12 23:25 JST)`。
- 全 .cs (27 個) の 1 行目が DNNT 識別行 (末尾の空白を含む) であること、BOM が無いことを確認。

### 3.2 v1.01 との出力の比較

v1.01 の配布物 (zip) からビルドし直した v1.01 と、v1.02 を、オプションを指定しない同じ引数で実行して比べた。

| 実行 | 比較の結果 |
|---|---|
| 解析のみ (全 24 パターン、日本語) | 画面表示 1,375 行のうち、違いは 1 行目 (バージョンとリリース日時) と最後の行 (ログファイルの名前) だけ。ログファイル (1,377 行) は各行の時刻を除くと、1 行目 (バージョン) だけが違う |
| 解析のみ (全 24 パターン、英語 LANG=en_US.UTF-8) | 同上 |
| 代表 4 VM (3.5 と同じ 4 VM) のチェックポイント再現モードの復元準備 (`--target_os:WIN2022 --restore_snapshot:true`) | 両版とも終了コード 0。画面表示は、日時・所要時間・速度・空き容量・CRC32C の値 (仮想ディスクの識別子が書き出しごとに変わるため) と約 3 秒ごとの進捗の行を除くと同一。出力したファイル 42 個のうち、仮想ディスク 38 個は名前と大きさが同一。RestoreCommand テキスト 4 個は、(5) に `--nwreplace` の案内のコメント 1 行 (`# ※ 別の名前の仮想スイッチに接続する場合は、本ツールの --nwreplace オプションで名前を置き換えて復元準備をやり直せます。`) が加わった点だけが違う (同じく日時などを除いて比較) |
| 同じ 4 VM の統合モードの復元準備 (`--target_os:WIN2022`) | 同上 (仮想ディスク 8 個は名前と大きさが同一。RestoreCommand テキスト 4 個の違いは案内のコメント 1 行だけ) |

- v1.01 は、v1.01 の配布物の zip を展開してビルドした (警告 0・エラー 0)。
- 実行されるコマンド列 (コメント以外の行) は v1.01 と同一で、画面表示・ログも v1.01 と同一 (バージョンの表示を除く) であることを確認した。

### 3.3 全 24 パターンの回帰

| 段階 | 結果 |
|---|---|
| 解析のみ (dst_dir 無し) | 終了コード 0、2 秒。24 個を検出、24 個とも復元可能。必要容量の見積り 86.46 GB (チェックポイントも再現する場合 108.93 GB)。文字化け (`????`) 0 件、エラー 0 件、警告 0 件 |
| 統合モードの復元 | 終了コード 0、24/24 成功 (致命的な失敗 0)、合計 84.16 GB、全体の所要時間 00:02:48 (168.4 秒)。警告は仮想 TPM の鍵に関するもののみ |
| 統合モードの検証 | 24/24 `RESULT OK`。統合した VHDX 48 個すべてが元の差分チェーンと全データ範囲で一致 (IDENTICAL。不一致のチャンク 0) |
| チェックポイント再現モードの復元 | 終了コード 0、24/24 成功、合計 108.42 GB、全体の所要時間 00:05:28 (328.5 秒)。警告は仮想 TPM の鍵に関するもののみ |
| チェックポイント再現モードの検証 | 24/24 `RESULT OK` (645 秒)。出力した仮想ディスク 206 個すべてが元と一致 (IDENTICAL。差分ディスクは書き換えた親ロケータで親子関係が識別子一致により解決)。各チェックポイント・現在の状態のディスク内 (ext4 / NTFS) のテスト用ファイルの内容 (117 か所) が作成手順どおり。チェックポイントの無い 6 VM は統合モードと同じ方法で検証 |

- 検出数・容量・仮想ディスクの数は v1.01 の回帰と同じ。

### 3.4 Hyper-V モックによる (14) の検証 (全 VM)

3.3 のチェックポイント再現モードの出力 (TARGET_OS = WIN2022) の全 24 VM のうち、チェックポイントのある 18 VM について、v1.01 と同じ
8 シナリオ (normal / twice / rerun14 / failrestore / failcheckpoint / partial / running / dup1。内容は v1.01 の 02_verification.md の 2.1) を
実行した: **144 件すべて OK** (NG 0 件)。チェックポイントの無い 6 VM は (14) が無いため対象外。
normal での戻る操作の回数は 0 回 1 VM / 1 回 8 VM / 2 回 9 VM で、v1.01 と同じ。

### 3.5 構文検査とモック (全 OS 指定)

TARGET_OS = WIN2012 / WIN2012R2 / WIN2016 / WIN2019 / WIN2022 / WIN2025 のそれぞれで、v1.01 と同じ代表の 4 VM (旧ホスト・第 1 世代・
Export-VM・チェックポイントあり / 旧ホスト・第 2 世代・wbadmin・分岐の先 / 新ホスト・第 2 世代・Export-VM・分岐の先 /
新ホスト・第 1 世代・wbadmin・チェックポイント 1 個) をチェックポイント再現モードで復元準備した。

- 復元準備の終了コードはすべて 0。生成テキスト 24 個の (4) 以降 (1 テキストあたり 83〜95 行) を PowerShell 7 のパーサーで構文検査: エラー 0 件。
- 同じ 24 個のテキストで、モック (normal) による (14) の照合: 24 件すべて OK。
- 同じ 24 個のテキストで、モックの 8 シナリオ (3.4 と同じ) を実行: **192 件すべて OK**。

### 3.6 英語環境

v1.01 で報告のあった VM (旧ホスト・第 1 世代・Export-VM・チェックポイント 4 個) を、`--nwreplace:NET=NEKO1` を指定して、
英語環境 (LANG=en_US.UTF-8) と日本語環境でチェックポイント再現モードで復元準備した。

- 終了コードは両方とも 0。英語のログファイルの `[PROGRESS]` 0 件、`[START]` 10 件、`[DONE]` 10 件、`time taken` 11 件 (v1.01 と同じ)。
- 生成テキストの構文エラー 0 件 (英語 92 行、日本語 95 行)。`Connect-VMNetworkAdapter` 8 行のうち、`NET` に接続していた 2 行が
  `-SwitchName 'NEKO1'` になり、ほかの 6 行は元の名前のまま (両言語とも)。
- 英語の表示: `1. 'NET' -> 'NEKO1'`、`switch: NET -> NEKO1 (--nwreplace rule 1)`、`Rule 1: 'NET' -> 'NEKO1'  (1 VM(s))`、
  `Virtual switch name replaced (--nwreplace rule 1): network adapter '...' 'NET' -> 'NEKO1'`、テキストの
  `# * The original switch 'NET' is replaced with 'NEKO1' by rule 1 of --nwreplace ('NET' -> 'NEKO1').`
- モックの 8 シナリオで、英語版と日本語版のテキストの実行結果 (チェックポイントの木・作業ディレクトリのファイル・エラーの件数) が
  すべて同じ (EN_CHECK OK)。最後の `Test-RestoreCheckpointTree` はすべて OK。
- 最初は規則に `OPEN_*` を指定して実行したが、この VM のスイッチには一致しなかった (置き換えが起きない条件でも EN_CHECK OK)。
  置き換えが起きる条件で確認するため、一致する規則で再実行した (上記)。

### 3.7 ログ

| 対象 | `[進捗]` | `[開始]` | `[完了]` |
|---|---|---|---|
| 解析のみのログファイル | 0 | 0 | 0 |
| 統合モードのログファイル | 0 | 48 | 48 |
| チェックポイント再現モードのログファイル | 0 | 206 | 206 |
| チェックポイント再現モードの RestoreCommand テキスト 24 個の合計 | 0 | 206 | 206 |

いずれも v1.01 と同じ件数 (v1.01 で変更した進捗の記録が、v1.02 でも保たれていること)。

## 4. 元データ

元のサンプルデータ (読み取り専用) の 464 ファイル・167 ディレクトリについて、v1.00 の作業開始 (2026/12/12 12:13 JST) 以降に
更新日時 (mtime)・変更日時 (ctime) が変わったものは 0 件 (v1.02 の検証をすべて終えた後の 23:53 に確認)。

## 5. 制限

- 実際の Hyper-V ホストでの実行による検証は行っていない (開発環境に Hyper-V が無い)。(14) の検証は v1.01 と同じモックによる。
  `--nwreplace` で置き換えた名前の仮想スイッチへの接続 (`Connect-VMNetworkAdapter`) は、モックでは何もしない関数のため、
  生成したテキストの行で確認した (復元先のホストにその名前の仮想スイッチが無い場合は、v1.01 までと同じく接続の行だけが失敗する)。
- Windows のコマンドプロンプト (cmd.exe)・Windows PowerShell 5.1 で実際にコマンドラインを入力しての確認は行っていない
  (Windows の実機が無い)。PowerShell 7 の引数の渡し方は 2.2 で確認し、コマンドプロンプトで `'...'` が空白で分かれて届く形は、
  その形の引数を直接与えて確認した (2.1 の 04・30)。
