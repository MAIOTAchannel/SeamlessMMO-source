<#
.SYNOPSIS
  ローカル (x86_64 Windows) の ZoneServer を Pi の k3s バックエンド（remote 構成）へ接続して起動する。

.DESCRIPTION
  remote 構成の Gateway は durable outbox（C2）経由でしかゾーンへの入場を完了できないため、
  ZoneServer 側にも outbox の lease 先・資格情報・上限値・転送ハンドオフ秘密が必要になる。
  それらを Pi の k8s Secret から **起動時に** ssh + kubectl で取り出して環境変数へ注入する
  （ファイルには書かない。リポジトリにも秘密は含まれない）。

  前提:
    - ZoneManager への SSH トンネル (既定 127.0.0.1:17061 → Service ClusterIP:7060) が別ウィンドウで張られていること。
      例: ssh -N -o ExitOnForwardFailure=yes -L 17061:10.43.93.134:7060 maiota@192.168.0.71
    - Pi への公開鍵 SSH が非対話で通ること（BatchMode）。

.EXAMPLE
  .\deploy\pi\run-local-zoneserver-remote.ps1
  .\deploy\pi\run-local-zoneserver-remote.ps1 -Scene AdventureTrailVillage -ZoneName Zone_Village -ZonePort 10001 -ZoneIntId 2
#>
[CmdletBinding()]
param(
    [string]$Scene = 'AdventureTrailGrassland',
    [string]$ZoneName = 'Zone_Default',
    [int]$ZonePort = 10000,
    [int]$ZoneIntId = 1,
    # このPCの LAN アドレス。Pi 上の Gateway からゾーンへ UDP で到達できる必要がある。
    [string]$AdvertiseHost = '192.168.0.66',
    # SSH トンネル越しの ZoneManager (gRPC-Web / outbox lease HTTP 兼用)。末尾は "/" のみ（パス・クエリ不可）。
    [string]$ZoneManagerAddress = 'http://127.0.0.1:17061/',
    [string]$PiSsh = 'maiota@192.168.0.71',
    [string]$OutboxStorageRoot = (Join-Path $env:LOCALAPPDATA "SeamlessMMO\zone-outbox\$ZoneName"),
    [int]$MaxActivePlacements = 1024,
    # 現在の Gateway transport と切替中の再接続 transport を同時に保持する Zone 側上限。
    [int]$MaxCurrentGatewayPeers = 4
)

$ErrorActionPreference = 'Stop'
if ($MaxCurrentGatewayPeers -le 0) { throw 'MaxCurrentGatewayPeers は 1 以上の整数で指定してください。' }
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$exe = Join-Path $repo "unity\Builds\Server\$Scene\ZoneServer.exe"
if (-not (Test-Path $exe)) { throw "ZoneServer が見つかりません: $exe（Unity の「ビルド」メニューでサーバーをビルドしてください）" }
$skills = Join-Path $repo 'backend\gateway\GatewayServer\skills.json'
if (-not (Test-Path $skills)) { throw "skills.json が見つかりません: $skills" }

# トンネル疎通
try { $null = Invoke-WebRequest -UseBasicParsing -TimeoutSec 5 $ZoneManagerAddress }
catch { throw "ZoneManager ($ZoneManagerAddress) に到達できません。SSH トンネルを先に張ってください。$($_.Exception.Message)" }

# Pi の Secret を起動時に取得（値は表示しない）
function Get-PiSecret([string]$name, [string]$key) {
    $b64 = ssh -o BatchMode=yes -o ConnectTimeout=8 $PiSsh "KUBECONFIG=/home/maiota/.kube/config kubectl get secret $name -o jsonpath='{.data.$key}'"
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($b64)) { throw "Secret $name/$key を取得できませんでした" }
    return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64.Trim([char]39)))
}
Write-Host "Pi から Secret を取得中..."
$serverSecret   = Get-PiSecret 'gateway-secret'               'GATEWAY_SERVER_SECRET'
$connectionKey  = Get-PiSecret 'gateway-secret'               'GATEWAY_CONNECTION_KEY'
$leaseActive    = Get-PiSecret 'zone-outbox-lease-secret'     'ACTIVE_SECRET'
$leaseRecovery  = Get-PiSecret 'zone-outbox-lease-secret'     'RECOVERY_SECRET'
$handoffSecret  = Get-PiSecret 'zone-transfer-handoff-secret' 'ZONE_TRANSFER_HANDOFF_SECRET'

New-Item -ItemType Directory -Force $OutboxStorageRoot | Out-Null
$logDirectory = Join-Path $env:LOCALAPPDATA 'SeamlessMMO\logs'
New-Item -ItemType Directory -Force $logDirectory | Out-Null
$logFile = Join-Path $logDirectory ("ZoneServer-{0}.log" -f $ZoneName)

# 環境変数（この PowerShell プロセスの子にだけ渡る）
$env:ZONEMANAGER_ADDRESS                    = $ZoneManagerAddress
$env:ZONE_ADVERTISE_HOST                    = $AdvertiseHost
$env:GATEWAY_SERVER_SECRET                  = $serverSecret
$env:GATEWAY_CONNECTION_KEY                 = $connectionKey
$env:ZONE_TRANSFER_HANDOFF_SECRET           = $handoffSecret
$env:SKILL_CATALOG_PATH                     = $skills
# durable outbox（C2）。シーンには焼き込まず、環境ごとに注入する。
$env:ZONE_OUTBOX_STORAGE_ROOT               = $OutboxStorageRoot
$env:ZONE_OUTBOX_LEASE_ADDRESS              = $ZoneManagerAddress
$env:ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL    = $leaseActive
$env:ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL  = $leaseRecovery
$env:ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS      = "$MaxActivePlacements"
$env:ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS  = "$MaxCurrentGatewayPeers"
$env:ZONE_OUTBOX_MAX_PENDING_EVENTS         = '4096'
$env:ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES  = '16777216'   # 16 MiB
$env:ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS     = '300'
$env:ZONE_OUTBOX_MAX_JOURNAL_BYTES          = '268435456'  # 256 MiB

Write-Host "ZoneServer 起動: scene=$Scene zone=$ZoneName port=$ZonePort id=$ZoneIntId advertise=$AdvertiseHost"
& $exe -batchmode -nographics `
    -zoneName $ZoneName -zonePort $ZonePort -zoneIntId $ZoneIntId `
    -zoneManagerAddress $ZoneManagerAddress -zoneAdvertiseHost $AdvertiseHost `
    -logFile $logFile 2>&1 | Where-Object { $_ -notmatch 'BoxCollider does not support|effective box size|convex MeshCollider' }
