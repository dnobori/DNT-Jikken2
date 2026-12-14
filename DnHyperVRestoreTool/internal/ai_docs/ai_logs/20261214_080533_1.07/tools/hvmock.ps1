# 検証専用 (本体には含めない。開発時の検証記録として ai_logs に同梱)。PowerShell 7 で実行する。
# Hyper-V コマンドレットの最小限のモックの上で、RestoreCommand テキストの (4) 以降の行を「1 行ずつ貼り付けて実行」するのと同じ順序で実行し、
# 結果 (チェックポイントの木・各チェックポイントのディスク・現在の状態・ファイルの増減・各行のエラー/警告/表示) を JSON に出力する。
#
#   pwsh -NoProfile -File hvmock.ps1 -TxtPath <txt> -WorkDir <作業用の空ディレクトリ> -OutJson <json> -Scenario <シナリオ>
#
# シナリオ:
#   normal      (4)〜(12), (14) を 1 回ずつ実行 ((13) の WMI 操作は対象外)
#   twice       (14) の各行を 2 回ずつ続けて実行 (同じ行の貼り付けの重複)
#   rerun14     (14) 全体を 2 回実行 (セクションの貼り付けの重複)
#   failrestore 最初の Restore-VMSnapshot を失敗させて (14) を実行し、その後 (14) 全体をもう一度実行 (失敗からの回復)。
#               失敗の注入は 1 回目の (14) の実行の中だけ (v1.04。1 回目に戻る操作が無い木では注入しない。v1.04 の再実行は
#               現在の状態の行で 1 回戻るため、そこに注入すると「回復」の実行自体が失敗し、シナリオの意味が変わるため)
#   failcheckpoint 2 回目の Checkpoint-VM (ディスクの差し替えの直後) を失敗させて (14) を実行し、その後 (14) 全体をもう一度実行
#   partial     (14) を 2 つ目のチェックポイント作成の行まで実行してから、(14) 全体を実行 (途中までの貼り付けの後の全体の貼り付け)
#   running     VM を起動中にした状態で (14) を実行し (何も変更されないこと)、停止してから (14) 全体をもう一度実行
#   dup1        (14) の最初のチェックポイント作成の行 (New-RestoreCheckpoint または Checkpoint-VM) だけを 2 回実行
#   dup1block   (v1.00 形式用) 最初のチェックポイントのブロック (Switch-RestoreDisk ... Checkpoint-VM) を 2 回実行
#   mergerule   normal と同じ順序で、下の「ディスク結合の保留」の規則を有効にして実行 (v1.03)
#   rerun5      (v1.07) (4)〜(12) の後、(5) ネットワークの行をもう一度すべて実行してから (14) を実行 (セクションの貼り付けの重複)
#   -MergeRule  (スイッチ) 任意のシナリオで「ディスク結合の保留」の規則を有効にする (v1.03)
#   -StaleReads N   (v1.04) Restore-VMSnapshot の後、Get-VM の ParentSnapshotId (と ParentSnapshotName) が新しい位置を示さない「表示の遅れ」を
#               模す。戻る操作の後の N 回の Get-VM の読み取り、または Start-Sleep による合計 N 秒の経過の、どちらか早い方まで古い値を返す
#               (-1 は、次の Checkpoint-VM まで返し続ける)。既定 0 (遅れなし)。
#               v1.03 の出力を実機 (Windows Server 2022) で実行したときの結果 (戻った直後の Get-VM の位置の確認が失敗) を模したもの。
#   -StaleValue Previous|Null (v1.04) 遅れている間に返す値: 戻る前の位置 (既定) / 値なし ($null)
#   -StaleDrives    (v1.04) 遅れている間 (N 回の Get-VM の読み取りまで。-1 では無効) は、Get-VMHardDiskDrive -VM も戻る前のドライブ
#               (パス) を返す (表示がまとめて遅れる場合)。古いドライブの情報で Set-/Remove-VMHardDiskDrive を行うと、位置で実際の
#               ドライブを特定して操作する (位置にドライブが無ければエラー)。
#   -NoWmi      (v1.04) Get-WmiObject を失敗させる (WMI を使用できない環境)。既定では Get-WmiObject は、Msvm_VirtualSystemSettingData の
#               VM 本体の設定 (Realized。Parent = 派生元のチェックポイントのパス) とチェックポイントの設定を、常に最新の状態で返す。
#   (v1.04) Start-Sleep は実際には待たず、待った秒数を合計して記録する (表示の遅れの残りは、待った秒数だけ減る)。
#   -ListAnomaly Empty|Missing|Dup|Old|ParentNull (v1.05) Checkpoint-VM の後、Get-VMSnapshot が返す一覧が一時的に正しくない「一覧の乱れ」を
#               模す。v1.04 の出力を実機 (Windows Server 2022) で実行したときの結果 (チェックポイント 2 の作成の直後に、作成済みの
#               チェックポイント 1 を Get-VMSnapshot の一覧から Id で 1 個に特定できず、最後の確認では見つかった) を模したもの
#               (実機で一覧がどう乱れたか (欠けたのか重複したのか) は分からないため、次の 5 通りを用意する)。
#                 Empty      一覧が空
#                 Missing    最も新しいチェックポイントだけを返す (それより前のものが欠ける)
#                 Dup        各チェックポイントを 2 回ずつ返す (重複)
#                 Old        最も新しいチェックポイントを返さない (作成したものが一覧にまだ現れない)
#                 ParentNull 最も新しいチェックポイントの ParentSnapshotId (と ParentSnapshotName) を値なしで返す
#   -ListReads N    (v1.05) 一覧の乱れが続く長さ: Checkpoint-VM の後の N 回の Get-VMSnapshot の呼び出し、または Start-Sleep による合計 N 秒の
#               経過の、どちらか早い方まで (-1 は、次の Checkpoint-VM まで続く)。
#   -ListAfterRestore (v1.05) Restore-VMSnapshot の後にも同じ一覧の乱れを起こす (Empty / Missing / Dup のみ。Old / ParentNull は作成の後だけ)。
#   (v1.07) ネットワークアダプター: 各アダプターに Id (Microsoft:<VM の ID>\<GUID>) と識別子 (VirtualSystemIdentifiers) を持たせる。
#               Add-VMNetworkAdapter は新しい識別子 (ランダム) で作成する。Get-WmiObject は Msvm_VirtualSystemManagementService
#               (AddResourceSettings)・Msvm_SyntheticEthernetPortSettingData (InstanceID LIKE '%Default' の既定の設定。GetText で埋め込み形式の文字列)・
#               VM 本体の設定の GetRelated('Msvm_SyntheticEthernetPortSettingData') (合成アダプターの WMI の設定) を返し、[wmi] による
#               ジョブ (Msvm_ConcreteJob) の読み取りに対応する。同じ VM で識別子が重複する作成は失敗 (ReturnValue 32773) とする。
#               Connect-VMNetworkAdapter / Set-VMNetworkAdapter / Set-VMNetworkAdapterVlan は、渡されたアダプターを Id で特定して記録する
#               (見つからない・値なしはエラー)。結果の JSON の nics に、最後の各アダプターの状態を出力する。
#   -NicWmi Ok|Job|JobFail|JobPending|Fail|Throw|IgnoreVsi (v1.07) AddResourceSettings の動作: 成功 (既定) / 非同期 (4096。ジョブは 2 回の読み取りの間
#               実行中で、完了時に作成) / 非同期で失敗 (JobState 10) / 完了しない / 失敗 (ReturnValue 32768) / 例外 / 識別子を無視して新しい値で作成
#   -NicListDelay N (v1.07) WMI で作成したアダプターを、Get-VMNetworkAdapter の N 回の読み取りの間は返さない (表示の遅れ)
#   -NicIdMismatch  (v1.07) WMI の InstanceID を Get-VMNetworkAdapter の Id と異なる値にする (Id による対応付けができない場合)
#
# モックの動作 (実機の Hyper-V の動作を模したもの):
#   - ディスクは作業ディレクトリ内のダミーのファイル ($RestoredFiles の各ファイル。中身は意味の無い短い文字列)。
#   - Checkpoint-VM: 現在の各ディスクをチェックポイントに記録し、同じフォルダーに <元の名前>_<GUID>.avhdx を作成して現在のディスクにする。
#     同名のチェックポイントも作成できる (Hyper-V と同じ)。CheckpointType が Disabled なら失敗。
#   - Restore-VMSnapshot: -VMSnapshot は単一の VMSnapshot 型 (配列を渡すと型変換エラー)。現在の状態の .avhdx のうち、
#     チェックポイントが参照していないものを削除し (最悪のケースを想定: 復元したファイルであっても削除する)、
#     チェックポイントの各ディスクの子を作成して現在のディスクにする。
#   - Set-/Add-VMHardDiskDrive: 指定のファイルが無い・同じ VM の別の位置で使用中・位置が使用中 などはエラー。チェックポイントのドライブは変更不可。
#   - Get-VM / Get-VMSnapshot / Get-VMHardDiskDrive は毎回新しいオブジェクトを返す (古いオブジェクトのプロパティに依存する誤りを検出するため)。
#   - ディスク結合の保留 (MergeRule が有効な場合のみ。v1.03): チェックポイントが 1 つも無い VM に差分ディスク (.avhdx / .avhd) を
#     接続すると (Add-/Set-VMHardDiskDrive。接続自体は成功する)、その VM は「ディスク結合が保留中」になり、以後の
#     Set-/Remove-VMHardDiskDrive と Checkpoint-VM はすべて失敗する。v1.02 の出力を実機 (Windows Server 2022) で実行したときの
#     エラー (最初のディスクの差し替えで「ディスクを変更できません。ディスク結合が保留中です」) を、最も厳しい条件で模したもの
#     (実機で保留になる正確な条件は不明。v1.00 の実機の結果では、第 1 世代の VM でこの状態からの差し替えが成功している)。
param(
    [Parameter(Mandatory = $true)][string]$TxtPath,
    [Parameter(Mandatory = $true)][string]$WorkDir,
    [Parameter(Mandatory = $true)][string]$OutJson,
    [ValidateSet('normal', 'twice', 'rerun14', 'failrestore', 'failcheckpoint', 'partial', 'running', 'dup1', 'dup1block', 'mergerule', 'rerun5')][string]$Scenario = 'normal',
    [switch]$MergeRule,
    [int]$StaleReads = 0,
    [ValidateSet('Previous', 'Null')][string]$StaleValue = 'Previous',
    [switch]$StaleDrives,
    [switch]$NoWmi,
    [ValidateSet('None', 'Empty', 'Missing', 'Dup', 'Old', 'ParentNull')][string]$ListAnomaly = 'None',
    [int]$ListReads = 0,
    [switch]$ListAfterRestore,
    [ValidateSet('Ok', 'Job', 'JobFail', 'JobPending', 'Fail', 'Throw', 'IgnoreVsi')][string]$NicWmi = 'Ok',
    [int]$NicListDelay = 0,
    [switch]$NicIdMismatch
)
$ErrorActionPreference = 'Continue'
$WarningPreference = 'Continue'
$InformationPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'

