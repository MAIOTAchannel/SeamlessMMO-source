[CmdletBinding()]
param([string]$PrerequisiteSpecPath,[string]$PrerequisiteSpecSha256,[string]$PayloadDirectory,
    [string]$PayloadInventoryPath,[string]$Output,[string]$NoteRuntimeSpecPath,[string]$NoteRuntimeSpecSha256,[switch]$LibraryOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
function Assert-Endurance([bool]$Value,[string]$Code){if(-not $Value){throw $Code}}
function Get-EnduranceProperty($Value,[string]$Name){if($null -ne $Value){$p=$Value.PSObject.Properties[$Name];if($null -ne $p){$p.Value}}}
function Test-EnduranceInteger($Value){($Value -is [int] -or $Value -is [long]) -and $Value -ge 0}
function Assert-EnduranceFalse($Value){Assert-Endurance ($Value -is [bool] -and -not $Value) 'EnduranceAcceptanceFalseRequired'}
function Assert-EnduranceTrue($Value){Assert-Endurance ($Value -is [bool] -and $Value) 'EnduranceTypedTrueRequired'}
function Assert-EndurancePath([string]$Path){
    Assert-Endurance ($Path -cmatch '\A[A-Za-z]:[\\/]' -and $Path -notmatch '[\x00-\x1f*?]' -and $Path.Substring(2).IndexOf(':') -lt 0) 'EnduranceLocalPath'
}
function Assert-EndurancePhysical([string]$Path){
    Assert-EndurancePath $Path;$i=Get-Item -LiteralPath $Path -Force
    while($null -ne $i){Assert-Endurance (($i.Attributes -band [IO.FileAttributes]::ReparsePoint)-eq 0) 'EnduranceReparse';if($i -is [IO.FileInfo]){$i=$i.Directory}else{$i=$i.Parent}}
}
function Get-EnduranceBytes([string]$Path,[int]$Maximum=1048576){
    Assert-EndurancePhysical $Path;$s=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try{Assert-Endurance ($s.Length -gt 0 -and $s.Length -le $Maximum) 'EnduranceInputBounds';$b=New-Object byte[] ([int]$s.Length);$offset=0;while($offset -lt $b.Length){$n=$s.Read($b,$offset,$b.Length-$offset);Assert-Endurance ($n -gt 0) 'EnduranceReadIncomplete';$offset+=$n};Assert-Endurance ($s.ReadByte() -eq -1) 'EnduranceInputChanged';,$b}finally{$s.Dispose()}
}
function Get-EnduranceHash([byte[]]$Bytes){$h=[Security.Cryptography.SHA256]::Create();try{([BitConverter]::ToString($h.ComputeHash($Bytes))).Replace('-','')}finally{$h.Dispose()}}
function Import-EnduranceLibraries {
    $load=Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticLoadReferencedSpec.ps1';$init=Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticInitializeBounded.ps1'
    Assert-Endurance ((Get-EnduranceHash (Get-EnduranceBytes $load)) -ceq '7359060B1B1FB143D1F335E621D1D0C11B533106E9A034E2487BC97C7CF71A91') 'EnduranceLoadLibraryPin'
    Assert-Endurance ((Get-EnduranceHash (Get-EnduranceBytes $init)) -ceq '09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79') 'EnduranceReaderLibraryPin'
    $db=Join-Path $PSScriptRoot 'Compare-FreshDiagnosticDatabase.ps1';Assert-Endurance ((Get-EnduranceHash (Get-EnduranceBytes $db)) -ceq '99AEA9925947C8B69EF952121BFFAC75B1452ED8BF8EB842596C81DA2848B74C') 'EnduranceDbLibraryPin'
    . $load -LibraryOnly
    foreach($n in @('Assert-FreshLaunch','Get-FreshLaunchBytes','Get-FreshLaunchHash','Read-FreshLaunchSpec','Assert-FreshLoadManifest','Assert-FreshLoadPayload','New-FreshSecretRemoteCommand','Assert-FreshNoteSpecBinding','Stop-FreshOwnedChild','Wait-FreshLaunchDeadline','Wait-FreshStreamDeadline')){Set-Item ('Function:script:'+$n) (Get-Item ('Function:'+$n)).ScriptBlock}
    . $init -LibraryOnly
    Set-Item Function:script:Initialize-FreshInitBoundedIO (Get-Item Function:Initialize-FreshInitBoundedIO).ScriptBlock
    Initialize-FreshInitBoundedIO
}
function Read-EnduranceJsonNode($State,[int]$Depth){
    Assert-Endurance ($Depth -le 32 -and $State.At -lt $State.Tokens.Count) 'EnduranceJsonGrammar';$token=$State.Tokens[$State.At];$State.At++
    if($token -ceq '{'){
        $names=New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
        if($State.At -lt $State.Tokens.Count -and $State.Tokens[$State.At] -ceq '}'){$State.At++;return}
        while($true){
            Assert-Endurance ($State.At -lt $State.Tokens.Count) 'EnduranceJsonGrammar';$key=$State.Tokens[$State.At];$State.At++
            Assert-Endurance ($key -cmatch '\A"[^"\\]*"\z' -and $names.Add($key)) 'EnduranceJsonDuplicateOrEscapedKey'
            Assert-Endurance ($State.At -lt $State.Tokens.Count -and $State.Tokens[$State.At] -ceq ':') 'EnduranceJsonGrammar';$State.At++;Read-EnduranceJsonNode $State ($Depth+1)
            Assert-Endurance ($State.At -lt $State.Tokens.Count) 'EnduranceJsonGrammar';$sep=$State.Tokens[$State.At];$State.At++;if($sep -ceq '}'){return};Assert-Endurance ($sep -ceq ',') 'EnduranceJsonGrammar'
        }
    }
    if($token -ceq '['){
        if($State.At -lt $State.Tokens.Count -and $State.Tokens[$State.At] -ceq ']'){$State.At++;return}
        while($true){Read-EnduranceJsonNode $State ($Depth+1);Assert-Endurance ($State.At -lt $State.Tokens.Count) 'EnduranceJsonGrammar';$sep=$State.Tokens[$State.At];$State.At++;if($sep -ceq ']'){return};Assert-Endurance ($sep -ceq ',') 'EnduranceJsonGrammar'}
    }
    Assert-Endurance ($token -cmatch '\A(?:"(?:\\.|[^"\\])*"|true|false|null|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)\z') 'EnduranceJsonGrammar'
}
function ConvertFrom-EnduranceJson([byte[]]$Bytes){
    try{$raw=(New-Object Text.UTF8Encoding($false,$true)).GetString($Bytes)}catch{throw 'EnduranceJsonEncoding'}
    if($raw.Length -gt 0 -and $raw[0] -eq [char]0xfeff){$raw=$raw.Substring(1)}
    $tokens=@([regex]::Matches($raw,'"(?:\\.|[^"\\])*"|[{}\[\]:,]|true|false|null|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?|[^\s]')|ForEach-Object{$_.Value})
    $state=[pscustomobject]@{Tokens=$tokens;At=0};Read-EnduranceJsonNode $state 0;Assert-Endurance ($state.At -eq $tokens.Count) 'EnduranceJsonGrammar'
    try{if((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')){$raw|ConvertFrom-Json -DateKind String}else{$raw|ConvertFrom-Json}}catch{throw 'EnduranceJsonMalformed'}
}
function Read-EndurancePinnedJson([string]$Path,[string]$Sha){Assert-Endurance ($Sha -cmatch '\A[A-F0-9]{64}\z') 'EndurancePinShape';$b=Get-EnduranceBytes $Path;Assert-Endurance ((Get-EnduranceHash $b) -ceq $Sha) 'EnduranceArtifactHash';ConvertFrom-EnduranceJson $b}
function Get-EnduranceUtc($Value,[bool]$Admission=$false){
    Assert-Endurance ($Value -is [string]) 'EnduranceDateString';$d=[DateTimeOffset]::MinValue
    Assert-Endurance ($Value -cmatch '\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|\+00:00)\z' -and (-not $Admission -or $Value -cmatch '\.[0-9]{7}Z\z')) 'EnduranceDateFormat'
    [string[]]$formats=@("yyyy-MM-ddTHH:mm:ss'Z'","yyyy-MM-ddTHH:mm:ss.FFFFFFF'Z'",'yyyy-MM-ddTHH:mm:sszzz','yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz')
    Assert-Endurance ([DateTimeOffset]::TryParseExact($Value,$formats,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::AssumeUniversal,[ref]$d)) 'EnduranceDateFormat';$d
}
function Assert-EndurancePrerequisiteShape($P,[DateTimeOffset]$Now){
    $fields=@('schemaVersion','kind','ReviewedRuntimeSpecPath','ReviewedRuntimeSpecSha256','ShortReportPath','ShortReportSha256','ShortDbPath','ShortDbSha256','ShortComparisonPath','ShortComparisonSha256','ShortOwnerPath','ShortOwnerSha256','ShortManifestPath','ShortManifestSha256','ShortParentEvidencePath','ShortParentEvidenceSha256','CurrentManifestPath','CurrentManifestSha256','CurrentParentEvidencePath','CurrentParentEvidenceSha256','TaskBootId','CreatedUtc','StartNotAfterUtc')
    Assert-Endurance ((@($P.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (($fields|Sort-Object)-join '|')) 'EndurancePrerequisiteFields'
    Assert-Endurance ((Test-EnduranceInteger $P.schemaVersion) -and $P.schemaVersion -eq 1 -and $P.kind -is [string] -and $P.kind -ceq 'FreshDiagnosticEndurancePrerequisite') 'EndurancePrerequisiteKind'
    foreach($f in $fields|Where-Object{$_ -notin @('schemaVersion','kind')}){Assert-Endurance ($P.$f -is [string] -and -not [string]::IsNullOrWhiteSpace($P.$f)) 'EndurancePrerequisiteType';if($f.EndsWith('Path')){Assert-EndurancePath $P.$f};if($f.EndsWith('Sha256')){Assert-Endurance ($P.$f -cmatch '\A[A-F0-9]{64}\z') 'EndurancePinShape'}}
    Assert-Endurance ($P.TaskBootId -cmatch '\A[a-f0-9]{32}\z') 'EnduranceTaskBootShape'
    $created=Get-EnduranceUtc $P.CreatedUtc $true;$end=Get-EnduranceUtc $P.StartNotAfterUtc $true
    Assert-Endurance ($end -eq $created.AddMinutes(30) -and $Now -ge $created -and $Now -lt $end) 'EndurancePrerequisiteExpired'
}
function Assert-EnduranceRuntimeSpec($Spec){
    Assert-Endurance ($Spec.CandidateInventorySha256 -ceq '8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20' -and $Spec.CollectorSha256 -ceq '7BC51EE75DDE4BDDBD7881BFA3F7E4464A9093F36D59469B7088BF04EFFC4FC2') 'EnduranceRuntimePins'
}
function Assert-EnduranceZones($Zones,[bool]$Parent=$false){
    Assert-Endurance ($Zones -is [array] -and $Zones.Count -eq 4 -and @($Zones.Id|Sort-Object -Unique).Count -eq 4 -and (@($Zones.Id|Sort-Object)-join '|') -ceq '21|22|23|24') 'EnduranceFourZones'
    foreach($z in $Zones){$names=@('StarterTown','StarterTownWest','StarterTownEast','StarterTownSouth');Assert-Endurance ((Test-EnduranceInteger $z.Id) -and $z.Name -is [string] -and $z.Name -ceq $names[$z.Id-21] -and (Test-EnduranceInteger $z.ProcessId) -and $z.ProcessId -gt 0 -and $z.BuildSha256 -ceq 'E2351A22B0C9F1A61989B723BFF0E035A96B04FEF65B1A81C2715EE6D7FDFBB0' -and $z.MetricsUri -ceq ('http://127.0.0.1:'+(41100+$z.Id)+'/metrics') -and (Test-EnduranceInteger $z.RuntimeGeneration) -and $z.RuntimeGeneration -gt 0) 'EnduranceZoneIdentity';[void](Get-EnduranceUtc $z.ProcessStartUtc)
        $guid=[Guid]::Empty;Assert-Endurance ($z.ZoneManagerId -is [string] -and [Guid]::TryParseExact($z.ZoneManagerId,'D',[ref]$guid) -and $guid -ne [Guid]::Empty) 'EnduranceZoneManager'
        if(-not $Parent){Assert-Endurance ($z.BootLifecycleId -is [string] -and $z.BootLifecycleId.Length -gt 0 -and $z.BootLifecycleId.Length -le 128) 'EnduranceZoneBoot'}
    };Assert-Endurance (@($Zones.ProcessId|Sort-Object -Unique).Count -eq 4 -and @($Zones.ZoneManagerId|Sort-Object -Unique).Count -eq 4) 'EnduranceZoneDuplicate'
}
function Assert-EnduranceSameZones($Left,$Right,[bool]$Parent=$false){
    Assert-EnduranceZones $Left $Parent;Assert-EnduranceZones $Right $Parent
    $fields=@('Id','Name','MetricsUri','ProcessId','ProcessStartUtc','BuildSha256','ZoneManagerId','RuntimeGeneration');if(-not $Parent){$fields+='BootLifecycleId'}
    foreach($l in $Left){$r=@($Right|Where-Object{$_.Id -eq $l.Id})[0];foreach($f in $fields){if($f -ceq 'ProcessStartUtc'){Assert-Endurance ((Get-EnduranceUtc $l.$f) -eq (Get-EnduranceUtc $r.$f)) 'EnduranceZoneBindingChanged'}else{Assert-Endurance ($l.$f -ceq $r.$f) 'EnduranceZoneBindingChanged'}}}
}
function Assert-EnduranceProcessProof($Proof,[string]$Component,[string]$Boot){
    Assert-Endurance ($Proof.Component -is [string] -and $Proof.Component -ceq $Component -and $Proof.OwnerSid -is [string] -and $Proof.OwnerSid -cmatch '\AS-1-[0-9-]+\z' -and (Test-EnduranceInteger $Proof.ProcessId) -and $Proof.ProcessId -gt 0 -and (Test-EnduranceInteger $Proof.HostProcessId) -and $Proof.HostProcessId -gt 0 -and $Proof.ProcessId -ne $Proof.HostProcessId -and (Test-EnduranceInteger $Proof.Attempt)) 'EnduranceParentProcessProof'
    foreach($f in @('ExePath','HostExePath')){Assert-Endurance ($Proof.$f -is [string]) 'EnduranceParentProcessProof';Assert-EndurancePath $Proof.$f};[void](Get-EnduranceUtc $Proof.ProcessStartUtc);[void](Get-EnduranceUtc $Proof.HostStartUtc)
    Assert-Endurance ($Proof.TaskName -is [string] -and $Proof.TaskName -ceq ('SeamlessMMO-stage6-55cefaab6c3a47ee9a549102c3321e65-s4u-6DE685901B53-'+$Boot+'-'+$Component) -and $Proof.TaskPath -is [string] -and $Proof.TaskPath -ceq '\') 'EnduranceParentTaskProof'
    Assert-EnduranceTrue $Proof.CommandAndOwnerVerified;Assert-EnduranceTrue $Proof.HostAndTaskVerified
}
function Assert-EnduranceParent($Parent,$Spec,$P,$Manifest,[bool]$Current,[DateTimeOffset]$Now){
    Assert-Endurance ((Test-EnduranceInteger $Parent.SchemaVersion) -and $Parent.SchemaVersion -eq 1 -and $Parent.BundleId -ceq '6DE685901B5371225FF58C4A9DD78B8B2AB65B378F52DE370BD9EF132A784882' -and $Parent.RuntimeInventorySha256 -ceq $Spec.CandidateInventorySha256 -and $Parent.CaptureScriptSha256 -ceq $Spec.CollectorSha256 -and $Parent.ServerManifestSha256 -ceq 'E2351A22B0C9F1A61989B723BFF0E035A96B04FEF65B1A81C2715EE6D7FDFBB0' -and $Parent.AdmissionSha256 -ceq $Spec.AdmissionSha256 -and $Parent.TaskBootId -ceq $P.TaskBootId) 'EnduranceParentBinding'
    Assert-EnduranceFalse $Parent.BootLifecycleIdKnown;Assert-EnduranceFalse $Parent.IndependentPidBootAuthentication;Assert-EnduranceFalse $Parent.SshForwardVerified
    $captured=Get-EnduranceUtc $Parent.CapturedUtc;Assert-Endurance ($captured -le $Now -and (-not $Current -or ($Now-$captured).TotalSeconds -le 300)) 'EnduranceParentStale'
    Assert-EnduranceSameZones @($Parent.Zones) $Manifest $true
    Assert-Endurance ($Parent.ProcessProofs -is [array] -and $Parent.ProcessProofs.Count -eq 4 -and $Parent.BackendProcesses -is [array] -and $Parent.BackendProcesses.Count -eq 4) 'EnduranceParentProofCount'
    foreach($z in $Manifest){$row=@($Parent.ProcessProofs|Where-Object{$_.Id -eq $z.Id});Assert-Endurance ($row.Count -eq 1 -and (Test-EnduranceInteger $row[0].MetricsListenPort) -and $row[0].MetricsListenPort -eq (31000+$z.Id)) 'EnduranceParentZoneProof';Assert-EnduranceTrue $row[0].ListenerOwned;Assert-EnduranceProcessProof $row[0].Process $z.Name $P.TaskBootId;Assert-Endurance ($row[0].Process.ProcessId -eq $z.ProcessId -and $row[0].Process.ProcessStartUtc -ceq $z.ProcessStartUtc -and $row[0].Process.ExePath -ceq (@($Parent.Zones|Where-Object Id -eq $z.Id)[0].ExePath) -and $row[0].ExeSha256 -is [string] -and $row[0].ExeSha256 -cmatch '\A[A-F0-9]{64}\z' -and $row[0].ExeSha256 -ceq (@($Parent.Zones|Where-Object Id -eq $z.Id)[0].ExeSha256)) 'EnduranceParentZoneProof'}
    foreach($name in @('Auth','ZoneManager','Progress','Gateway')){$row=@($Parent.BackendProcesses|Where-Object{$_.Component -ceq $name});Assert-Endurance ($row.Count -eq 1) 'EnduranceParentBackendProof';Assert-EnduranceProcessProof $row[0] $name $P.TaskBootId}
    $all=@($Parent.ProcessProofs|ForEach-Object{$_.Process})+@($Parent.BackendProcesses);Assert-Endurance (@($all.ProcessId|Sort-Object -Unique).Count -eq 8 -and @($all.HostProcessId|Sort-Object -Unique).Count -eq 8 -and @($all.OwnerSid|Sort-Object -Unique).Count -eq 1 -and @($all.TaskName|Sort-Object -Unique).Count -eq 8) 'EnduranceParentOwnerDuplicate'
    Assert-Endurance ((Test-EnduranceInteger $Parent.GatewayCurrentConnections) -and $Parent.GatewayCurrentConnections -eq 4) 'EnduranceParentGatewayRegistry'
    foreach($collection in @('RegistryBefore','RegistryAfter','GatewayAcceptances')){Assert-Endurance ($Parent.$collection -is [array] -and $Parent.$collection.Count -eq 4 -and (@($Parent.$collection.Id|Sort-Object)-join '|') -ceq '21|22|23|24') 'EnduranceParentRegistryShape'}
    foreach($z in $Manifest){
        $before=@($Parent.RegistryBefore|Where-Object Id -eq $z.Id)[0];$after=@($Parent.RegistryAfter|Where-Object Id -eq $z.Id)[0];$accept=@($Parent.GatewayAcceptances|Where-Object Id -eq $z.Id)[0]
        foreach($r in @($before,$after)){Assert-Endurance ($r.Name -ceq $z.Name -and $r.Manager -ceq $z.ZoneManagerId -and (Test-EnduranceInteger $r.Generation) -and $r.Generation -eq $z.RuntimeGeneration -and (Test-EnduranceInteger $r.UdpPort) -and $r.UdpPort -eq (30000+$z.Id) -and $r.Address -cin @('127.0.0.1','192.168.0.12') -and (Test-EnduranceInteger $r.Revision) -and $r.Revision -gt 0 -and (Test-EnduranceInteger $r.HeartbeatSequence) -and (Test-EnduranceInteger $r.ExpiresUnixMilliseconds)) 'EnduranceParentRegistryIdentity'}
        Assert-Endurance ($after.Revision -ge $before.Revision -and $after.HeartbeatSequence -ge $before.HeartbeatSequence -and $after.ExpiresUnixMilliseconds -ge $captured.ToUnixTimeMilliseconds() -and $accept.Name -ceq $z.Name -and $accept.Manager -ceq $z.ZoneManagerId -and $accept.Peer -is [string] -and $accept.Peer.Length -gt 0 -and $accept.Peer.Length -le 256) 'EnduranceParentRegistryAcceptance'
    }
}
function Assert-EnduranceShortReport($Report,$Manifest,[DateTimeOffset]$Now){
    Assert-Endurance ($Report.Status -is [string] -and $Report.Status -ceq 'observation_complete' -and $null -eq $Report.Failure -and (Test-EnduranceInteger $Report.RequestedConnections) -and $Report.RequestedConnections -eq 8 -and (Test-EnduranceInteger $Report.RequestedObservationSeconds) -and $Report.RequestedObservationSeconds -eq 30 -and (Test-EnduranceInteger $Report.InputHz) -and $Report.InputHz -eq 10 -and (Test-EnduranceInteger $Report.SaveEverySeconds) -and $Report.SaveEverySeconds -eq 0 -and (Test-EnduranceInteger $Report.MinimumReadyOwners) -and $Report.MinimumReadyOwners -eq 8) 'EnduranceShortReport'
    Assert-Endurance (($Report.PureObservationSeconds -is [int] -or $Report.PureObservationSeconds -is [long] -or $Report.PureObservationSeconds -is [double] -or $Report.PureObservationSeconds -is [decimal]) -and -not [double]::IsInfinity($Report.PureObservationSeconds) -and -not [double]::IsNaN($Report.PureObservationSeconds) -and $Report.PureObservationSeconds -ge 30 -and $Report.Commands -is [array] -and $Report.Commands.Count -eq 0) 'EnduranceShortWindowOrCommands'
    Assert-EnduranceFalse $Report.Stage6Complete;Assert-EnduranceFalse $Report.PerformancePassClaimed
    $finished=Get-EnduranceUtc $Report.FinishedUtc;$started=Get-EnduranceUtc $Report.StartedUtc;Assert-Endurance ($started -le $finished -and $finished -le $Now -and ($Now-$finished).TotalSeconds -le 1800) 'EnduranceShortStale'
    Assert-EnduranceSameZones @($Report.Manifest) $Manifest
    Assert-Endurance ($Report.Accounts -is [array] -and $Report.Accounts.Count -eq 8 -and (@($Report.Accounts.Account|Sort-Object)-join '|') -ceq '0|1|2|3|4|5|6|7' -and @($Report.Accounts.UserIdSha256|Sort-Object -Unique).Count -eq 8) 'EnduranceShortCohort'
    Assert-Endurance (($Report.Accounts.Account -join '|') -ceq '0|1|2|3|4|5|6|7') 'EnduranceShortCohortOrder'
    foreach($a in $Report.Accounts){Assert-Endurance ((Test-EnduranceInteger $a.Account) -and $a.UserIdSha256 -is [string] -and $a.UserIdSha256 -cmatch '\A[A-F0-9]{64}\z' -and (Test-EnduranceInteger $a.Epoch) -and $a.Epoch -eq 2 -and (Test-EnduranceInteger $a.Revision) -and $a.Revision -eq 0 -and (Test-EnduranceInteger $a.FinalReloginClass) -and $a.FinalReloginClass -eq 0 -and (Test-EnduranceInteger $a.RequestedZone) -and $a.RequestedZone -eq (21+[int][Math]::Floor($a.Account/2.0)) -and (Test-EnduranceInteger $a.CurrentZone) -and $a.CurrentZone -eq $a.RequestedZone -and $null -eq $a.Failure) 'EnduranceShortAccount'
        Assert-EnduranceFalse $a.PendingCommand;foreach($f in @('ReloginVerified','NewSidVerified','NewBindingVerified')){Assert-EnduranceTrue $a.$f};Assert-Endurance ($a.BootLifecycleId -is [string] -and $a.BootLifecycleId -ceq (@($Manifest|Where-Object Id -eq $a.CurrentZone)[0].BootLifecycleId)) 'EnduranceShortAccountBoot'
    }
}
function Assert-EnduranceDbEvidence($Db,$Comparison,$Report,$Spec,$P){
    foreach($doc in @($Db,$Comparison)){$e=$doc.Evidence;Assert-Endurance ($e.reportSha256 -is [string] -and $e.reportSha256 -ceq $P.ShortReportSha256 -and $e.reviewedSpecSha256 -ceq $P.ReviewedRuntimeSpecSha256 -and $e.configSha256 -ceq $Spec.ConfigSha256 -and $e.admissionSha256 -ceq $Spec.AdmissionSha256 -and (Test-EnduranceInteger $e.SecretRead) -and $e.SecretRead -eq 0) 'EnduranceDbTrace';Assert-EnduranceTrue $e.ReadOnlyOwnedDb;Assert-EnduranceFalse $e.WholeStage6Accepted;Assert-Endurance ((Get-EnduranceUtc $e.utc) -ge (Get-EnduranceUtc $Report.FinishedUtc)) 'EnduranceDbBeforeReport'}
    Assert-Endurance (($Db.Evidence|ConvertTo-Json -Compress) -ceq ($Comparison.Evidence|ConvertTo-Json -Compress)) 'EnduranceDbTraceDifferent'
    Assert-EnduranceTrue $Db.CommandLedgerKnownZero;Assert-EnduranceTrue $Comparison.Passed
    Assert-Endurance ($Db.Accounts -is [array] -and $Db.Accounts.Count -eq 8 -and (@($Db.Accounts.index|Sort-Object)-join '|') -ceq '0|1|2|3|4|5|6|7' -and $Comparison.Checks -is [array] -and $Comparison.Checks.Count -eq 8 -and (@($Comparison.Checks.Index|Sort-Object)-join '|') -ceq '0|1|2|3|4|5|6|7') 'EnduranceDbCohort'
    foreach($row in $Db.Accounts){Assert-Endurance (Test-EnduranceInteger $row.index) 'EnduranceDbCohort';$a=$Report.Accounts[$row.index];foreach($f in @('characterClass','revision','commandEpoch','sessionEpoch','currentPlacementCount')){Assert-Endurance (Test-EnduranceInteger $row.$f) 'EnduranceDbTypedValue'};Assert-Endurance ($row.characterClass -eq $a.FinalReloginClass -and $row.revision -eq $a.Revision -and $row.commandEpoch -eq $a.Epoch -and $row.sessionEpoch -eq 2 -and $row.currentPlacementCount -eq 1) 'EnduranceDbValues';Assert-EnduranceTrue $row.allPlacementsClosed}
    foreach($row in $Comparison.Checks){Assert-Endurance (Test-EnduranceInteger $row.Index) 'EnduranceDbCohort';foreach($f in @('DataPresent','UniqueRoot','ClassRevisionEpochExact','Closed','CommandsExact','Relogin','NewSid','NewBinding','ZoneExact','NoPending')){Assert-EnduranceTrue $row.$f}}
}
function New-EnduranceArguments([string]$Manifest,[string]$NewOutput){@('--run','--manifest',$Manifest,'--duration-seconds','1800','--input-hz','10','--save-every-seconds','0','--output',$NewOutput)}
function Assert-EnduranceShortOwner($Owner,$P){
    Assert-Endurance ($Owner.mode -is [string] -and $Owner.mode -ceq 'ClosureFocused' -and $Owner.specSha256 -ceq $P.ReviewedRuntimeSpecSha256 -and $Owner.manifestSha256 -ceq $P.ShortManifestSha256 -and $Owner.dllSha256 -ceq '58E3D9BFAA8FF7A19E5A4D699C27ABD6B8D5BA166F5BD13BCF85699F041788A5' -and (Test-EnduranceInteger $Owner.pid) -and $Owner.pid -gt 0 -and $Owner.exe -is [string]) 'EnduranceShortOwner';Assert-EndurancePath $Owner.exe;[void](Get-EnduranceUtc $Owner.startUtc);Assert-EnduranceFalse $Owner.secretInArgvOrFile;Assert-EnduranceFalse $Owner.gameCleanupConfirmed
    $args=@('--run','--closure-focused','--manifest',$P.ShortManifestPath,'--duration-seconds','30','--input-hz','10','--save-every-seconds','0','--output',[IO.Path]::GetDirectoryName($P.ShortReportPath));Assert-Endurance ($Owner.arguments -is [array] -and $Owner.arguments.Count -eq $args.Count) 'EnduranceShortOwnerArgs';foreach($i in 0..($args.Count-1)){Assert-Endurance ($Owner.arguments[$i] -is [string] -and $Owner.arguments[$i] -ceq $args[$i]) 'EnduranceShortOwnerArgs'}
}
function Read-EndurancePrerequisites([string]$Path,[string]$Sha,[DateTimeOffset]$Now){
    $p=Read-EndurancePinnedJson $Path $Sha;Assert-EndurancePrerequisiteShape $p $Now
    $spec=Read-FreshLaunchSpec $p.ReviewedRuntimeSpecPath $p.ReviewedRuntimeSpecSha256;Assert-EnduranceRuntimeSpec $spec
    $docs=@{};foreach($name in @('ShortReport','ShortDb','ShortComparison','ShortOwner','ShortManifest','ShortParentEvidence','CurrentManifest','CurrentParentEvidence')){$docs[$name]=Read-EndurancePinnedJson $p.($name+'Path') $p.($name+'Sha256')}
    Assert-Endurance ($p.ShortManifestSha256 -ceq $p.CurrentManifestSha256) 'EnduranceManifestReplaced';Assert-EnduranceSameZones @($docs.ShortManifest) @($docs.CurrentManifest)
    Assert-EnduranceShortReport $docs.ShortReport @($docs.ShortManifest) $Now;Assert-EnduranceDbEvidence $docs.ShortDb $docs.ShortComparison $docs.ShortReport $spec $p;Assert-EnduranceShortOwner $docs.ShortOwner $p
    Assert-EnduranceParent $docs.ShortParentEvidence $spec $p @($docs.ShortManifest) $false $Now;Assert-EnduranceParent $docs.CurrentParentEvidence $spec $p @($docs.CurrentManifest) $true $Now
    $finished=Get-EnduranceUtc $docs.ShortReport.FinishedUtc;Assert-Endurance ((Get-EnduranceUtc $docs.CurrentParentEvidence.CapturedUtc) -ge $finished -and $finished -le (Get-EnduranceUtc $p.CreatedUtc)) 'EnduranceParentBeforeShortComplete'
    Assert-Endurance ((Get-EnduranceUtc $docs.ShortParentEvidence.CapturedUtc) -le (Get-EnduranceUtc $docs.ShortReport.StartedUtc) -and $docs.ShortParentEvidence.ComputerName -is [string] -and $docs.ShortParentEvidence.ComputerName -ceq $docs.CurrentParentEvidence.ComputerName -and $docs.ShortParentEvidence.BackendManifestSha256 -is [string] -and $docs.ShortParentEvidence.BackendManifestSha256 -cmatch '\A[A-F0-9]{64}\z' -and $docs.ShortParentEvidence.BackendManifestSha256 -ceq $docs.CurrentParentEvidence.BackendManifestSha256) 'EnduranceParentMachineOrBackendChanged'
    # Snapshot equality is structural, not merely asserted flags. Child/host/owner/task/attempt remain exact.
    foreach($name in @('ProcessProofs','BackendProcesses')){Assert-Endurance (($docs.ShortParentEvidence.$name|ConvertTo-Json -Depth 15 -Compress) -ceq ($docs.CurrentParentEvidence.$name|ConvertTo-Json -Depth 15 -Compress)) 'EnduranceParentProcessChanged'}
    [pscustomobject]@{Prerequisite=$p;RuntimeSpec=$spec}
}
function Assert-EnduranceLaunchClock($Prerequisite,[Diagnostics.Stopwatch]$Watch,[DateTimeOffset]$InitialUtc){
    $now=[DateTimeOffset]::UtcNow;Assert-Endurance ($now -ge $InitialUtc -and $now -lt (Get-EnduranceUtc $Prerequisite.StartNotAfterUtc) -and $Watch.IsRunning -and $Watch.Elapsed.TotalSeconds -lt ((Get-EnduranceUtc $Prerequisite.StartNotAfterUtc)-$InitialUtc).TotalSeconds) 'EnduranceMonotonicAdmissionExpired'
}
function Wait-EnduranceOwnedCompletion($Process,$OutTask,$ErrorTask,[Diagnostics.Stopwatch]$Watch,[double]$Budget){
    while(-not $Process.WaitForExit(100)){Assert-Endurance ($Watch.Elapsed.TotalSeconds -lt $Budget -and -not $OutTask.IsFaulted -and -not $ErrorTask.IsFaulted) 'EnduranceOwnedDeadlineOrStreamBudget'}
    Wait-FreshLaunchDeadline $Process $Watch $Budget 'EnduranceOwnedDeadline';Wait-FreshStreamDeadline $OutTask $Watch $Budget 'EnduranceStreamDeadline';Wait-FreshStreamDeadline $ErrorTask $Watch $Budget 'EnduranceStreamDeadline'
    Assert-Endurance (-not $OutTask.IsFaulted -and -not $ErrorTask.IsFaulted -and $Process.ExitCode -eq 0) 'EnduranceChildRejected'
}
if($LibraryOnly){return}
$ssh=$null;$child=$null;$reservation=$null;$sshStarted=$false;$childStarted=$false;$key=$null;$forced=$false;$failure=$null
try{
    Assert-Endurance ($PSVersionTable.PSVersion.Major -ge 7) 'EnduranceMainPowerShell7Required';Import-EnduranceLibraries
    $initialUtc=[DateTimeOffset]::UtcNow;$preWatch=[Diagnostics.Stopwatch]::StartNew();$context=Read-EndurancePrerequisites $PrerequisiteSpecPath $PrerequisiteSpecSha256 $initialUtc;$p=$context.Prerequisite;$spec=$context.RuntimeSpec;Assert-Endurance ($NoteRuntimeSpecSha256 -ceq $p.ReviewedRuntimeSpecSha256) 'EnduranceMainNoteSpecPin';Assert-FreshNoteSpecBinding $spec $NoteRuntimeSpecPath $NoteRuntimeSpecSha256
    $dll=Assert-FreshLoadPayload $PayloadDirectory $PayloadInventoryPath;$manifestHash=Assert-FreshLoadManifest $p.CurrentManifestPath 'ClosureFocused';Assert-Endurance ($manifestHash -ceq $p.CurrentManifestSha256) 'EnduranceCurrentManifestChanged'
    Assert-EndurancePath $Output;Assert-Endurance (-not(Test-Path -LiteralPath $Output)) 'EnduranceOutputExists';$ownerPath=$Output+'-process-owner.json';Assert-EndurancePhysical ([IO.Path]::GetDirectoryName($ownerPath));$reservation=[IO.File]::Open($ownerPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    Assert-EnduranceLaunchClock $p $preWatch $initialUtc;[void](Read-EndurancePrerequisites $PrerequisiteSpecPath $PrerequisiteSpecSha256 ([DateTimeOffset]::UtcNow))
    $remote=New-FreshSecretRemoteCommand $spec $NoteRuntimeSpecPath $NoteRuntimeSpecSha256;$si=[Diagnostics.ProcessStartInfo]::new();$si.FileName="$env:WINDIR/System32/OpenSSH/ssh.exe";$si.UseShellExecute=$false;$si.CreateNoWindow=$true;$si.RedirectStandardOutput=$true;$si.RedirectStandardError=$true
    foreach($a in @('-i',"$env:USERPROFILE/.ssh/id_ed25519_startertown_note",'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','h2005@192.168.0.12','powershell','-NoProfile','-EncodedCommand',[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($remote)))){[void]$si.ArgumentList.Add($a)};$remote=$null
    $ssh=[Diagnostics.Process]::new();$ssh.StartInfo=$si;[void]$ssh.Start();$sshWatch=[Diagnostics.Stopwatch]::StartNew();$sshStarted=$true;$sshStart=$ssh.StartTime.ToUniversalTime();$so=[FreshDiagnosticInitialize.BoundedIO]::ReadAsync($ssh.StandardOutput,44);$se=[FreshDiagnosticInitialize.BoundedIO]::ReadAsync($ssh.StandardError,65536)
    Wait-EnduranceOwnedCompletion $ssh $so $se $sshWatch 30;$key=$so.GetAwaiter().GetResult();[void]$se.GetAwaiter().GetResult();Assert-Endurance ($key -cmatch '\A[A-Za-z0-9+/]{43}=\z') 'EnduranceConnectionTransferRejected';$so=$null;$se=$null
    Assert-EnduranceLaunchClock $p $preWatch $initialUtc;[void](Read-EndurancePrerequisites $PrerequisiteSpecPath $PrerequisiteSpecSha256 ([DateTimeOffset]::UtcNow));[void](Assert-FreshLoadPayload $PayloadDirectory $PayloadInventoryPath);Assert-Endurance (-not(Test-Path -LiteralPath $Output)) 'EnduranceOutputExists'
    $info=[Diagnostics.ProcessStartInfo]::new();$info.FileName=(Get-Command dotnet -ErrorAction Stop).Source;$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    foreach($envName in @($info.Environment.Keys)){if($envName -match '^(STAGE6_|AUTH_|GATEWAY_|ZONE_|SEAMLESS_)'){$info.Environment.Remove($envName)|Out-Null}}
    [void]$info.ArgumentList.Add($dll);$argsList=New-EnduranceArguments $p.CurrentManifestPath $Output;foreach($a in $argsList){[void]$info.ArgumentList.Add($a)}
    $info.Environment['STAGE6_AUTH_URL']='https://192.168.0.12:27070';$info.Environment['STAGE6_AUTH_TRANSPORT']='grpc-web';$info.Environment['STAGE6_GATEWAY_HOST']='192.168.0.12';$info.Environment['STAGE6_GATEWAY_PORT']='29050';$info.Environment['STAGE6_CONNECTION_KEY']=$key
    $child=[Diagnostics.Process]::new();$child.StartInfo=$info;Assert-EnduranceLaunchClock $p $preWatch $initialUtc;[void]$child.Start();$watch=[Diagnostics.Stopwatch]::StartNew();$childStarted=$true;$childStart=$child.StartTime.ToUniversalTime();$co=[FreshDiagnosticInitialize.BoundedIO]::ReadAsync($child.StandardOutput,65536);$ce=[FreshDiagnosticInitialize.BoundedIO]::ReadAsync($child.StandardError,65536);$info.Environment.Remove('STAGE6_CONNECTION_KEY')|Out-Null;$key=$null
    $owner=[ordered]@{pid=$child.Id;startUtc=$childStart.ToString('o');exe=$info.FileName;mode='OrdinaryEndurance';arguments=$argsList;prerequisiteSha256=$PrerequisiteSpecSha256;specSha256=$p.ReviewedRuntimeSpecSha256;manifestSha256=$manifestHash;dllSha256='58E3D9BFAA8FF7A19E5A4D699C27ABD6B8D5BA166F5BD13BCF85699F041788A5';secretInArgvOrFile=$false;gameCleanupConfirmed=$false;stage6Complete=$false}
    $ownerBytes=[Text.Encoding]::UTF8.GetBytes(($owner|ConvertTo-Json -Depth 6));$reservation.Write($ownerBytes,0,$ownerBytes.Length);$reservation.Flush();$reservation.Dispose();$reservation=$null
    Wait-EnduranceOwnedCompletion $child $co $ce $watch 2400;[void]$co.GetAwaiter().GetResult();[void]$ce.GetAwaiter().GetResult()
}catch{$failure='FreshEnduranceRejected'}finally{
    $key=$null;$so=$null;$se=$null;$co=$null;$ce=$null
    if($null -ne $child){$child.StartInfo.Environment.Remove('STAGE6_CONNECTION_KEY')|Out-Null}
    try{if($childStarted){$forced=Stop-FreshOwnedChild $child $childStart $child.StartInfo.FileName}}catch{$failure='FreshEnduranceCleanupUnknown'}
    try{if($sshStarted){[void](Stop-FreshOwnedChild $ssh $sshStart $ssh.StartInfo.FileName)}}catch{$failure='FreshEnduranceSecretCleanupUnknown'}
    if($null -ne $reservation){$reservation.Dispose()};if($null -ne $child){$child.Dispose()};if($null -ne $ssh){$ssh.Dispose()}
}
[ordered]@{status=$(if($null -eq $failure){'ordinary-child-completed-final-db-required'}else{$failure});forcedOwnedChildTermination=[bool]$forced;gameCleanupConfirmed=$false;stage6Complete=$false}|ConvertTo-Json -Compress|Write-Output
if($null -ne $failure){throw $failure}
