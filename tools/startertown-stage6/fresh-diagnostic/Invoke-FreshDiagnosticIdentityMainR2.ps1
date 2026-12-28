[CmdletBinding()]
param([switch]$Run,[string]$ReviewedSelfSha256,[string]$MainRuntimeSpecPath,[string]$MainRuntimeSpecSha256,
 [string]$NoteRuntimeSpecPath,[string]$NoteRuntimeSpecSha256,[string]$MainStartResultPath,[string]$MainStartResultSha256,
 [string]$InitializeResultPath,[string]$InitializeResultSha256,[string]$PreparedEvidencePath,[string]$PreparedEvidenceSha256,
 [string]$FirewallEvidencePath,[string]$FirewallEvidenceSha256,[string]$OutputDirectory,[switch]$LibraryOnly)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
function Assert-Identity([bool]$Value,[string]$Code='IdentityBarrier'){if(-not $Value){throw $Code}}
function Get-IdentityHash([byte[]]$Bytes){$sha=[Security.Cryptography.SHA256]::Create();try{([BitConverter]::ToString($sha.ComputeHash($Bytes))).Replace('-','')}finally{$sha.Dispose()}}
function Read-IdentityPin([string]$Path,[string]$Hash,[int]$Maximum=1048576){
 Assert-Identity ($Hash -cmatch '\A[A-F0-9]{64}\z' -and [IO.Path]::GetFullPath($Path) -ceq $Path) 'IdentityPinInput'
 $cursor=$Path;while($cursor){if(Test-Path -LiteralPath $cursor){Assert-Identity (((Get-Item -LiteralPath $cursor -Force).Attributes -band 1024) -eq 0) 'IdentityReparse'};$cursor=[IO.Path]::GetDirectoryName($cursor)}
 $stream=[IO.File]::Open($Path,3,1,1);try{Assert-Identity ($stream.Length -gt 0 -and $stream.Length -le $Maximum) 'IdentitySize';$bytes=([IO.BinaryReader]::new($stream)).ReadBytes([int]$stream.Length);Assert-Identity ($bytes.Length -eq $stream.Length -and $stream.ReadByte() -eq -1) 'IdentityRead'}finally{$stream.Dispose()}
 Assert-Identity ((Get-IdentityHash $bytes) -ceq $Hash) 'IdentityPin';,$bytes
}
function Assert-IdentityFields($Doc,[string[]]$Names){$set=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal);$set.UnionWith($Names);Assert-Identity ($null -ne $Doc -and $set.SetEquals([string[]]@($Doc.PSObject.Properties.Name))) 'IdentityFields'}
function Read-IdentityJson([byte[]]$Bytes,[int]$Maximum=1048576){
 Assert-Identity ($Bytes.Length -gt 0 -and $Bytes.Length -le $Maximum) 'IdentityJsonSize';$raw=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes)
 foreach($match in [regex]::Matches($raw,'"((?:\\.|[^"\\])*)"\s*:')){Assert-Identity (-not $match.Groups[1].Value.Contains([string][char]92)) 'IdentityEscapedProperty'}
 $document=[System.Text.Json.JsonDocument]::Parse($raw)
 try{$queue=[Collections.Generic.Queue[System.Text.Json.JsonElement]]::new();$queue.Enqueue($document.RootElement)
  while($queue.Count){$element=$queue.Dequeue();if($element.ValueKind -eq [System.Text.Json.JsonValueKind]::Object){$seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase);foreach($property in $element.EnumerateObject()){Assert-Identity ($seen.Add($property.Name)) 'IdentityDuplicateProperty';$queue.Enqueue($property.Value)}}elseif($element.ValueKind -eq [System.Text.Json.JsonValueKind]::Array){foreach($value in $element.EnumerateArray()){$queue.Enqueue($value)}}}
  $raw|ConvertFrom-Json -DateKind String
 }finally{$document.Dispose();$raw=$null}
}
function Test-IdentityInteger($Value){$Value -is [int] -or $Value -is [long]}
function Assert-IdentityFalse($Value){Assert-Identity ($Value -is [bool] -and -not $Value) 'IdentityFalseRequired'}
function Import-IdentityLibraries {
 $deps=@(@('Stage-FreshDiagnosticPublicRemoteR7.ps1','49805F5E453BA2E744AEE27FCD30D5A6C4FFEAE25CA4C5298CC642247AE78C46'),@('Invoke-FreshDiagnosticInitializeBounded.ps1','09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79'),@('Invoke-FreshDiagnosticInitializeMainR4.ps1','5241B99F455BB00431FAD365FF5DCC4F96E10F4EF500519836084067E5CC1B4B'),@('Invoke-FreshDiagnosticEndurance.ps1','527388922644A34BBE5F50FB9502895622A3DA184EED0949B464F8A504195832'))
 foreach($pair in $deps){$bytes=Read-IdentityPin (Join-Path $PSScriptRoot $pair[0]) $pair[1];$tokens=$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseInput([Text.UTF8Encoding]::new($false,$true).GetString($bytes),[ref]$tokens,[ref]$errors);Assert-Identity ($errors.Count -eq 0) 'IdentityLibrarySyntax'
  $nodes=@($ast.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst]})
  if($pair[0] -ceq 'Invoke-FreshDiagnosticInitializeMainR4.ps1'){$nodes=@($nodes|Where-Object Name -CEQ 'Assert-InitializeMainPrepared');Assert-Identity ($nodes.Count -eq 1)}
  if($pair[0] -ceq 'Invoke-FreshDiagnosticEndurance.ps1'){$names=@('Assert-Endurance','Assert-EndurancePath','Test-EnduranceInteger','Get-EnduranceUtc','Assert-EnduranceTrue','Assert-EnduranceFalse','Assert-EnduranceZones','Assert-EnduranceSameZones','Assert-EnduranceProcessProof','Assert-EnduranceParent');$nodes=@($nodes|Where-Object Name -cin $names);Assert-Identity ($nodes.Count -eq $names.Count)}
  foreach($node in $nodes){. ([scriptblock]::Create($node.Extent.Text));Set-Item ('Function:script:'+$node.Name) (Get-Item ('Function:'+$node.Name)).ScriptBlock}
 }
 $bytes=Read-IdentityPin (Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicIncomingR9.ps1') 'E0E11EB632BAF005AC6FEA32060A8AAC5F1F28D9F2423CC5BDFFD9C95D6BD2DF';$tokens=$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($bytes),[ref]$tokens,[ref]$errors);Assert-Identity ($errors.Count -eq 0)
 $node=@($ast.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -ceq 'Invoke-OwnedPublicController'});Assert-Identity ($node.Count -eq 1)
 $text=$node[0].Extent.Text;Assert-Identity ([regex]::Matches($text,[regex]::Escape('$watch.Elapsed.TotalSeconds -lt 120')).Count -eq 1)
 $old='Assert-Stage ($done -and $exit -eq 0);[Text.Encoding]::UTF8.GetString($output.ToArray())';Assert-Identity ($text.Contains($old))
 $text=$text.Replace($old,'Assert-Stage ($done -and $exit -eq 0 -and $errLength -eq 0);[Text.UTF8Encoding]::new($false,$true).GetString($output.ToArray())')
 . ([scriptblock]::Create($text));Set-Item 'Function:script:Invoke-OwnedPublicController' (Get-Item 'Function:Invoke-OwnedPublicController').ScriptBlock
 $script:IdentityControllerSource=$text
 $bytes=Read-IdentityPin (Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticPrivateIngressMainR2.ps1') 'F31BDB4D2AF891CE4B9E4D65933208F20037C6C119482B9863DE71FBD7B13333';$tokens=$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($bytes),[ref]$tokens,[ref]$errors);Assert-Identity ($errors.Count -eq 0)
 $names=@('Assert-Ingress','Assert-IngressObject','Open-IngressJson','Get-IngressExpectedRules','Read-IngressStringArray','Assert-IngressArray','Read-IngressReadback');$nodes=@($ast.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -cin $names});Assert-Identity ($nodes.Count -eq $names.Count)
 foreach($node in $nodes){. ([scriptblock]::Create($node.Extent.Text));Set-Item ('Function:script:'+$node.Name) (Get-Item ('Function:'+$node.Name)).ScriptBlock}
}
function Set-IdentityControllerPhase([ValidateSet('Capture','Export')][string]$Phase){
 $text=$script:IdentityControllerSource;if($Phase -ceq 'Capture'){$text=$text.Replace('$watch.Elapsed.TotalSeconds -lt 120','$watch.Elapsed.TotalSeconds -lt 180')}
 . ([scriptblock]::Create($text));Set-Item 'Function:script:Invoke-OwnedPublicController' (Get-Item 'Function:Invoke-OwnedPublicController').ScriptBlock
}
function Assert-IdentityRuntimeSpec($Spec,$Init){
 Assert-IdentityFields $Spec @('schemaVersion','kind','RuntimeDirectory','CandidateInventoryPath','CandidateInventorySha256','ConfigPath','ConfigSha256','AdmissionPath','AdmissionSha256','CollectorPath','CollectorSha256','FrozenCollectorPath')
 Assert-Identity ((Test-IdentityInteger $Spec.schemaVersion) -and $Spec.schemaVersion -eq 1 -and $Spec.kind -is [string] -and $Spec.kind -ceq 'FreshDiagnosticRuntimeSpec')
 $incoming='C:\Users\h2005\SeamlessMMO-stage5\incoming-freshdiagnostic-55cefaab6c3a47ee9a549102c3321e65';$ops=$incoming+'\operations'
 foreach($pair in @(@('RuntimeDirectory',$incoming+'\runtime9-v2'),@('CandidateInventoryPath',$incoming+'\runtime-candidate-inventory.json'),@('CandidateInventorySha256','8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20'),@('ConfigPath',$Init.configPath),@('ConfigSha256',$Init.targetConfigSha256),@('AdmissionPath',$Init.admissionPath),@('AdmissionSha256',$Init.admissionSha256),@('CollectorPath',$ops+'\Capture-FreshDiagnosticIdentity.ps1'),@('CollectorSha256','7BC51EE75DDE4BDDBD7881BFA3F7E4464A9093F36D59469B7088BF04EFFC4FC2'),@('FrozenCollectorPath',$ops+'\Capture-NotebookZoneIdentity-publication-94DD.ps1'))){Assert-Identity ($Spec.($pair[0]) -is [string] -and $Spec.($pair[0]) -ceq $pair[1]) 'IdentityRuntimeBinding'}
}
function Assert-IdentityInit($Doc,$Prepared,[string]$PreparedHash){
 Assert-IdentityFields $Doc @('status','preparedEvidenceSha256','noteSpecSha256','requestId','mainBudgetSeconds','elapsedSeconds','forcedOwnedController','cleanupStatus','initializeRetry','gameHostForcedTermination','sourceForcedTermination','stage6Accepted','stage7Accepted','result')
 Assert-InitializeMainPrepared $Prepared
 foreach($name in @('status','preparedEvidenceSha256','noteSpecSha256','requestId','cleanupStatus')){Assert-Identity ($Doc.$name -is [string])}
 Assert-Identity ($Doc.status -ceq 'prepared-unstarted' -and $Doc.preparedEvidenceSha256 -ceq $PreparedHash -and $Doc.noteSpecSha256 -ceq $Prepared.specSha256 -and $Doc.requestId -ceq $Prepared.spec.RequestId -and $Doc.cleanupStatus -ceq 'remote-target-and-utility-descendants-unknown')
 Assert-Identity ((Test-IdentityInteger $Doc.mainBudgetSeconds) -and $Doc.mainBudgetSeconds -eq 1230 -and (Test-IdentityInteger $Doc.initializeRetry) -and $Doc.initializeRetry -eq 0)
 Assert-Identity (($Doc.elapsedSeconds -is [double] -or (Test-IdentityInteger $Doc.elapsedSeconds)) -and -not[double]::IsNaN([double]$Doc.elapsedSeconds) -and -not[double]::IsInfinity([double]$Doc.elapsedSeconds) -and $Doc.elapsedSeconds -ge 0 -and $Doc.elapsedSeconds -le 1230)
 foreach($name in @('forcedOwnedController','gameHostForcedTermination','sourceForcedTermination','stage6Accepted','stage7Accepted')){Assert-IdentityFalse $Doc.$name}
 ConvertFrom-FreshInitPublicResult ($Doc.result|ConvertTo-Json -Depth 8 -Compress)
}
function Assert-IdentityStart($Doc,$Init,$Prepared,$Binding){
 Assert-IdentityFields $Doc @('status','initMainResultSha256','preparedEvidenceSha256','firewallReadbackSha256','requestId','bootId','runId','operationId','MainRuntimeSpecPath','MainRuntimeSpecSha256','NoteRuntimeSpecPath','NoteRuntimeSpecSha256','controlEvidencePath','controlEvidenceSha256','specCreateCommandChars','startCommandChars','specCreateSshBudgetSeconds','outerSshBudgetSeconds','ownedCleanupSeconds','seriesBudgetSeconds','controllerCalls','elapsedSeconds','localPreflightWholeDeadlineGuaranteed','sourcePreservationSameCut','remoteResidualState','automaticRetry','stage6Accepted','stage7Accepted')
 foreach($name in @('status','initMainResultSha256','preparedEvidenceSha256','firewallReadbackSha256','requestId','bootId','runId','operationId','MainRuntimeSpecPath','MainRuntimeSpecSha256','NoteRuntimeSpecPath','NoteRuntimeSpecSha256','controlEvidencePath','controlEvidenceSha256','remoteResidualState')){Assert-Identity ($Doc.$name -is [string]) 'IdentityStartScalar'}
 foreach($name in @('initMainResultSha256','preparedEvidenceSha256','firewallReadbackSha256','MainRuntimeSpecSha256','NoteRuntimeSpecSha256','controlEvidenceSha256')){Assert-Identity ($Doc.$name -cmatch '\A[A-F0-9]{64}\z') 'IdentityStartHash'}
 foreach($name in @('requestId','bootId','runId','operationId')){Assert-Identity ($Doc.$name -cmatch '\A[a-f0-9]{32}\z') 'IdentityStartGuid'}
 foreach($pair in @(@('status','start-provider-completed-identity-required'),@('remoteResidualState','Unknown'),@('initMainResultSha256',$Binding.InitializeResultSha256),@('preparedEvidenceSha256',$Binding.PreparedEvidenceSha256),@('firewallReadbackSha256',$Binding.FirewallEvidenceSha256),@('requestId',$Prepared.spec.RequestId),@('bootId',$Init.bootId),@('runId',$Init.runId),@('MainRuntimeSpecPath',$Binding.MainRuntimeSpecPath),@('MainRuntimeSpecSha256',$Binding.MainRuntimeSpecSha256),@('NoteRuntimeSpecPath',$Binding.NoteRuntimeSpecPath),@('NoteRuntimeSpecSha256',$Binding.NoteRuntimeSpecSha256))){Assert-Identity ($Doc.($pair[0]) -ceq $pair[1]) 'IdentityStartBinding'}
 $external='C:\Users\h2005\SeamlessMMO-stage6-operations-55cefaab6c3a47ee9a549102c3321e65'
 Assert-Identity ($Doc.NoteRuntimeSpecPath -ceq ($external+'\runtime-spec-'+$Doc.operationId+'.json') -and $Doc.controlEvidencePath -ceq ($external+'\start-'+$Doc.operationId+'.json') -and $Binding.MainStartResultPath -ceq (Join-Path ([IO.Path]::GetDirectoryName($Doc.MainRuntimeSpecPath)) 'result.json')) 'IdentityStartPaths'
 foreach($pair in @(@('specCreateCommandChars',7798),@('startCommandChars',7566),@('specCreateSshBudgetSeconds',120),@('outerSshBudgetSeconds',800),@('ownedCleanupSeconds',10),@('seriesBudgetSeconds',940),@('controllerCalls',2))){Assert-Identity ((Test-IdentityInteger $Doc.($pair[0])) -and $Doc.($pair[0]) -eq $pair[1]) 'IdentityStartBudget'}
 Assert-Identity (($Doc.elapsedSeconds -is [double] -or (Test-IdentityInteger $Doc.elapsedSeconds)) -and -not[double]::IsNaN([double]$Doc.elapsedSeconds) -and -not[double]::IsInfinity([double]$Doc.elapsedSeconds) -and $Doc.elapsedSeconds -ge 0 -and $Doc.elapsedSeconds -le 940) 'IdentityStartElapsed'
 foreach($name in @('localPreflightWholeDeadlineGuaranteed','sourcePreservationSameCut','automaticRetry','stage6Accepted','stage7Accepted')){Assert-IdentityFalse $Doc.$name}
}
function New-IdentityCaptureBody([string]$NoteSpecFile,[string]$SpecHash,[string]$OperationId,[ValidateSet('Capture','Export')][string]$Phase='Capture'){
 Assert-Identity ($NoteSpecFile -cmatch '\AC:\\Users\\h2005\\SeamlessMMO-stage6-operations-55cefaab6c3a47ee9a549102c3321e65\\runtime-spec-[a-f0-9]{32}\.json\z' -and $SpecHash -cmatch '\A[A-F0-9]{64}\z' -and $OperationId -cmatch '\A[a-f0-9]{32}\z') 'IdentityBodyInput'
 $body=@'
$ErrorActionPreference=1;$ProgressPreference=0;[Console]::OutputEncoding=[Text.UTF8Encoding]::new();try{
$cs='__SPEC__';$ch='__SHA__';$co='__OP__';$cb='C:\Users\h2005\SeamlessMMO-stage5\incoming-freshdiagnostic-55cefaab6c3a47ee9a549102c3321e65\operations\Invoke-FreshDiagnosticInitializeBounded.ps1'
$cu=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$ct=[Security.Principal.SecurityIdentifier]
$ci=Get-Item -Lit $cb -Force;while($ci){if($ci.Attributes -band 1024){throw 1};if($ci -is [IO.FileInfo]){$ci=$ci.Directory}else{$ci=$ci.Parent}}
foreach($cp in @($cb,[IO.Path]::GetDirectoryName($cb))){$ca=Get-Acl -Lit $cp;$car=@($ca.GetAccessRules(1,1,$ct));if($ca.GetOwner($ct).Value -cne $cu -or -not $ca.AreAccessRulesProtected -or $car.Count -ne 2){throw 1};$cds=@();foreach($cr in $car){if($cr.AccessControlType -ne 'Allow' -or $cr.IsInherited -or $cr.FileSystemRights -ne 2032127){throw 1};$cds+=$cr.IdentityReference.Value};if($cds -cnotcontains $cu -or $cds -cnotcontains 'S-1-5-18'){throw 1}}
if($env:COMPUTERNAME -cne 'NOTE-SERVER' -or (Get-FileHash -Lit $cb).Hash -cne '09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79'){throw 1}
. $cb -LibraryOnly
Assert-FreshInitPrivateFile $cs $cu;$csb=Get-FreshInitBytes $cs 65536;Assert-FreshInit ((Get-FreshInitHash $csb) -ceq $ch)
$cx=[Text.UTF8Encoding]::new($false,$true).GetString($csb)|ConvertFrom-Json
foreach($cn in @(@($cx.CollectorPath,$cx.CollectorSha256),@($cx.FrozenCollectorPath,'94DD6AC83DF5E36E523AFB851B06BC893A0BFB7AF27D205EE444F403FA2EB222'),@($cx.ConfigPath,$cx.ConfigSha256),@($cx.AdmissionPath,$cx.AdmissionSha256))){Assert-FreshInitPrivateFile $cn[0] $cu;Assert-FreshInit ((Get-FreshInitHash (Get-FreshInitBytes $cn[0] 16777216)) -ceq $cn[1])}
$cp=[IO.Path]::GetDirectoryName($cx.AdmissionPath);Assert-FreshInitNoReparse $cp;Assert-FreshInitPrivateDescriptor (Get-Acl -Lit $cp) $cu
$cd=Join-Path $cp ('identity-'+$co+'.json');$cpr=Join-Path $cp ('identity-parent-'+$co+'.json')

'@
 if($Phase -ceq 'Capture'){$body+=@'
$cm='C:\Users\h2005\SeamlessMMO-rpub-5ae88b6ec9a049b68a801a1fd1d03530\'
$cl=@(& $cx.CollectorPath -F $cx.FrozenCollectorPath -Ru $cx.RuntimeDirectory -ReviewedRuntimeManifestP $cx.CandidateInventoryPath -ReviewedRuntimeManifestS $cx.CandidateInventorySha256 -Co $cx.ConfigPath -AdmissionP $cx.AdmissionPath -AdmissionS $cx.AdmissionSha256 -Se ($cm+'server16-files.json') -B ($cm+'backend-files.json') -M 41121,41122,41123,41124 -Output $cd -Evi $cpr)
Assert-FreshInit ($cl.Count -eq 1 -and $cl[0] -ceq 'FreshDiagnosticIdentityCaptured; parent SSH-forward verification required.')
foreach($cf in @($cd,$cpr)){Assert-FreshInitNoReparse $cf;Protect-FreshInitNewEvidence $cf $cu}
[Console]::Write($cl[0])
'@}else{$body+=@'
foreach($cf in @($cd,$cpr)){Assert-FreshInitPrivateFile $cf $cu}
$cdb=Get-FreshInitBytes $cd 262144;$cpb=Get-FreshInitBytes $cpr 262144
[Console]::Write((([ordered]@{Doc=[Convert]::ToBase64String($cdb);Parent=[Convert]::ToBase64String($cpb);Sha=Get-FreshInitHash $cpb})|ConvertTo-Json -Compress))
'@}
 $body+='}catch{exit 1}'
 $body=$body.Replace('__SPEC__',$NoteSpecFile).Replace('__SHA__',$SpecHash).Replace('__OP__',$OperationId)
 Assert-Identity (('powershell -NoProfile -NonInteractive -EncodedCommand '+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body))).Length -le 7800) 'IdentityCommandLength';$body
}
function ConvertFrom-IdentityEnvelope([byte[]]$Bytes,$Spec,[string]$BootId){
 $envelope=Read-IdentityJson $Bytes;Assert-IdentityFields $envelope @('Doc','Parent','Sha')
 foreach($name in @('Doc','Parent','Sha')){Assert-Identity ($envelope.$name -is [string]) 'IdentityEnvelopeType'}
 Assert-Identity ($envelope.Sha -cmatch '\A[A-F0-9]{64}\z') 'IdentityEnvelopeHash'
 $decoded=@{};foreach($name in @('Doc','Parent')){Assert-Identity ($envelope.$name.Length -gt 0 -and $envelope.$name.Length -le 349528 -and $envelope.$name -cmatch '\A[A-Za-z0-9+/]*={0,2}\z') 'IdentityBase64';$value=[Convert]::FromBase64String($envelope.$name);Assert-Identity ($value.Length -gt 0 -and $value.Length -le 262144 -and [Convert]::ToBase64String($value) -ceq $envelope.$name) 'IdentityBase64Canonical';$decoded[$name]=$value}
 Assert-Identity ((Get-IdentityHash $decoded.Parent) -ceq $envelope.Sha) 'IdentityParentBytesHash'
 $doc=Read-IdentityJson $decoded.Doc 262144;$parent=Read-IdentityJson $decoded.Parent 262144;Assert-IdentityFields $doc @('SchemaVersion','ParentEvidenceCapturedUtc','ParentEvidenceSha256','Zones')
 Assert-IdentityFields $parent @('SchemaVersion','CapturedUtc','ComputerName','BundleId','RuntimeInventorySha256','CaptureScriptSha256','ServerManifestSha256','BackendManifestSha256','AdmissionSha256','TaskBootId','Zones','ProcessProofs','BackendProcesses','RegistryBefore','RegistryAfter','GatewayAcceptances','GatewayCurrentConnections','BootLifecycleIdKnown','IndependentPidBootAuthentication','SshForwardVerified')
 Assert-Identity ((Test-IdentityInteger $doc.SchemaVersion) -and $doc.SchemaVersion -eq 1 -and $doc.ParentEvidenceSha256 -is [string] -and $doc.ParentEvidenceSha256 -ceq $envelope.Sha -and $doc.ParentEvidenceCapturedUtc -is [string] -and $doc.ParentEvidenceCapturedUtc -ceq $parent.CapturedUtc) 'IdentityDocumentBinding'
 Assert-Identity ((Get-IdentityHash ([Text.Encoding]::UTF8.GetBytes(($parent|ConvertTo-Json -Depth 18 -Compress)))) -ceq $envelope.Sha) 'IdentityCanonicalParentHash'
 Assert-Identity ($parent.ComputerName -is [string] -and $parent.ComputerName -ceq 'NOTE-SERVER' -and $parent.BackendManifestSha256 -ceq '1237F6CA4FE0B46F8A764425D3CAE8776C9A8CD97333B8C27DF9884DF3150924') 'IdentityParentHostBackend'
 Assert-EnduranceParent $parent $Spec ([pscustomobject]@{TaskBootId=$BootId}) @($doc.Zones) $true ([DateTimeOffset]::UtcNow)
 [pscustomobject]@{DocBytes=$decoded.Doc;ParentBytes=$decoded.Parent;DocHash=Get-IdentityHash $decoded.Doc;ParentHash=$envelope.Sha}
}
function Invoke-IdentityCaptureAndExport($Spec,$Init,[string]$Owner,[string]$Directory,[string]$NoteSpecFile,[string]$SpecHash,[object[]]$PinnedInputs){
 # This function is reachable from Run only after the frozen Start gate accepts.
 Assert-Identity ($PinnedInputs.Count -eq 5) 'IdentityPhaseInputs'
 $base='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\identity-main-candidate\run-'
 Assert-Identity ($Directory -cmatch ('\A'+[regex]::Escape($base)+'[a-f0-9]{32}\z') -and [IO.Path]::GetFullPath($Directory) -ceq $Directory -and -not(Test-Path -LiteralPath $Directory)) 'IdentityNewOutput'
 Assert-FreshInitNoReparse ([IO.Path]::GetDirectoryName($Directory))
 [void][IO.Directory]::CreateDirectory($Directory);Protect-StageNewPath $Directory $Owner
 $operation=[guid]::NewGuid().ToString('N');$reservation=[ordered]@{kind='IdentityCaptureReservation';operationId=$operation;runtimeSpecSha256=$SpecHash;automaticRetry=$false;stage6Accepted=$false;stage7Accepted=$false}
 Write-StageNewFile (Join-Path $Directory 'run-once.json') ([Text.Encoding]::UTF8.GetBytes(($reservation|ConvertTo-Json -Compress))) $Owner
 $controllerResults=[Collections.Generic.List[object]]::new();$captureCompleted=$false;$exportCompleted=$false;$mainSaved=$false;$decoded=$null;$phase='Capture'
 $networkArgs=@('-i',(Join-Path $env:USERPROFILE '.ssh/id_ed25519_startertown_note'),'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=10','-o','ServerAliveInterval=5','-o','ServerAliveCountMax=2','h2005@192.168.0.12')
 try{
  foreach($phase in @('Capture','Export')){
   foreach($inputPin in $PinnedInputs){Assert-IdentityFields $inputPin @('Path','Sha256');Assert-FreshInitPrivateFile $inputPin.Path $Owner;[void](Read-IdentityPin $inputPin.Path $inputPin.Sha256)}
   Set-IdentityControllerPhase $phase;$body=New-IdentityCaptureBody $NoteSpecFile $SpecHash $operation $phase
   $command='powershell -NoProfile -NonInteractive -EncodedCommand '+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body));Assert-Identity ($command.Length -le 7800)
   $response=Invoke-OwnedPublicController $phase ($env:WINDIR+'\System32\OpenSSH\ssh.exe') ([string[]]($networkArgs+@($command)))
   if($phase -ceq 'Capture'){Assert-Identity ($response -is [string] -and $response -ceq 'FreshDiagnosticIdentityCaptured; parent SSH-forward verification required.') 'IdentityCaptureOutput';$captureCompleted=$true}
   else{$decoded=ConvertFrom-IdentityEnvelope ([Text.UTF8Encoding]::new($false,$true).GetBytes($response)) $Spec $Init.bootId;$exportCompleted=$true}
   $body=$command=$response=$null
  }
  Write-StageNewFile (Join-Path $Directory 'identity-parent.json') $decoded.ParentBytes $Owner
  Write-StageNewFile (Join-Path $Directory 'identity.json') $decoded.DocBytes $Owner
  $mainSaved=$true;$status='identity-captured-forward-proof-required'
 }catch{$status='identity-partial-unknown'}finally{
  $result=[ordered]@{status=$status;operationId=$operation;captureProviderCompleted=$captureCompleted;exportValidated=$exportCompleted;mainEvidenceSaved=$mainSaved;remoteResidualState='Unknown';sourcePreservationSameCut=$false;bootLifecycleIdKnown=$false;sshForwardVerified=$false;automaticRetry=$false;stage6Accepted=$false;stage7Accepted=$false;controllers=@($controllerResults)}
  if($mainSaved){$result.identityPath=(Join-Path $Directory 'identity.json');$result.parentEvidencePath=(Join-Path $Directory 'identity-parent.json');$result.identitySha256=$decoded.DocHash;$result.parentEvidenceSha256=$decoded.ParentHash}
  Write-StageNewFile (Join-Path $Directory 'result.json') ([Text.Encoding]::UTF8.GetBytes(($result|ConvertTo-Json -Depth 5 -Compress))) $Owner
  $response=$decoded=$null
 }
 if($status -cne 'identity-captured-forward-proof-required'){throw 'IdentityPartialUnknown'}
 'Identity operation recorded; acceptance remains false.'
}
if($LibraryOnly -or -not $Run){return}
try {
Assert-Identity ($PSVersionTable.PSVersion -ge [Version]'7.6' -and $env:COMPUTERNAME -ine 'NOTE-SERVER') 'IdentityMainOnly'
[void](Read-IdentityPin $PSCommandPath $ReviewedSelfSha256);Import-IdentityLibraries
$owner=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
foreach($path in @($MainRuntimeSpecPath,$MainStartResultPath,$InitializeResultPath,$PreparedEvidencePath,$FirewallEvidencePath)){Assert-FreshInitPrivateFile $path $owner}
$prepared=Read-IdentityJson (Read-IdentityPin $PreparedEvidencePath $PreparedEvidenceSha256);$init=Assert-IdentityInit (Read-IdentityJson (Read-IdentityPin $InitializeResultPath $InitializeResultSha256)) $prepared $PreparedEvidenceSha256
$spec=Read-IdentityJson (Read-IdentityPin $MainRuntimeSpecPath $MainRuntimeSpecSha256) 65536;Assert-IdentityRuntimeSpec $spec $init;Assert-Identity ($MainRuntimeSpecSha256 -ceq $NoteRuntimeSpecSha256) 'IdentitySameRuntimeSpecBytes'
# Freeze binding is outside the aggregate JSON to avoid a self-hash cycle.
[void](Read-IdentityPin (Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticStartMainR2.ps1') 'FB3E2CBAF4455F8755485279AF63D435B7E2C09E5CDE0A62B3EEFC08AAFA67A0')
$start=Read-IdentityJson (Read-IdentityPin $MainStartResultPath $MainStartResultSha256);$firewallBytes=Read-IdentityPin $FirewallEvidencePath $FirewallEvidenceSha256;[void](Read-IdentityJson $firewallBytes 65536);$firewall=Read-IngressReadback $firewallBytes
$binding=[pscustomobject]@{InitializeResultSha256=$InitializeResultSha256;PreparedEvidenceSha256=$PreparedEvidenceSha256;FirewallEvidenceSha256=$FirewallEvidenceSha256;MainRuntimeSpecPath=$MainRuntimeSpecPath;MainRuntimeSpecSha256=$MainRuntimeSpecSha256;NoteRuntimeSpecPath=$NoteRuntimeSpecPath;NoteRuntimeSpecSha256=$NoteRuntimeSpecSha256;MainStartResultPath=$MainStartResultPath}
Assert-IdentityStart $start $init $prepared $binding
$pins=@([pscustomobject]@{Path=$MainRuntimeSpecPath;Sha256=$MainRuntimeSpecSha256},[pscustomobject]@{Path=$MainStartResultPath;Sha256=$MainStartResultSha256},[pscustomobject]@{Path=$InitializeResultPath;Sha256=$InitializeResultSha256},[pscustomobject]@{Path=$PreparedEvidencePath;Sha256=$PreparedEvidenceSha256},[pscustomobject]@{Path=$FirewallEvidencePath;Sha256=$FirewallEvidenceSha256})
Invoke-IdentityCaptureAndExport $spec $init $owner $OutputDirectory $NoteRuntimeSpecPath $NoteRuntimeSpecSha256 $pins
}catch{throw 'IdentityMainRejectedPrivateDetailsDiscarded'}