class VirtualMachine {
    [guid]$Id
    [guid]$VMId
    [string]$Name
    [int]$Generation
    [string]$Version
    [string]$State = 'Off'
    [object]$ParentSnapshotId
    [string]$ParentSnapshotName
    [string]$CheckpointType
    [int]$ProcessorCount = 1
    [long]$MemoryStartup
    [bool]$DynamicMemoryEnabled
    [string]$AutomaticStartAction
    [string]$AutomaticStopAction
}
class VMSnapshot {
    [guid]$Id
    [string]$Name
    [object]$ParentSnapshotId
    [string]$ParentSnapshotName
    [datetime]$CreationTime
    [guid]$VMId
    [string]$VMName
    [string]$SnapshotType = 'Standard'
}
class HardDiskDrive {
    [string]$ControllerType
    [int]$ControllerNumber
    [int]$ControllerLocation
    [string]$Path
    [guid]$VMId
    [string]$VMName
    [object]$VMSnapshotId
    [string]$Name = 'Hard Drive'
}

$global:HV = @{
    VMs     = [System.Collections.Generic.List[object]]::new()
    Snaps   = [System.Collections.Generic.List[object]]::new()
    Tick    = 0
    FailRestore = 0
    CheckpointCalls = 0
    FailCheckpointAt = 0
    Deleted = [System.Collections.Generic.List[string]]::new()
    Notes   = [System.Collections.Generic.List[string]]::new()
    Calls   = [System.Collections.Generic.List[string]]::new()
    MergeRule = ($MergeRule.IsPresent -or $Scenario -eq 'mergerule')
    StaleReads = $StaleReads
    StaleValue = $StaleValue
    StaleDrives = $StaleDrives.IsPresent
    NoWmi   = $NoWmi.IsPresent
    GetVmReads = 0
    StaleHits = 0
    StaleDriveHits = 0
    Slept   = 0.0
    SleepCalls = 0
    WmiCalls = 0
    ListAnomaly = $ListAnomaly
    ListReads = $ListReads
    ListAfterRestore = $ListAfterRestore.IsPresent
    ListCalls = 0
    ListHits = 0
    NicWmi = $NicWmi
    NicListDelay = $NicListDelay
    NicIdMismatch = $NicIdMismatch.IsPresent
    NicAddCalls = 0
    Jobs = @{}
    JobReads = 0
}

# v1.07: [wmi] '<パス>' (System.Management.ManagementObject) をモックのジョブの読み取りに置き換える
class MockWmiObject {
    [string]$Path
    [int]$JobState
    [string]$ErrorDescription
    [int]$ErrorCode
    MockWmiObject([string]$p) {
        $this.Path = $p
        $global:HV.JobReads++
        $j = $global:HV.Jobs[$p]
        if ($null -eq $j) { throw "モック: [wmi] で未対応のパス $p" }
        if ($j.RunReads -ne 0) {
            if ($j.RunReads -gt 0) { $j.RunReads-- }
            $this.JobState = 4
            return
        }
        if ($j.Final -eq 7 -and $null -ne $j.OnComplete) { & $j.OnComplete; $j.OnComplete = $null }
        $this.JobState = $j.Final
        $this.ErrorDescription = $j.Error
        $this.ErrorCode = $(if ($j.Final -eq 7) { 0 } else { 32768 })
    }
}
$__ta = [psobject].Assembly.GetType('System.Management.Automation.TypeAccelerators')
[void]$__ta::Remove('wmi')
$__ta::Add('wmi', [MockWmiObject])

