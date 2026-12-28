# Raspberry Pi(ARM64) の k3s 向けに backend の .NET 3 サーバーを arm64 ビルドし、
# containerd へ取り込める docker-archive tar として出力する（このPC=Windows/amd64 で実行）。
#
# 前提: Docker Desktop（buildx + QEMU binfmt 同梱）。arm64 は amd64 上でエミュレートビルドされる。
# 使い方:
#   pwsh deploy/pi/build-images-arm64.ps1                 # 既定の出力先 deploy/pi/images へ
#   pwsh deploy/pi/build-images-arm64.ps1 -OutDir D:\imgs
#
# 生成物（各 tar は `sudo k3s ctr images import <tar>` で Pi に取り込む）:
#   seamless-auth-arm64.tar / seamless-gateway-arm64.tar / seamless-zonemanager-arm64.tar
param(
    [string]$OutDir = "$PSScriptRoot\images"
)
$ErrorActionPreference = "Stop"

$RepoRoot = Resolve-Path "$PSScriptRoot\..\.."

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$targets = @(
    @{ Name = "seamless-auth";        Dockerfile = "backend/gateway/AuthServer/Dockerfile";        Context = "." },
    @{ Name = "seamless-gateway";     Dockerfile = "backend/gateway/GatewayServer/Dockerfile";     Context = "." },
    @{ Name = "seamless-zonemanager"; Dockerfile = "backend/gateway/ZoneManagerServer/Dockerfile"; Context = "." }
)

# docker/buildx は進捗を stderr に出すため、Windows PowerShell 5.1 では Stop だと
# それを誤ってエラー終了扱いしてしまう。ネイティブ呼び出し中は Continue にし、
# 成否は $LASTEXITCODE で判定する。
$ErrorActionPreference = "Continue"
Push-Location $RepoRoot
try {
    foreach ($t in $targets) {
        $tar = Join-Path $OutDir ("{0}-arm64.tar" -f $t.Name)
        Write-Host "==== building $($t.Name) (linux/arm64) -> $tar ====" -ForegroundColor Cyan
        docker buildx build `
            --platform linux/arm64 `
            -t "$($t.Name):latest" `
            -f $t.Dockerfile `
            --output "type=docker,dest=$tar" `
            $t.Context
        if ($LASTEXITCODE -ne 0) { throw "build failed: $($t.Name)" }
    }
}
finally {
    Pop-Location
}

Write-Host "`nDONE. 出力先: $OutDir" -ForegroundColor Green
Get-ChildItem $OutDir -Filter *.tar | Select-Object Name, @{n="SizeMB";e={[math]::Round($_.Length/1MB,1)}}
Write-Host "`n次: これらの tar を Pi へ転送し、deploy/pi/import-and-deploy.sh を Pi 上で実行する。"
