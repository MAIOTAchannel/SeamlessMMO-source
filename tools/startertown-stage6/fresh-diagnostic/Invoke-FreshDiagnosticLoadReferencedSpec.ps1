[CmdletBinding()]
param([ValidateSet('Discovery','ClosureFocused')][string]$Mode,
    [string]$ReviewedRuntimeSpecPath,[ValidatePattern('^[A-F0-9]{64}$')][string]$ReviewedRuntimeSpecSha256,
    [string]$Manifest,[string]$Output,[string]$PostIdentity,
    [string]$PayloadDirectory,[string]$PayloadInventoryPath,[string]$NoteRuntimeSpecPath,[string]$NoteRuntimeSpecSha256,[switch]$LibraryOnly)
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
function Assert-FreshLoadManifest([string]$Path,[string]$SelectedMode){
    $raw=[Text.Encoding]::UTF8.GetString((Get-FreshLaunchBytes $Path));$doc=$raw|ConvertFrom-Json
    $zones=$(if($SelectedMode -ceq 'Discovery'){$doc.Zones}else{$doc})
    Assert-FreshLaunch (@($zones).Count -eq 4 -and (@($zones.Id|Sort-Object)-join '|') -ceq '21|22|23|24') 'FourFreshZonesRequired'
    foreach($z in $zones){$index=[int]$z.Id-21;Assert-FreshLaunch ($z.BuildSha256 -ceq 'E2351A22B0C9F1A61989B723BFF0E035A96B04FEF65B1A81C2715EE6D7FDFBB0' -and $z.MetricsUri -ceq ('http://127.0.0.1:'+(41121+$index)+'/metrics')) 'FreshBuildOrForwardMismatch'}
    Get-FreshLaunchHash ([Text.Encoding]::UTF8.GetBytes($raw))
}
function Assert-FreshLoadPayload([string]$Directory,[string]$InventoryPath){
    $bytes=Get-FreshLaunchBytes $InventoryPath
    Assert-FreshLaunch ((Get-FreshLaunchHash $bytes)-ceq '55BA12A49B9CF5F0B03315D0DB1588E2377A512DDCE16264227560E6DD9F57F7') 'LoadInventoryPinMismatch'
    $parsed=[Text.Encoding]::UTF8.GetString($bytes)|ConvertFrom-Json
    $files=@($parsed)
    Assert-FreshLaunch ($files.Count -eq 12 -and @($files.path|Sort-Object -Unique).Count -eq 12 -and @(Get-ChildItem -LiteralPath $Directory -Force).Count -eq 12) 'LoadInventoryCountMismatch'
    foreach($f in $files){Assert-FreshLaunch ($f.path -cmatch '\A[A-Za-z0-9_.-]+\z' -and $f.sha256 -cmatch '\A[A-F0-9]{64}\z') 'LoadDependencyShape';Assert-FreshLaunch ((Get-FreshLaunchHash (Get-FreshLaunchBytes (Join-Path $Directory $f.path) 67108864))-ceq $f.sha256) 'LoadDependencyMismatch'}
    $dll=Join-Path $Directory 'StarterTown.RemoteLoad.dll'
    Assert-FreshLaunch ((Get-FreshLaunchHash (Get-FreshLaunchBytes $dll 67108864))-ceq '58E3D9BFAA8FF7A19E5A4D699C27ABD6B8D5BA166F5BD13BCF85699F041788A5') 'LoadDllPinMismatch'
    [IO.Path]::GetFullPath($dll)
}
function Stop-FreshOwnedChild($Process,[DateTime]$StartUtc,[string]$Exe){
    if($null -eq $Process -or $Process.HasExited){return $false}
    $current=[Diagnostics.Process]::GetProcessById($Process.Id)
    try{Assert-FreshLaunch ($current.StartTime.ToUniversalTime().Ticks -eq $StartUtc.Ticks -and [IO.Path]::GetFullPath($current.MainModule.FileName)-ieq [IO.Path]::GetFullPath($Exe)) 'OwnedChildIdentityUncertain';$current.Kill();Assert-FreshLaunch ($current.WaitForExit(10000)) 'OwnedChildTerminationTimeout';$true}finally{$current.Dispose()}
}
function Wait-FreshLaunchDeadline($Process,[Diagnostics.Stopwatch]$Watch,[double]$BudgetSeconds,[string]$FailureCode){
    while(-not $Process.WaitForExit(100)){Assert-FreshLaunch ($Watch.Elapsed.TotalSeconds -lt $BudgetSeconds) $FailureCode}
    Assert-FreshLaunch ($Watch.Elapsed.TotalSeconds -lt $BudgetSeconds) $FailureCode
}
function Wait-FreshStreamDeadline($Task,[Diagnostics.Stopwatch]$Watch,[double]$BudgetSeconds,[string]$FailureCode){
    while(-not $Task.IsCompleted){Assert-FreshLaunch ($Watch.Elapsed.TotalSeconds -lt $BudgetSeconds) $FailureCode;[void]$Task.Wait(100)}
    Assert-FreshLaunch ($Watch.Elapsed.TotalSeconds -lt $BudgetSeconds) $FailureCode
}
function Assert-FreshNoteSpecBinding($Spec,[string]$NotePath,[string]$NoteHash){
    $id='55cefaab6c3a47ee9a549102c3321e65';$incoming='C:\Users\h2005\SeamlessMMO-stage5\incoming-freshdiagnostic-'+$id;$ops=$incoming+'\operations';$target='C:\Users\h2005\SeamlessMMO-stage6-diagnostic-'+$id;$external='C:\Users\h2005\SeamlessMMO-stage6-operations-'+$id
    Assert-FreshLaunch ($NotePath -cmatch ('\A'+[regex]::Escape($external)+'\\runtime-spec-[a-f0-9]{32}\.json\z') -and [IO.Path]::GetFullPath($NotePath) -ceq $NotePath -and $NoteHash -cmatch '\A[A-F0-9]{64}\z') 'FreshNoteSpecInput'
    foreach($row in @(@('RuntimeDirectory',($incoming+'\runtime9-v2')),@('CandidateInventoryPath',($incoming+'\runtime-candidate-inventory.json')),@('ConfigPath',($target+'\runtime.json')),@('AdmissionPath',($target+'\public\diagnostic-admission.json')),@('CollectorPath',($ops+'\Capture-FreshDiagnosticIdentity.ps1')),@('FrozenCollectorPath',($ops+'\Capture-NotebookZoneIdentity-publication-94DD.ps1')),@('CandidateInventorySha256','8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20'),@('CollectorSha256','7BC51EE75DDE4BDDBD7881BFA3F7E4464A9093F36D59469B7088BF04EFFC4FC2'))){Assert-FreshLaunch ($Spec.($row[0]) -is [string] -and $Spec.($row[0]) -ceq $row[1]) 'FreshNoteSpecFixedBinding'}
    Assert-FreshLaunch ((Get-FreshLaunchHash ([Text.Encoding]::UTF8.GetBytes(($Spec|ConvertTo-Json -Compress)))) -ceq $NoteHash) 'FreshNoteSpecCanonicalBytes'
}
function New-FreshSecretRemoteCommand($Spec,[string]$NotePath,[string]$NoteHash){
    Assert-FreshNoteSpecBinding $Spec $NotePath $NoteHash
    $nonce=[IO.Path]::GetFileNameWithoutExtension($NotePath).Substring('runtime-spec-'.Length)
    $body=@'
$ErrorActionPreference='Stop';$ProgressPreference=0;[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);try{
$u=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$st=[Security.Principal.SecurityIdentifier];$p='C:\Users\h2005\SeamlessMMO-stage6-operations-55cefaab6c3a47ee9a549102c3321e65\runtime-spec-__NOTE_SPEC_NONCE__.json';$s='__NOTE_SPEC_SHA__';$h='C:\Users\h2005\SeamlessMMO-stage5\incoming-freshdiagnostic-55cefaab6c3a47ee9a549102c3321e65\operations\';$l=$h+'Invoke-FreshDiagnosticControlBounded.ps1';$cl=$h+'Capture-FreshDiagnosticIdentity.ps1'
foreach($f in @($p,$l,$cl,[IO.Path]::GetDirectoryName($p),[IO.Path]::GetDirectoryName($l))){$x=Get-Item -Lit $f -Force;$a=Get-Acl -Lit $f;if($a.GetOwner($st).Value-cne$u-or-not$a.AreAccessRulesProtected-or@($a.Access).Count-ne2){throw 1};$d=@{};foreach($r in $a.Access){$v=$r.IdentityReference.Translate($st).Value;if($r.AccessControlType-ne'Allow'-or$r.IsInherited-or$r.FileSystemRights-ne2032127-or($v-cne$u-and$v-cne'S-1-5-18')){throw 1};$d[$v]=1};if($d.Count-ne2){throw 1};while($x){if($x.Attributes-band1024){throw 1};if($x-is[IO.FileInfo]){$x=$x.Directory}else{$x=$x.Parent}}}
$f=[IO.File]::Open($l,3,1,1);try{if($f.Length-lt1-or$f.Length-gt65536){throw 1};$b=([IO.BinaryReader]::new($f)).ReadBytes([int]$f.Length)}finally{$f.Dispose()};$h=[Security.Cryptography.SHA256]::Create();try{if([Convert]::ToBase64String($h.ComputeHash($b))-cne'ymKX9fPNRDlxJIhA4j2tHh+TmAmwDyWLVG5HAvgzLVE='){throw 1}}finally{$h.Dispose()};. ([scriptblock]::Create([Text.UTF8Encoding]::new($false,$true).GetString($b))) -LibraryOnly;$s=Read-FreshLaunchSpec $p $s;if($s.CollectorPath-cne$cl){throw 1}
if((Get-FileHash -LiteralPath $s.ConfigPath).Hash -cne $s.ConfigSha256 -or (Get-FileHash -LiteralPath $s.CollectorPath).Hash -cne $s.CollectorSha256){throw 1}
. $s.CollectorPath -FrozenCollectorPath $s.FrozenCollectorPath -LibraryOnly
. Import-ReviewedFreshRuntime $s.RuntimeDirectory $s.CandidateInventoryPath $s.CandidateInventorySha256
$c=Read-RuntimeConfig $s.ConfigPath
if((Get-FileHash -LiteralPath $s.ConfigPath).Hash -cne $s.ConfigSha256){throw 1}
if($c.bundleId -cne '6DE685901B5371225FF58C4A9DD78B8B2AB65B378F52DE370BD9EF132A784882'){throw 1}
Assert-RuntimeBundle $c
$ctx=Read-RuntimeDiagnosticAdmission $c $s.ConfigPath $s.AdmissionPath $s.AdmissionSha256 'Capture' 'BindingOnly'
if($ctx.targetConfigSha256 -cne $s.ConfigSha256 -or $ctx.candidateRuntimeInventorySha256 -cne $s.CandidateInventorySha256 -or $ctx.candidateRuntimeInventoryPath -ine $s.CandidateInventoryPath){throw 1}
$p=Assert-FreshPortMap $c @(41121,41122,41123,41124)
if($p.ports.auth -ne 27070 -or $p.ports.gateway -ne 29050){throw 1}
$k=Get-FreshDiagnosticConnectionKey -Config $c -Context $ctx
if($k -cnotmatch '\A[A-Za-z0-9+/]{43}=\z'){throw 1}
[Console]::Write($k);$k=$null
}catch{exit 1}
'@
    $body=$body.Replace('__NOTE_SPEC_NONCE__',$nonce).Replace('__NOTE_SPEC_SHA__',$NoteHash)
    Assert-FreshLaunch (('powershell -NoProfile -NonInteractive -EncodedCommand '+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body))).Length -le 7800) 'FreshSecretPublicCommandBudget'
    $body
}
if($LibraryOnly){return}
Assert-FreshLaunch ($PSVersionTable.PSVersion.Major -ge 7) 'MainPowerShell7Required'
Assert-FreshLaunch ($Mode -cin @('Discovery','ClosureFocused')) 'LimitedModeRequired'
$spec=Read-FreshLaunchSpec $ReviewedRuntimeSpecPath $ReviewedRuntimeSpecSha256
Assert-FreshLaunch ($NoteRuntimeSpecSha256 -ceq $ReviewedRuntimeSpecSha256) 'FreshMainAndNoteSpecPin'
Assert-FreshNoteSpecBinding $spec $NoteRuntimeSpecPath $NoteRuntimeSpecSha256
$dll=Assert-FreshLoadPayload $PayloadDirectory $PayloadInventoryPath
$manifestHash=Assert-FreshLoadManifest $Manifest $Mode
Assert-FreshLaunch (-not(Test-Path -LiteralPath $Output)) 'OutputAlreadyExists'
if($Mode -ceq 'Discovery'){Assert-FreshLaunch (-not[string]::IsNullOrWhiteSpace($PostIdentity) -and -not(Test-Path -LiteralPath $PostIdentity) -and -not [IO.Path]::GetFullPath($PostIdentity).StartsWith([IO.Path]::GetFullPath($Output).TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) 'ExternalPostIdentityRequired'}
$ownerPath=[IO.Path]::GetFullPath($Output+'-process-owner.json')
Assert-FreshLaunch (Test-Path -LiteralPath ([IO.Path]::GetDirectoryName($ownerPath)) -PathType Container) 'OwnerParentMissing'
$reservation=[IO.File]::Open($ownerPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
$ssh=$null;$child=$null;$sshStarted=$false;$childStarted=$false;$key=$null;$forced=$false;$failure=$null
try{
    $remote=New-FreshSecretRemoteCommand $spec $NoteRuntimeSpecPath $NoteRuntimeSpecSha256
    $si=[Diagnostics.ProcessStartInfo]::new();$si.FileName="$env:WINDIR/System32/OpenSSH/ssh.exe";$si.UseShellExecute=$false;$si.CreateNoWindow=$true;$si.RedirectStandardOutput=$true;$si.RedirectStandardError=$true
    foreach($a in @('-i',"$env:USERPROFILE/.ssh/id_ed25519_startertown_note",'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','h2005@192.168.0.12','powershell','-NoProfile','-EncodedCommand',[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($remote)))){[void]$si.ArgumentList.Add($a)}
    $ssh=[Diagnostics.Process]::new();$ssh.StartInfo=$si;[void]$ssh.Start();$sshWatch=[Diagnostics.Stopwatch]::StartNew();$sshStarted=$true;$sshStart=$ssh.StartTime.ToUniversalTime();$so=$ssh.StandardOutput.ReadToEndAsync();$se=$ssh.StandardError.ReadToEndAsync()
    Wait-FreshLaunchDeadline $ssh $sshWatch 30 'SecretTransferTimeout';Wait-FreshStreamDeadline $so $sshWatch 30 'SecretTransferStreamTimeout';Wait-FreshStreamDeadline $se $sshWatch 30 'SecretTransferStreamTimeout';$key=$so.GetAwaiter().GetResult();[void]$se.GetAwaiter().GetResult()
    Assert-FreshLaunch ($ssh.ExitCode -eq 0 -and $key -cmatch '\A[A-Za-z0-9+/]{43}=\z') 'FreshConnectionTransferRefused';$so=$null;$se=$null
    $info=[Diagnostics.ProcessStartInfo]::new();$info.FileName=(Get-Command dotnet -ErrorAction Stop).Source;$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    foreach($envName in @($info.Environment.Keys)){if($envName -cmatch '^(STAGE6_|AUTH_|GATEWAY_|ZONE_|SEAMLESS_)'){$info.Environment.Remove($envName)|Out-Null}}
    [void]$info.ArgumentList.Add($dll)
    $argsList=$(if($Mode -ceq 'Discovery'){@('--discover-only','--identity-manifest',$Manifest,'--post-identity-manifest',$PostIdentity,'--output',$Output)}else{@('--run','--closure-focused','--manifest',$Manifest,'--duration-seconds','30','--input-hz','10','--save-every-seconds','0','--output',$Output)})
    foreach($a in $argsList){[void]$info.ArgumentList.Add($a)}
    $info.Environment['STAGE6_AUTH_URL']='https://192.168.0.12:27070';$info.Environment['STAGE6_AUTH_TRANSPORT']='grpc-web';$info.Environment['STAGE6_GATEWAY_HOST']='192.168.0.12';$info.Environment['STAGE6_GATEWAY_PORT']='29050';$info.Environment['STAGE6_CONNECTION_KEY']=$key
    $child=[Diagnostics.Process]::new();$child.StartInfo=$info;[void]$child.Start();$watch=[Diagnostics.Stopwatch]::StartNew();$childStarted=$true;$childStart=$child.StartTime.ToUniversalTime();$co=$child.StandardOutput.ReadToEndAsync();$ce=$child.StandardError.ReadToEndAsync();$info.Environment.Remove('STAGE6_CONNECTION_KEY')|Out-Null;$key=$null
    $owner=[ordered]@{pid=$child.Id;startUtc=$childStart.ToString('o');exe=$info.FileName;mode=$Mode;arguments=$argsList;specSha256=$ReviewedRuntimeSpecSha256;manifestSha256=$manifestHash;dllSha256='58E3D9BFAA8FF7A19E5A4D699C27ABD6B8D5BA166F5BD13BCF85699F041788A5';secretInArgvOrFile=$false;gameCleanupConfirmed=$false}
    $ownerBytes=[Text.Encoding]::UTF8.GetBytes(($owner|ConvertTo-Json -Depth 6));$reservation.Write($ownerBytes,0,$ownerBytes.Length);$reservation.Flush();$reservation.Dispose();$reservation=$null
    $budget=$(if($Mode -ceq 'Discovery'){600}else{300})
    Wait-FreshLaunchDeadline $child $watch $budget 'FreshLoadChildTimeout'
    Wait-FreshStreamDeadline $co $watch $budget 'FreshLoadStreamTimeout';Wait-FreshStreamDeadline $ce $watch $budget 'FreshLoadStreamTimeout'
    [void]$co.GetAwaiter().GetResult();[void]$ce.GetAwaiter().GetResult();Assert-FreshLaunch ($child.ExitCode -eq 0) 'FreshLoadChildFailed'
}catch{$failure='FreshLoadRejected'}finally{
    $key=$null
    if($null -ne $child){$child.StartInfo.Environment.Remove('STAGE6_CONNECTION_KEY')|Out-Null}
    try{if($childStarted){$forced=(Stop-FreshOwnedChild $child $childStart $child.StartInfo.FileName)}}catch{$failure='FreshLoadCleanupUnknown'}
    try{if($sshStarted){[void](Stop-FreshOwnedChild $ssh $sshStart $ssh.StartInfo.FileName)}}catch{$failure='FreshSecretTransferCleanupUnknown'}
    if($null -ne $reservation){$reservation.Dispose()};if($null -ne $child){$child.Dispose()};if($null -ne $ssh){$ssh.Dispose()}
}
[ordered]@{status=$(if($null -eq $failure){'child-completed-review-output-artifacts'}else{$failure});forcedOwnedChildTermination=$forced;gameCleanupConfirmed=$false;stage6Complete=$false}|ConvertTo-Json -Compress|Write-Output
if($null -ne $failure){throw $failure}
