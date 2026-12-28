<# 
.SYNOPSIS
    GitHub Actions self-hosted runner を Windows PC にセットアップする（CI 実行用）。
    ラベル "windows-ci" を付与するので、ワークフローの test/build ジョブ
    (runs-on: [self-hosted, windows-ci]) がここで走る。

.DESCRIPTION
    Pi 版 deploy/pi/setup-github-runner.sh に相当する Windows 用スクリプト。
    - 最新の actions/runner (win-x64) を自動取得・展開
    - --labels windows-ci で登録
    - Windows サービスとして常駐化する手順を案内

.PARAMETER Token
    GitHub の runner 登録トークン（短期有効）。
    取得方法（gh 認証済みの端末で）:
      gh api -X POST repos/MAIOTAchannel/SeamlessMMO/actions/runners/registration-token --jq .token

.EXAMPLE
    .\setup-github-runner-windows.ps1 -Token "AXXXXXXXXXXXXXX..."
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, HelpMessage = "GitHub runner 登録トークン")]
    [string]$Token
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoUrl  = "https://github.com/MAIOTAchannel/SeamlessMMO"
$Labels   = "windows-ci"
$RunnerDir = Join-Path $env:USERPROFILE "actions-runner"

# ── 前提チェック ──────────────────────────────────────────
Write-Host "`n== 前提チェック ==" -ForegroundColor Cyan

# Git
if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    Write-Error "git が見つかりません。https://git-scm.com からインストールしてください。"
}
Write-Host "  [OK] git $(git --version)" -ForegroundColor Green

# .NET SDK
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Error ".NET SDK が見つかりません。https://dot.net からインストールしてください。"
}
$dotnetVer = dotnet --version
Write-Host "  [OK] dotnet $dotnetVer" -ForegroundColor Green

# Docker (build ジョブ用)
if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    Write-Warning "docker が見つかりません。build ジョブを実行するには Docker Desktop が必要です。"
    Write-Warning "test ジョブのみ実行する場合は続行できます。"
} else {
    $dockerVer = docker --version
    Write-Host "  [OK] $dockerVer" -ForegroundColor Green
}

# ── Runner ダウンロード & 展開 ────────────────────────────
Write-Host "`n== Runner セットアップ ==" -ForegroundColor Cyan

if (-not (Test-Path $RunnerDir)) {
    New-Item -ItemType Directory -Path $RunnerDir -Force | Out-Null
}

$configCmd = Join-Path $RunnerDir "config.cmd"
if (-not (Test-Path $configCmd)) {
    Write-Host "  最新の runner を取得中..." -ForegroundColor Yellow

    # GitHub API から最新バージョンを取得
    $releaseInfo = Invoke-RestMethod -Uri "https://api.github.com/repos/actions/runner/releases/latest"
    $ver = $releaseInfo.tag_name -replace '^v', ''
    Write-Host "  runner v$ver (win-x64)" -ForegroundColor Yellow

    $downloadUrl = "https://github.com/actions/runner/releases/download/v$ver/actions-runner-win-x64-$ver.zip"
    $zipPath = Join-Path $RunnerDir "runner.zip"

    Invoke-WebRequest -Uri $downloadUrl -OutFile $zipPath -UseBasicParsing
    Expand-Archive -Path $zipPath -DestinationPath $RunnerDir -Force
    Remove-Item $zipPath -Force

    Write-Host "  [OK] 展開完了: $RunnerDir" -ForegroundColor Green
} else {
    Write-Host "  [SKIP] Runner は既にインストール済み: $RunnerDir" -ForegroundColor Yellow
}

# ── Runner 登録 ───────────────────────────────────────────
Write-Host "`n== Runner 登録 ==" -ForegroundColor Cyan

& $configCmd --url $RepoUrl --token $Token --name "windows-ci" --labels $Labels --unattended --replace

if ($LASTEXITCODE -ne 0) {
    Write-Error "config.cmd が失敗しました (exit code: $LASTEXITCODE)"
}

Write-Host "`n== Runner 登録完了 ==" -ForegroundColor Green

# ── サービス化の案内 ──────────────────────────────────────
Write-Host @"

== 次のステップ: Windows サービスとして常駐化 ==

管理者権限の PowerShell で以下を実行してください:

  cd $RunnerDir
  .\svc.cmd install
  .\svc.cmd start
  .\svc.cmd status

サービス名: actions.runner.MAIOTAchannel-SeamlessMMO.windows-ci

停止・アンインストール:
  .\svc.cmd stop
  .\svc.cmd uninstall

== 電源管理に関する注意 ==

セルフホストランナーは常時接続が前提です。
ノート PC の場合、以下を設定することを推奨します:
  - 電源接続時のスリープを「なし」に設定
  - Windows Update の自動再起動を制御

"@ -ForegroundColor Cyan