function global:HvNow { $global:HV.Tick++; return ([datetime]'2026-12-12T21:00:00').AddSeconds($global:HV.Tick) }
function global:HvVmRec($v) {
    $id = if ($v -is [guid]) { $v } elseif ($null -ne $v) { $v.Id } else { $null }
    $r = $global:HV.VMs | Where-Object { $_.Id -eq $id }
    if (-not $r) { throw "モック: VM が見つかりません (Id=$id)" }
    return $r
}
function global:HvSnapRec($id) {
    $s = $global:HV.Snaps | Where-Object { $_.Id -eq $id }
    if (-not $s) { throw "モック: チェックポイントが見つかりません (Id=$id)" }
    return $s
}
# v1.04: -Read (Get-VM による読み取り) の場合は、戻る操作の後の「表示の遅れ」(StaleReads / StaleValue) を反映する
function global:HvVmOut($r, [switch]$Read) {
    $o = [VirtualMachine]::new()
    $o.Id = $r.Id; $o.VMId = $r.Id; $o.Name = $r.Name; $o.Generation = $r.Generation; $o.Version = $r.Version
    $shown = $r.ParentSnapshotId
    if ($Read) {
        $global:HV.GetVmReads++
        if ($r.PSObject.Properties['StaleLeft'] -and $r.StaleLeft -ne 0) {
            $shown = if ($global:HV.StaleValue -eq 'Null') { $null } else { $r.StalePrev }
            $global:HV.StaleHits++
            if ($r.StaleLeft -gt 0) { $r.StaleLeft-- }
        }
    }
    $o.ParentSnapshotId = $shown
    $o.ParentSnapshotName = if ($null -ne $shown) { (HvSnapRec $shown).Name } else { $null }
    $o.CheckpointType = $r.CheckpointType
    if ($r.PSObject.Properties['State']) { $o.State = $r.State }
    return $o
}
function global:HvSnapOut($s, [switch]$NoParent) {
    $o = [VMSnapshot]::new()
    $o.Id = $s.Id; $o.Name = $s.Name; $o.ParentSnapshotId = $(if ($NoParent) { $null } else { $s.ParentSnapshotId })
    $o.ParentSnapshotName = if ($null -ne $o.ParentSnapshotId) { (HvSnapRec $s.ParentSnapshotId).Name } else { $null }
    $o.CreationTime = $s.CreationTime; $o.VMId = $s.VMId; $o.VMName = (HvVmRec $s.VMId).Name
    return $o
}
function global:HvDriveOut($vmId, $d, $snapId) {
    $o = [HardDiskDrive]::new()
    $o.ControllerType = $d.Type; $o.ControllerNumber = $d.Num; $o.ControllerLocation = $d.Loc; $o.Path = $d.Path
    $o.VMId = $vmId; $o.VMName = (HvVmRec $vmId).Name; $o.VMSnapshotId = $snapId
    return $o
}
function global:HvMatch($d, $type, $num, $loc) {
    if ($type -and $d.Type -ne $type) { return $false }
    if ($null -ne $num -and $num -ge 0 -and $d.Num -ne $num) { return $false }
    if ($null -ne $loc -and $loc -ge 0 -and $d.Loc -ne $loc) { return $false }
    return $true
}
function global:HvNewAuto([string]$parent) {
    $dir = [IO.Path]::GetDirectoryName($parent)
    $ext = [IO.Path]::GetExtension($parent).ToLowerInvariant()
    $stem = [IO.Path]::GetFileNameWithoutExtension($parent) -replace '_[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$', ''
    $newExt = if ($ext -eq '.vhd' -or $ext -eq '.avhd') { '.avhd' } else { '.avhdx' }
    $p = Join-Path $dir ($stem + '_' + [guid]::NewGuid().ToString().ToUpperInvariant() + $newExt)
    [IO.File]::WriteAllText($p, 'auto child of ' + [IO.Path]::GetFileName($parent))
    return $p
}
function global:HvSnapRefs($r) {
    return @($global:HV.Snaps | Where-Object { $_.VMId -eq $r.Id } | ForEach-Object { $_.Drives } | ForEach-Object { $_.Path })
}
function global:HvCheckAttachable($r, [string]$path, $self) {
    if (-not $path) { throw 'モック: Path が指定されていません' }
    if (-not (Test-Path -LiteralPath $path)) { throw "モック: ファイルが見つかりません: $path" }
    foreach ($d in $r.Drives) { if ($d -ne $self -and $d.Path -eq $path) { throw "モック: ファイルは同じ VM の別の位置で使用中です: $path" } }
    if ((HvSnapRefs $r) -contains $path) { $global:HV.Notes.Add('チェックポイントが参照中のファイルを現在のディスクとして接続: ' + [IO.Path]::GetFileName($path)) }
}
# ディスク結合の保留 (MergeRule): チェックポイントの無い VM に差分ディスクを接続したら保留にする
function global:HvMergeRuleAfterAttach($r, [string]$path) {
    if (-not $global:HV.MergeRule) { return }
    $e = [IO.Path]::GetExtension($path).ToLowerInvariant()
    if (($e -eq '.avhdx' -or $e -eq '.avhd') -and @($global:HV.Snaps | Where-Object { $_.VMId -eq $r.Id }).Count -eq 0) {
        if (-not $r.PSObject.Properties['MergePending']) { $r | Add-Member -NotePropertyName MergePending -NotePropertyValue $null -Force }
        if (-not $r.MergePending) { $r.MergePending = [IO.Path]::GetFileName($path); $global:HV.Calls.Add('MergePending ' + [IO.Path]::GetFileName($path)) }
    }
}
function global:HvMergeRuleCheck($r, [string]$what) {
    if (-not $global:HV.MergeRule) { return }
    if ($r.PSObject.Properties['MergePending'] -and $r.MergePending) {
        throw ('モック: ディスクを変更できません。ディスク結合が保留中です。' + $what + "仮想マシン '" + $r.Name + "' のディスク結合が保留中です (仮想マシン ID " + $r.Id.ToString().ToUpperInvariant() + ')。結合が終了してから再試行してください。(チェックポイントの無い VM に差分ディスク ' + $r.MergePending + ' が接続されたため)')
    }
}
function global:HvSlotBusy($r, $type, $num, $loc, $self) {
    foreach ($d in $r.Drives) { if ($d -ne $self -and $d.Type -eq $type -and $d.Num -eq $num -and $d.Loc -eq $loc) { return $true } }
    foreach ($d in $r.Dvds) { if ($d -ne $self -and $d.Type -eq $type -and $d.Num -eq $num -and $d.Loc -eq $loc) { return $true } }
    return $false
}
function global:HvCheckSlot($r, $type, $num, $loc) {
    if ($type -eq 'IDE') {
        if ($r.Generation -eq 2) { throw 'モック: 第 2 世代 VM には IDE コントローラがありません' }
        if ($num -lt 0 -or $num -gt 1 -or $loc -lt 0 -or $loc -gt 1) { throw "モック: IDE の位置が不正です ($num`:$loc)" }
    } elseif ($type -eq 'SCSI') {
        if ($num -lt 0 -or $num -ge $r.ScsiCount) { throw "モック: SCSI コントローラ $num がありません (コントローラ数 $($r.ScsiCount))" }
        if ($loc -lt 0 -or $loc -gt 63) { throw "モック: SCSI の位置が不正です ($loc)" }
    } else { throw "モック: 未対応のコントローラ種別 $type" }
}

# ---- VM ----
function global:New-VM {
    [CmdletBinding()]
    param([Parameter(Position = 0)][string]$Name, [long]$MemoryStartupBytes, [int16]$Generation = 1, [string]$Version, [switch]$NoVHD,
          [string]$Path, [string]$BootDevice, [string]$SwitchName, [string]$VHDPath, [long]$NewVHDSizeBytes, [string]$NewVHDPath, [switch]$Prerelease, [switch]$Force, [switch]$AsJob)
    $global:HV.Calls.Add('New-VM')
    $r = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name; Generation = [int]$Generation; Version = $Version; ParentSnapshotId = $null
        Drives = [System.Collections.Generic.List[object]]::new(); Dvds = [System.Collections.Generic.List[object]]::new()
        Nics = [System.Collections.Generic.List[object]]::new(); ScsiCount = 1; CheckpointType = 'Production' }
    if ($Generation -eq 1) { $r.Dvds.Add([pscustomobject]@{ Type = 'IDE'; Num = 1; Loc = 0 }) }
    $r.Nics.Add((HvNewNic $r 'Network Adapter' $false '' ('{' + [guid]::NewGuid().ToString() + '}')))
    $global:HV.VMs.Add($r)
    return (HvVmOut $r)
}
function global:Get-VM {
    [CmdletBinding(DefaultParameterSetName = 'Name')]
    param([Parameter(ParameterSetName = 'Name', Position = 0)][string[]]$Name, [Parameter(ParameterSetName = 'Id', Mandatory = $true)][guid]$Id, [string[]]$ComputerName)
    if ($PSCmdlet.ParameterSetName -eq 'Id') {
        $r = $global:HV.VMs | Where-Object { $_.Id -eq $Id }
        if (-not $r) { Write-Error "モック Get-VM: Id $Id の VM が見つかりません"; return }
        return (HvVmOut $r -Read)
    }
    foreach ($r in $global:HV.VMs) { if (-not $Name -or ($Name | Where-Object { $r.Name -like $_ })) { HvVmOut $r -Read } }
}
function global:Set-VM {
    # 主要な引数のみを解釈する (CheckpointType)
    $global:HV.Calls.Add('Set-VM')
    for ($i = 0; $i -lt $args.Count; $i++) {
        if ("$($args[$i])" -eq '-CheckpointType') { $r = $null; for ($j = 0; $j -lt $args.Count; $j++) { if ("$($args[$j])" -eq '-VM') { $r = HvVmRec $args[$j + 1] } }; if ($r) { $r.CheckpointType = "$($args[$i + 1])" } }
    }
}

