[CmdletBinding()]
param([ValidateSet('Start','Status','Stop')][string]$Action,[string]$ReviewedRuntimeSpecPath,
    [ValidatePattern('^[A-F0-9]{64}$')][string]$ReviewedRuntimeSpecSha256,[string]$EvidencePath,
    [switch]$PrivateNetworkReady,[switch]$LibraryOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
function Assert-FreshLaunch([bool]$Value,[string]$Code){if(-not $Value){throw $Code}}
function Get-FreshLaunchBytes([string]$Path,[int]$Maximum=1048576){
    $full=[IO.Path]::GetFullPath($Path);$item=Get-Item -LiteralPath $full
    Assert-FreshLaunch (-not $item.PSIsContainer -and $item.Length -gt 0 -and $item.Length -le $Maximum) 'PublicInputBounds'
    $cursor=$item
    while($null -ne $cursor){Assert-FreshLaunch (($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint)-eq 0) 'PublicInputReparse';if($cursor -is [IO.FileInfo]){$cursor=$cursor.Directory}else{$cursor=$cursor.Parent}}
    [IO.File]::ReadAllBytes($full)
}
function Get-FreshLaunchHash([byte[]]$Bytes){$h=[Security.Cryptography.SHA256]::Create();try{([BitConverter]::ToString($h.ComputeHash($Bytes))).Replace('-','')}finally{$h.Dispose()}}
function Read-FreshLaunchSpec([string]$Path,[string]$Sha){
    $bytes=Get-FreshLaunchBytes $Path
    Assert-FreshLaunch ($Sha -cmatch '^[A-F0-9]{64}$' -and (Get-FreshLaunchHash $bytes)-ceq $Sha) 'ReviewedSpecHashMismatch'
    $raw=[Text.Encoding]::UTF8.GetString($bytes)
    $fields=@('schemaVersion','kind','RuntimeDirectory','CandidateInventoryPath','CandidateInventorySha256','ConfigPath','ConfigSha256','AdmissionPath','AdmissionSha256','CollectorPath','CollectorSha256','FrozenCollectorPath')
    # The public spec is a flat object: reject duplicate/escaped/unknown keys before ConvertFrom-Json.
    $keys=@([regex]::Matches($raw,'"([^"\\]*)"\s*:')|ForEach-Object{$_.Groups[1].Value})
    Assert-FreshLaunch ($keys.Count -eq $fields.Count -and (($keys|Sort-Object)-join '|') -ceq (($fields|Sort-Object)-join '|')) 'ReviewedSpecFieldsMismatch'
    $spec=$raw|ConvertFrom-Json
    Assert-FreshLaunch (($spec.schemaVersion -is [int] -or $spec.schemaVersion -is [long]) -and $spec.schemaVersion -eq 1 -and $spec.kind -ceq 'FreshDiagnosticRuntimeSpec') 'ReviewedSpecSchemaMismatch'
    foreach($n in @('CandidateInventorySha256','ConfigSha256','AdmissionSha256','CollectorSha256')){Assert-FreshLaunch ($spec.$n -is [string] -and $spec.$n -cmatch '^[A-F0-9]{64}$') 'ReviewedSpecPinShape'}
    foreach($n in @('RuntimeDirectory','CandidateInventoryPath','ConfigPath','AdmissionPath','CollectorPath','FrozenCollectorPath')){Assert-FreshLaunch ($spec.$n -is [string] -and $spec.$n -cmatch '^[A-Za-z]:[\\/]' -and $spec.$n -notmatch '[\x00-\x1f*?]' -and $spec.$n.Substring(2).IndexOf(':') -lt 0) 'ReviewedSpecLocalPath'}
    $spec
}
function Stop-FreshOwnedChild($Process,[DateTime]$StartUtc,[string]$Exe){
    if($null -eq $Process -or $Process.HasExited){return $false}
    $current=[Diagnostics.Process]::GetProcessById($Process.Id)
    try{Assert-FreshLaunch ($current.StartTime.ToUniversalTime().Ticks -eq $StartUtc.Ticks -and [IO.Path]::GetFullPath($current.MainModule.FileName)-ieq [IO.Path]::GetFullPath($Exe)) 'OwnedChildIdentityUncertain';$current.Kill();Assert-FreshLaunch ($current.WaitForExit(10000)) 'OwnedChildTerminationTimeout';$true}finally{$current.Dispose()}
}
function Quote-FreshControlArgument([string]$Value){
    Assert-FreshLaunch ($Value -notmatch '[\r\n\x00]') 'PublicArgumentInvalid'
    $b=New-Object Text.StringBuilder;[void]$b.Append('"');$slashes=0
    foreach($c in $Value.ToCharArray()){
        if($c -eq '\'){$slashes++;continue}
        if($c -eq '"'){[void]$b.Append(('\'*(2*$slashes+1)))}else{[void]$b.Append(('\'*$slashes))}
        [void]$b.Append($c);$slashes=0
    }
    [void]$b.Append(('\'*(2*$slashes)));[void]$b.Append('"');$b.ToString()
}
function Wait-FreshLaunchDeadline($Process,[Diagnostics.Stopwatch]$Watch,[double]$BudgetSeconds,[string]$FailureCode){
    while(-not $Process.WaitForExit(100)){Assert-FreshLaunch ($Watch.Elapsed.TotalSeconds -lt $BudgetSeconds) $FailureCode}
    Assert-FreshLaunch ($Watch.Elapsed.TotalSeconds -lt $BudgetSeconds) $FailureCode
}
function Wait-FreshStreamDeadline($Task,[Diagnostics.Stopwatch]$Watch,[double]$BudgetSeconds,[string]$FailureCode){
    while(-not $Task.IsCompleted){Assert-FreshLaunch ($Watch.Elapsed.TotalSeconds -lt $BudgetSeconds) $FailureCode;[void]$Task.Wait(100)}
    Assert-FreshLaunch ($Watch.Elapsed.TotalSeconds -lt $BudgetSeconds) $FailureCode
}
function Get-FreshControlBudget([string]$SelectedAction){switch -CaseSensitive ($SelectedAction){Start{750}Status{30}Stop{120}default{throw 'LimitedControlActionRequired'}}}
function New-FreshControlCommand($Spec,[string]$SelectedAction,[bool]$NetworkReady){
    Assert-FreshLaunch ($SelectedAction -cin @('Start','Status','Stop')) 'LimitedControlActionRequired'
    Assert-FreshLaunch ($SelectedAction -cne 'Start' -or $NetworkReady) 'PrivateNetworkReadyRequired'
    $encoded=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($Spec|ConvertTo-Json -Compress)))
    $body=@'
$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue'
try{
$s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__PUBLIC_SPEC__'))|ConvertFrom-Json
if((Get-FileHash -LiteralPath $s.ConfigPath).Hash -cne $s.ConfigSha256 -or (Get-FileHash -LiteralPath $s.CollectorPath).Hash -cne $s.CollectorSha256){throw 'PublicBindingMismatch'}
. $s.CollectorPath -FrozenCollectorPath $s.FrozenCollectorPath -LibraryOnly
. Import-ReviewedFreshRuntime $s.RuntimeDirectory $s.CandidateInventoryPath $s.CandidateInventorySha256
$c=Read-RuntimeConfig $s.ConfigPath
if((Get-FileHash -LiteralPath $s.ConfigPath).Hash -cne $s.ConfigSha256){throw 'ConfigChanged'}
if($c.bundleId -cne '6DE685901B5371225FF58C4A9DD78B8B2AB65B378F52DE370BD9EF132A784882'){throw 'Server16BundleRequired'}
Assert-RuntimeBundle $c
$ctx=Read-RuntimeDiagnosticAdmission $c $s.ConfigPath $s.AdmissionPath $s.AdmissionSha256 'Capture' 'BindingOnly'
if($ctx.targetConfigSha256 -cne $s.ConfigSha256 -or $ctx.candidateRuntimeInventorySha256 -cne $s.CandidateInventorySha256 -or $ctx.candidateRuntimeInventoryPath -ine $s.CandidateInventoryPath){throw 'AdmissionBindingMismatch'}
[void](Assert-FreshPortMap $c @(41121,41122,41123,41124))
$options=@{Action='__ACTION__';ConfigPath=$s.ConfigPath;AdmissionPath=$s.AdmissionPath;AdmissionSha256=$s.AdmissionSha256;ReviewedRuntimeManifestPath=$s.CandidateInventoryPath;ReviewedRuntimeManifestSha256=$s.CandidateInventorySha256}
if('__ACTION__' -ceq 'Start'){$options.PrivateNetworkReady=$true}
if('__ACTION__' -ceq 'Stop'){$options.StopTimeoutSeconds=90}
# The complete runtime inventory above pins Control before its invocation. No outer game-host kill.
& (Join-Path $s.RuntimeDirectory 'Control-NotebookRuntime.ps1') @options
}catch{exit 1}
'@
    $body.Replace('__PUBLIC_SPEC__',$encoded).Replace('__ACTION__',$SelectedAction)
}
if($LibraryOnly){return}
Assert-FreshLaunch ($env:COMPUTERNAME -ceq 'NOTE-SERVER') 'NotebookHostRequired'
$spec=Read-FreshLaunchSpec $ReviewedRuntimeSpecPath $ReviewedRuntimeSpecSha256
$budget=Get-FreshControlBudget $Action
$command=New-FreshControlCommand $spec $Action ([bool]$PrivateNetworkReady)
$path=[IO.Path]::GetFullPath($EvidencePath)
Assert-FreshLaunch (Test-Path -LiteralPath ([IO.Path]::GetDirectoryName($path)) -PathType Container) 'EvidenceParentMissing'
$reservation=[IO.File]::Open($path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
$child=$null;$started=$false;$forced=$false;$failure=$null;$startUtc=$null
try{
    $info=New-Object Diagnostics.ProcessStartInfo
    $info.FileName=Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/powershell.exe';$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    $arguments=@('-NoProfile','-NonInteractive','-WindowStyle','Hidden','-EncodedCommand',[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command)))
    $info.Arguments=(@($arguments|ForEach-Object{Quote-FreshControlArgument $_})-join ' ')
    $child=New-Object Diagnostics.Process;$child.StartInfo=$info;[void]$child.Start();$watch=[Diagnostics.Stopwatch]::StartNew();$started=$true;$startUtc=$child.StartTime.ToUniversalTime();$stdout=$child.StandardOutput.ReadToEndAsync();$stderr=$child.StandardError.ReadToEndAsync()
    Wait-FreshLaunchDeadline $child $watch $budget 'ControlProviderOuterTimeout'
    Wait-FreshStreamDeadline $stdout $watch $budget 'ControlProviderStreamTimeout';Wait-FreshStreamDeadline $stderr $watch $budget 'ControlProviderStreamTimeout'
    # No arbitrary provider output, secret or stderr is emitted or persisted.
    [void]$stdout.GetAwaiter().GetResult();[void]$stderr.GetAwaiter().GetResult()
    Assert-FreshLaunch ($child.ExitCode -eq 0) 'ControlProviderRejected'
}catch{$failure='ControlRejectedOrTimedOut'}finally{
    try{if($started){$forced=(Stop-FreshOwnedChild $child $startUtc $child.StartInfo.FileName)}}catch{$failure='ControlChildCleanupUnknown'}
    $record=[ordered]@{schemaVersion=1;action=$Action;specSha256=$ReviewedRuntimeSpecSha256;childPid=$(if($started){$child.Id}else{0});childStartUtc=$(if($started){$startUtc.ToString('o')}else{$null});childExe=$(if($started){$child.StartInfo.FileName}else{$null});outerBudgetSeconds=$budget;forcedOwnedControlChild=$forced;gameHostForcedTermination=$false;gameCleanupConfirmed=$false;cleanupStatus=$(if($null -ne $failure){'unknown'}else{'not-established-by-wrapper'});status=$(if($null -ne $failure){$failure}else{'provider-completed'});stage6Complete=$false}
    $bytes=[Text.Encoding]::UTF8.GetBytes(($record|ConvertTo-Json -Depth 6));$reservation.Write($bytes,0,$bytes.Length);$reservation.Dispose();if($null -ne $child){$child.Dispose()}
}
$record|ConvertTo-Json -Compress|Write-Output
if($null -ne $failure){throw $failure}
