#requires -Version 7.0
# This trade launcher does not invoke v1 kill rewards. New v1 reward calls require an
# explicitly isolated proof process with PROGRESS_ISOLATED_REWARD_PROOF_MODE=true;
# Canonical mode rejects this flag; this launcher explicitly uses IsolatedProof.
[CmdletBinding()]
param(
    [string]$ClientExecutable,
    [int]$PostgresPort = 55432,
    [int]$ProgressPort = 7080,
    [int]$AuthPort = 7070,
    [int]$GatewayPortA = 9050,
    [int]$GatewayPortB = 9060,
    [switch]$SmokeTest,
    [switch]$AutomatedDemo
)

$ErrorActionPreference = 'Stop'
$proofRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$proofRun = Join-Path ([IO.Path]::GetTempPath()) ('seamless-trade-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($proofRun) | Out-Null
$proofContainer = 'seamless-trade-' + [Guid]::NewGuid().ToString('N')
$proofProcesses = [Collections.Generic.List[Diagnostics.Process]]::new()
$proofContainerCreated = $false
$proofAuthSecret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$proofServiceSecret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$proofConnectionKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(16))
$proofDatabasePassword = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))

function Start-ProofProcess([string]$Name, [string]$Executable, [string[]]$Arguments, [hashtable]$Variables) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.WorkingDirectory = $proofRun
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    foreach ($entry in $Variables.GetEnumerator()) { $info.Environment[$entry.Key] = [string]$entry.Value }
    $process = [Diagnostics.Process]::Start($info)
    $proofProcesses.Add($process)
    return $process
}

function Wait-ProofPort([int]$Port, [Diagnostics.Process]$Process) {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($Process.HasExited) { throw "Server exited before opening port $Port." }
        $client = [Net.Sockets.TcpClient]::new()
        try { $client.Connect('127.0.0.1', $Port); return } catch { Start-Sleep -Milliseconds 100 } finally { $client.Dispose() }
    }
    throw "Server did not open port $Port."
}

