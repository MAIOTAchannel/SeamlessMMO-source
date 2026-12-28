[CmdletBinding()]
param(
    [string]$AuthExe,
    [string]$ZoneManagerExe,
    [string]$ProgressExe,
    [string]$GatewayExe,
    [string]$Filter,
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9_-]*\z')]
    [string]$ArtifactsName = 'e2e'
)

$ErrorActionPreference = 'Stop'
$testArgs = @()
if ($Filter) {
    $testArgs += @('--filter', $Filter)
}

# Keep paths and VSTest filter operators out of the shell program.
$command = @'
set -eu
artifacts="/build/$1"
shift
export NUGET_PACKAGES="$artifacts/packages"
export "$1" "$2" "$3" "$4"
shift 4
dotnet publish backend/gateway/GatewayServer/GatewayServer.csproj -c Release --artifacts-path "$artifacts"
exec dotnet test backend/gateway/E2ETests/E2ETests.csproj -c Release --artifacts-path "$artifacts" --results-directory "$artifacts/results" --logger trx "$@"
'@
$serviceOverrides = @(
    "SEAMLESS_E2E_AUTH_EXE=$AuthExe"
    "SEAMLESS_E2E_ZONEMANAGER_EXE=$ZoneManagerExe"
    "SEAMLESS_E2E_PROGRESS_EXE=$ProgressExe"
    "SEAMLESS_E2E_GATEWAY_EXE=$GatewayExe"
)
& (Join-Path $PSScriptRoot 'dev.ps1') --docker-socket bash -c ($command -replace "`r", '') run-e2e $ArtifactsName @serviceOverrides @testArgs
exit $LASTEXITCODE