# ---- ディスク / コントローラ ----
function global:Get-VMScsiController {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object]$VM, [int]$ControllerNumber = -1)
    $r = HvVmRec $VM
    for ($i = 0; $i -lt $r.ScsiCount; $i++) { if ($ControllerNumber -lt 0 -or $i -eq $ControllerNumber) { [pscustomobject]@{ VMId = $r.Id; ControllerNumber = $i; Name = 'SCSI Controller' } } }
}
function global:Add-VMScsiController {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object]$VM, [switch]$Passthru)
    $r = HvVmRec $VM
    if ($r.ScsiCount -ge 4) { throw 'モック: SCSI コントローラは 4 個までです' }
    $r.ScsiCount++
}
function global:Get-VMHardDiskDrive {
    [CmdletBinding(DefaultParameterSetName = 'VM')]
    param([Parameter(ParameterSetName = 'VM', Mandatory = $true, Position = 0)][object[]]$VM,
          [Parameter(ParameterSetName = 'Snapshot', Mandatory = $true, ValueFromPipeline = $true)][VMSnapshot]$VMSnapshot,
          [string]$ControllerType, [object]$ControllerNumber = -1, [object]$ControllerLocation = -1)
    process {
        if ($PSCmdlet.ParameterSetName -eq 'Snapshot') {
            $s = HvSnapRec $VMSnapshot.Id
            foreach ($d in $s.Drives) { if (HvMatch $d $ControllerType ([int]$ControllerNumber) ([int]$ControllerLocation)) { HvDriveOut $s.VMId $d $s.Id } }
        } else {
            foreach ($v in $VM) {
                $r = HvVmRec $v
                # v1.04: 表示の遅れ (-StaleDrives) の間は、戻る前のドライブ (パス) を返す
                $list = $r.Drives
                if ($global:HV.StaleDrives -and $r.PSObject.Properties['StaleLeft'] -and $r.StaleLeft -gt 0) { $list = $r.StaleDriveList; $global:HV.StaleDriveHits++ }
                foreach ($d in $list) { if (HvMatch $d $ControllerType ([int]$ControllerNumber) ([int]$ControllerLocation)) { HvDriveOut $r.Id $d $null } }
            }
        }
    }
}
function global:Add-VMHardDiskDrive {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true, Position = 0)][object[]]$VM, [string]$ControllerType = 'IDE', [int]$ControllerNumber = -1, [int]$ControllerLocation = -1,
          [string]$Path, [switch]$Passthru, [object]$DiskNumber, [switch]$AllowUnverifiedPaths, [object]$MaximumIOPS, [object]$MinimumIOPS, [object]$SupportPersistentReservations)
    $r = HvVmRec $VM[0]
    $type = $ControllerType.ToUpperInvariant()
    HvCheckSlot $r $type $ControllerNumber $ControllerLocation
    if (HvSlotBusy $r $type $ControllerNumber $ControllerLocation $null) { throw "モック: $type $ControllerNumber`:$ControllerLocation は使用中です" }
    HvCheckAttachable $r $Path $null
    $d = [pscustomobject]@{ Type = $type; Num = $ControllerNumber; Loc = $ControllerLocation; Path = $Path }
    $r.Drives.Add($d)
    HvMergeRuleAfterAttach $r $Path
    if ($Passthru) { return (HvDriveOut $r.Id $d $null) }
}
function global:Set-VMHardDiskDrive {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true, Position = 0, ValueFromPipeline = $true)][HardDiskDrive[]]$VMHardDiskDrive, [string]$Path, [switch]$Passthru)
    process {
        foreach ($h in $VMHardDiskDrive) {
            if ($null -ne $h.VMSnapshotId) { throw 'モック: チェックポイントのドライブは変更できません' }
            $r = HvVmRec $h.VMId
            $d = $r.Drives | Where-Object { $_.Type -eq $h.ControllerType -and $_.Num -eq $h.ControllerNumber -and $_.Loc -eq $h.ControllerLocation }
            if (-not $d) { throw 'モック: ドライブが見つかりません' }
            HvMergeRuleCheck $r ("ディスクを '" + $d.Path + "' に変更できません。")
            if ($Path) { HvCheckAttachable $r $Path $d; $d.Path = $Path; HvMergeRuleAfterAttach $r $Path }
            if ($Passthru) { HvDriveOut $r.Id $d $null }
        }
    }
}
function global:Remove-VMHardDiskDrive {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true, Position = 0, ValueFromPipeline = $true)][HardDiskDrive[]]$VMHardDiskDrive, [switch]$Passthru)
    process {
        foreach ($h in $VMHardDiskDrive) {
            if ($null -ne $h.VMSnapshotId) { throw 'モック: チェックポイントのドライブは削除できません' }
            $r = HvVmRec $h.VMId
            $d = $r.Drives | Where-Object { $_.Type -eq $h.ControllerType -and $_.Num -eq $h.ControllerNumber -and $_.Loc -eq $h.ControllerLocation }
            if (-not $d) { throw 'モック: ドライブが見つかりません' }
            HvMergeRuleCheck $r ("ディスク '" + $d.Path + "' を削除できません。")
            [void]$r.Drives.Remove($d)
        }
    }
}
function global:Get-VMDvdDrive {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object]$VM)
    $r = HvVmRec $VM
    foreach ($d in @($r.Dvds)) { [pscustomobject]@{ VMId = $r.Id; ControllerType = $d.Type; ControllerNumber = $d.Num; ControllerLocation = $d.Loc } }
}
function global:Remove-VMDvdDrive {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0, ValueFromPipeline = $true)][object[]]$VMDvdDrive)
    process { foreach ($x in $VMDvdDrive) { $r = HvVmRec $x.VMId; $d = $r.Dvds | Where-Object { $_.Type -eq $x.ControllerType -and $_.Num -eq $x.ControllerNumber -and $_.Loc -eq $x.ControllerLocation }; [void]$r.Dvds.Remove($d) } }
}
function global:Add-VMDvdDrive {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object]$VM, [string]$ControllerType, [int]$ControllerNumber = -1, [int]$ControllerLocation = -1, [string]$Path, [switch]$Passthru)
    $r = HvVmRec $VM
    $type = if ($ControllerType) { $ControllerType.ToUpperInvariant() } elseif ($r.Generation -eq 2) { 'SCSI' } else { 'IDE' }
    HvCheckSlot $r $type $ControllerNumber $ControllerLocation
    if (HvSlotBusy $r $type $ControllerNumber $ControllerLocation $null) { throw "モック: $type $ControllerNumber`:$ControllerLocation は使用中です (DVD)" }
    $d = [pscustomobject]@{ Type = $type; Num = $ControllerNumber; Loc = $ControllerLocation }
    $r.Dvds.Add($d)
    if ($Passthru) { return [pscustomobject]@{ VMId = $r.Id; ControllerType = $type; ControllerNumber = $ControllerNumber; ControllerLocation = $ControllerLocation } }
}
function global:Test-VHD {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][string[]]$Path)
    foreach ($p in $Path) { if (Test-Path -LiteralPath $p) { $true } else { Write-Error "モック Test-VHD: ファイルが見つかりません: $p" } }
}
function global:Get-VHD {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][string[]]$Path)
    foreach ($p in $Path) { if (Test-Path -LiteralPath $p) { [pscustomobject]@{ Path = $p; VhdFormat = 'VHDX'; VhdType = 'Dynamic'; Size = 0; FileSize = 0; LogicalSectorSize = 512; PhysicalSectorSize = 4096; ParentPath = '' } } else { Write-Error "モック Get-VHD: ファイルが見つかりません: $p" } }
}

