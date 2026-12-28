[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('csharp-before','cpp-replacement','csharp-after')] [string]$Phase,
    [Parameter(Mandatory)] [ValidateSet('compose.yaml','compose-cs.yaml')] [string]$ComposeFile,
    [Parameter(Mandatory)] [ValidatePattern('\Acppfinal[0-9a-f]{12}\z')] [string]$Project,
    [Parameter(Mandatory)] [pscredential]$Account,
    [Parameter(Mandatory)] [string]$RunId,
    [Parameter(Mandatory)] [string]$ResultFile
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location $PSScriptRoot
if ((docker context show) -ne 'desktop-linux') { throw 'Expected local Docker Desktop Linux.' }
$gateway = "$Project-gateway-1"
if ((docker --context desktop-linux inspect --format '{{index .Config.Labels "com.docker.compose.project"}}' $gateway) -ne $Project) {
    throw 'Expected disposable rehearsal gateway.'
}
$timeline = "$RunId-$Phase-scenarios.log"
$result = [ordered]@{}
$players = [Collections.Generic.List[Diagnostics.Process]]::new()

function Log([string]$Message) {
    Add-Content -LiteralPath $timeline ("{0} {1}" -f [DateTime]::UtcNow.ToString('O'), $Message)
}
function Query([string]$Sql) {
    docker --context desktop-linux compose -p $Project -f $ComposeFile exec -T postgres psql -X -v ON_ERROR_STOP=1 -U compat -d compat -Atc $Sql
}
function Await([int]$Seconds, [string]$Description, [scriptblock]$Condition) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 180
    } while ($watch.Elapsed.TotalSeconds -lt $Seconds)
    throw "Timed out awaiting $Description"
}
function Start-Player([string]$Label, [string[]]$Arguments) {
    if (Get-Process -Name MmoClient -ErrorAction SilentlyContinue) { throw 'A client is already running.' }
    $p = & ./launch-client.ps1 -Client develop1118 -Log "$RunId-$Label.player.log" -Account $Account -ScenarioArguments $Arguments
    $players.Add($p)
    Log "client $Label pid=$($p.Id)"
    return $p
}
function Stop-Player([Diagnostics.Process]$Player, [switch]$Abrupt) {
    if (!$Player.HasExited) {
        if ($Abrupt) { $Player.Kill() }
        else {
            $matches = @(Get-Process -Name MmoClient -ErrorAction SilentlyContinue)
            if ($matches.Count -ne 1 -or $matches[0].Id -ne $Player.Id) { throw 'Could not identify the owned Unity client.' }
            $closed = agent-desktop close-app MmoClient | ConvertFrom-Json
            if (!$closed.ok) { throw 'Could not request ordinary Unity window close.' }
        }
        if (!$Player.WaitForExit(18000)) { throw 'Client close timed out.' }
    }
}
function Log-Match([string]$File, [string]$Pattern) {
    (Test-Path -LiteralPath $File) -and (Select-String -LiteralPath $File -Pattern $Pattern -Quiet)
}
function Lifecycle {
    Query "SELECT count(*) FILTER(WHERE state='Active'),count(*) FILTER(WHERE state='Prepared'),(SELECT count(*) FROM trade_proof.player_lifecycle_recovery_claim),(SELECT count(*) FROM trade_proof.player_lifecycle_recovery_completion) FROM trade_proof.player_zone_placement;"
}
function Await-Drain {
    Await 100 'retirement and claim drain' { (Lifecycle) -match '^0\|0\|0\|\d+$' }
    Log "drained (Active|Prepared|claims|completed): $(Lifecycle)"
}
function Invoke-Quest([string]$Action, [string]$Quest, [string]$Label) {
    if (!(Test-Path -LiteralPath $env:CPP_REHEARSAL_CLIENT_DLL)) { throw 'Missing compiled wire client.' }
    if (Get-Process -Name MmoClient -ErrorAction SilentlyContinue) { throw 'A client is already running.' }
    $env:CPP_REHEARSAL_USERNAME = $Account.UserName
    $env:CPP_REHEARSAL_PASSWORD = $Account.GetNetworkCredential().Password
    try {
        $json = dotnet $env:CPP_REHEARSAL_CLIENT_DLL $Action $Quest
        if ($LASTEXITCODE -ne 0) { throw "The protocol quest client failed: $Label" }
    } finally {
        $env:CPP_REHEARSAL_USERNAME = $null
        $env:CPP_REHEARSAL_PASSWORD = $null
    }
    $json | Set-Content -LiteralPath "$RunId-$Label.quest.json" -Encoding utf8
    $sample = $json | ConvertFrom-Json
    if ($sample.quest -ne $Quest -or $sample.questStatus -ne 1) { throw "Expected an Active $Quest." }
    $database = Query "SELECT q.status,r.progress_revision FROM trade_proof.player_quest q JOIN trade_proof.player_root r USING(user_id) WHERE q.quest_id='$Quest';"
    if ($database -ne "1|$($sample.revision)") { throw "Quest and Canonical V6 revision did not match: $Label" }
    if ($Action -eq 'accept' -and [long]$sample.revision -le [long]$sample.previousRevision) { throw 'Expected a non-initial revision change.' }
    Await-Drain
    return [long]$sample.revision
}

