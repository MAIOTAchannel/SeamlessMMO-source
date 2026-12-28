param([string]$FrozenCollectorPath)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if([string]::IsNullOrEmpty($FrozenCollectorPath)) {
    $FrozenCollectorPath=Join-Path $PSScriptRoot '../../../outputs/startertown-zone-stage6-20261001/notebook-bundle/Capture-NotebookZoneIdentity.ps1'
}
$collector=Join-Path $PSScriptRoot 'Capture-FreshDiagnosticIdentity.ps1'
. $collector -FrozenCollectorPath $FrozenCollectorPath -LibraryOnly
$script:checks=0
function Check([bool]$Condition,[string]$Name) { if(-not $Condition){throw ('FixtureFailed: '+$Name)};$script:checks++ }
function Reject([scriptblock]$Action,[string]$Expected) {
    $message=$null
    try{& $Action|Out-Null}catch{$message=$_.Exception.Message}
    Check ($null -ne $message -and $message.Contains($Expected)) $Expected
}
$tokens=$null;$errors=$null;$collectorAst=[Management.Automation.Language.Parser]::ParseFile($collector,[ref]$tokens,[ref]$errors)
$fullReads=@($collectorAst.FindAll({param($n)$n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq 'Read-RuntimeConfig'},$true))
$fullBundles=@($collectorAst.FindAll({param($n)$n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq 'Assert-RuntimeBundle'},$true))
$contexts=@($collectorAst.FindAll({param($n)$n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq 'Read-RuntimeDiagnosticAdmission'},$true))
Check ($fullReads.Count -eq 1 -and $fullBundles.Count -eq 1 -and $contexts.Count -eq 2) 'ExplicitInitialFullValidationPreserved'
Check ($fullReads[0].Extent.StartOffset -lt $fullBundles[0].Extent.StartOffset -and $fullBundles[0].Extent.StartOffset -lt $contexts[0].Extent.StartOffset) 'InitialFullBeforeBindingOnly'
Check (@($contexts|Where-Object {$_.Extent.Text -notmatch '-ValidationScope BindingOnly'}).Count -eq 0) 'AllContextScopesExplicit'
function Get-RuntimeProfile($Configuration){$Configuration.profile}
function Get-RuntimePorts($Configuration){$Configuration.ports}
$configuration=[pscustomobject]@{profile=[pscustomobject]@{kind='FreshDiagnostic';ports=[pscustomobject]@{auth=27070;manager=27060;progress=27080;progressMetrics=29185;gateway=29050;gatewayZone=29051;gatewayMetrics=29184;postgres=25432;redis=26379}};ports=@(27070,27060,27080,29185,29050,29051,29184,25432,26379,30021,30022,30023,30024,31021,31022,31023,31024);zones=@(21..24|ForEach-Object{[pscustomobject]@{id=$_;port=30000+$_;metrics=31000+$_}})}
Check ((Assert-FreshPortMap $configuration @(41121,41122,41123,41124)).kind -ceq 'FreshDiagnostic') 'ExplicitFreshPortsAccepted'
Reject {Assert-FreshPortMap $configuration @(21121,41122,41123,41124)} 'InvalidFreshForwardPort'
Reject {Assert-FreshPortMap $configuration @(31021,41122,41123,41124)} 'InvalidFreshForwardPort'
Reject {Assert-FreshPortMap $configuration @(41121,41121,41123,41124)} 'FourForwardPortsRequired'
Reject {Assert-FreshPortMap $configuration @(80,41122,41123,41124)} 'InvalidFreshForwardPort'
$configuration.ports[16]=31023
Reject {Assert-FreshPortMap $configuration @(41121,41122,41123,41124)} 'FreshPortMapRequired'
$configuration.ports[16]=31024;$configuration.profile.kind='Default'
Reject {Assert-FreshPortMap $configuration @(41121,41122,41123,41124)} 'FreshProfileRequired'
$configuration.profile.kind='FreshDiagnostic';$configuration.profile.ports.auth=7070
Reject {Assert-FreshPortMap $configuration @(41121,41122,41123,41124)} 'ReviewedFreshEndpointRequired'
$configuration.profile.ports.auth=27070;$configuration.zones[0].metrics=11021
Reject {Assert-FreshPortMap $configuration @(41121,41122,41123,41124)} 'ReviewedFreshZoneEndpointRequired'
$configuration.zones[0].metrics=31021
function Get-NetUDPEndpoint {param($LocalPort,$ErrorAction);$script:udpFixture}
$script:udpFixture=@([pscustomobject]@{OwningProcess=123})
Owned-FreshUdpListener 30021 123;Check $true 'ExactUdpOwnerAccepted'
$script:udpFixture=@([pscustomobject]@{OwningProcess=123},[pscustomobject]@{OwningProcess=124})
Reject {Owned-FreshUdpListener 30021 123} 'FreshUdpOwnershipMismatch'
$script:udpFixture=@()
Reject {Owned-FreshUdpListener 30021 123} 'FreshUdpOwnershipMismatch'
$root=Join-Path ([IO.Path]::GetTempPath()) ('stage6-fresh-identity-fixture-'+[Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
try {
    $runtimePath=Join-Path $root 'Runtime.ps1';$support=Join-Path $root 'ProcessIO.cs';$manifestPath=Join-Path $root 'inventory.json'
    [IO.File]::WriteAllText($runtimePath,'function Get-FixtureRuntimeIdentity { ''FreshFixtureRuntime'' }',(New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText($support,'// inert fixture support',(New-Object Text.UTF8Encoding($false)))
    $manifest=[pscustomobject]@{schemaVersion=1;kind='RuntimeCandidateInventory';files=@([pscustomobject]@{name='Runtime.ps1';sha256=(Get-FileHash $runtimePath).Hash},[pscustomobject]@{name='ProcessIO.cs';sha256=(Get-FileHash $support).Hash})}
    [IO.File]::WriteAllText($manifestPath,($manifest|ConvertTo-Json -Depth 6),(New-Object Text.UTF8Encoding($false)))
    $manifestHash=(Get-FileHash $manifestPath).Hash
    . Import-ReviewedFreshRuntime $root $manifestPath $manifestHash
    Check ((Get-FixtureRuntimeIdentity) -ceq 'FreshFixtureRuntime') 'ImportedFunctionVisibleInCaller'
    Check ($script:RuntimeReviewedCandidateBound -and $script:RuntimeReviewedCandidatePins.Count -eq 2) 'CompleteSourcePinsBound'
    Reject {Import-ReviewedFreshRuntime $root $manifestPath ('0'*64)} 'FreshRuntimeInventoryHashMismatch'
    [IO.File]::AppendAllText($support,' changed')
    Reject {Import-ReviewedFreshRuntime $root $manifestPath $manifestHash} 'FreshRuntimeSourceHashMismatch'
    [IO.File]::WriteAllText($support,'// inert fixture support',(New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText((Join-Path $root 'Extra.ps1'),'# extra')
    Reject {Import-ReviewedFreshRuntime $root $manifestPath $manifestHash} 'FreshRuntimeInventoryIncomplete'
    [IO.File]::Delete((Join-Path $root 'Extra.ps1'))
    $manifest.files+= $manifest.files[0]
    [IO.File]::WriteAllText($manifestPath,($manifest|ConvertTo-Json -Depth 6),(New-Object Text.UTF8Encoding($false)))
    Reject {Import-ReviewedFreshRuntime $root $manifestPath (Get-FileHash $manifestPath).Hash} 'FreshRuntimeInventoryIncomplete'
    $manifest.files=@($manifest.files|Select-Object -First 2);$manifest.kind='UnknownCandidate'
    [IO.File]::WriteAllText($manifestPath,($manifest|ConvertTo-Json -Depth 6),(New-Object Text.UTF8Encoding($false)))
    Reject {Import-ReviewedFreshRuntime $root $manifestPath (Get-FileHash $manifestPath).Hash} 'FreshRuntimeInventorySchemaMismatch'
}finally {
    $resolved=[IO.Path]::GetFullPath($root)
    $temporaryRoot=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')+'\'
    if(-not $resolved.StartsWith($temporaryRoot,[StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($resolved) -cnotmatch '^stage6-fresh-identity-fixture-[a-f0-9]{32}$'){throw 'FixtureCleanupBoundaryMismatch'}
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
[pscustomobject]@{schemaVersion=1;kind='FreshIdentityPureFixture';checks=$script:checks;passed=$true;nativeProcessesTested=$false;notebookExecution=$false}|ConvertTo-Json