try {
    if ($AutomatedDemo -and !$ClientExecutable) { throw 'AutomatedDemo requires ClientExecutable.' }
    Write-Host "Trade proof run directory: $proofRun"
    if ($ClientExecutable) { $ClientExecutable = (Resolve-Path -LiteralPath $ClientExecutable).Path }
    foreach ($project in @('ProgressServer', 'GatewayServer', 'AuthServer')) {
        & dotnet build (Join-Path $proofRoot "backend/gateway/$project/$project.csproj") -c Release --nologo -v:q
        if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
    }
    # Pass the generated password through the child environment, never a command argument.
    $dockerInfo = [Diagnostics.ProcessStartInfo]::new('docker')
    $dockerInfo.UseShellExecute = $false
    $dockerInfo.CreateNoWindow = $true
    $dockerInfo.Environment['POSTGRES_PASSWORD'] = $proofDatabasePassword
    foreach ($argument in @('run', '--detach', '--name', $proofContainer, '--publish', "127.0.0.1:${PostgresPort}:5432", '--env', 'POSTGRES_PASSWORD', 'postgres:16-alpine')) {
        $dockerInfo.ArgumentList.Add($argument)
    }
    $docker = [Diagnostics.Process]::Start($dockerInfo)
    $docker.WaitForExit()
    if ($docker.ExitCode -ne 0) { throw 'PostgreSQL container could not start.' }
    $proofContainerCreated = $true
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        & docker exec $proofContainer pg_isready -U postgres *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Milliseconds 500
    }
    if (!$ready) { throw 'PostgreSQL readiness timed out.' }
    $progress = Start-ProofProcess 'progress' 'dotnet' @((Join-Path $proofRoot 'backend/gateway/ProgressServer/bin/Release/net10.0/ProgressServer.dll')) @{
        ASPNETCORE_URLS = "http://127.0.0.1:$ProgressPort"
        PROGRESS_RUNTIME_MODE = 'IsolatedProof'
        PROGRESS_ISOLATED_REWARD_PROOF_MODE = 'false'
        PROGRESS_SERVICE_SECRET = $proofServiceSecret
        PROGRESS_POSTGRES_CONNECTION_STRING = "Host=127.0.0.1;Port=$PostgresPort;Database=postgres;Username=postgres;Password=$proofDatabasePassword"
    }
    Wait-ProofPort $ProgressPort $progress
    $auth = Start-ProofProcess 'auth' 'dotnet' @((Join-Path $proofRoot 'backend/gateway/AuthServer/bin/Release/net10.0/AuthServer.dll')) @{
        AUTH_ENVIRONMENT = 'Development'; AUTH_TOKEN_SECRET = $proofAuthSecret
        AUTH_DB_PATH = (Join-Path $proofRun 'auth.db'); AUTH_PORT = $AuthPort
    }
    Wait-ProofPort $AuthPort $auth
    $proofClientIndex = 0
    foreach ($port in @($GatewayPortA, $GatewayPortB)) {
        $gateway = Start-ProofProcess 'gateway' 'dotnet' @((Join-Path $proofRoot 'backend/gateway/GatewayServer/bin/Release/net10.0/GatewayServer.dll')) @{
            GATEWAY_ENVIRONMENT = 'Development'; AUTH_TOKEN_SECRET = $proofAuthSecret
            GATEWAY_SERVER_SECRET = $proofServiceSecret; GATEWAY_CONNECTION_KEY = $proofConnectionKey
            GATEWAY_UDP_PORT = $port; PROGRESS_SERVICE_ADDRESS = "http://127.0.0.1:$ProgressPort"
            PROGRESS_SERVICE_SECRET = $proofServiceSecret
        }
        Start-Sleep -Milliseconds 500
        if ($gateway.HasExited) { throw "Gateway failed on UDP $port." }
        if ($ClientExecutable) {
            $proofRole = @('A', 'B')[$proofClientIndex++]
            $proofClientArguments = @('-tradeProof', '-gateway', "127.0.0.1:$port", '-authServer', "http://127.0.0.1:$AuthPort", '-screen-width', '1100', '-screen-height', '900', '-screen-fullscreen', '0', '-logFile', (Join-Path $proofRun "$proofRole-player.log"))
            if ($AutomatedDemo) { $proofClientArguments += '-tradeProofDemo' }
            $null = Start-ProofProcess 'client' $ClientExecutable $proofClientArguments @{
                GATEWAY_CONNECTION_KEY = $proofConnectionKey
                TRADE_DEMO_ROLE = $proofRole
                TRADE_DEMO_DIRECTORY = $proofRun
            }
        }
    }
    Write-Host "Trade proof ready: Gateway UDP $GatewayPortA / $GatewayPortB; Progress TCP $ProgressPort."
    Write-Host 'This is an isolated disposable demo. Its PostgreSQL data is removed on exit.'
    if ($AutomatedDemo) {
        $proofDeadline = [DateTime]::UtcNow.AddSeconds(150)
        foreach ($proofRole in @('A', 'B')) {
            $proofResultPath = Join-Path $proofRun "$proofRole.result"
            while (!(Test-Path -LiteralPath $proofResultPath)) {
                if ([DateTime]::UtcNow -ge $proofDeadline) { throw "Client $proofRole demo timed out. Logs: $proofRun" }
                Start-Sleep -Milliseconds 250
            }
            $proofResult = Get-Content -LiteralPath $proofResultPath -Raw
            Write-Host $proofResult
            if (!$proofResult.StartsWith('PASS ')) { throw "Client $proofRole demo failed. Logs: $proofRun" }
        }
        Write-Host "Both real Unity clients verified committed assets. Results: $proofRun"
    }
    if (!$SmokeTest) { $null = Read-Host 'Press Enter to stop the processes and remove the demo database' }
}
finally {
    foreach ($process in $proofProcesses) {
        try { if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit(5000) | Out-Null } } finally { $process.Dispose() }
    }
    if ($proofContainerCreated) { & docker rm --force --volumes $proofContainer | Out-Null }
}