function Transfer-Disconnect([string]$When) {
    $label = "cpp-$When"
    $log = "$RunId-$label.player.log"
    $p = Start-Player $label @('-starterTownStage3Routes', "$PSScriptRoot/movement-hold-route.json",
        '-starterTownStage3Result', "$PSScriptRoot/$RunId-$label.stage3.json")
    Await 100 'client admission' { Log-Match $log '\[Client\] Session accepted:' }
    if ($When -eq 'mid-transfer') {
        Await 120 'prepared placement before destination binding' {
            if (Log-Match $log 'Zone transferred: zoneId=23') { throw 'Destination bound before the mid-transfer sample.' }
            (Lifecycle) -match '^\d+\|[1-9]\d*\|'
        }
        if (Log-Match $log 'Zone transferred: zoneId=23') { throw 'Mid-transfer window closed before disconnect.' }
    } else {
        Await 120 'destination binding' { Log-Match $log 'Zone transferred: zoneId=23' }
    }
    Stop-Player $p -Abrupt
    Log "client disconnected $When"
    Confirm-Login "$label-relogin"
    return $true
}
function Confirm-Login([string]$Label) {
    $p = Start-Player $Label @()
    Await 90 'relogin and Active placement' {
        (Log-Match "$RunId-$Label.player.log" '\[Client\] Session accepted:') -and ((Lifecycle) -match '^[1-9]\d*\|')
    }
    Stop-Player $p
    Await-Drain
}

try {
    if ((Query 'SELECT count(*) FROM trade_proof.player_root;') -ne '1') {
        throw 'The rehearsal must isolate a single fixture account.'
    }
    switch ($Phase) {
        'csharp-before' {
            $result.csharpReward = (Invoke-Quest accept q_slime_hunt 'csharp-quest') -gt 0
            $client = Start-Player 'force-active' @()
            Await 90 'active placement for fault drill' { (Lifecycle) -match '^[1-9]\d*\|' }
            Stop-Player $client -Abrupt
            $retry = Start-Player 'force-claim' @()
            $killCondition = ''
            Await 70 'simultaneous Active placement and unfinished recovery claim' {
                $sample = Lifecycle
                if ($sample -match '^[1-9]\d*\|\d+\|[1-9]\d*\|\d+$') {
                    $script:killCondition = $sample
                    docker --context desktop-linux kill --signal KILL $gateway | Out-Null
                    return $true
                }
                return $false
            }
            Log "immediately before SIGKILL (Active|Prepared|claims|completed): $killCondition"
            $exit = docker --context desktop-linux inspect --format '{{.State.ExitCode}}' $gateway
            if ($exit -ne '137') { throw "Unexpected Gateway exit: $exit" }
            Log 'SIGKILL recorded exit=137'
            Stop-Player $retry -Abrupt
            $result.forcedStopWithActiveAndClaim = $true
        }
        'cpp-replacement' {
            $completedBefore = (Select-String -LiteralPath "$RunId-csharp-before-scenarios.log" -Pattern 'before SIGKILL .*: ([0-9|]+)$').Matches[0].Groups[1].Value.Split('|')[3]
            $expected = (Get-Content "$RunId-csharp-quest.quest.json" -Raw | ConvertFrom-Json).revision
            $result.readCsharpReward = (Invoke-Quest read q_slime_hunt 'cpp-read-csharp') -eq $expected
            if ([long](Lifecycle).Split('|')[3] -le [long]$completedBefore) { throw 'C++ recovery completion did not advance after C# kill.' }
            $result.recoveredForcedStop = $true
            $result.cppReward = (Invoke-Quest accept q_startertown_exploration 'cpp-quest') -gt $expected
            $result.midTransferDisconnect = Transfer-Disconnect 'mid-transfer'
            $result.postTransferDisconnect = Transfer-Disconnect 'post-transfer'
        }
        'csharp-after' {
            $expected = (Get-Content "$RunId-cpp-quest.quest.json" -Raw | ConvertFrom-Json).revision
            $result.readCppReward = (Invoke-Quest read q_startertown_exploration 'csharp-read-cpp') -eq $expected
            Confirm-Login 'csharp-recovered'
            $result.recoveredAndRetired = $true
        }
    }
} finally {
    foreach ($p in $players) {
        if (!$p.HasExited) { Stop-Player $p -Abrupt }
    }
    $result | ConvertTo-Json | Set-Content -LiteralPath $ResultFile -Encoding utf8
}