# ---- チェックポイント ----
function global:Get-VMSnapshot {
    [CmdletBinding(DefaultParameterSetName = 'VMName')]
    param([Parameter(ParameterSetName = 'VMName', Position = 0)][string[]]$VMName,
          [Parameter(ParameterSetName = 'VM', Mandatory = $true, Position = 0, ValueFromPipeline = $true)][object[]]$VM,
          [Parameter(Position = 1)][string]$Name, [string]$SnapshotType)
    process {
        $ids = @()
        if ($PSCmdlet.ParameterSetName -eq 'VM') { $ids = @($VM | ForEach-Object { (HvVmRec $_).Id }) }
        else { $ids = @($global:HV.VMs | Where-Object { $__vr = $_; -not $VMName -or ($VMName | Where-Object { $__vr.Name -like $_ }) } | ForEach-Object { $_.Id }) }
        foreach ($id in $ids) {
            $r = HvVmRec $id
            $global:HV.ListCalls++
            $list = @($global:HV.Snaps | Where-Object { $_.VMId -eq $id })
            $noParentId = $null
            # v1.05: 一覧の乱れ (-ListAnomaly)。乱れている間の呼び出しごとに残りを 1 減らす (-1 は次の Checkpoint-VM まで)
            if ($r.PSObject.Properties['ListLeft'] -and $r.ListLeft -ne 0) {
                $global:HV.ListHits++
                switch ($r.ListMode) {
                    'Empty' { $list = @() }
                    'Missing' { $list = @($list | Where-Object { $_.Id -eq $r.ListNewest }) }
                    'Dup' { $list = @($list | ForEach-Object { $_; $_ }) }
                    'Old' { $list = @($list | Where-Object { $_.Id -ne $r.ListNewest }) }
                    'ParentNull' { $noParentId = $r.ListNewest }
                }
                if ($r.ListLeft -gt 0) { $r.ListLeft-- }
            }
            foreach ($s in $list) { if (-not $Name -or $s.Name -like $Name) { if ($null -ne $noParentId -and $s.Id -eq $noParentId) { HvSnapOut $s -NoParent } else { HvSnapOut $s } } }
        }
    }
}
# v1.05: 一覧の乱れを始める (Checkpoint-VM の後、-ListAfterRestore なら Restore-VMSnapshot の後も)
function global:HvListAnomalyStart($r, [string]$after, $newest) {
    if ($global:HV.ListAnomaly -eq 'None' -or $global:HV.ListReads -eq 0) { return }
    if ($after -eq 'restore' -and (-not $global:HV.ListAfterRestore -or @('Old', 'ParentNull') -contains $global:HV.ListAnomaly)) { return }
    foreach ($k in 'ListLeft', 'ListMode', 'ListNewest') { if (-not $r.PSObject.Properties[$k]) { $r | Add-Member -NotePropertyName $k -NotePropertyValue $null -Force } }
    $r.ListLeft = $global:HV.ListReads
    $r.ListMode = $global:HV.ListAnomaly
    if ($null -ne $newest) { $r.ListNewest = $newest }
    $global:HV.Calls.Add('ListAnomalyStart ' + $after + ' ' + $global:HV.ListAnomaly + ' ' + $global:HV.ListReads)
}
function global:Checkpoint-VM {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true, Position = 0, ValueFromPipeline = $true)][object[]]$VM, [Parameter(Position = 1)][string]$SnapshotName, [switch]$Passthru, [switch]$AsJob)
    process {
        foreach ($v in $VM) {
            $r = HvVmRec $v
            $global:HV.Calls.Add('Checkpoint-VM ' + $SnapshotName)
            $global:HV.CheckpointCalls++
            if ($global:HV.FailCheckpointAt -gt 0 -and $global:HV.CheckpointCalls -eq $global:HV.FailCheckpointAt) { throw 'モック: 注入した Checkpoint-VM の失敗 (何も変更していません)' }
            if ($r.CheckpointType -eq 'Disabled') { throw 'モック: チェックポイントは無効に設定されています' }
            HvMergeRuleCheck $r 'チェックポイントを作成できません。'
            foreach ($d in $r.Drives) { if (-not (Test-Path -LiteralPath $d.Path)) { throw "モック Checkpoint-VM: ディスクがありません: $($d.Path)" } }
            $id = [guid]::NewGuid()
            $s = [pscustomobject]@{ Id = $id; Name = $(if ($SnapshotName) { $SnapshotName } else { $r.Name + ' - (auto)' }); ParentSnapshotId = $r.ParentSnapshotId; VMId = $r.Id; CreationTime = (HvNow)
                Drives = @($r.Drives | ForEach-Object { [pscustomobject]@{ Type = $_.Type; Num = $_.Num; Loc = $_.Loc; Path = $_.Path } }) }
            foreach ($d in $r.Drives) { $d.Path = HvNewAuto $d.Path }
            $global:HV.Snaps.Add($s)
            $r.ParentSnapshotId = $id
            # v1.04: Checkpoint-VM の後は表示が最新になる (実機の v1.03 の結果: 作成直後の Get-VM の位置は正しかった)
            if ($r.PSObject.Properties['StaleLeft']) { $r.StaleLeft = 0 }
            # v1.05: 作成の後の一覧の乱れ (-1 で続いていたものも、ここで新しく始まる)
            HvListAnomalyStart $r 'checkpoint' $id
            if ($Passthru) { HvSnapOut $s }
        }
    }
}
function global:Restore-VMSnapshot {
    [CmdletBinding(SupportsShouldProcess = $true, DefaultParameterSetName = 'Snapshot')]
    param([Parameter(ParameterSetName = 'Snapshot', Mandatory = $true, Position = 0, ValueFromPipeline = $true)][VMSnapshot]$VMSnapshot,
          [Parameter(ParameterSetName = 'Name', Mandatory = $true)][string]$Name, [Parameter(ParameterSetName = 'Name')][object]$VM,
          [switch]$Passthru, [switch]$AsJob)
    process {
        $global:HV.Calls.Add('Restore-VMSnapshot ' + $VMSnapshot.Name)
        if ($global:HV.FailRestore -gt 0) { $global:HV.FailRestore--; throw 'モック: 注入した Restore-VMSnapshot の失敗 (何も変更していません)' }
        $s = HvSnapRec $VMSnapshot.Id
        $r = HvVmRec $s.VMId
        $prev = $r.ParentSnapshotId
        $prevDrives = @($r.Drives | ForEach-Object { [pscustomobject]@{ Type = $_.Type; Num = $_.Num; Loc = $_.Loc; Path = $_.Path } })
        $refs = HvSnapRefs $r
        foreach ($d in $r.Drives) {
            $e = [IO.Path]::GetExtension($d.Path).ToLowerInvariant()
            if (($e -eq '.avhdx' -or $e -eq '.avhd') -and $refs -notcontains $d.Path) { Remove-Item -LiteralPath $d.Path -ErrorAction SilentlyContinue; $global:HV.Deleted.Add([IO.Path]::GetFileName($d.Path)) }
        }
        $r.Drives.Clear()
        foreach ($d in $s.Drives) { $r.Drives.Add([pscustomobject]@{ Type = $d.Type; Num = $d.Num; Loc = $d.Loc; Path = (HvNewAuto $d.Path) }) }
        $r.ParentSnapshotId = $s.Id
        # v1.04: 表示の遅れ。遅れている途中でもう一度戻った場合は、表示は最初の戻る操作の前のまま (回数だけ数え直す)
        if ($global:HV.StaleReads -ne 0) {
            foreach ($k in 'StaleLeft', 'StalePrev', 'StaleDriveList') { if (-not $r.PSObject.Properties[$k]) { $r | Add-Member -NotePropertyName $k -NotePropertyValue $null -Force } }
            if (-not $r.StaleLeft) { $r.StalePrev = $prev; $r.StaleDriveList = $prevDrives }
            $r.StaleLeft = $global:HV.StaleReads
            $global:HV.Calls.Add('StaleStart ' + $global:HV.StaleReads)
        }
        # v1.05: 戻る操作の後の一覧の乱れ (-ListAfterRestore)
        HvListAnomalyStart $r 'restore' $null
    }
}

