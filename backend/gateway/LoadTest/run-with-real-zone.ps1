<#
.SYNOPSIS
  実 ZoneServer を繋いだ状態で負荷試験を回す。

.DESCRIPTION
  ハーネスは動的ポートでクラスタを立てるため、ZoneServer へ渡す ZoneManager のアドレスと
  サーバー間シークレットは実行するまで決まらない。このスクリプトは

    1. ハーネスを --external-zones で起動する
    2. 標準出力に出た接続情報を読み取る
    3. その値で ZoneServer.exe を起動する
    4. ハーネスの終了を待ち、ZoneServer を確実に止める

  を一続きで行う。手作業だと 4 を忘れて次回の起動がポート衝突で失敗する（実際に起きた）。

  代役（LoadZoneServer）はパケットを折り返すだけなので、tick・interest 再計算・physics cast は
  測れない。ゾーン側の負荷を見たいときだけこちらを使うこと。

.PARAMETER Scenario
  負荷シナリオ。既定は move。

.PARAMETER Bots
  Bot 数。既定は 20。

.PARAMETER StepSeconds
  1 段の観測時間。既定は 60。

.PARAMETER ZoneServerExe
  ZoneServer の実行ファイル。既定は HauntedVillage のビルド。
  ビルドは Unity から: -executeMethod BuildCli.BuildServer

.PARAMETER OutputDirectory
  結果 JSON と /metrics スナップショットの出力先。

.PARAMETER FramePhaseDetail
  エンティティ単位の工程（PlayerMovement のシミュレーション）まで計時する。
  人数ぶん計時するので計器自体が重く、280 bots でフレームあたり約 1ms（予算の 3%）増える。
  フレームの内訳を見たいときだけ付けること。K を測るときは付けない。

.EXAMPLE
  pwsh backend/gateway/LoadTest/run-with-real-zone.ps1 -Bots 20 -StepSeconds 60
#>
[CmdletBinding()]
param(
    [string]$Scenario = 'move',
    [int]$Bots = 20,
    [int]$StepSeconds = 60,
    [string]$ZoneServerExe = 'unity/Builds/Server/HauntedVillage/ZoneServer.exe',
    [string]$OutputDirectory = '',
    [switch]$FramePhaseDetail
)

$ErrorActionPreference = 'Stop'
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '../../..')
Set-Location $repoRoot

if (-not (Test-Path $ZoneServerExe)) {
    throw "ZoneServer が見つかりません: $ZoneServerExe`nUnity から -executeMethod BuildCli.BuildServer でビルドしてください。"
}

# 前回の残骸が居るとポートを取れず、原因の分かりにくい失敗になる。
$orphans = Get-Process ZoneServer -ErrorAction SilentlyContinue
if ($orphans) {
    Write-Host "==> 残っていた ZoneServer $($orphans.Count) 個を停止します"
    $orphans | Stop-Process -Force
    Start-Sleep -Seconds 2
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "seamless-realzone-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
}

$consoleLog = Join-Path $OutputDirectory 'harness-console.txt'
$zoneLog = Join-Path $OutputDirectory 'zoneserver.log'
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

