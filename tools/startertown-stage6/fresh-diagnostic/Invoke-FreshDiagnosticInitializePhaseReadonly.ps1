[CmdletBinding()]
param([switch]$Run,[string]$ReviewedSelfSha256)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if(-not $Run){return}
$phaseExecutorPath=$PSCommandPath;$phaseReviewedSelfHash=$ReviewedSelfSha256
$readonlyLibraryPath=Join-Path $PSScriptRoot 'Observe-FreshDiagnosticInitializeFailureStateR2.ps1'
$phaseLibraryCursor=Get-Item -LiteralPath $readonlyLibraryPath -Force
while($phaseLibraryCursor){if($phaseLibraryCursor.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'PhaseReadonlyLibraryReparse'};if($phaseLibraryCursor -is [IO.FileInfo]){$phaseLibraryCursor=$phaseLibraryCursor.Directory}else{$phaseLibraryCursor=$phaseLibraryCursor.Parent}}
$phaseLibraryGuard=[IO.File]::Open($readonlyLibraryPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
try{if((Get-FileHash -LiteralPath $readonlyLibraryPath).Hash -cne '6896B0414355927C877EFFB3F848ADC7A6AA33E8352F194870DADF7CF7FF8538'){throw 'PhaseReadonlyLibraryPin'};. $readonlyLibraryPath}finally{$phaseLibraryGuard.Dispose()}
[void](Read-Pinned $phaseExecutorPath $phaseReviewedSelfHash)
$probePath=Join-Path $PSScriptRoot 'Prepare-FreshDiagnosticInitializePhaseProbe.ps1'
[void](Read-Pinned $probePath '4D28934587C10E5E0DD92A7212FB4F5DCB84577CE689C3A6B203A551529D4695')
. $probePath -LibraryOnly
Import-InitializePhaseLibrary
$remote=Read-Pinned (Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicRemoteR7.ps1') '49805F5E453BA2E744AEE27FCD30D5A6C4FFEAE25CA4C5298CC642247AE78C46'
$controller=Read-Pinned (Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicIncomingR9.ps1') 'E0E11EB632BAF005AC6FEA32060A8AAC5F1F28D9F2423CC5BDFFD9C95D6BD2DF'
foreach($source in @($remote,$controller)){
 $tokens=$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($source),[ref]$tokens,[ref]$errors)
 if($errors.Count){throw 'PhaseReadonlyPinnedSyntax'}
 if([object]::ReferenceEquals($source,$controller)){
  $nodes=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Invoke-OwnedPublicController'},$false))
  if($nodes.Count -ne 1){throw 'PhaseReadonlyControllerCount'}
  $text=$nodes[0].Extent.Text
  if([regex]::Matches($text,[regex]::Escape('TotalSeconds -lt 120')).Count -ne 1){throw 'PhaseReadonlyControllerBudget'}
  . ([scriptblock]::Create($text.Replace('TotalSeconds -lt 120','TotalSeconds -lt 30')))
 }else{foreach($node in @($ast.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst]},$false))){. ([scriptblock]::Create($node.Extent.Text))}}
}
$outRoot='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001'
$bodyRoot=Join-Path $outRoot 'initialize-phase-diagnostic-candidate\prepared'
$pins=@('77A893D0B4E51F63E33DF9CA84AB72C0E3AF9FCA5F83D95F1838F3715B6DEC16','4BC577A85307C82487B36CE1188CB075859586B554C29A0B162BF469D9364DEF')
$bodies=@();foreach($part in @(1,2)){$bytes=Read-Pinned (Join-Path $bodyRoot ('phase-body-'+$part+'.ps1')) $pins[$part-1];$encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes([Text.Encoding]::UTF8.GetString($bytes)));Assert-FreshInit (54+$encoded.Length -le 7800) 'PhaseReadonlyCommandBudget';$bodies+=,$encoded}
$dest=Join-Path $outRoot 'initialize-phase-actual-v1';Assert-FreshInitNoReparse $dest;Assert-FreshInit (-not(Test-Path -LiteralPath $dest)) 'PhaseReadonlyRunOnce'
[void][IO.Directory]::CreateDirectory($dest);$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;Protect-StageNewPath $dest $sid
$controllerResults=New-Object Collections.Generic.List[object]
$observations=New-Object Collections.Generic.List[object]
$resultStatus='readonly-phase-unknown'
try{
 foreach($part in @(1,2)){
  $networkArgs=@('-i',(Join-Path $env:USERPROFILE '.ssh/id_ed25519_startertown_note'),'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=10','-o','ServerAliveInterval=5','-o','ServerAliveCountMax=2','h2005@192.168.0.12','powershell','-NoProfile','-NonInteractive','-EncodedCommand',$bodies[$part-1])
  $raw=Invoke-OwnedPublicController ('InitializeReadonlyPhase'+$part) (Join-Path $env:WINDIR 'System32\OpenSSH\ssh.exe') $networkArgs
  $observation=Read-InitializePhaseResult ([Text.Encoding]::UTF8.GetBytes($raw));Assert-FreshInit ($observation.part -eq $part) 'PhaseReadonlyPartBinding';$observations.Add($observation)
  # B repeats A's bootstrap and alias predicates. A failure is sufficient to locate the current boundary.
  if(-not $observation.subsetPassed){break}
 }
 $resultStatus='readonly-phase-observed'
}catch{$resultStatus='readonly-phase-unknown'}finally{
 $doc=[pscustomobject]@{status=$resultStatus;observations=$observations.ToArray();controllers=$controllerResults.ToArray();sourcePreservationEvidence='initialize-failure-readonly-v2/state-observation.json';sourcePreservationSha256='303514F1933D44EC2010F32945E61811515B862BFAE02CFBB024BA99E4DAB272';sourcePreservationSameCut=$false;historicalCauseConfirmed=$false;crossAtomic=$false;controllerSecondsEach=30;ownedCleanupSecondsEach=10;maximumControllers=2;maximumControllerBudgetSeconds=80;initializeRetried=$false;writesOnNote=0;stage6Accepted=$false;stage7Accepted=$false}
 Write-StageNewFile (Join-Path $dest 'phase-result.json') ([Text.Encoding]::UTF8.GetBytes(($doc|ConvertTo-Json -Depth 7))) $sid
}
if($resultStatus -cne 'readonly-phase-observed'){throw 'PhaseReadonlyUnknownNoRetry'}
'Readonly phase observed; initialization was not invoked.'