# ---- v1.04: Start-Sleep (実際には待たない) と WMI (Msvm_VirtualSystemSettingData のみ) ----
function global:Start-Sleep {
    [CmdletBinding()] param([Parameter(Position = 0)][double]$Seconds, [int]$Milliseconds)
    $global:HV.SleepCalls++
    $sec = $(if ($Milliseconds) { $Milliseconds / 1000.0 } else { $Seconds })
    $global:HV.Slept += $sec
    # 表示の遅れは時間でも解消する (-StaleReads N は「N 回の読み取りか N 秒の、早い方」。-1 は次の Checkpoint-VM まで)
    foreach ($r in $global:HV.VMs) {
        if ($r.PSObject.Properties['StaleLeft'] -and $r.StaleLeft -gt 0) { $r.StaleLeft = [Math]::Max(0, $r.StaleLeft - [int][Math]::Ceiling($sec)) }
        # v1.05: 一覧の乱れも時間で解消する (-ListReads N は「N 回の呼び出しか N 秒の、早い方」)
        if ($r.PSObject.Properties['ListLeft'] -and $r.ListLeft -gt 0) { $r.ListLeft = [Math]::Max(0, $r.ListLeft - [int][Math]::Ceiling($sec)) }
    }
}
function global:Get-WmiObject {
    [CmdletBinding()] param([string]$Namespace, [Alias('ClassName')][Parameter(Position = 0)][string]$Class, [string]$Filter)
    $global:HV.WmiCalls++
    $global:HV.Calls.Add('Get-WmiObject ' + $Class)
    if ($global:HV.NoWmi) { throw 'モック: WMI を使用できません (注入した失敗)' }
    if ($Namespace -ne 'root\virtualization\v2') { throw "モック: 未対応の名前空間 $Namespace" }
    if ($Class -eq 'Msvm_VirtualSystemManagementService') {
        if ($Filter) { throw "モック: 未対応のフィルター $Filter" }
        $o = [pscustomobject]@{ ElementName = 'Hyper-V Virtual System Management Service' }
        $o | Add-Member -MemberType ScriptMethod -Name AddResourceSettings -Value { param($Affected, $Settings) HvAddResourceSettings $Affected $Settings }
        return $o
    }
    if ($Class -eq 'Msvm_SyntheticEthernetPortSettingData') {
        if ($Filter -ne "InstanceID LIKE '%Default'") { throw "モック: 未対応のフィルター $Filter" }
        $o = [pscustomobject]@{ InstanceID = 'Microsoft:Definition\6A45335D-4C3A-44B7-B61F-C9808BBDF8ED\Default'; ElementName = 'Network Adapter'; ResourceType = 10
            ResourceSubType = 'Microsoft:Hyper-V:Synthetic Ethernet Port'; VirtualSystemIdentifiers = $null; StaticMacAddress = $false; Address = '' }
        $o | Add-Member -MemberType ScriptMethod -Name GetText -Value { param($Format)
            if ($Format -ne 1 -and $Format -ne 2) { throw "モック: 未対応の形式 $Format" }
            'MOCK-EMBEDDED-INSTANCE:' + (@{ ElementName = $this.ElementName; VirtualSystemIdentifiers = $this.VirtualSystemIdentifiers; StaticMacAddress = $this.StaticMacAddress; Address = $this.Address; ResourceSubType = $this.ResourceSubType } | ConvertTo-Json -Compress -Depth 3) }
        return $o
    }
    if ($Class -ne 'Msvm_VirtualSystemSettingData') { throw "モック: 未対応のクラス $Class" }
    $path = { param($id) if ($null -eq $id) { $null } else { '\\MOCKHOST\root\virtualization\v2:Msvm_VirtualSystemSettingData.InstanceID="Microsoft:' + ([guid]$id).ToString().ToUpperInvariant() + '"' } }
    foreach ($r in $global:HV.VMs) {
        $o = [pscustomobject]@{ InstanceID = 'Microsoft:' + $r.Id.ToString().ToUpperInvariant(); VirtualSystemIdentifier = $r.Id.ToString().ToUpperInvariant(); VirtualSystemType = 'Microsoft:Hyper-V:System:Realized'; ElementName = $r.Name; Parent = (& $path $r.ParentSnapshotId); MockVmId = $r.Id }
        # v1.07: VM 本体の設定に関連付けられた合成アダプターの設定 (呼び出しのたびに現在の状態を返す)
        $o | Add-Member -MemberType ScriptMethod -Name GetRelated -Value { param($RelatedClass)
            if ($RelatedClass -ne 'Msvm_SyntheticEthernetPortSettingData') { throw "モック: GetRelated の未対応のクラス $RelatedClass" }
            $vr = HvVmRec $this.MockVmId
            foreach ($n in @($vr.Nics | Where-Object { -not $_.IsLegacy })) { HvNicWmiOut $n } }
        $o
        foreach ($s in @($global:HV.Snaps | Where-Object { $_.VMId -eq $r.Id })) {
            [pscustomobject]@{ InstanceID = 'Microsoft:' + $s.Id.ToString().ToUpperInvariant(); VirtualSystemIdentifier = $r.Id.ToString().ToUpperInvariant(); VirtualSystemType = 'Microsoft:Hyper-V:Snapshot:Realized'; ElementName = $s.Name; Parent = (& $path $s.ParentSnapshotId) }
        }
    }
}

# ---- v1.07: ネットワークアダプター (識別子 = VirtualSystemIdentifiers を持つ) ----
function global:HvNewNic($r, [string]$Name, [bool]$Legacy, [string]$Mac, [string]$Vsi) {
    $static = [bool]$Mac
    return [pscustomobject]@{ Id = 'Microsoft:' + $r.Id.ToString().ToUpperInvariant() + '\' + [guid]::NewGuid().ToString().ToUpperInvariant(); VMId = $r.Id; Name = $Name; IsLegacy = $Legacy
        MacAddress = $(if ($static) { $Mac.ToUpperInvariant() } else { '000000000000' }); DynamicMacAddressEnabled = -not $static; Vsi = $Vsi; SwitchName = $null
        MacSpoofing = $null; DeviceNaming = $null; Vlan = $null; Hidden = 0; Via = '' }
}
function global:HvNicWmiOut($n) {
    $iid = $n.Id; if ($global:HV.NicIdMismatch) { $iid = $n.Id + '\Mock' }
    [pscustomobject]@{ InstanceID = $iid; ElementName = $n.Name; VirtualSystemIdentifiers = @($n.Vsi); Address = $n.MacAddress; StaticMacAddress = -not $n.DynamicMacAddressEnabled; ResourceSubType = 'Microsoft:Hyper-V:Synthetic Ethernet Port' }
}
function global:HvNicOut($n) {
    [pscustomobject]@{ PSTypeName = 'MockVMNetworkAdapter'; VMId = $n.VMId; Id = $n.Id; Name = $n.Name; IsLegacy = $n.IsLegacy; MacAddress = $n.MacAddress; DynamicMacAddressEnabled = $n.DynamicMacAddressEnabled; SwitchName = $n.SwitchName }
}
function global:HvNicRec($a) {
    if ($null -eq $a) { throw 'モック: ネットワークアダプターが値なしです' }
    if (-not $a.PSObject.Properties['Id'] -or -not $a.PSObject.Properties['VMId']) { throw ('モック: ネットワークアダプターではありません: ' + $a) }
    $r = HvVmRec $a.VMId
    $n = @($r.Nics | Where-Object { $_.Id -eq $a.Id })
    if ($n.Count -ne 1) { throw ('モック: ネットワークアダプターが見つかりません (Id=' + $a.Id + ')') }
    return $n[0]
}
function global:HvAddResourceSettings($Affected, $Settings) {
    $global:HV.NicAddCalls++
    $global:HV.Calls.Add('AddResourceSettings ' + $global:HV.NicWmi)
    if ($null -eq $Affected -or -not $Affected.PSObject.Properties['MockVmId'] -or $Affected.VirtualSystemType -ne 'Microsoft:Hyper-V:System:Realized') { throw 'モック: AffectedConfiguration が VM 本体の設定ではありません' }
    $r = HvVmRec $Affected.MockVmId
    $txt = @($Settings)
    if ($txt.Count -ne 1 -or -not ([string]$txt[0]).StartsWith('MOCK-EMBEDDED-INSTANCE:')) { throw ('モック: ResourceSettings が埋め込み形式の文字列 1 個ではありません: ' + $Settings) }
    $p = ([string]$txt[0]).Substring(23) | ConvertFrom-Json
    $vsi = @($p.VirtualSystemIdentifiers)
    if ($vsi.Count -ne 1 -or [string]$vsi[0] -notmatch '^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$') { throw ('モック: VirtualSystemIdentifiers が {GUID} 1 個ではありません: ' + ($vsi -join ',')) }
    if ($p.ResourceSubType -ne 'Microsoft:Hyper-V:Synthetic Ethernet Port') { throw 'モック: ResourceSubType が合成アダプターではありません' }
    $mac = ''
    if ($p.StaticMacAddress -eq $true) { if ([string]$p.Address -notmatch '^[0-9A-Fa-f]{12}$') { throw ('モック: Address が 12 桁の 16 進ではありません: ' + $p.Address) }; $mac = [string]$p.Address }
    elseif ($p.StaticMacAddress -ne $false) { throw ('モック: StaticMacAddress が真偽値ではありません: ' + $p.StaticMacAddress) }
    $mode = $global:HV.NicWmi
    if ($mode -eq 'Throw') { throw 'モック: AddResourceSettings の例外 (注入した失敗)' }
    if ($mode -eq 'Fail') { return [pscustomobject]@{ ReturnValue = 32768; Job = $null; ResultingResourceSettings = $null } }
    $want = [string]$vsi[0]
    if ($mode -eq 'IgnoreVsi') { $want = '{' + [guid]::NewGuid().ToString() + '}' }
    if (@($r.Nics | Where-Object { -not $_.IsLegacy -and ([string]$_.Vsi).ToLowerInvariant() -eq $want.ToLowerInvariant() }).Count -gt 0) {
        $global:HV.Notes.Add('識別子が重複するアダプターの作成 (Hyper-V は拒否する想定): ' + $want)
        return [pscustomobject]@{ ReturnValue = 32773; Job = $null; ResultingResourceSettings = $null }
    }
    $n = HvNewNic $r ([string]$p.ElementName) $false $mac $want
    $n.Hidden = $global:HV.NicListDelay
    $n.Via = 'wmi'
    $rp = '\\MOCKHOST\root\virtualization\v2:Msvm_SyntheticEthernetPortSettingData.InstanceID="' + $n.Id.Replace('\', '\\') + '"'
    if ($mode -eq 'Ok' -or $mode -eq 'IgnoreVsi') { $r.Nics.Add($n); return [pscustomobject]@{ ReturnValue = 0; Job = $null; ResultingResourceSettings = @($rp) } }
    $jp = '\\MOCKHOST\root\virtualization\v2:Msvm_ConcreteJob.InstanceID="' + [guid]::NewGuid().ToString().ToUpperInvariant() + '"'
    $job = [pscustomobject]@{ RunReads = 2; Final = 7; Error = ''; OnComplete = $null }
    if ($mode -eq 'Job') { $vr = $r; $nn = $n; $job.OnComplete = { $vr.Nics.Add($nn) }.GetNewClosure() }
    elseif ($mode -eq 'JobFail') { $job.Final = 10; $job.Error = 'モック: ジョブの失敗 (注入した失敗)' }
    elseif ($mode -eq 'JobPending') { $job.RunReads = -1 }
    $global:HV.Jobs[$jp] = $job
    return [pscustomobject]@{ ReturnValue = 4096; Job = $jp; ResultingResourceSettings = $null }
}

# ---- その他 (動作に関係しないものは何もしない) ----
function global:Get-VMNetworkAdapter {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object]$VM, [string]$Name)
    $r = HvVmRec $VM
    foreach ($n in @($r.Nics)) {
        if ($n.Hidden -gt 0) { $n.Hidden--; continue }
        if ($Name -and $n.Name -ne $Name) { continue }
        HvNicOut $n
    }
}
function global:Remove-VMNetworkAdapter {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0, ValueFromPipeline = $true)][object[]]$VMNetworkAdapter)
    process { foreach ($x in $VMNetworkAdapter) { $n = HvNicRec $x; [void](HvVmRec $n.VMId).Nics.Remove($n) } }
}
function global:Add-VMNetworkAdapter {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object]$VM, [string]$Name, [object]$IsLegacy = $false, [string]$StaticMacAddress, [string]$SwitchName, [switch]$Passthru, [switch]$DynamicMacAddress, [string]$DeviceNaming)
    $r = HvVmRec $VM
    if ($StaticMacAddress -and $StaticMacAddress -notmatch '^[0-9A-Fa-f]{12}$') { throw "モック: StaticMacAddress が 12 桁の 16 進ではありません: $StaticMacAddress" }
    $vsi = $(if ([bool]$IsLegacy) { '' } else { '{' + [guid]::NewGuid().ToString() + '}' })
    $n = HvNewNic $r $Name ([bool]$IsLegacy) $StaticMacAddress $vsi
    $n.Via = 'cmdlet'
    if ($SwitchName) { $n.SwitchName = $SwitchName }
    if ($DeviceNaming) { $n.DeviceNaming = $DeviceNaming }
    $global:HV.Calls.Add('Add-VMNetworkAdapter' + $(if ([bool]$IsLegacy) { ' (legacy)' } else { '' }))
    $r.Nics.Add($n)
    if ($Passthru) { return (HvNicOut $n) }
}
function global:Connect-VMNetworkAdapter {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object[]]$VMNetworkAdapter, [Parameter(Mandatory = $true)][string]$SwitchName)
    foreach ($x in $VMNetworkAdapter) { (HvNicRec $x).SwitchName = $SwitchName }
}
function global:Set-VMNetworkAdapter {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object[]]$VMNetworkAdapter, [string]$MacAddressSpoofing, [string]$DeviceNaming)
    foreach ($x in $VMNetworkAdapter) { $n = HvNicRec $x; if ($MacAddressSpoofing) { $n.MacSpoofing = $MacAddressSpoofing }; if ($DeviceNaming) { $n.DeviceNaming = $DeviceNaming } }
}
function global:Set-VMNetworkAdapterVlan {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object[]]$VMNetworkAdapter, [switch]$Access, [switch]$Trunk, [switch]$Isolated, [switch]$Community, [switch]$Promiscuous, [switch]$Untagged,
        [int]$VlanId, [string]$AllowedVlanIdList, [int]$NativeVlanId, [int]$PrimaryVlanId, [int]$SecondaryVlanId, [string]$SecondaryVlanIdList)
    $t = (@($PSBoundParameters.Keys | Where-Object { $_ -ne 'VMNetworkAdapter' } | Sort-Object | ForEach-Object { $_ + '=' + $PSBoundParameters[$_] }) -join ';')
    foreach ($x in $VMNetworkAdapter) { (HvNicRec $x).Vlan = $t }
}
$global:HvIntegrationIds = @('6C09BB55-D683-4DA0-8931-C9BF705F6480', '84EAAE65-2F2E-45F5-9BB5-0E857DC8EB47', '2A34B1C2-FD73-4043-8A5B-DD2159BC743F',
    '9F8233AC-BE49-4C79-8EE3-E7E1985B2077', '2497F4DE-E9FA-4204-80E4-4B75C46419C0', '5CED1297-4598-4915-A5FC-AD21BB4D02A4')
