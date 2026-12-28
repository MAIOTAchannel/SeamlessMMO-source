[CmdletBinding()]
param([Parameter(Mandatory=$true)][ValidatePattern('^[a-f0-9]{32}$')][string]$IsolationId,
    [Parameter(Mandatory=$true)][string]$ServerRoot,
    [Parameter(Mandatory=$true)][string]$ServerManifestPath,
    [switch]$PlanOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue'
if($env:COMPUTERNAME -ine 'NOTE-SERVER'){throw 'NotebookHostRequired'}
$expectedRoot='C:\Users\h2005\SeamlessMMO-stage5\incoming-server16-e2351a22b0c9f1a6\Server'
if([IO.Path]::GetFullPath($ServerRoot) -ine $expectedRoot){throw 'ReviewedCandidateServerRootRequired'}
if((Get-FileHash -LiteralPath $ServerManifestPath).Hash -cne 'E2351A22B0C9F1A61989B723BFF0E035A96B04FEF65B1A81C2715EE6D7FDFBB0'){throw 'ServerManifestPinMismatch'}
$manifest=Get-Content -LiteralPath $ServerManifestPath -Raw -Encoding UTF8|ConvertFrom-Json
$prefix='SeamlessMMO-FreshDiagnostic-'+$IsolationId+'-'
$outsideLoopback=@('0.0.0.0-126.255.255.255','128.0.0.0-255.255.255.255','::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff')
$outsideMain=@('0.0.0.0-126.255.255.255','128.0.0.0-192.168.0.65','192.168.0.67-255.255.255.255','::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff')
$rules=@(
 @{name=$prefix+'PrivateTCP';protocol='TCP';ports=@('27060','27080','29184','29185','31021-31024','25432','26379');action='Block';remote=$outsideLoopback;program='Any'},
 @{name=$prefix+'PrivateUDP';protocol='UDP';ports=@('29051','30021-30024');action='Block';remote=$outsideLoopback;program='Any'},
 @{name=$prefix+'AuthOther';protocol='TCP';ports=@('27070');action='Block';remote=$outsideMain;program='Any'},
 @{name=$prefix+'GatewayOther';protocol='UDP';ports=@('29050');action='Block';remote=$outsideMain;program='Any'},
 @{name=$prefix+'AuthMAIN';protocol='TCP';ports=@('27070');action='Allow';remote=@('192.168.0.66');program='Any'},
 @{name=$prefix+'GatewayMAIN';protocol='UDP';ports=@('29050');action='Allow';remote=@('192.168.0.66');program='Any'}
)
$folders=@('StarterTownCore','StarterTownWest','StarterTownEast','StarterTownSouth')
foreach($i in 0..3){
    $relative=$folders[$i]+'/ZoneServer.exe';$path=Join-Path $ServerRoot $relative
    $pin=@($manifest|Where-Object path -ceq ('Server/'+$relative))
    if($pin.Count -ne 1 -or (Get-FileHash -LiteralPath $path).Hash -cne $pin[0].sha256.ToUpperInvariant()){throw 'CandidateZoneExePinMismatch'}
    $cursor=Get-Item -LiteralPath $path
    while($null -ne $cursor){if(($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint)-ne 0){throw 'CandidateZonePathReparse'};if($cursor -is [IO.FileInfo]){$cursor=$cursor.Directory}else{$cursor=$cursor.Parent}}
    $rules+=@{name=$prefix+'ZoneTCP-'+(21+$i);protocol='TCP';ports=@('Any');action='Block';remote=$outsideLoopback;program=$path}
}
if($PlanOnly){[pscustomobject]@{schemaVersion=1;kind='FreshDiagnosticIngressPlan';rules=$rules;mainIp='192.168.0.66';publicIngress=$false;firewallChanged=$false}|ConvertTo-Json -Depth 10;return}
if(@(Get-NetFirewallProfile|Where-Object {-not $_.Enabled}).Count){throw 'FirewallProfileDisabled'}
foreach($r in $rules){if(Get-NetFirewallRule -Name $r.name -ErrorAction SilentlyContinue){throw 'DedicatedRuleAlreadyExistsDoNotReplace'}}
$proof=@()
foreach($r in $rules){
    [void](New-NetFirewallRule -Name $r.name -DisplayName $r.name -Group ('SeamlessMMO FreshDiagnostic '+$IsolationId) -Direction Inbound -Action $r.action -Protocol $r.protocol -LocalPort $r.ports -RemoteAddress $r.remote -Program $r.program -Profile Any -Enabled True)
    $rule=Get-NetFirewallRule -Name $r.name
    $port=$rule|Get-NetFirewallPortFilter;$address=$rule|Get-NetFirewallAddressFilter;$application=$rule|Get-NetFirewallApplicationFilter
    $actualProtocol=[string]$port.Protocol;$expectedProtocol=$(if($r.protocol -ceq 'TCP'){'6'}else{'17'})
    if([string]$rule.Enabled -cne 'True' -or [string]$rule.Direction -cne 'Inbound' -or [string]$rule.Action -cne $r.action -or [string]$rule.Profile -cne 'Any' -or
        $actualProtocol -notin @($r.protocol,$expectedProtocol) -or (@($port.LocalPort|Sort-Object)-join '|') -cne (@($r.ports|Sort-Object)-join '|') -or
        (@($address.RemoteAddress|Sort-Object)-join '|') -cne (@($r.remote|Sort-Object)-join '|') -or $application.Program -ine $r.program){throw 'NewIngressRuleReadbackMismatchPartialRulesRetained'}
    $proof+=[ordered]@{name=$rule.Name;enabled=[string]$rule.Enabled;action=[string]$rule.Action;direction=[string]$rule.Direction;profile=[string]$rule.Profile;protocol=$actualProtocol;localPorts=@($port.LocalPort);remoteAddresses=@($address.RemoteAddress);program=$application.Program}
}
[pscustomobject]@{schemaVersion=1;kind='FreshDiagnosticIngressReadback';capturedUtc=[DateTime]::UtcNow.ToString('o');rules=$proof;mainIp='192.168.0.66';publicIngress=$false;existingRulesChanged=$false;liveReachabilityVerified=$false}|ConvertTo-Json -Depth 10
