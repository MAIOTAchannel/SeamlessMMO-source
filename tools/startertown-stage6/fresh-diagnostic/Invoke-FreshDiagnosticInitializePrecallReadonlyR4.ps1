[CmdletBinding()]param([switch]$Run,[string]$ReviewedSelfSha256,[switch]$LibraryOnly)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
if($LibraryOnly -or -not $Run){return}
try{
 $precallSelfPath=$PSCommandPath;$precallSelfHash=$ReviewedSelfSha256
 $probePath=Join-Path $PSScriptRoot 'Prepare-FreshDiagnosticInitializePrecallProbeR2.ps1'
 # Verify self and helper bytes before any imported function executes.
 foreach($pair in @(@($precallSelfPath,$precallSelfHash),@($probePath,'908D05644DF8A752100F002C5C0370C2AA45B511DEDD0E25A462D7CB2315DCA7'))){
  if($pair[1] -cnotmatch '\A[A-F0-9]{64}\z'){throw 'PrecallEntryPin'};$cursor=$pair[0];while($cursor){if(Test-Path -LiteralPath $cursor){if((Get-Item -LiteralPath $cursor -Force).Attributes -band 1024){throw 'PrecallEntryReparse'}};$cursor=[IO.Path]::GetDirectoryName($cursor)}
  $entryStream=[IO.File]::Open($pair[0],3,1,1);try{if($entryStream.Length -lt 1 -or $entryStream.Length -gt 1048576){throw 'PrecallEntrySize'};$entryBytes=([IO.BinaryReader]::new($entryStream)).ReadBytes([int]$entryStream.Length)}finally{$entryStream.Dispose()};$entrySha=[Security.Cryptography.SHA256]::Create();try{if(([BitConverter]::ToString($entrySha.ComputeHash($entryBytes))).Replace('-','') -cne $pair[1]){throw 'PrecallEntryPin'}}finally{$entrySha.Dispose()}
  if($pair[0] -ceq $probePath){$probeBytes=$entryBytes}
 }
 if($PSVersionTable.PSVersion.Major -lt 7 -or $env:COMPUTERNAME -ieq 'NOTE-SERVER'){throw 'PrecallMainOnly'}
 $tokens=$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseInput([Text.UTF8Encoding]::new($false,$true).GetString($probeBytes),[ref]$tokens,[ref]$errors);if($errors.Count){throw 'PrecallProbeSyntax'}
 $physicalProbeLock=[IO.File]::Open($probePath,3,1,1);try{
  $physicalProbeSha=[Security.Cryptography.SHA256]::Create();try{if(([BitConverter]::ToString($physicalProbeSha.ComputeHash($physicalProbeLock))).Replace('-','') -cne '908D05644DF8A752100F002C5C0370C2AA45B511DEDD0E25A462D7CB2315DCA7'){throw 'PrecallPhysicalPin'}}finally{$physicalProbeSha.Dispose()}
  . $probePath -LibraryOnly
  Import-PrecallLibraries;$prepared=Read-PrecallActualPrepared
 }finally{$physicalProbeLock.Dispose()}

 $remote=Read-PrecallPin (Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicRemoteR7.ps1') '49805F5E453BA2E744AEE27FCD30D5A6C4FFEAE25CA4C5298CC642247AE78C46'
 $r9=Read-PrecallPin (Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicIncomingR9.ps1') 'E0E11EB632BAF005AC6FEA32060A8AAC5F1F28D9F2423CC5BDFFD9C95D6BD2DF'
 foreach($source in @($remote,$r9)){
  $tokens=$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($source),[ref]$tokens,[ref]$errors);Assert-Precall ($errors.Count -eq 0)
  if([object]::ReferenceEquals($source,$r9)){
   $nodes=@($ast.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -ceq 'Invoke-OwnedPublicController'});Assert-Precall ($nodes.Count -eq 1);$text=$nodes[0].Extent.Text
   Assert-Precall ([regex]::Matches($text,[regex]::Escape('$watch.Elapsed.TotalSeconds -lt 120')).Count -eq 1)
   $old='Assert-Stage ($done -and $exit -eq 0);[Text.Encoding]::UTF8.GetString($output.ToArray())';Assert-Precall ([regex]::Matches($text,[regex]::Escape($old)).Count -eq 1)
   $text=$text.Replace($old,'Assert-Stage ($done -and $exit -eq 0 -and $errLength -eq 0);[Text.UTF8Encoding]::new($false,$true).GetString($output.ToArray())');. ([scriptblock]::Create($text))
  }else{foreach($node in @($ast.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst]})){. ([scriptblock]::Create($node.Extent.Text))}}
 }
 $root='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001';$bodyRoot=Join-Path $root 'initialize-precall-diagnostic-candidate\prepared-v3'
 $pins=@('5EEE0DBF29BD2687DC3C133EBE8A2B51E32C5768AF00342EB42F5B490A8745C3','59F72F0BB23E17AB77F2D70F7AA4E4B85F4A3039AF3A665808BEC465C8C1A640');$commands=@()
 foreach($part in @(1,2)){$bytes=Read-PrecallPin (Join-Path $bodyRoot ('body-'+$part+'.ps1')) $pins[$part-1];$body=[Text.UTF8Encoding]::new($false,$true).GetString($bytes);Assert-Precall ($body -ceq (New-PrecallBody $prepared $part));$encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body));Assert-Precall (('powershell -NoProfile -NonInteractive -EncodedCommand '+$encoded).Length -le 7800);$commands+=,$encoded}
 $destination=Join-Path $root 'initialize-precall-diagnostic-actual-r4';Assert-Precall (-not(Test-Path -LiteralPath $destination));[void](Assert-StagePath $destination)
 [void][IO.Directory]::CreateDirectory($destination);$owner=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;Protect-StageNewPath $destination $owner
 Write-StageNewFile (Join-Path $destination 'run-once.json') ([Text.Encoding]::UTF8.GetBytes('{"readonly":true,"initializeInvoked":false,"automaticRetry":false,"maximumControllers":2}')) $owner
 $controllerResults=[Collections.Generic.List[object]]::new();$observations=[Collections.Generic.List[object]]::new();$intervals=[Collections.Generic.List[object]]::new();$status='readonly-precall-unknown'
 try{
  foreach($part in @(1,2)){
   [void](Read-PrecallActualPrepared)
   $networkArgs=@('-i',(Join-Path $env:USERPROFILE '.ssh/id_ed25519_startertown_note'),'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=10','-o','ServerAliveInterval=5','-o','ServerAliveCountMax=2','h2005@192.168.0.12','powershell','-NoProfile','-NonInteractive','-EncodedCommand',$commands[$part-1])
   $mainPhaseStarted=[DateTime]::UtcNow.ToString('o');$raw=Invoke-OwnedPublicController ('InitializePrecall'+$part) (Join-Path $env:WINDIR 'System32\OpenSSH\ssh.exe') $networkArgs;$observation=Read-PrecallResult ([Text.Encoding]::UTF8.GetBytes($raw));$raw=$null;Assert-Precall ($observation.part -eq $part);$observations.Add($observation);$intervals.Add([pscustomobject]@{part=$part;mainStartedUtc=$mainPhaseStarted;mainCompletedUtc=[DateTime]::UtcNow.ToString('o')})
   if(-not $observation.passed){break}
  };$status='readonly-precall-observed'
 }catch{$raw=$null}finally{
  $result=[ordered]@{status=$status;observations=@($observations);mainPhaseIntervals=@($intervals);metadataExactNoteUtcKnown=$false;currentSnapshotOnly=$true;controllers=@($controllerResults);preparedEvidenceSha256='4032548CEBA11A9637268817F49858A066812E9BAEA54E6771E34A7A46C4D5EF';failedInitResultSha256='FCD412DA55BA5A2EF34E7EE6D51FAC9D978A1CB58B0219D058D63444AE9E745E';sourcePreservationSameCut=$false;historicalCauseConfirmed=$false;crossAtomic=$false;maximumControllers=2;controllerSecondsEach=120;ownedCleanupSecondsEach=10;maximumControllerBudgetSeconds=260;localPreflightWholeDeadlineGuaranteed=$false;automaticRetry=$false;initializeInvoked=$false;writesOnNote=0;stage6Accepted=$false;stage7Accepted=$false}
  Write-StageNewFile (Join-Path $destination 'precall-result.json') ([Text.Encoding]::UTF8.GetBytes(($result|ConvertTo-Json -Depth 7))) $owner
 };if($status -cne 'readonly-precall-observed'){throw 'PrecallUnknownNoRetry'}
 'Readonly pre-call observation saved; Init not invoked.'
}catch{throw 'InitializePrecallRejectedPrivateDetailsDiscarded'}