function global:Get-VMIntegrationService {
    [CmdletBinding()] param([Parameter(Mandatory = $true, Position = 0)][object]$VM, [string[]]$Name)
    $r = HvVmRec $VM
    foreach ($g in $global:HvIntegrationIds) { [pscustomobject]@{ VMId = $r.Id; Id = 'Microsoft:' + $r.Id.ToString().ToUpperInvariant() + '\' + $g; Name = $g; Enabled = $true } }
}

# ---- 実行 ----
$WorkDir = [IO.Path]::GetFullPath($WorkDir)
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
$__all = [IO.File]::ReadAllLines($TxtPath, [Text.Encoding]::UTF8)
$__text = [string]::Join("`n", $__all)
# ダミーのディスクファイル ($RestoredFiles の各ファイル) と、(4) で存在を確認するテキストファイル
$__rf = $__all | Where-Object { $_.StartsWith('$RestoredFiles = @(') } | Select-Object -First 1
if (-not $__rf) {
    # (14) が無い VM (チェックポイントなし) は、(7) の Add-VMHardDiskDrive のファイルを用意する
    $__names = @([regex]::Matches($__text, "-Path \(Join-Path \`$RestoreDir '((?:[^']|'')*)'\)") | ForEach-Object { $_.Groups[1].Value.Replace("''", "'") } | Select-Object -Unique)
} else {
    $__names = @([regex]::Matches($__rf, "'((?:[^']|'')*)'") | ForEach-Object { $_.Groups[1].Value.Replace("''", "'") })
}
foreach ($__n in $__names) { [IO.File]::WriteAllText((Join-Path $WorkDir $__n), 'restored file') }
$__m = [regex]::Match($__text, "Join-Path \`$RestoreDir '(RestoreCommand_(?:[^']|'')*\.txt)'")
if ($__m.Success) { Copy-Item -LiteralPath $TxtPath -Destination (Join-Path $WorkDir $__m.Groups[1].Value.Replace("''", "'")) }
$__filesBefore = @(Get-ChildItem -LiteralPath $WorkDir -File | ForEach-Object Name | Sort-Object)

# 実行する行: (4) の最初の行 ($RestoreDir = ...) 以降の、空行・コメント以外の行。(13) は対象外。
$__start = -1
for ($__i = 0; $__i -lt $__all.Length; $__i++) { if ($__all[$__i].StartsWith('$RestoreDir = ')) { $__start = $__i; break } }
if ($__start -lt 0) { throw '(4) の開始行が見つかりません' }
$__sec = 4
$__lines = [System.Collections.Generic.List[object]]::new()
for ($__i = $__start; $__i -lt $__all.Length; $__i++) {
    $__l = $__all[$__i]
    if ($__l -match '^# \((\d+)\) ') { $__sec = [int]$Matches[1]; continue }
    if ($__l.Trim().Length -eq 0 -or $__l.TrimStart().StartsWith('#')) { continue }
    if ($__sec -eq 13) { continue }
    $__lines.Add([pscustomobject]@{ No = $__i + 1; Sec = $__sec; Text = $__l })
}
$__records = [System.Collections.Generic.List[object]]::new()
# テキスト中のコマンドのうち、モックにも pwsh にも無いもの (動作に関係しない設定系) は、何もしない関数として用意する
$__defined = @{}
$__cmds = @{}
foreach ($__e in $__lines) {
    $__ast = [System.Management.Automation.Language.Parser]::ParseInput($__e.Text, [ref]$null, [ref]$null)
    $__ast.FindAll({ param($a) $a -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true) | ForEach-Object { $__defined[$_.Name] = 1 }
    $__ast.FindAll({ param($a) $a -is [System.Management.Automation.Language.CommandAst] }, $true) | ForEach-Object { $__c = $_.GetCommandName(); if ($__c) { $__cmds[$__c] = 1 } }
}
$__stubs = @()
foreach ($__c in $__cmds.Keys) {
    if ($__defined.ContainsKey($__c)) { continue }
    if (Get-Command -Name $__c -ErrorAction SilentlyContinue) { continue }
    $__stubs += $__c
    Invoke-Expression ('function global:' + $__c + ' { $input | Out-Null }')
}
Set-Location -LiteralPath $WorkDir

$__exec = {
    param($__e, $__pass)
    $__rec = [ordered]@{ no = $__e.No; sec = $__e.Sec; pass = $__pass; text = $__e.Text; errors = [System.Collections.Generic.List[string]]::new(); warnings = [System.Collections.Generic.List[string]]::new(); host = [System.Collections.Generic.List[string]]::new() }
    $__sb = [scriptblock]::Create($__e.Text)
    try {
        . $__sb *>&1 | ForEach-Object {
            if ($_ -is [System.Management.Automation.ErrorRecord]) { $__rec.errors.Add($_.ToString()) }
            elseif ($_ -is [System.Management.Automation.WarningRecord]) { $__rec.warnings.Add($_.Message) }
            elseif ($_ -is [System.Management.Automation.InformationRecord]) { $__rec.host.Add([string]$_.MessageData) }
        }
    } catch { $__rec.errors.Add($_.ToString()) }
    $__records.Add($__rec)
}

$__pre = @($__lines | Where-Object { $_.Sec -lt 14 })
$__s14 = @($__lines | Where-Object { $_.Sec -ge 14 })
foreach ($__e in $__pre) { . $__exec $__e 1 }
if ($Scenario -eq 'rerun5') { foreach ($__e in @($__pre | Where-Object { $_.Sec -eq 5 })) { . $__exec $__e 2 } }
switch ($Scenario) {
    'normal' { foreach ($__e in $__s14) { . $__exec $__e 1 } }
    'rerun5' { foreach ($__e in $__s14) { . $__exec $__e 1 } }
    'mergerule' { foreach ($__e in $__s14) { . $__exec $__e 1 } }
    'twice' { foreach ($__e in $__s14) { . $__exec $__e 1; . $__exec $__e 2 } }
    'rerun14' { foreach ($__e in $__s14) { . $__exec $__e 1 }; foreach ($__e in $__s14) { . $__exec $__e 2 } }
    'failrestore' { $global:HV.FailRestore = 1; foreach ($__e in $__s14) { . $__exec $__e 1 }; $global:HV.FailRestore = 0; foreach ($__e in $__s14) { . $__exec $__e 2 } }
    'failcheckpoint' { $global:HV.FailCheckpointAt = 2; foreach ($__e in $__s14) { . $__exec $__e 1 }; foreach ($__e in $__s14) { . $__exec $__e 2 } }
    'running' {
        foreach ($__r in $global:HV.VMs) { $__r | Add-Member -NotePropertyName State -NotePropertyValue 'Running' -Force }
        foreach ($__e in $__s14) { . $__exec $__e 1 }
        foreach ($__r in $global:HV.VMs) { $__r.State = 'Off' }
        foreach ($__e in $__s14) { . $__exec $__e 2 }
    }
    'partial' {
        $__k = -1; $__n = 0; for ($__i = 0; $__i -lt $__s14.Count; $__i++) { if ($__s14[$__i].Text -match '^New-RestoreCheckpoint ') { $__n++; $__k = $__i; if ($__n -ge 2) { break } } }
        for ($__i = 0; $__i -le $__k; $__i++) { . $__exec $__s14[$__i] 1 }
        foreach ($__e in $__s14) { . $__exec $__e 2 }
    }
    'dup1' {
        $__k = -1; for ($__i = 0; $__i -lt $__s14.Count; $__i++) { if ($__s14[$__i].Text -match '^(New-RestoreCheckpoint|Checkpoint-VM) ') { $__k = $__i; break } }
        for ($__i = 0; $__i -lt $__s14.Count; $__i++) { . $__exec $__s14[$__i] 1; if ($__i -eq $__k) { . $__exec $__s14[$__i] 2 } }
    }
    'dup1block' {
        $__a = -1; $__b = -1
        for ($__i = 0; $__i -lt $__s14.Count; $__i++) { if ($__a -lt 0 -and $__s14[$__i].Text -match '^Switch-RestoreDisk ') { $__a = $__i }; if ($__s14[$__i].Text -match '^Checkpoint-VM ') { $__b = $__i; break } }
        for ($__i = 0; $__i -lt $__s14.Count; $__i++) { . $__exec $__s14[$__i] 1; if ($__i -eq $__b) { for ($__j = $__a; $__j -le $__b; $__j++) { . $__exec $__s14[$__j] 2 } } }
    }
}
Set-Location -LiteralPath '/'

$__vmr = $global:HV.VMs | Select-Object -Last 1
$__snapName = { param($id) if ($null -eq $id) { $null } else { ($global:HV.Snaps | Where-Object { $_.Id -eq $id }).Name } }
$__state = [ordered]@{
    scenario     = $Scenario
    merge_rule   = [bool]$global:HV.MergeRule
    merge_pending = $(if ($__vmr -and $__vmr.PSObject.Properties['MergePending']) { $__vmr.MergePending } else { $null })
    stale_reads  = $global:HV.StaleReads
    stale_value  = $global:HV.StaleValue
    stale_drives = [bool]$global:HV.StaleDrives
    no_wmi       = [bool]$global:HV.NoWmi
    getvm_reads  = $global:HV.GetVmReads
    stale_hits   = $global:HV.StaleHits
    stale_drive_hits = $global:HV.StaleDriveHits
    slept        = $global:HV.Slept
    sleep_calls  = $global:HV.SleepCalls
    wmi_calls    = $global:HV.WmiCalls
    list_anomaly = $global:HV.ListAnomaly
    list_reads   = $global:HV.ListReads
    list_after_restore = [bool]$global:HV.ListAfterRestore
    list_calls   = $global:HV.ListCalls
    list_hits    = $global:HV.ListHits
    txt          = $TxtPath
    vm_count     = $global:HV.VMs.Count
    lines        = $__records
    snapshots    = @(foreach ($s in $global:HV.Snaps) { [ordered]@{ id = [string]$s.Id; name = $s.Name; parent_id = [string]$s.ParentSnapshotId; parent_name = (& $__snapName $s.ParentSnapshotId); vm_id = [string]$s.VMId
                        drives = @(foreach ($d in $s.Drives) { [ordered]@{ type = $d.Type; num = $d.Num; loc = $d.Loc; file = [IO.Path]::GetFileName($d.Path); in_workdir = ([IO.Path]::GetDirectoryName($d.Path) -eq $WorkDir) } }) } })
    current      = if ($__vmr) { [ordered]@{ parent_id = [string]$__vmr.ParentSnapshotId; parent_name = (& $__snapName $__vmr.ParentSnapshotId); checkpoint_type = $__vmr.CheckpointType; scsi_count = $__vmr.ScsiCount
                        drives = @(foreach ($d in $__vmr.Drives) { [ordered]@{ type = $d.Type; num = $d.Num; loc = $d.Loc; file = [IO.Path]::GetFileName($d.Path); in_workdir = ([IO.Path]::GetDirectoryName($d.Path) -eq $WorkDir) } })
                        dvds = @(foreach ($d in $__vmr.Dvds) { [ordered]@{ type = $d.Type; num = $d.Num; loc = $d.Loc } }) } } else { $null }
    files_before = $__filesBefore
    files_after  = @(Get-ChildItem -LiteralPath $WorkDir -File | ForEach-Object Name | Sort-Object)
    deleted_by_restore = @($global:HV.Deleted)
    notes        = @($global:HV.Notes)
    calls        = @($global:HV.Calls)
    stubs        = @($__stubs | Sort-Object)
    nic_wmi      = $global:HV.NicWmi
    nic_list_delay = $global:HV.NicListDelay
    nic_id_mismatch = [bool]$global:HV.NicIdMismatch
    nic_add_calls = $global:HV.NicAddCalls
    job_reads    = $global:HV.JobReads
    nics         = @(if ($__vmr) { foreach ($n in $__vmr.Nics) { [ordered]@{ name = $n.Name; legacy = [bool]$n.IsLegacy; mac = $n.MacAddress; dynamic = [bool]$n.DynamicMacAddressEnabled; vsi = $n.Vsi; switch = $n.SwitchName; spoofing = $n.MacSpoofing; device_naming = $n.DeviceNaming; vlan = $n.Vlan; via = $n.Via } } })
}
$__state | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $OutJson -Encoding utf8NoBOM
