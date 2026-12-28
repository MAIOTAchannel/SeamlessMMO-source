[CmdletBinding()]
param([ValidateSet('Collect','Run','Worker','Correlate')][string]$Action='Collect',
 [string]$SpecPath,[string]$SpecSha256,[string]$OutputPath,
 [ValidateSet('Initial','Sample','Final')][string]$Phase='Sample',
 [string]$ResourcePath,[string]$ResourceSha256,[string]$ReportPath,[string]$ReportSha256,[switch]$LibraryOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$script:ResourceComponents=@('Auth','ZoneManager','Progress','Gateway','StarterTown','StarterTownWest','StarterTownEast','StarterTownSouth')
function Import-ResourceLibraries {
 $p=Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticEndurance.ps1'
 if((Get-FileHash -LiteralPath $p).Hash -cne '527388922644A34BBE5F50FB9502895622A3DA184EED0949B464F8A504195832'){throw 'ResourceLibraryPin'}
 $t=$null;$e=$null;$a=[Management.Automation.Language.Parser]::ParseFile($p,[ref]$t,[ref]$e);if($e.Count){throw 'ResourceLibraryParse'}
 . $p -LibraryOnly
 foreach($n in @($a.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst]})){Set-Item ('Function:script:'+$n.Name) (Get-Item ('Function:'+$n.Name)).ScriptBlock}
 Import-EnduranceLibraries
}
function Assert-ResourceSpec($S,[bool]$Starting) {
 $fields=@('schemaVersion','kind','ObserverSha256','ReviewedRuntimeSpecPath','ReviewedRuntimeSpecSha256','TargetParentPath','TargetParentSha256','SourceConfigPath','SourceConfigSha256','SourceNativeProofPath','SourceNativeProofSha256','SourceRuntimeDirectory','ServerManifestPath','ServerManifestSha256','BackendManifestPath','BackendManifestSha256','TaskBootId','OperationId','CreatedUtc','StartNotAfterUtc','DurationSeconds','IntervalSeconds')
 Assert-Endurance ((@($S.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (($fields|Sort-Object)-join '|')) 'ResourceSpecFields'
 Assert-Endurance ((Test-EnduranceInteger $S.schemaVersion) -and $S.schemaVersion -eq 1 -and $S.kind -ceq 'FreshDiagnosticResourceSpec') 'ResourceSpecKind'
 foreach($n in @('ObserverSha256','ReviewedRuntimeSpecSha256','TargetParentSha256','SourceConfigSha256','SourceNativeProofSha256','ServerManifestSha256','BackendManifestSha256')){Assert-Endurance ($S.$n -is [string] -and $S.$n -cmatch '\A[A-F0-9]{64}\z') 'ResourceSpecPin'}
 foreach($n in @('ReviewedRuntimeSpecPath','TargetParentPath','SourceConfigPath','SourceNativeProofPath','SourceRuntimeDirectory','ServerManifestPath','BackendManifestPath')){Assert-Endurance ($S.$n -is [string]) 'ResourceSpecPath';Assert-EndurancePath $S.$n}
 Assert-Endurance ($S.TaskBootId -is [string] -and $S.TaskBootId -cmatch '\A[a-f0-9]{32}\z' -and $S.OperationId -is [string] -and $S.OperationId -cmatch '\A[a-f0-9]{32}\z') 'ResourceSpecId'
 Assert-Endurance ((Test-EnduranceInteger $S.DurationSeconds) -and $S.DurationSeconds -ge 10 -and $S.DurationSeconds -le 2100 -and $S.DurationSeconds%10 -eq 0 -and (Test-EnduranceInteger $S.IntervalSeconds) -and $S.IntervalSeconds -eq 10) 'ResourceSpecBudget'
 $created=Get-EnduranceUtc $S.CreatedUtc;$deadline=Get-EnduranceUtc $S.StartNotAfterUtc
 Assert-Endurance (($deadline-$created).TotalSeconds -eq 1800 -and $created -le [DateTimeOffset]::UtcNow) 'ResourceSpecLifetime'
 if($Starting){Assert-Endurance ([DateTimeOffset]::UtcNow -lt $deadline) 'ResourceSpecExpired'}
 Assert-Endurance ($S.SourceConfigSha256 -ceq '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA' -and $S.ServerManifestSha256 -ceq 'E2351A22B0C9F1A61989B723BFF0E035A96B04FEF65B1A81C2715EE6D7FDFBB0' -and $S.BackendManifestSha256 -ceq '1237F6CA4FE0B46F8A764425D3CAE8776C9A8CD97333B8C27DF9884DF3150924') 'ResourceFixedRelease'
}
function Read-ResourceSpec([string]$Path,[string]$Sha,[bool]$Starting) {
 $s=Read-EndurancePinnedJson $Path $Sha;Assert-ResourceSpec $s $Starting
 Assert-Endurance ((Get-EnduranceHash (Get-EnduranceBytes $PSCommandPath)) -ceq $s.ObserverSha256) 'ResourceSelfPin'
 $s
}
function Assert-ResourceDistinct($Rows) {
 Assert-Endurance (@($Rows).Count -eq 32 -and @($Rows.pid|Sort-Object -Unique).Count -eq 32) 'ResourceDuplicateProcess'
 foreach($group in @('TargetChild','TargetHost','SourceChild','SourceHost')){Assert-Endurance (@($Rows|Where-Object group -ceq $group).Count -eq 8) 'ResourceGroupCount'}
}
function Assert-ResourcePublicArgumentPath([string]$Path,[string]$Extension) {
 Assert-EndurancePath $Path
 Assert-Endurance ($Path -notmatch '["\r\n]' -and [IO.Path]::GetExtension($Path) -ieq $Extension -and [IO.Path]::GetFileName($Path) -cmatch '\A[A-Za-z0-9][A-Za-z0-9_.-]{0,120}\z') 'ResourcePublicArgumentPath'
}
function Get-ResourceNativeTuple([string]$Group,[string]$Component,[int]$ProcessNumber,[string]$Start,[string]$Exe,[string]$OwnerSid,[int]$ExpectedParent=0) {
 Assert-Endurance ($ProcessNumber -gt 0) 'ResourcePid';$expected=Get-EnduranceUtc $Start
 $p=Get-Process -Id $ProcessNumber -ErrorAction Stop
 try {
  $p.Refresh();$c=Get-CimInstance Win32_Process -Filter ('ProcessId='+$ProcessNumber) -OperationTimeoutSec 2 -ErrorAction Stop
  $o=Invoke-CimMethod -InputObject $c -MethodName GetOwnerSid -OperationTimeoutSec 2 -ErrorAction Stop
  Assert-Endurance ($o.ReturnValue -eq 0 -and $o.Sid -ceq $OwnerSid -and $p.Id -eq $ProcessNumber -and $p.StartTime.ToUniversalTime().Ticks -eq $expected.UtcTicks -and $p.Path -ieq $Exe -and $c.ExecutablePath -ieq $Exe -and $c.CreationDate.ToUniversalTime().Ticks -eq ($expected.UtcTicks-($expected.UtcTicks%10)) -and -not $p.HasExited) 'ResourceNativeMismatch'
  if($ExpectedParent -gt 0){Assert-Endurance ($c.ParentProcessId -eq $ExpectedParent) 'ResourceNativeParentMismatch'}
  Assert-Endurance ($p.PrivateMemorySize64 -gt 0 -and $p.WorkingSet64 -gt 0 -and $p.TotalProcessorTime.TotalSeconds -ge 0) 'ResourceNativeMetric'
  [ordered]@{group=$Group;component=$Component;pid=$ProcessNumber;startUtc=$expected.ToString('o');exePath=$Exe;exeMatched=$true;ownerMatched=$true;cpuSeconds=$p.TotalProcessorTime.TotalSeconds;privateBytes=$p.PrivateMemorySize64;workingSetBytes=$p.WorkingSet64}
 }finally{$p.Dispose()}
}
function Assert-ResourceSourceProof($Proof,$S) {
 $fields=@('capturedUtc','kind','sourceConfigUnchanged','bundleId','processes','allEightNativeOwned','sourceSecretRead','taskFullSpecVerified','stage6Accepted')
 Assert-Endurance ((@($Proof.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (($fields|Sort-Object)-join '|') -and $Proof.kind -ceq 'Source15ReadonlyNativePreservation' -and $Proof.bundleId -ceq '654AAD6EEF583845746C536CA6C9704BA9DE84CE1FD15E8A50B4D9968D5F802C') 'ResourceSourceProofShape'
 Assert-EnduranceTrue $Proof.sourceConfigUnchanged;Assert-EnduranceTrue $Proof.allEightNativeOwned;Assert-EnduranceFalse $Proof.sourceSecretRead;Assert-EnduranceFalse $Proof.taskFullSpecVerified;Assert-EnduranceFalse $Proof.stage6Accepted
 $captured=Get-EnduranceUtc $Proof.capturedUtc;$created=Get-EnduranceUtc $S.CreatedUtc
 Assert-Endurance ($captured -le $created -and ($created-$captured).TotalSeconds -le 86400) 'ResourceSourceSnapshotIntentAge'
 Assert-Endurance ($Proof.processes -is [array] -and $Proof.processes.Count -eq 8 -and ((@($Proof.processes.component|Sort-Object)-join '|') -ceq (($script:ResourceComponents|Sort-Object)-join '|'))) 'ResourceSourceEight'
 $tupleFields=@('component','pid','startUtc','hostPid','hostStartUtc','ownedChildHostParent','bootId','taskFullSpecVerified')
 foreach($r in $Proof.processes){Assert-Endurance ((@($r.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (($tupleFields|Sort-Object)-join '|')) 'ResourceSourceTupleShape';Assert-Endurance ((Test-EnduranceInteger $r.pid) -and $r.pid -gt 0 -and (Test-EnduranceInteger $r.hostPid) -and $r.hostPid -gt 0 -and $r.bootId -is [string] -and $r.bootId -cmatch '\A[a-f0-9]{32}\z') 'ResourceSourceTuple';[void](Get-EnduranceUtc $r.startUtc);[void](Get-EnduranceUtc $r.hostStartUtc);Assert-EnduranceTrue $r.ownedChildHostParent;Assert-EnduranceFalse $r.taskFullSpecVerified}
 Assert-Endurance (@(@($Proof.processes.pid)+@($Proof.processes.hostPid)|Sort-Object -Unique).Count -eq 16) 'ResourceSourceTupleAlias'
}
function Assert-ResourceSourceRecord($Record,$Snapshot,$Source,[string]$ExpectedExe,[string]$HostExe) {
 Assert-Endurance ($Record.component -ceq $Snapshot.component -and $Record.pid -eq $Snapshot.pid -and $Record.startUtc -ceq $Snapshot.startUtc -and $Record.hostPid -eq $Snapshot.hostPid -and $Record.hostStartUtc -ceq $Snapshot.hostStartUtc -and $Record.bootId -ceq $Snapshot.bootId -and $Record.bundleId -ceq $Source.bundleId -and $Record.ownerSid -ceq $Source.ownerSid -and $Record.exe -ieq $ExpectedExe -and $Record.hostExe -ieq $HostExe -and $Record.status -ceq 'running' -and $null -eq $Record.exitCode -and $Record.stopRequested -is [bool] -and -not $Record.stopRequested -and (Test-EnduranceInteger $Record.pid) -and (Test-EnduranceInteger $Record.hostPid) -and (Test-EnduranceInteger $Record.attempt)) 'ResourceSourceCurrentRecord'
}
function Assert-ResourceRecordIdentity($Before,$After) {
 Assert-Endurance ($After.stopRequested -is [bool] -and -not $After.stopRequested -and $null -eq $After.exitCode -and $After.status -ceq 'running' -and (Test-EnduranceInteger $After.pid) -and (Test-EnduranceInteger $After.hostPid) -and (Test-EnduranceInteger $After.attempt)) 'ResourceSourceRecordAfterType'
 foreach($field in @('component','pid','startUtc','hostPid','hostStartUtc','bootId','bundleId','ownerSid','exe','hostExe','status','exitCode','stopRequested','attempt')){Assert-Endurance ($Before.$field -ceq $After.$field) 'ResourceSourceRecordChanged'}
}
function Get-ResourceHost {
 # Host CPU and RAM are independent system measurements, not subtraction of actor sums.
 $cpu=$null;$ram=$null;$private=$null;$working=$null;$missing=0
 try{$c=Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'" -OperationTimeoutSec 2;Assert-Endurance ($null -ne $c.PercentProcessorTime -and $c.PercentProcessorTime -ge 0 -and $c.PercentProcessorTime -le 100) 'ResourceHostCpu';$cpu=[double]$c.PercentProcessorTime}catch{}
 try{$r=Get-CimInstance Win32_OperatingSystem -OperationTimeoutSec 2;Assert-Endurance ($r.TotalVisibleMemorySize -gt 0 -and $r.FreePhysicalMemory -ge 0 -and $r.FreePhysicalMemory -le $r.TotalVisibleMemorySize) 'ResourceHostRam';$ram=[ordered]@{totalBytes=[long]$r.TotalVisibleMemorySize*1024;freeBytes=[long]$r.FreePhysicalMemory*1024}}catch{}
 $ps=@(Get-Process -ErrorAction Stop);Assert-Endurance ($ps.Count -le 4096) 'ResourceHostProcessBounds';$sumP=0L;$sumW=0L
 foreach($p in $ps){try{$p.Refresh();Assert-Endurance (-not $p.HasExited -and $p.PrivateMemorySize64 -ge 0 -and $p.WorkingSet64 -ge 0) 'ResourceHostProcessMissing';$sumP+=$p.PrivateMemorySize64;$sumW+=$p.WorkingSet64}catch{$missing++}finally{$p.Dispose()}}
 if($missing -eq 0){$private=$sumP;$working=$sumW}
 [ordered]@{cpuHostNormalizedPercent=$cpu;ram=$ram;privateBytesAllProcesses=$private;workingSetBytesAllProcesses=$working;unreadableProcesses=$missing;atomic=$false;workingSetHasSharedPageDuplicates=$true;otherIncludesPgRedisOs=$true;otherResidualIsExact=$false;diskAvailable=$false;diskFreeBytes=$null;acAvailable=$false;acOnLine=$null}
}
function Invoke-ResourceWorker($S,[string]$SelectedPhase) {
 Assert-Endurance ($env:COMPUTERNAME -ieq 'NOTE-SERVER') 'ResourceNoteHost'
 $spec=Read-FreshLaunchSpec $S.ReviewedRuntimeSpecPath $S.ReviewedRuntimeSpecSha256
 Assert-Endurance ($spec.CandidateInventorySha256 -ceq '8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20' -and $spec.CollectorSha256 -ceq '7BC51EE75DDE4BDDBD7881BFA3F7E4464A9093F36D59469B7088BF04EFFC4FC2') 'ResourceRuntimePins'
 Assert-Endurance ((Get-EnduranceHash (Get-EnduranceBytes $spec.CollectorPath)) -ceq $spec.CollectorSha256) 'ResourceCollectorPin'
 . $spec.CollectorPath -FrozenCollectorPath $spec.FrozenCollectorPath -LibraryOnly
 . Import-ReviewedFreshRuntime $spec.RuntimeDirectory $spec.CandidateInventoryPath $spec.CandidateInventorySha256
 $ConfigPath=$spec.ConfigPath;$RuntimeDirectory=$spec.RuntimeDirectory
 Assert-Endurance ((Get-EnduranceHash (Get-EnduranceBytes $ConfigPath)) -ceq $spec.ConfigSha256) 'ResourceConfigPin'
 if($SelectedPhase -ceq 'Sample'){$config=Read-RuntimeJson $ConfigPath}else{$config=Read-RuntimeConfig $ConfigPath;Assert-RuntimeBundle $config}
 $context=Read-RuntimeDiagnosticAdmission $config $ConfigPath $spec.AdmissionPath $spec.AdmissionSha256 Capture BindingOnly
 Assert-Endurance ($context.bootId -ceq $S.TaskBootId -and $context.targetConfigSha256 -ceq $spec.ConfigSha256 -and $config.bundleId -ceq '6DE685901B5371225FF58C4A9DD78B8B2AB65B378F52DE370BD9EF132A784882') 'ResourceContextBinding'
 [void](Assert-FreshPortMap $config @(41121,41122,41123,41124))
 [void](Read-EndurancePinnedJson $S.ServerManifestPath $S.ServerManifestSha256);[void](Read-EndurancePinnedJson $S.BackendManifestPath $S.BackendManifestSha256)
 $parent=Read-EndurancePinnedJson $S.TargetParentPath $S.TargetParentSha256
 Assert-Endurance ($parent.TaskBootId -ceq $context.bootId -and $parent.AdmissionSha256 -ceq $spec.AdmissionSha256 -and $parent.BundleId -ceq $config.bundleId -and $parent.RuntimeInventorySha256 -ceq $spec.CandidateInventorySha256 -and $parent.CaptureScriptSha256 -ceq $spec.CollectorSha256) 'ResourceParentBinding'
 $proofs=@($parent.BackendProcesses)+@($parent.ProcessProofs|ForEach-Object{$_.Process});Assert-Endurance ($proofs.Count -eq 8) 'ResourceParentCount'
 $source=Read-EndurancePinnedJson $S.SourceConfigPath $S.SourceConfigSha256
 $names=@();foreach($f in @($source.runtimeFiles)){Assert-Endurance ((Get-EnduranceHash (Get-EnduranceBytes $f.path)) -ceq $f.sha256.ToUpperInvariant()) 'ResourceSourceRuntimePin';Assert-Endurance ([IO.Path]::GetDirectoryName($f.path) -ieq $S.SourceRuntimeDirectory) 'ResourceSourceRuntimeDirectory';$names+=[IO.Path]::GetFileName($f.path)}
 Assert-Endurance ((($names|Sort-Object)-join '|') -ceq ((@('ComponentHost.ps1','Control-NotebookRuntime.ps1','MachineCertificateIdentity.cs','ProcessIO.cs','Runtime.ps1','Setup-NotebookRuntime.ps1','Test-RuntimePure.ps1')|Sort-Object)-join '|')) 'ResourceSourceCodeSet'
 $sp=Read-EndurancePinnedJson $S.SourceNativeProofPath $S.SourceNativeProofSha256
 Assert-ResourceSourceProof $sp $S
 $rows=@();$sourceRecords=@{}
 foreach($component in $script:ResourceComponents){
  if($SelectedPhase -ceq 'Sample'){$r=Read-RuntimeJson (Get-RuntimeRecordPath $config $component)}else{$r=Fresh-OwnedRecord $component}
  $b=@($proofs|Where-Object Component -ceq $component);Assert-Endurance ($b.Count -eq 1 -and $r.component -ceq $component -and $r.status -ceq 'running' -and $r.stopRequested -is [bool] -and -not $r.stopRequested -and $null -eq $r.exitCode -and $r.bundleId -ceq $config.bundleId -and $r.bootId -ceq $context.bootId -and $r.ownerSid -ceq $config.ownerSid -and $r.pid -eq $b[0].ProcessId -and $r.startUtc -ceq $b[0].ProcessStartUtc -and $r.exe -ieq $b[0].ExePath -and $r.hostPid -eq $b[0].HostProcessId -and $r.hostStartUtc -ceq $b[0].HostStartUtc -and $r.hostExe -ieq $b[0].HostExePath -and $r.attempt -eq $b[0].Attempt) 'ResourceTargetRecordChanged'
  $rows+=Get-ResourceNativeTuple TargetChild $component $r.pid $r.startUtc $r.exe $config.ownerSid $r.hostPid
  $rows+=Get-ResourceNativeTuple TargetHost $component $r.hostPid $r.hostStartUtc $r.hostExe $config.ownerSid
  $b=@($sp.processes|Where-Object component -ceq $component);Assert-Endurance ($b.Count -eq 1) 'ResourceSourceComponent';$b=$b[0]
  $expected=$source.dotnet;if($component -notin @('Auth','ZoneManager','Progress','Gateway')){$z=@($source.zones|Where-Object name -ceq $component);Assert-Endurance ($z.Count -eq 1) 'ResourceSourceZone';$expected=Join-Path $source.serverRoot ($z[0].folder+'/ZoneServer.exe')}
  $hostExe=Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/powershell.exe'
  # R7 pinned Get-RuntimeRecordPath is stateRoot/processes/component.json. No source runtime import or task/secret API.
  $recordPath=Join-Path $source.stateRoot ('processes/'+$component+'.json');$record=ConvertFrom-EnduranceJson (Get-EnduranceBytes $recordPath)
  Assert-ResourceSourceRecord $record $b $source $expected $hostExe;$sourceRecords[$component]=$record
  $rows+=Get-ResourceNativeTuple SourceChild $component $b.pid $b.startUtc $expected $source.ownerSid $b.hostPid
  $rows+=Get-ResourceNativeTuple SourceHost $component $b.hostPid $b.hostStartUtc $hostExe $source.ownerSid
 }
 Assert-ResourceDistinct $rows
 $hostResult=Get-ResourceHost
 Assert-Endurance ((Get-EnduranceHash (Get-EnduranceBytes $S.SourceConfigPath)) -ceq $S.SourceConfigSha256) 'ResourceSourceConfigChanged'
 foreach($component in $script:ResourceComponents){$again=ConvertFrom-EnduranceJson (Get-EnduranceBytes (Join-Path $source.stateRoot ('processes/'+$component+'.json')));Assert-ResourceRecordIdentity $sourceRecords[$component] $again}
 Assert-Endurance ((Get-EnduranceHash (Get-EnduranceBytes $ConfigPath)) -ceq $spec.ConfigSha256) 'ResourceConfigChanged'
 [void](Read-RuntimeDiagnosticAdmission $config $ConfigPath $spec.AdmissionPath $spec.AdmissionSha256 Capture BindingOnly)
 [ordered]@{status='Observed';capturedUtc=[DateTimeOffset]::UtcNow.ToString('o');rows=$rows;host=$hostResult;targetTaskFullVerified=($SelectedPhase -cne 'Sample');sourceTaskFullVerified=$false;sourceTaskFullStatus='Unknown';sourceProofKind=$sp.kind;sourceSnapshotIntentAgeSeconds=((Get-EnduranceUtc $S.CreatedUtc)-(Get-EnduranceUtc $sp.capturedUtc)).TotalSeconds;bindingVerified=$true;targetZones=@($parent.Zones)}
}
function Get-ResourceCpuDelta($Current,$Previous,[double]$Seconds,[bool]$Consecutive) {
 if(-not $Consecutive -or $null -eq $Previous -or $null -eq $Current -or $Seconds -le 0 -or [double]::IsNaN($Seconds) -or [double]::IsInfinity($Seconds) -or $Current.pid -ne $Previous.pid -or $Current.startUtc -cne $Previous.startUtc){return $null}
 foreach($v in @($Current.cpuSeconds,$Previous.cpuSeconds)){if($null -eq $v -or ($v -isnot [double] -and $v -isnot [decimal] -and $v -isnot [int] -and $v -isnot [long]) -or $v -lt 0 -or [double]::IsNaN([double]$v) -or [double]::IsInfinity([double]$v)){return $null}}
 if($Current.cpuSeconds -lt $Previous.cpuSeconds){return $null}
 100.0*($Current.cpuSeconds-$Previous.cpuSeconds)/$Seconds
}
function Get-ResourceSampleBudget([double]$Elapsed,[int]$Duration) {
 if($Elapsed -lt 0 -or [double]::IsNaN($Elapsed) -or [double]::IsInfinity($Elapsed) -or $Elapsed -ge $Duration){return 0.0}
 [Math]::Min(5.0,$Duration-$Elapsed)
}
function Get-ResourceGroupSummary($Rows) {
 Assert-ResourceDistinct $Rows;$groups=@()
 foreach($group in @('TargetChild','TargetHost','SourceChild','SourceHost')){
  $selected=@($Rows|Where-Object group -ceq $group);$private=0L;$working=0L;$cpu=0.0;$cpuKnown=$true
  foreach($r in $selected){Assert-Endurance ($null -ne $r.privateBytes -and $null -ne $r.workingSetBytes -and $r.privateBytes -ge 0 -and $r.workingSetBytes -ge 0) 'ResourceGroupMemory';$private+=$r.privateBytes;$working+=$r.workingSetBytes;$v=Get-EnduranceProperty $r cpuOneCorePercent;if($null -eq $v){$cpuKnown=$false}else{$cpu+=$v}}
  $groups+=[ordered]@{group=$group;count=8;privateBytes=$private;workingSetBytes=$working;cpuOneCorePercent=$(if($cpuKnown){$cpu}else{$null});workingSetHasSharedPageDuplicates=$true;atomic=$false;taskFullVerified=$(if($group -like 'Source*'){$false}else{$null})}
 };$groups
}
function Invoke-ResourceOwnedController([string[]]$Arguments,[double]$Budget,[Diagnostics.Stopwatch]$Whole,[string]$ControllerExe) {
 $p=$null;$started=$false;$result=$null;$cleanup='NotNeeded';$forced=$false
 try{
  Assert-Endurance ($Budget -gt 0 -and $Whole.Elapsed.TotalSeconds -lt 2160) 'ResourceWholeDeadline'
  $info=New-Object Diagnostics.ProcessStartInfo;$info.FileName=$(if($ControllerExe){$ControllerExe}else{"$env:WINDIR/System32/WindowsPowerShell/v1.0/powershell.exe"});$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
  # The real NOTE entry uses public paths/hashes only; credentials are neither requested nor forwarded.
  foreach($name in @($info.EnvironmentVariables.Keys)){if($name -match '^(STAGE6_|AUTH_|GATEWAY_|ZONE_|SEAMLESS_)'){$info.EnvironmentVariables.Remove($name)}}
  $info.Arguments=(@($Arguments|ForEach-Object{'"'+$_.Replace('"','\"')+'"'})-join ' ')
  $p=New-Object Diagnostics.Process;$p.StartInfo=$info;[void]$p.Start();$watch=[Diagnostics.Stopwatch]::StartNew();$started=$true;$start=$p.StartTime.ToUniversalTime()
  $o=[FreshDiagnosticInitialize.BoundedIO]::ReadAsync($p.StandardOutput,65536);$e=[FreshDiagnosticInitialize.BoundedIO]::ReadAsync($p.StandardError,65536)
  Wait-EnduranceOwnedCompletion $p $o $e $watch ([Math]::Min($Budget,2160-$Whole.Elapsed.TotalSeconds))
  $raw=$o.GetAwaiter().GetResult();[void]$e.GetAwaiter().GetResult();$result=ConvertFrom-EnduranceJson ([Text.Encoding]::UTF8.GetBytes($raw))
 }catch{$result=$null}finally{if($started){try{$forced=Stop-FreshOwnedChild $p $start $p.StartInfo.FileName;$cleanup='OwnedControllerOnly'}catch{$cleanup='Unknown'}};if($null -ne $p){$p.Dispose()}}
 [ordered]@{result=$result;forcedOwnedController=[bool]$forced;cleanup=$cleanup;descendantsCleanup='Unknown';gameCleanupConfirmed=$false}
}
function Write-ResourcePublicLine($Stream,$Value,[ref]$Count) {
 Assert-Endurance ($Count.Value -lt 214) 'ResourceLineCount';$b=[Text.Encoding]::UTF8.GetBytes(($Value|ConvertTo-Json -Depth 14 -Compress)+"`n")
 Assert-Endurance ($b.Length -le 65536 -and $Stream.Length+$b.Length -le 16777216) 'ResourcePublicByteBounds'
 $Stream.Write($b,0,$b.Length);$Stream.Flush();$Count.Value++
}
function Get-ResourceCorrelation($Report,$Lines,[string]$ReportHash,[string]$ResourceHash) {
 $h=@($Lines|Where-Object family -ceq 'header');$end=@($Lines|Where-Object family -ceq 'end');$samples=@($Lines|Where-Object family -ceq 'sample')
 Assert-Endurance ($h.Count -eq 1 -and $end.Count -eq 1 -and $samples.Count -le 210) 'ResourceCorrelationShape'
 $anchor=Get-EnduranceUtc $h[0].capturedUtc;$start=Get-EnduranceUtc $Report.StartedUtc;$finish=Get-EnduranceUtc $Report.FinishedUtc
 $startOffset=($start-$anchor).TotalSeconds;$finishOffset=($finish-$anchor).TotalSeconds;$known=$finish -gt $start -and $startOffset -ge 0 -and $finishOffset -le $end[0].elapsedSeconds -and $end[0].valid -is [bool] -and $end[0].valid -and $Report.Status -ceq 'observation_complete' -and $Report.Stage6Complete -is [bool] -and -not $Report.Stage6Complete
 try{Assert-EnduranceSameZones @($Report.Manifest) @($h[0].initial.targetZones) $true;Assert-Endurance ($Report.RequestedObservationSeconds -eq 1800 -and $Report.InputHz -eq 10 -and $Report.SaveEverySeconds -eq 0 -and $Report.RequestedConnections -eq 8 -and $Report.MinimumReadyOwners -eq 8 -and $Report.PureObservationSeconds -ge 1800 -and $null -eq $Report.Failure -and $Report.PerformancePassClaimed -is [bool] -and -not $Report.PerformancePassClaimed) 'ResourceLoadMismatch'}catch{$known=$false}
 $previous=-1.0;$index=0;foreach($sample in $samples){if($sample.elapsedSeconds -le $previous -or $sample.elapsedSeconds -lt 0 -or $sample.status -cne 'Observed' -or $sample.index -ne $index -or ($previous -ge 0 -and $sample.elapsedSeconds-$previous -gt 15)){$known=$false};$previous=$sample.elapsedSeconds;$index++;$projected=$anchor.AddSeconds($sample.elapsedSeconds);if([Math]::Abs(((Get-EnduranceUtc $sample.capturedUtc)-$projected).TotalSeconds) -gt 2){$known=$false}}
 if($samples.Count -eq 0 -or $samples[0].elapsedSeconds -gt $startOffset+15 -or $samples[-1].elapsedSeconds -lt $finishOffset-15){$known=$false}
 [ordered]@{status=$(if($known){'ProjectedOverlapObserved'}else{'Unknown'});reportSha256=$ReportHash;resourceSha256=$ResourceHash;reportStartedUtc=$start.ToString('o');reportFinishedUtc=$finish.ToString('o');startObserverOffsetSeconds=$startOffset;finishObserverOffsetSeconds=$finishOffset;clockCorrelation='UtcProjectionWithObserverMonotonic';exactCrossHost=$false;performancePass=$false;stage6Complete=$false}
}
if($LibraryOnly){return}
Import-ResourceLibraries
if($Action -ceq 'Worker'){
 [Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)
 try{$s=Read-ResourceSpec $SpecPath $SpecSha256 ($Phase -ceq 'Initial');Invoke-ResourceWorker $s $Phase|ConvertTo-Json -Depth 14 -Compress|Write-Output}catch{[Console]::Write('{"status":"Unknown"}');exit 2};return
}
if($Action -ceq 'Correlate'){
 $s=Read-ResourceSpec $SpecPath $SpecSha256 $false;$report=Read-EndurancePinnedJson $ReportPath $ReportSha256;$bytes=Get-EnduranceBytes $ResourcePath 16777216;Assert-Endurance ((Get-EnduranceHash $bytes) -ceq $ResourceSha256) 'ResourceCorrelationPin'
 $lines=@();foreach($line in ([Text.UTF8Encoding]::new($false,$true).GetString($bytes)-split "`n")){if($line.Trim().Length){$lines+=ConvertFrom-EnduranceJson ([Text.Encoding]::UTF8.GetBytes($line))}}
 $header=@($lines|Where-Object family -ceq 'header');Assert-Endurance ($header.Count -eq 1 -and $header[0].specSha256 -ceq $SpecSha256 -and $header[0].taskBootId -ceq $s.TaskBootId) 'ResourceCorrelationSpecBinding'
 Get-ResourceCorrelation $report $lines $ReportSha256 $ResourceSha256|ConvertTo-Json -Compress|Write-Output;return
}
if($Action -ceq 'Collect'){
 Assert-ResourcePublicArgumentPath $SpecPath '.json';Assert-ResourcePublicArgumentPath $OutputPath '.jsonl';Assert-Endurance ($SpecSha256 -cmatch '\A[A-F0-9]{64}\z') 'ResourcePublicArgumentPin'
 $outer=[Diagnostics.Stopwatch]::StartNew()
 $args=@('-NoProfile','-NonInteractive','-OutputFormat','Text','-File',$PSCommandPath,'-Action','Run','-SpecPath',$SpecPath,'-SpecSha256',$SpecSha256,'-OutputPath',$OutputPath)
 $owned=Invoke-ResourceOwnedController $args 2160 $outer
 if($null -eq $owned.result -or $owned.result.status -cne 'ResourceCaptureFinished'){throw 'ResourceCaptureUnknown'}
 $owned.result|ConvertTo-Json -Compress|Write-Output;return
}
$whole=[Diagnostics.Stopwatch]::StartNew();$stream=$null;$count=0;$samples=0;$valid=$false
try{
 Assert-Endurance ($env:COMPUTERNAME -ieq 'NOTE-SERVER') 'ResourceNoteHost';$s=Read-ResourceSpec $SpecPath $SpecSha256 $true;Assert-EndurancePhysical ([IO.Path]::GetDirectoryName($OutputPath))
 $stream=[IO.File]::Open($OutputPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
 $common=@('-NoProfile','-NonInteractive','-OutputFormat','Text','-File',$PSCommandPath,'-Action','Worker','-SpecPath',$SpecPath,'-SpecSha256',$SpecSha256,'-Phase')
 $initial=Invoke-ResourceOwnedController ($common+@('Initial')) 30 $whole
 Assert-Endurance ($null -ne $initial.result -and $initial.result.status -ceq 'Observed' -and $initial.result.targetTaskFullVerified -is [bool] -and $initial.result.targetTaskFullVerified) 'ResourceInitialUnknown'
 $anchor=[DateTimeOffset]::UtcNow;$window=[Diagnostics.Stopwatch]::StartNew();Write-ResourcePublicLine $stream ([ordered]@{family='header';capturedUtc=$anchor.ToString('o');specSha256=$SpecSha256;taskBootId=$s.TaskBootId;durationSeconds=$s.DurationSeconds;intervalSeconds=10;initial=$initial.result;sourceTaskFullVerified=$false;sourceTaskFullStatus='Unknown';stage6Complete=$false}) ([ref]$count)
 $previous=$null;$previousAt=0.0;$previousIndex=-2;$next=0.0
 while($samples -lt 210 -and $next -lt $s.DurationSeconds -and $window.Elapsed.TotalSeconds -lt $s.DurationSeconds -and $whole.Elapsed.TotalSeconds -lt 2130){
  $remaining=$next-$window.Elapsed.TotalSeconds;if($remaining -gt 0){Start-Sleep -Milliseconds ([int][Math]::Ceiling($remaining*1000))}
  $call=Invoke-ResourceOwnedController ($common+@('Sample')) (Get-ResourceSampleBudget $window.Elapsed.TotalSeconds $s.DurationSeconds) $whole;$elapsed=$window.Elapsed.TotalSeconds;$now=[DateTimeOffset]::UtcNow;$sample=$call.result
  $observed=$null -ne $sample -and $sample.status -ceq 'Observed' -and $elapsed-$next -le 10 -and $elapsed -lt $s.DurationSeconds
  if($observed){Assert-ResourceDistinct $sample.rows;foreach($row in $sample.rows){$old=$null;if($null -ne $previous){$old=@($previous.rows|Where-Object {$_.group -ceq $row.group -and $_.component -ceq $row.component});if($old.Count -eq 1){$old=$old[0]}else{$old=$null}};$row|Add-Member -NotePropertyName cpuOneCorePercent -NotePropertyValue (Get-ResourceCpuDelta $row $old ($elapsed-$previousAt) ($previousIndex -eq $samples-1))}}
  Write-ResourcePublicLine $stream ([ordered]@{family='sample';index=$samples;capturedUtc=$now.ToString('o');elapsedSeconds=$elapsed;status=$(if($observed){'Observed'}else{'Unknown'});measurement=$(if($observed){$sample}else{$null});groups=$(if($observed){@(Get-ResourceGroupSummary $sample.rows)}else{$null});ownedControllerForced=$call.forcedOwnedController;descendantsCleanup='Unknown';gameCleanupConfirmed=$false}) ([ref]$count)
  if($observed){$previous=$sample;$previousAt=$elapsed;$previousIndex=$samples}else{$previous=$null;$previousIndex=-2};$samples++;$next+=10
 }
 $final=Invoke-ResourceOwnedController ($common+@('Final')) ([Math]::Min(30,2160-$whole.Elapsed.TotalSeconds)) $whole
 $valid=$null -ne $final.result -and $final.result.status -ceq 'Observed' -and $final.result.targetTaskFullVerified -is [bool] -and $final.result.targetTaskFullVerified
 Write-ResourcePublicLine $stream ([ordered]@{family='end';capturedUtc=[DateTimeOffset]::UtcNow.ToString('o');elapsedSeconds=$window.Elapsed.TotalSeconds;sampleCount=$samples;valid=[bool]$valid;final=$(if($valid){$final.result}else{$null});gameCleanupConfirmed=$false;sourceTaskFullStatus='Unknown';performancePass=$false;stage6Complete=$false}) ([ref]$count)
}catch{if($null -ne $stream){try{Write-ResourcePublicLine $stream ([ordered]@{family='invalid';status='Unknown';valid=$false;stage6Complete=$false}) ([ref]$count)}catch{}}}finally{if($null -ne $stream){$stream.Dispose()}}
if(-not $valid){throw 'ResourceObservationUnknown'}
[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false);[Console]::Write('{"status":"ResourceCaptureFinished","stage6Complete":false}')