Write-Host "==> ハーネスを起動します（出力: $OutputDirectory）"
$harness = Start-Process -FilePath 'dotnet' -PassThru -NoNewWindow -RedirectStandardOutput $consoleLog `
    -ArgumentList @(
        'run', '-c', 'Release', '--project', 'backend/gateway/LoadTest', '--',
        '--scenario', $Scenario,
        '--start-bots', $Bots, '--max-bots', $Bots,
        '--step-seconds', $StepSeconds,
        '--external-zones', '1',
        '--ignore-slo',
        '--output', $OutputDirectory
    )

$zone = $null
try {
    # 接続情報が出るまで待つ。クラスタの起動には数秒かかる。
    $deadline = (Get-Date).AddMinutes(2)
    $address = $null
    while ((Get-Date) -lt $deadline -and -not $address) {
        Start-Sleep -Milliseconds 500
        if (-not (Test-Path $consoleLog)) { continue }
        $text = Get-Content $consoleLog -Raw -ErrorAction SilentlyContinue
        if ($text -match '-zoneManagerAddress (\S+)') { $address = $Matches[1] }
    }

    if (-not $address) { throw "ハーネスが ZoneManager のアドレスを出力しませんでした。$consoleLog を確認してください。" }

    $text = Get-Content $consoleLog -Raw
    if ($text -notmatch 'GATEWAY_SERVER_SECRET=(\S+)') { throw 'サーバー間シークレットを読み取れませんでした。' }
    $serverSecret = $Matches[1]
    if ($text -notmatch 'GATEWAY_CONNECTION_KEY=(\S+)') { throw '接続キーを読み取れませんでした。' }
    $connectionKey = $Matches[1]

    Write-Host "==> ZoneServer を起動します（ZoneManager: $address）"
    $env:GATEWAY_SERVER_SECRET = $serverSecret
    $env:GATEWAY_CONNECTION_KEY = $connectionKey
    $zoneArgs = @(
        '-batchmode', '-nographics',
        '-zoneName', 'Zone_Default', '-zonePort', '10000', '-zoneIntId', '1',
        '-zoneManagerAddress', $address,
        '-metricsPort', '11000',
        '-logFile', $zoneLog
    )
    if ($FramePhaseDetail) {
        Write-Host '==> エンティティ単位の工程まで計時します（計器のぶんフレームが伸びます）'
        $zoneArgs += '-framePhaseDetail'
    }

    $zone = Start-Process -FilePath $ZoneServerExe -PassThru -NoNewWindow -ArgumentList $zoneArgs

    # ハーネスと ZoneServer を別のコアへ寄せる。
    #
    # 1 台に同居させているため、既定のままだと OS が両者を同じコアへ載せる。ゾーンの
    # シミュレーションはメインスレッド 1 本で、そこが 1ms 遅れればフレーム予算に直接効く。
    # 実測では、無関係な残留プロセスが居るかどうかだけで 280 bots のフレーム間隔が
    # 35.8ms と 42.9ms の間で動いた（2026-09-06）。段どうしを比べる前提が崩れるので分ける。
    #
    # ゾーンには低位 4 コア、ハーネスには残り全部を割り当てる。別ホストへ移すまでの代用。
    $logicalCores = [Environment]::ProcessorCount
    if ($logicalCores -ge 8) {
        $zoneCores = 4
        # [int] のまま 32 ビット以上シフトすると回り込む（32 コアで allMask が 0 になった）。
        $zoneMask = ([int64]1 -shl $zoneCores) - 1
        $allMask = ([int64]1 -shl $logicalCores) - 1
        $harnessMask = $allMask -band (-bnot $zoneMask)

        $zone.ProcessorAffinity = [IntPtr]$zoneMask
        $harness.ProcessorAffinity = [IntPtr]$harnessMask
        $zone.PriorityClass = [System.Diagnostics.ProcessPriorityClass]::High

        Write-Host ("==> CPU を分離しました（ZoneServer: コア 0-{0} / ハーネス: 残り {1} コア）" `
            -f ($zoneCores - 1), ($logicalCores - $zoneCores))
    }
    else {
        Write-Host "==> 論理コアが $logicalCores しか無いため CPU 分離は行いません（測定値のばらつきが大きくなります）"
    }

    Write-Host '==> ハーネスの終了を待ちます（ゾーン側 /metrics は http://127.0.0.1:11000/metrics）'

    # ZoneServer の CPU を測る。フレーム間隔が伸びたとき、それが「ゾーンの処理が重い」のか
    # 「1 台に同居させているせいで CPU を取り合っている」のかは、これが無いと区別できない。
    # Unity 側の /metrics はプロセス CPU を出さないので、外から取る。
    $zoneCpuStart = $zone.TotalProcessorTime
    $waitStart = Get-Date

    # このホストで他に動いているものの CPU も測る。
    #
    # ゾーンのシミュレーションはメインスレッド 1 本なので、同じホストで別のアプリが回っていると
    # 段の数値が静かに膨らむ。実測で、裏でゲームが動いているだけで同じ 340 bots が
    # 33.9ms と 41.7ms の間で動いた。段どうしを比べる前提が崩れるのに、結果からは見分けが付かない。
    # 「測れなかった」と分かる形にしておく。
    $otherCpuStart = 0.0
    foreach ($p in Get-Process -ErrorAction SilentlyContinue) {
        if ($p.Id -eq $zone.Id -or $p.Id -eq $harness.Id -or $p.Id -eq $PID) { continue }
        try { $otherCpuStart += $p.TotalProcessorTime.TotalSeconds } catch { }
    }

    $harness.WaitForExit()

    $otherCpuEnd = 0.0
    foreach ($p in Get-Process -ErrorAction SilentlyContinue) {
        if ($p.Id -eq $zone.Id -or $p.Id -eq $harness.Id -or $p.Id -eq $PID) { continue }
        try { $otherCpuEnd += $p.TotalProcessorTime.TotalSeconds } catch { }
    }

    $observed = ((Get-Date) - $waitStart).TotalSeconds
    $otherCores = ($otherCpuEnd - $otherCpuStart) / $observed
    # ゾーンに割り当てたコア数の半分を超える他所の負荷が居たら、この実行の数値は信用しない。
    $otherCoreBudget = if ($logicalCores -ge 8) { $zoneCores / 2.0 } else { 1.0 }

    if ($otherCores -gt $otherCoreBudget) {
        Write-Warning ("このホストで他に {0:F1} コア分が動いていました（許容 {1:F1}）。" `
            -f $otherCores, $otherCoreBudget)
        Write-Warning "ゾーンはメインスレッド 1 本なので、この実行のフレーム間隔は膨らんでいます。段の比較に使わないこと。"
    }
    else {
        Write-Host ("==> 他プロセスの CPU: {0:F2} コア（許容 {1:F1}）" -f $otherCores, $otherCoreBudget)
    }

    $zone.Refresh()
    if (-not $zone.HasExited) {
        $elapsed = ((Get-Date) - $waitStart).TotalSeconds
        $zoneCpu = ($zone.TotalProcessorTime - $zoneCpuStart).TotalSeconds
        $cores = [Environment]::ProcessorCount
        Write-Host ("==> ZoneServer CPU: {0:F1} 秒 / 経過 {1:F1} 秒 = {2:F2} コア（割り当て {3} コア中）" `
            -f $zoneCpu, $elapsed, ($zoneCpu / $elapsed), $(if ($logicalCores -ge 8) { $zoneCores } else { $cores }))
    }

    Write-Host "==> 終了コード: $($harness.ExitCode)"
}
finally {
    # ここを忘れると次回の起動が UDP 10000 / TCP 11000 の衝突で失敗する。
    if ($zone -and -not $zone.HasExited) {
        Write-Host '==> ZoneServer を停止します'
        $zone | Stop-Process -Force
    }
    Get-Process ZoneServer -ErrorAction SilentlyContinue | Stop-Process -Force
    $env:GATEWAY_SERVER_SECRET = $null
    $env:GATEWAY_CONNECTION_KEY = $null
}

Write-Host ''
Write-Host "コンソール出力: $consoleLog"
Write-Host "ZoneServer ログ: $zoneLog"
Write-Host "結果: $(Join-Path $OutputDirectory 'report.json')"
