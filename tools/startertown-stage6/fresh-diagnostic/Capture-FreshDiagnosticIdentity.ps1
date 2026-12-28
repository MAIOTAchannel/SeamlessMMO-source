# Read-only NOTE observations; only new protected evidence files are written.
[CmdletBinding(DefaultParameterSetName='Capture')]
param(
    [Parameter(Mandatory=$true)][string]$FrozenCollectorPath,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][string]$RuntimeDirectory,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][string]$ReviewedRuntimeManifestPath,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][ValidatePattern('^[A-F0-9]{64}$')][string]$ReviewedRuntimeManifestSha256,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][string]$ConfigPath,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][string]$AdmissionPath,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][ValidatePattern('^[A-F0-9]{64}$')][string]$AdmissionSha256,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][string]$ServerManifest,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][string]$BackendManifest,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][int[]]$MainMetricsPorts,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][string]$OutputPath,
    [Parameter(Mandatory=$true,ParameterSetName='Capture')][string]$EvidencePath,
    [Parameter(Mandatory=$true,ParameterSetName='Library')][switch]$LibraryOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$frozenPin='94DD6AC83DF5E36E523AFB851B06BC893A0BFB7AF27D205EE444F403FA2EB222'
$serverPin='E2351A22B0C9F1A61989B723BFF0E035A96B04FEF65B1A81C2715EE6D7FDFBB0'
$backendPin='1237F6CA4FE0B46F8A764425D3CAE8776C9A8CD97333B8C27DF9884DF3150924'
# Reuse precisely the reviewed helper definitions, never execute the old capture body.
if ((Get-FileHash -LiteralPath $FrozenCollectorPath).Hash -cne $frozenPin) { throw 'FrozenCollectorPinMismatch' }
$tokens=$null;$parseErrors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($FrozenCollectorPath,[ref]$tokens,[ref]$parseErrors)
if (@($parseErrors).Count -ne 0) { throw 'FrozenCollectorParseFailure' }
$helperNames=@('Require','Hash-Bytes','Canonical-Guid','Save-NewAtomic','Safe-ProcessProof','Owned-Listener','Assert-GatewayLogBinding','Assert-RegistryPublication')
foreach($name in $helperNames) {
    $nodes=@($ast.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -ceq $name})
    if($nodes.Count -ne 1){throw 'FrozenHelperDefinitionMismatch'}
    . ([ScriptBlock]::Create($nodes[0].Extent.Text))
}
function Assert-FreshPortMap($Configuration,[int[]]$ForwardPorts) {
    $profile=Get-RuntimeProfile $Configuration
    Require ($profile.kind -ceq 'FreshDiagnostic') 'FreshProfileRequired'
    $ports=@(Get-RuntimePorts $Configuration)
    Require ($ports.Count -eq 17 -and @($ports|Sort-Object -Unique).Count -eq 17) 'FreshPortMapRequired'
    $expected=@{auth=27070;manager=27060;progress=27080;progressMetrics=29185;gateway=29050;gatewayZone=29051;gatewayMetrics=29184;postgres=25432;redis=26379}
    foreach($name in $expected.Keys){Require ($profile.ports.$name -eq $expected[$name]) 'ReviewedFreshEndpointRequired'}
    foreach($id in 21..24){$zone=@($Configuration.zones|Where-Object id -eq $id);Require ($zone.Count -eq 1 -and $zone[0].port -eq (30000+$id) -and $zone[0].metrics -eq (31000+$id)) 'ReviewedFreshZoneEndpointRequired'}
    Require ($ForwardPorts.Count -eq 4 -and @($ForwardPorts|Sort-Object -Unique).Count -eq 4) 'FourForwardPortsRequired'
    foreach($port in $ForwardPorts) { Require ($port -ge 1024 -and $port -le 65535 -and $port -notin $ports -and $port -notin @(21121,21122,21123,21124)) 'InvalidFreshForwardPort' }
    $profile
}
function Owned-FreshUdpListener([int]$Port,[int]$ProcessId) {
    $listeners=@(Get-NetUDPEndpoint -LocalPort $Port -ErrorAction Stop)
    Require ($listeners.Count -gt 0 -and @($listeners|Where-Object OwningProcess -ne $ProcessId).Count -eq 0) 'FreshUdpOwnershipMismatch'
}
function Assert-FreshPhysicalPath([string]$Path) {
    $item=Get-Item -LiteralPath ([IO.Path]::GetFullPath($Path))
    while($null -ne $item) {
        Require (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'FreshReviewedPathContainsReparse'
        if($item -is [IO.FileInfo]){$item=$item.Directory}else{$item=$item.Parent}
    }
}
function Import-ReviewedFreshRuntime([string]$Directory,[string]$ManifestPath,[string]$ManifestHash) {
    Assert-FreshPhysicalPath $Directory;Assert-FreshPhysicalPath $ManifestPath
    Require ((Get-FileHash -LiteralPath $ManifestPath).Hash -ceq $ManifestHash) 'FreshRuntimeInventoryHashMismatch'
    $manifest=Get-Content -LiteralPath $ManifestPath -Raw -Encoding UTF8|ConvertFrom-Json
    Require ($manifest.schemaVersion -eq 1 -and $manifest.kind -ceq 'RuntimeCandidateInventory') 'FreshRuntimeInventorySchemaMismatch'
    $actual=@(Get-ChildItem -LiteralPath $Directory -File|Where-Object Extension -in @('.ps1','.cs')|Sort-Object Name)
    Require ($actual.Count -gt 0 -and (@($manifest.files.name|Sort-Object)-join '|') -ceq (@($actual.Name)-join '|')) 'FreshRuntimeInventoryIncomplete'
    foreach($file in $actual) {
        Assert-FreshPhysicalPath $file.FullName
        $pin=@($manifest.files|Where-Object name -ceq $file.Name)
        Require ($pin.Count -eq 1 -and $pin[0].sha256 -cmatch '^[A-F0-9]{64}$' -and (Get-FileHash -LiteralPath $file.FullName).Hash -ceq $pin[0].sha256) 'FreshRuntimeSourceHashMismatch'
    }
    $script:RuntimeReviewedCandidatePins=@($manifest.files|ForEach-Object {[pscustomobject]@{path=(Join-Path $Directory $_.name);sha256=$_.sha256}})
    $script:RuntimeReviewedCandidateBound=$true
    . (Join-Path $Directory 'Runtime.ps1')
}
function Fresh-OwnedRecord([string]$Component) {
    $record=Read-RuntimeJson (Get-RuntimeRecordPath $config $Component)
    Require ($record.component -ceq $Component -and $record.status -ceq 'running' -and -not $record.stopRequested -and $null -eq $record.exitCode) 'InactiveComponentRecord'
    Require (Test-RuntimeOwnedProcess $record $config) 'ChildOwnershipMismatch'
    Require (Test-RuntimeOwnedProcess $record $config -HostProcess) 'HostOwnershipMismatch'
    $spec=New-RuntimeTaskSpec $config $ConfigPath $Component $record.bootId $RuntimeDirectory $context
    $sidecar=Read-RuntimeJson (Join-Path $config.stateRoot ('tasks/'+$spec.name+'.json'))
    Require (($sidecar|ConvertTo-Json -Depth 15 -Compress) -ceq ($spec|ConvertTo-Json -Depth 15 -Compress)) 'TaskSidecarMismatch'
    Require (Test-RuntimeTaskRecord $record $spec) 'TaskRecordMismatch'
    $task=Get-RuntimeTask $spec;Assert-RuntimeTask $task $spec
    Require ([string]$task.State -in @('Running','4')) 'TaskNotRunning'
    Require ($record.bootId -ceq $context.bootId) 'FreshBootMismatch'
    $record
}
function Fresh-RegistryObservation {
    $snapshot=Get-RuntimeRegistry $config
    $entries=@(Get-RuntimeGenerations $config)
    Require (Test-RuntimeGenerations $config $snapshot $entries) 'RegistryGenerationMismatch'
    foreach($zone in $config.zones|Sort-Object id) {
        $servers=@($snapshot.zones|ForEach-Object {$_.servers}|Where-Object runtimeZoneId -eq $zone.id)
        $rows=@($entries|Where-Object z -eq $zone.id)
        Require ($servers.Count -eq 1 -and $rows.Count -eq 1) 'RegistryExactRowsRequired'
        $server=$servers[0];$entry=$rows[0]
        Require ($entry.ip -ceq $server.ip -and $server.port -eq $zone.port -and $server.zoneName -ceq $zone.name -and [long]$entry.e -gt [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()) 'RegistryExpiredOrAddressMismatch'
        [pscustomobject][ordered]@{Id=[int]$zone.id;Name=[string]$zone.name;Address=[string]$server.ip;UdpPort=[int]$server.port;ManagerRaw=[string]$server.zoneId;Manager=(Canonical-Guid $server.zoneId);Generation=[long]$entry.g;Revision=[long]$entry.r;HeartbeatSequence=[long]$entry.hs;ExpiresUnixMilliseconds=[long]$entry.e}
    }
}
if($LibraryOnly){return}
try {
    Require ($env:COMPUTERNAME -ieq 'NOTE-SERVER') 'NotebookHostRequired'
    $ConfigPath=[IO.Path]::GetFullPath($ConfigPath);$RuntimeDirectory=[IO.Path]::GetFullPath($RuntimeDirectory)
    . Import-ReviewedFreshRuntime $RuntimeDirectory $ReviewedRuntimeManifestPath $ReviewedRuntimeManifestSha256
    $configHash=(Get-FileHash -LiteralPath $ConfigPath).Hash
    $config=Read-RuntimeConfig $ConfigPath
    Require ((Get-FileHash -LiteralPath $ConfigPath).Hash -ceq $configHash) 'FreshConfigChangedDuringRead'
    $profile=Assert-FreshPortMap $config $MainMetricsPorts
    Assert-RuntimeBundle $config
    $context=Read-RuntimeDiagnosticAdmission -Config $config -ConfigPath $ConfigPath -AdmissionPath $AdmissionPath -AdmissionSha256 $AdmissionSha256 -Mode Capture -ValidationScope BindingOnly
    Require ($context.targetConfigSha256 -ceq $configHash) 'FreshAdmissionConfigMismatch'
    Initialize-RuntimeTypes
    $OutputPath=[IO.Path]::GetFullPath($OutputPath);$EvidencePath=[IO.Path]::GetFullPath($EvidencePath)
    Require ($OutputPath -ine $EvidencePath -and -not(Test-Path -LiteralPath $OutputPath) -and -not(Test-Path -LiteralPath $EvidencePath)) 'NewDistinctOutputsRequired'
    foreach($path in @($OutputPath,$EvidencePath)) {
        $parent=[IO.Path]::GetDirectoryName($path)
        Require ($parent.StartsWith($config.stateRoot.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $parent -PathType Container)) 'FreshEvidenceParentRequired'
        Require ([IO.Path]::GetFileName($path) -cmatch '^[A-Za-z0-9][A-Za-z0-9_.-]{0,100}\.json$') 'FreshEvidenceFileNameRequired'
        [void](Assert-RuntimePathAncestors $parent)
        Assert-RuntimePrivateAcl $parent
    }
    foreach($pin in @(@{path=$ServerManifest;hash=$serverPin},@{path=$BackendManifest;hash=$backendPin})) { Require ((Get-FileHash -LiteralPath $pin.path).Hash -ceq $pin.hash) 'ReviewedManifestPinsRequired' }
    $bundlePin=Hash-Bytes ([Text.Encoding]::ASCII.GetBytes($serverPin+$backendPin))
    Require ($config.bundleId -ceq $bundlePin) 'ManifestBundleMismatch'
    $names=@('StarterTown','StarterTownWest','StarterTownEast','StarterTownSouth');$folders=@('StarterTownCore','StarterTownWest','StarterTownEast','StarterTownSouth')
    $records=@();$zoneProofs=@()
    foreach($i in 0..3) {
        $matches=@($config.zones|Where-Object id -eq (21+$i));Require ($matches.Count -eq 1) 'ExactZoneIdRequired';$zone=$matches[0]
        Require ($zone.name -ceq $names[$i] -and $zone.folder -ceq $folders[$i]) 'ExactZoneConfigurationRequired'
        $record=Fresh-OwnedRecord $zone.name;$exe=Join-Path $config.serverRoot ($zone.folder+'/ZoneServer.exe')
        Require ($record.exe -ieq $exe) 'ZoneExeMismatch'
        $arguments=@('-batchmode','-nographics','-zoneName',$zone.name,'-zoneIntId',[string]$zone.id,'-zonePort',[string]$zone.port,'-metricsPort',[string]$zone.metrics,'-logFile','-')
        $actual=@([Stage5Runtime.ProcessIO]::SplitCommandLine($record.commandLine));$expected=@($exe)+$arguments
        Require ($actual.Count -eq $expected.Count) 'ZoneCommandLengthMismatch'
        foreach($at in 0..($expected.Count-1)){Require ($actual[$at] -ceq $expected[$at]) 'ZoneCommandMismatch'}
        Owned-Listener $zone.metrics $record.pid
        Owned-FreshUdpListener $zone.port $record.pid
        $records+=$record;$zoneProofs+=[ordered]@{Id=[int]$zone.id;Process=(Safe-ProcessProof $record);MetricsListenPort=[int]$zone.metrics;ListenerOwned=$true;ExeSha256=(Get-FileHash -LiteralPath $record.exe).Hash}
    }
    $backendRecords=@()
    foreach($item in @(@{name='Auth';dll='Auth/AuthServer.dll';port=$profile.ports.auth},@{name='ZoneManager';dll='ZM/ZoneManagerServer.dll';port=$profile.ports.manager},@{name='Progress';dll='Progress/ProgressServer.dll';port=$profile.ports.progress},@{name='Gateway';dll='Gateway/GatewayServer.dll';port=$profile.ports.gatewayMetrics})) {
        $record=Fresh-OwnedRecord $item.name;$argv=@([Stage5Runtime.ProcessIO]::SplitCommandLine($record.commandLine))
        Require ($record.exe -ieq $config.dotnet -and $argv.Count -eq 3 -and $argv[0] -ieq $config.dotnet -and $argv[1] -ceq 'exec' -and $argv[2] -ieq (Join-Path $config.backendRoot $item.dll)) 'BackendCommandMismatch'
        Owned-Listener $item.port $record.pid;$backendRecords+=$record
    }
    Require (@((@($records)+@($backendRecords)).bootId|Sort-Object -Unique).Count -eq 1) 'FreshBootMismatch'
    $gateway=@($backendRecords|Where-Object component -eq 'Gateway')[0];$manager=@($backendRecords|Where-Object component -eq 'ZoneManager')[0]
    Owned-FreshUdpListener $profile.ports.gateway $gateway.pid;Owned-FreshUdpListener $profile.ports.gatewayZone $gateway.pid
    Owned-Listener $profile.ports.progressMetrics (@($backendRecords|Where-Object component -eq 'Progress')[0].pid)
    $first=@(Fresh-RegistryObservation);$watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 500;$last=@(Fresh-RegistryObservation);$advanced=$true
        foreach($i in 0..3){Require ($first[$i].Manager -ceq $last[$i].Manager -and $first[$i].Generation -eq $last[$i].Generation) 'RegistryRestartDuringCapture';if($last[$i].HeartbeatSequence -le $first[$i].HeartbeatSequence){$advanced=$false}}
    }while(-not $advanced -and $watch.Elapsed.TotalSeconds -lt 15)
    Require $advanced 'FreshHeartbeatDeadlineExceeded'
    $logPath=Join-Path $config.stateRoot ('logs/'+$gateway.bootId+'/Gateway.'+$gateway.attempt+'.stdout.log');$logFile=Get-Item -LiteralPath $logPath
    Assert-GatewayLogBinding $logFile $gateway $config ([DateTime]::UtcNow)
    $accepted=@{};$disconnected=@{};$characters=0
    $stream=[IO.File]::Open($logPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite);$reader=New-Object IO.StreamReader($stream)
    try {while($null -ne ($line=$reader.ReadLine())) {
        $characters+=$line.Length+2;Require ($characters -le 33554432) 'GatewayLogGrowthBudgetExceeded'
        if($line -match '^Zone registered: zone=(21|22|23|24), name=(StarterTown(?:West|East|South)?), zoneManagerId=([A-Fa-f0-9-]+), addr=([^ ]+)$') {$accepted[[int]$Matches[1]]=[ordered]@{Id=[int]$Matches[1];Name=$Matches[2];Manager=(Canonical-Guid $Matches[3]);Peer=$Matches[4]};$disconnected.Remove($Matches[4])}
        elseif($line -match '^Zone peer disconnected: ([^,]+),'){$disconnected[$Matches[1]]=$true}
    }}finally{$reader.Dispose();$stream.Dispose()}
    foreach($row in $last){Require ($accepted.ContainsKey($row.Id)) 'GatewayAcceptanceMissing';$seen=$accepted[$row.Id];Require ($seen.Name -ceq $row.Name -and $seen.Manager -ceq $row.Manager -and -not $disconnected.ContainsKey($seen.Peer)) 'GatewayAcceptanceMismatch'}
    $metric=Invoke-WebRequest -UseBasicParsing -Uri (Get-RuntimeEndpoint $config GatewayMetrics) -TimeoutSec 3
    Require ($metric.StatusCode -eq 200 -and $metric.Content.Length -le 1048576) 'GatewayMetricsBudgetOrStatus'
    $connections=@($metric.Content -split '\r?\n'|Where-Object {$_ -match '^gateway_zone_connections(?:\s|$)'})
    Require ($connections.Count -eq 1 -and $connections[0] -match '^gateway_zone_connections\s+4(?:\.0+)?\s*$') 'GatewayFourConnectionsRequired'
    foreach($record in @($records)+@($backendRecords)) {$again=Fresh-OwnedRecord $record.component;Require (($again|ConvertTo-Json -Depth 15 -Compress) -ceq ($record|ConvertTo-Json -Depth 15 -Compress)) 'RecordChangedDuringCapture'}
    foreach($i in 0..3){$zone=@($config.zones|Where-Object id -eq (21+$i))[0];Owned-Listener $zone.metrics $records[$i].pid;Owned-FreshUdpListener $zone.port $records[$i].pid}
    Owned-FreshUdpListener $profile.ports.gateway $gateway.pid;Owned-FreshUdpListener $profile.ports.gatewayZone $gateway.pid
    Owned-Listener $profile.ports.gatewayMetrics $gateway.pid;Owned-Listener $profile.ports.manager $manager.pid
    Require ((Get-FileHash -LiteralPath $ConfigPath).Hash -ceq $configHash) 'FreshConfigChangedDuringCapture'
    $againContext=Read-RuntimeDiagnosticAdmission -Config $config -ConfigPath $ConfigPath -AdmissionPath $AdmissionPath -AdmissionSha256 $AdmissionSha256 -Mode Capture -ValidationScope BindingOnly
    Require (($context|ConvertTo-Json -Depth 18 -Compress) -ceq ($againContext|ConvertTo-Json -Depth 18 -Compress)) 'FreshAdmissionChangedDuringCapture'
    $publication=@(Fresh-RegistryObservation);Assert-RegistryPublication $first $last $publication ([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())
    $captured=[DateTime]::UtcNow.ToString('o');$zones=@()
    foreach($i in 0..3){$row=$publication[$i];$record=$records[$i];$zones+=[ordered]@{Id=$row.Id;Name=$row.Name;MetricsUri=('http://127.0.0.1:'+$MainMetricsPorts[$i]+'/metrics');ProcessId=[int]$record.pid;ProcessStartUtc=[string]$record.startUtc;ExePath=[string]$record.exe;ExeSha256=$zoneProofs[$i].ExeSha256;BuildSha256=$serverPin;ZoneManagerId=$row.Manager;RuntimeGeneration=$row.Generation}}
    Require (@($zones.ProcessId|Sort-Object -Unique).Count -eq 4 -and @($zones.ZoneManagerId|Sort-Object -Unique).Count -eq 4) 'DistinctZoneIdentitiesRequired'
    $payload=[ordered]@{SchemaVersion=1;CapturedUtc=$captured;ComputerName=$env:COMPUTERNAME;BundleId=$bundlePin;RuntimeInventorySha256=$ReviewedRuntimeManifestSha256;CaptureScriptSha256=(Get-FileHash -LiteralPath $PSCommandPath).Hash;ServerManifestSha256=$serverPin;BackendManifestSha256=$backendPin;AdmissionSha256=$AdmissionSha256;TaskBootId=$context.bootId;Zones=$zones;ProcessProofs=$zoneProofs;BackendProcesses=@($backendRecords|ForEach-Object {Safe-ProcessProof $_});RegistryBefore=$first;RegistryAfter=$publication;GatewayAcceptances=@($publication|ForEach-Object {$accepted[$_.Id]});GatewayCurrentConnections=4;BootLifecycleIdKnown=$false;IndependentPidBootAuthentication=$false;SshForwardVerified=$false}
    $canonical=$payload|ConvertTo-Json -Depth 18 -Compress;$hash=Hash-Bytes ([Text.Encoding]::UTF8.GetBytes($canonical))
    $document=[ordered]@{SchemaVersion=1;ParentEvidenceCapturedUtc=$captured;ParentEvidenceSha256=$hash;Zones=$zones}
    Save-NewAtomic $EvidencePath $canonical;Save-NewAtomic $OutputPath ($document|ConvertTo-Json -Depth 10 -Compress)
    Write-Output 'FreshDiagnosticIdentityCaptured; parent SSH-forward verification required.'
} catch {
    $type=$_.Exception.GetType().FullName;if($type -cnotmatch '^[A-Za-z0-9_.+`]{1,256}$'){$type='Exception'}
    $line=[Math]::Max(0,[int]$_.InvocationInfo.ScriptLineNumber)
    [Console]::Error.WriteLine(('Fresh diagnostic capture refused; exceptionType={0}; scriptLine={1}; no usable identity claimed.' -f $type,$line))
    exit 1
}
