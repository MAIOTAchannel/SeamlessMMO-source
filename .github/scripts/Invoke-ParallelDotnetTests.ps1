# 独立した dotnet test プロジェクトを同時に実行し、全プロセスの終了を待ってから結果をまとめる。
# CI の backend-cicd から Windows PowerShell 5.1 で呼ぶ。各プロジェクトは --no-build で実行するため、
# 呼び出し前に Release ビルドを済ませておくこと。
# 同じ Group のテストは記載順に 1 つずつ実行し、異なる Group 同士を同時に実行する（Group 省略時は Name）。
#   & .github/scripts/Invoke-ParallelDotnetTests.ps1 -Tests @(
#       @{ Name = 'backend-tests'; Group = 'progress-domain'; Project = 'backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj' })
param(
    [Parameter(Mandatory = $true)]
    [hashtable[]] $Tests,
    [string] $ResultsDirectory = 'artifacts/test-results',
    [int] $TimeoutMinutes = 30
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $ResultsDirectory | Out-Null
$logDirectory = Join-Path $ResultsDirectory 'logs'
New-Item -ItemType Directory -Force $logDirectory | Out-Null

$queues = [ordered]@{}
foreach ($test in $Tests) {
    $group = if ($test.Group) { $test.Group } else { $test.Name }
    if (-not $queues.Contains($group)) { $queues[$group] = New-Object System.Collections.Queue }
    $queues[$group].Enqueue($test)
}

function Start-DotnetTest([hashtable] $test) {
    $stdout = Join-Path $logDirectory ($test.Name + '.log')
    $stderr = Join-Path $logDirectory ($test.Name + '.err.log')
    $arguments = 'test "' + $test.Project + '" -c Release --no-build --logger "trx;LogFileName=' + $test.Name + '.trx" --results-directory "' + $ResultsDirectory + '"'
    $process = Start-Process -FilePath 'dotnet' -ArgumentList $arguments -NoNewWindow -PassThru `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    # Handle を先に取得しておかないと、終了後に ExitCode が $null になる（Windows PowerShell 5.1）。
    $null = $process.Handle
    Write-Host "Started $($test.Name) (pid $($process.Id))"
    return [pscustomobject]@{ Name = $test.Name; Process = $process; Stdout = $stdout; Stderr = $stderr }
}

function Write-DotnetTestLog($run) {
    $elapsed = [int]($run.Process.ExitTime - $run.Process.StartTime).TotalSeconds
    Write-Host "::group::$($run.Name) (${elapsed}s)"
    # dotnet はリダイレクト先へ UTF-8 で書く。
    Get-Content -Encoding UTF8 $run.Stdout
    if ((Get-Item $run.Stderr).Length -gt 0) { Get-Content -Encoding UTF8 $run.Stderr }
    Write-Host '::endgroup::'
}

$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
$running = @{}
$failed = @()
while ($true) {
    foreach ($group in @($queues.Keys)) {
        if (-not $running.ContainsKey($group) -and $queues[$group].Count -gt 0) {
            $running[$group] = Start-DotnetTest $queues[$group].Dequeue()
        }
    }
    if ($running.Count -eq 0) { break }

    foreach ($group in @($running.Keys)) {
        $run = $running[$group]
        if (-not $run.Process.HasExited) { continue }
        $run.Process.WaitForExit()
        if ($run.Process.ExitCode -ne 0) { $failed += "$($run.Name) (exit code $($run.Process.ExitCode))" }
        Write-DotnetTestLog $run
        $running.Remove($group)
    }

    if ($running.Count -gt 0 -and (Get-Date) -gt $deadline) {
        foreach ($run in @($running.Values)) {
            # dotnet test は testhost を子プロセスで起動するため、プロセスツリーごと止める。
            & taskkill /T /F /PID $run.Process.Id | Out-Null
            $run.Process.WaitForExit()
            $failed += "$($run.Name) (timed out after $TimeoutMinutes minutes)"
            Write-DotnetTestLog $run
        }
        foreach ($queue in $queues.Values) {
            foreach ($test in $queue) { $failed += "$($test.Name) (not started before the timeout)" }
        }
        break
    }
    Start-Sleep -Seconds 2
}

if ($failed.Count -gt 0) {
    foreach ($name in $failed) { Write-Host "::error::dotnet test failed: $name" }
    exit 1
}
