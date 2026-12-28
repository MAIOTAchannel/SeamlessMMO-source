#requires -Version 7.0
[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path ([IO.Path]::GetTempPath()) ('seamless-sync-' + [Guid]::NewGuid().ToString('N'))))

$ErrorActionPreference = 'Stop'
$haRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$haRunId = 'seamless-sync-' + [Guid]::NewGuid().ToString('N')
$haPrimary = "$haRunId-primary"
$haStandby = "$haRunId-standby"
$haPassword = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$haSecret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$haProcesses = [Collections.Generic.List[Diagnostics.Process]]::new()
$haClients = [Collections.Generic.List[Net.Http.HttpClient]]::new()
$haReport = [ordered]@{ Passed = $false; Scope = 'Two disposable PostgreSQL containers on one Docker host; synchronous replication and scripted promotion, not host-loss HA'; StartedAtUtc = [DateTimeOffset]::UtcNow; CommitWaitObserved = $false; CommittedAssetsPreserved = $false }
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null

function Invoke-HaProcess([string]$Executable, [string[]]$Arguments, [hashtable]$Variables = @{}) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    foreach ($entry in $Variables.GetEnumerator()) { $info.Environment[$entry.Key] = [string]$entry.Value }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(60000)) { $process.Kill($true); throw "$Executable timed out." }
        $text = $stdout.GetAwaiter().GetResult()
        $null = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw "$Executable exited with code $($process.ExitCode)." }
        return $text.Trim()
    }
    finally { $process.Dispose() }
}

function Get-HaPort {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { return $listener.LocalEndpoint.Port } finally { $listener.Stop() }
}

function Invoke-HaSql([string]$Container, [string]$Sql) {
    return Invoke-HaProcess 'docker' @('exec', $Container, 'psql', '-U', 'postgres', '-d', 'postgres', '-At', '-v', 'ON_ERROR_STOP=1', '-c', $Sql)
}

function Wait-HaDatabase([string]$Container) {
    for ($attempt = 0; $attempt -lt 90; $attempt++) {
        try { $null = Invoke-HaProcess 'docker' @('exec', $Container, 'pg_isready', '-U', 'postgres'); return } catch { Start-Sleep -Milliseconds 500 }
    }
    throw 'PostgreSQL readiness timed out.'
}

function Start-HaProgress([int]$DatabasePort) {
    $port = Get-HaPort
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.ArgumentList.Add((Join-Path $haRoot 'backend/gateway/ProgressServer/bin/Release/net10.0/ProgressServer.dll'))
    $info.Environment['ASPNETCORE_URLS'] = "http://127.0.0.1:$port"
    $info.Environment['PROGRESS_SERVICE_SECRET'] = $haSecret
    $info.Environment['PROGRESS_RUNTIME_MODE'] = 'IsolatedProof'
    $info.Environment['PROGRESS_ISOLATED_REWARD_PROOF_MODE'] = 'false'
    $info.Environment['PROGRESS_POSTGRES_CONNECTION_STRING'] = "Host=127.0.0.1;Port=$DatabasePort;Database=postgres;Username=postgres;Password=$haPassword"
    $process = [Diagnostics.Process]::Start($info)
    $haProcesses.Add($process)
    $process.BeginOutputReadLine()
    $process.BeginErrorReadLine()
    $client = [Net.Http.HttpClient]::new()
    $client.BaseAddress = [Uri]::new("http://127.0.0.1:$port")
    $client.Timeout = [TimeSpan]::FromSeconds(30)
    $client.DefaultRequestHeaders.Add('X-Progress-Secret', $haSecret)
    $haClients.Add($client)
    for ($attempt = 0; $attempt -lt 90; $attempt++) {
        if ($process.HasExited) { throw 'Progress exited before readiness.' }
        try {
            $response = $client.GetAsync('/health').GetAwaiter().GetResult()
            try { if ($response.IsSuccessStatusCode) { return $client } } finally { $response.Dispose() }
        } catch { }
        Start-Sleep -Milliseconds 500
    }
    throw 'Progress readiness timed out.'
}

function Start-HaRequest([Net.Http.HttpClient]$Client, [string]$Route, [hashtable]$Body) {
    $content = [Net.Http.StringContent]::new(($Body | ConvertTo-Json -Depth 12 -Compress), [Text.Encoding]::UTF8, 'application/json')
    return @{ Task = $Client.PostAsync($Route, $content); Content = $content }
}

function Complete-HaRequest([hashtable]$Request) {
    $response = $null
    try {
        $response = $Request.Task.GetAwaiter().GetResult()
        if (!$response.IsSuccessStatusCode) { throw "Progress HTTP $([int]$response.StatusCode)." }
        return $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
    }
    finally { if ($response) { $response.Dispose() }; $Request.Content.Dispose() }
}

try {
    $null = Invoke-HaProcess 'dotnet' @('build', (Join-Path $haRoot 'backend/gateway/ProgressServer/ProgressServer.csproj'), '-c', 'Release', '--nologo', '-v:q')
    $null = Invoke-HaProcess 'docker' @('network', 'create', $haRunId)
    $haPrimaryPort = Get-HaPort
    $haStandbyPort = Get-HaPort
    while ($haStandbyPort -eq $haPrimaryPort) { $haStandbyPort = Get-HaPort }
    $null = Invoke-HaProcess 'docker' @('run', '--detach', '--name', $haPrimary, '--network', $haRunId, '--network-alias', 'primary', '--publish', "127.0.0.1:${haPrimaryPort}:5432", '--env', 'POSTGRES_PASSWORD', 'postgres:16-alpine', '-c', 'wal_level=replica', '-c', 'wal_keep_size=256MB') @{ POSTGRES_PASSWORD = $haPassword }
    Wait-HaDatabase $haPrimary
    $null = Invoke-HaProcess 'docker' @('exec', $haPrimary, 'sh', '-c', 'echo "host replication all all scram-sha-256" >> "$PGDATA/pg_hba.conf"')
    $null = Invoke-HaSql $haPrimary 'SELECT pg_reload_conf();'
    $haBootstrap = 'if [ ! -f "$PGDATA/PG_VERSION" ]; then pg_basebackup --dbname="host=primary user=postgres application_name=standby" -D "$PGDATA" -R -X stream --checkpoint=fast && chown -R postgres:postgres "$PGDATA" || exit 1; fi; exec docker-entrypoint.sh postgres'
    $null = Invoke-HaProcess 'docker' @('run', '--detach', '--name', $haStandby, '--network', $haRunId, '--publish', "127.0.0.1:${haStandbyPort}:5432", '--env', 'PGPASSWORD', '--entrypoint', 'sh', 'postgres:16-alpine', '-c', $haBootstrap) @{ PGPASSWORD = $haPassword }
    Wait-HaDatabase $haStandby
    $null = Invoke-HaSql $haPrimary "ALTER SYSTEM SET synchronous_standby_names = 'FIRST 1 (standby)';"
    $null = Invoke-HaSql $haPrimary "ALTER SYSTEM SET synchronous_commit = 'remote_apply';"
    $null = Invoke-HaSql $haPrimary 'SELECT pg_reload_conf();'
    $haSyncReady = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        if ((Invoke-HaSql $haPrimary "SELECT count(*) FROM pg_stat_replication WHERE application_name='standby' AND sync_state='sync' AND state='streaming';") -eq '1') { $haSyncReady = $true; break }
        Start-Sleep -Milliseconds 500
    }
    if (!$haSyncReady -or (Invoke-HaSql $haPrimary 'SHOW synchronous_commit;') -ne 'remote_apply') { throw 'Synchronous replication was not established.' }
    $haClient = Start-HaProgress $haPrimaryPort
    $haA = Complete-HaRequest (Start-HaRequest $haClient '/api/progress/session' @{ UserId = 'sync-a'; SessionId = 'sync-session-a' })
    $haB = Complete-HaRequest (Start-HaRequest $haClient '/api/progress/session' @{ UserId = 'sync-b'; SessionId = 'sync-session-b' })
    if ($haA.Response.Outcome -ne 'Ok' -or $haB.Response.Outcome -ne 'Ok') { throw 'Session registration failed.' }

    $null = Invoke-HaProcess 'docker' @('stop', '--time', '1', $haStandby)
    $haBody = @{ UserId = 'sync-a'; SessionEpoch = $haA.SessionEpoch; Command = @{ Operation = 'CreateTrade'; CommandEpoch = $haA.Response.CommandEpoch; Sequence = $haA.Response.NextSequence; PeerUserId = 'sync-b' } }
    $haPending = Start-HaRequest $haClient '/api/progress/command' $haBody
    Start-Sleep -Seconds 2
    if ($haPending.Task.IsCompleted) { $null = Complete-HaRequest $haPending; throw 'Command returned while the synchronous standby was stopped.' }
    if ([int](Invoke-HaSql $haPrimary "SELECT count(*) FROM pg_stat_activity WHERE wait_event='SyncRep';") -lt 1) { throw 'The pending response was not verified as a synchronous replication wait.' }
    $haReport.CommitWaitObserved = $true
    # 再起動時はバックアップを取り直さず、既存のstandbyデータで再開する。
    $null = Invoke-HaProcess 'docker' @('start', $haStandby)
    Wait-HaDatabase $haStandby
    $haCreated = Complete-HaRequest $haPending
    if ($haCreated.Outcome -ne 'Created' -or !$haCreated.Recorded) { throw 'Command did not commit after standby resumed.' }
    $haOfferB = Complete-HaRequest (Start-HaRequest $haClient '/api/progress/command' @{ UserId = 'sync-b'; SessionEpoch = $haB.SessionEpoch; Command = @{ Operation = 'UpdateOffer'; CommandEpoch = $haB.Response.CommandEpoch; Sequence = 1; TradeId = $haCreated.Trade.TradeId; OfferVersion = 0; Gold = 25 } })
    if ($haOfferB.Outcome -ne 'OfferUpdated') { throw 'B offer failed.' }
    $haOfferA = Complete-HaRequest (Start-HaRequest $haClient '/api/progress/command' @{ UserId = 'sync-a'; SessionEpoch = $haA.SessionEpoch; Command = @{ Operation = 'UpdateOffer'; CommandEpoch = $haA.Response.CommandEpoch; Sequence = 2; TradeId = $haCreated.Trade.TradeId; OfferVersion = $haOfferB.Trade.OfferVersion; Lines = @(@{ StackId = $haA.Response.Player.Stacks[0].StackId; Quantity = 1 }) } })
    if ($haOfferA.Outcome -ne 'OfferUpdated') { throw 'A offer failed.' }
    $haAcceptA = Complete-HaRequest (Start-HaRequest $haClient '/api/progress/command' @{ UserId = 'sync-a'; SessionEpoch = $haA.SessionEpoch; Command = @{ Operation = 'AcceptOffer'; CommandEpoch = $haA.Response.CommandEpoch; Sequence = 3; TradeId = $haCreated.Trade.TradeId; OfferVersion = $haOfferA.Trade.OfferVersion; OfferHash = $haOfferA.Trade.OfferHash } })
    if ($haAcceptA.Outcome -ne 'AcceptedAwaitingPeer') { throw 'A accept failed.' }
    $haAcceptB = Complete-HaRequest (Start-HaRequest $haClient '/api/progress/command' @{ UserId = 'sync-b'; SessionEpoch = $haB.SessionEpoch; Command = @{ Operation = 'AcceptOffer'; CommandEpoch = $haB.Response.CommandEpoch; Sequence = 2; TradeId = $haCreated.Trade.TradeId; OfferVersion = $haOfferA.Trade.OfferVersion; OfferHash = $haOfferA.Trade.OfferHash } })
    if ($haAcceptB.Outcome -ne 'Completed' -or !$haAcceptB.Recorded) { throw 'Transfer did not commit.' }
    $haBefore = Complete-HaRequest (Start-HaRequest $haClient '/api/progress/command' @{ UserId = 'sync-a'; SessionEpoch = $haA.SessionEpoch; Command = @{ Operation = 'GetPlayer' } })
    $haBeforeB = Complete-HaRequest (Start-HaRequest $haClient '/api/progress/command' @{ UserId = 'sync-b'; SessionEpoch = $haB.SessionEpoch; Command = @{ Operation = 'GetPlayer' } })
    if ($haBefore.Player.Gold -ne 125 -or $haBefore.Player.Stacks[0].Quantity -ne 4) { throw 'Committed transfer assets differ from expected values.' }
    if ($haBeforeB.Player.Gold -ne 75 -or $haBeforeB.Player.Stacks[0].Quantity -ne 6) { throw 'Committed peer assets differ from expected values.' }

    $haRecovery = [Diagnostics.Stopwatch]::StartNew()
    $null = Invoke-HaProcess 'docker' @('kill', '--signal', 'KILL', $haPrimary)
    $null = Invoke-HaProcess 'docker' @('exec', '--user', 'postgres', $haStandby, 'pg_ctl', 'promote', '-w')
    if ((Invoke-HaSql $haStandby 'SELECT pg_is_in_recovery();') -ne 'f') { throw 'Standby was not promoted.' }
    $haSuccessor = Start-HaProgress $haStandbyPort
    $haAfter = Complete-HaRequest (Start-HaRequest $haSuccessor '/api/progress/command' @{ UserId = 'sync-a'; SessionEpoch = $haA.SessionEpoch; Command = @{ Operation = 'GetPlayer' } })
    $haAfterB = Complete-HaRequest (Start-HaRequest $haSuccessor '/api/progress/command' @{ UserId = 'sync-b'; SessionEpoch = $haB.SessionEpoch; Command = @{ Operation = 'GetPlayer' } })
    $haReplay = Complete-HaRequest (Start-HaRequest $haSuccessor '/api/progress/command' $haBody)
    $haRecovery.Stop()
    if ($haAfter.Outcome -ne 'Ok' -or ($haBefore.Player | ConvertTo-Json -Depth 12 -Compress) -ne ($haAfter.Player | ConvertTo-Json -Depth 12 -Compress)) { throw 'Committed player snapshot changed across promotion.' }
    if ($haAfterB.Outcome -ne 'Ok' -or ($haBeforeB.Player | ConvertTo-Json -Depth 12 -Compress) -ne ($haAfterB.Player | ConvertTo-Json -Depth 12 -Compress)) { throw 'Committed peer snapshot changed across promotion.' }
    if ($haReplay.Outcome -ne 'Created' -or !$haReplay.Recorded -or $haReplay.Trade.TradeId -ne $haCreated.Trade.TradeId) { throw 'Committed command replay changed across promotion.' }
    $haReport.CommittedAssetsPreserved = $true
    $haReport.ScriptedRecoveryMilliseconds = $haRecovery.Elapsed.TotalMilliseconds
    $haReport.Passed = $true
}
catch {
    $haReport.Failure = $_.Exception.GetType().Name + ': ' + $_.Exception.Message
    throw
}
finally {
    foreach ($client in $haClients) { $client.Dispose() }
    foreach ($process in $haProcesses) {
        try { if (!$process.HasExited) { $process.Kill($true); $null = $process.WaitForExit(5000) } } finally { $process.Dispose() }
    }
    foreach ($container in @($haStandby, $haPrimary)) { try { $null = Invoke-HaProcess 'docker' @('rm', '--force', '--volumes', $container) } catch { } }
    try { $null = Invoke-HaProcess 'docker' @('network', 'rm', $haRunId) } catch { }
    $haReport.FinishedAtUtc = [DateTimeOffset]::UtcNow
    $haReport | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'synchronous-replica-report.json') -Encoding utf8
    Write-Host "Synchronous replica proof Passed=$($haReport.Passed). Results: $OutputDirectory"
}
