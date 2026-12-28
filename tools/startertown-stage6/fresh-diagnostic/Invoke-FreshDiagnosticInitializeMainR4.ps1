[CmdletBinding()]
param([string]$PreparedEvidencePath,[string]$PreparedEvidenceSha256,[string]$OutputPath,[switch]$LibraryOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
function Import-InitializeMainLibrary {
 $path=Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticInitializeBoundedUtc.ps1'
 $item=Get-Item -LiteralPath $path -Force
 while($null -ne $item){if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint)-ne 0){throw 'MainInitLibraryReparse'};if($item -is [IO.FileInfo]){$item=$item.Directory}else{$item=$item.Parent}}
 if((Get-FileHash -LiteralPath $path).Hash -cne '7D04ED287FD53D3BCB61E926B4D9D80F59644D4770E6BBD76A4DAF9C55F527A6'){throw 'MainInitLibraryPin'}
 . $path -LibraryOnly
 $tokens=$null;$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseFile($path,[ref]$tokens,[ref]$errors);if($errors.Count){throw 'MainInitLibraryParse'}
 foreach($n in @($ast.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst]})){Set-Item ('Function:script:'+$n.Name) (Get-Item ('Function:'+$n.Name)).ScriptBlock}
 Import-FreshInitControlLibrary
}
function Assert-InitializeMainPrepared($E) {
 $fields=@('status','specPath','specSha256','ownerSidExactCurrentAndSource','exact22FieldCount','spec','initializeExecuted')
 Assert-FreshInit ((@($E.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (($fields|Sort-Object)-join '|') -and $E.status -is [string] -and $E.status -ceq 'initialize-input-prepared-unexecuted' -and $E.ownerSidExactCurrentAndSource -is [bool] -and $E.ownerSidExactCurrentAndSource -and $E.initializeExecuted -is [bool] -and -not $E.initializeExecuted -and ($E.exact22FieldCount -is [int] -or $E.exact22FieldCount -is [long]) -and $E.exact22FieldCount -eq 22 -and $E.specSha256 -is [string] -and $E.specSha256 -cmatch '\A[A-F0-9]{64}\z') 'MainInitPreparedShape'
 $redactedFields=@('schemaVersion','kind','ComputerName','TargetRoot','TargetId','RuntimeDirectory','CandidateInventoryPath','CandidateInventorySha256','SourceConfigPath','SourceConfigSha256','PlanPath','PlanSha256','ReviewedReleasePath','ReviewedReleaseSha256','WrapperPath','WrapperSha256','EvidencePath','RequestId','CreatedUtc','StartNotAfterUtc','OuterBudgetSeconds')
 Assert-FreshInit ((@($E.spec.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (($redactedFields|Sort-Object)-join '|')) 'MainInitRedactedExact21'
 # This synthetic SID is only a format validator input. It is never a claimed owner or an argv value.
 $copy=[ordered]@{};foreach($p in $E.spec.PSObject.Properties){$copy[$p.Name]=$p.Value};$copy.OwnerSid='S-1-5-21-0-0-0-0';Assert-FreshInitSpec ([pscustomobject]$copy)
 $s=$E.spec;$incoming='C:\Users\h2005\SeamlessMMO-stage5\incoming-freshdiagnostic-55cefaab6c3a47ee9a549102c3321e65';$ops=$incoming+'\operations';$external='C:\Users\h2005\SeamlessMMO-stage6-operations-55cefaab6c3a47ee9a549102c3321e65'
 Assert-FreshInit ($s.CandidateInventorySha256 -ceq '8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20' -and $s.WrapperSha256 -ceq '7D04ED287FD53D3BCB61E926B4D9D80F59644D4770E6BBD76A4DAF9C55F527A6') 'MainInitCandidateWrapperPin'
 Assert-FreshInit ($s.WrapperPath -is [string] -and $s.WrapperPath -cmatch '\AC:\\Users\\h2005\\SeamlessMMO-rini-[a-f0-9]{32}\\Invoke-FreshDiagnosticInitializeBoundedUtc\.ps1\z') 'MainInitUtcWrapperPath'
 foreach($pair in @(@($s.RuntimeDirectory,($incoming+'\runtime9-v2')),@($s.CandidateInventoryPath,($incoming+'\runtime-candidate-inventory.json')),@($s.PlanPath,($ops+'\fresh-diagnostic-actual-target-plan.json')),@($s.ReviewedReleasePath,($ops+'\fresh-diagnostic-release-binding.json')),@($s.EvidencePath,($external+'\initialize-'+$s.RequestId+'.json')),@($E.specPath,($external+'\initialize-spec-'+$s.RequestId+'.json')))){Assert-FreshInit ($pair[0] -is [string] -and [IO.Path]::GetFullPath($pair[0]) -ieq [IO.Path]::GetFullPath($pair[1])) 'MainInitFixedPreparedPath'}
}
function Read-InitializeMainPrepared([string]$Path,[string]$Hash) {
 $bytes=Get-FreshInitBytes $Path;Assert-FreshInit ($Hash -cmatch '\A[A-F0-9]{64}\z' -and (Get-FreshInitHash $bytes) -ceq $Hash) 'MainInitPreparedHash'
 # Reject escaped/duplicate names by checking the exact flattened field multiset before parsing.
 $raw=[Text.UTF8Encoding]::new($false,$true).GetString($bytes);$keys=@([regex]::Matches($raw,'"([^"\\]*)"\s*:')|ForEach-Object{$_.Groups[1].Value})
 $expected=@('status','specPath','specSha256','ownerSidExactCurrentAndSource','exact22FieldCount','spec','initializeExecuted','schemaVersion','kind','ComputerName','TargetRoot','TargetId','RuntimeDirectory','CandidateInventoryPath','CandidateInventorySha256','SourceConfigPath','SourceConfigSha256','PlanPath','PlanSha256','ReviewedReleasePath','ReviewedReleaseSha256','WrapperPath','WrapperSha256','EvidencePath','RequestId','CreatedUtc','StartNotAfterUtc','OuterBudgetSeconds')
 Assert-FreshInit ((($keys|Sort-Object)-join '|') -ceq (($expected|Sort-Object)-join '|')) 'MainInitPreparedJsonKeys'
 if((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')){$e=$raw|ConvertFrom-Json -DateKind String}else{$e=$raw|ConvertFrom-Json};Assert-InitializeMainPrepared $e;$e
}
function Get-InitializeMainRedactedHash($Spec) {Get-FreshInitHash ([Text.Encoding]::UTF8.GetBytes(($Spec|ConvertTo-Json -Depth 5 -Compress)))}
function New-InitializeMainRemote($E) {
 Assert-InitializeMainPrepared $E
 $body=@'
$ErrorActionPreference='Stop';$ProgressPreference=0;[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)
try{
$u=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$st=[Security.Principal.SecurityIdentifier]
$w='__WRAPPER__';$p='__SPEC__';$h='__SHA__';$k='7D04ED287FD53D3BCB61E926B4D9D80F59644D4770E6BBD76A4DAF9C55F527A6'
$i=gi -Lit $w -Force;if($i.PSIsContainer -or $i.Length -lt 1 -or $i.Length -gt 16MB){throw 1}
$c=$i;while($c){if($c.Attributes -band 1024){throw 1};if($c -is [IO.FileInfo]){$c=$c.Directory}else{$c=$c.Parent}}
foreach($q in @($w,$i.DirectoryName)){$a=Get-Acl -Lit $q;$o=$a.Owner;if($o -notmatch '^S-1-'){$o=(New-Object Security.Principal.NTAccount($o)).Translate($st).Value};if($o -cne $u -or -not $a.AreAccessRulesProtected -or @($a.Access).Count -ne 2){throw 1};$j=@();foreach($r in $a.Access){if($r.AccessControlType -ne 'Allow' -or $r.IsInherited -or $r.FileSystemRights -ne 2032127){throw 1};$j+=$r.IdentityReference.Translate($st).Value};if((($j|sort)-join '|') -cne ((@($u,'S-1-5-18')|sort)-join '|')){throw 1}}
if((Get-FileHash -Lit $w).Hash -cne $k){throw 1}
. $w -LibraryOnly;sal A Assert-FreshInit;sal P Assert-FreshInitPrivateFile;sal B Get-FreshInitBytes
P $p $u;$s=Read-FreshInitSpec $p $h
A ($env:COMPUTERNAME -ceq 'NOTE-SERVER' -and $s.OwnerSid -ceq $u -and $s.CandidateInventorySha256 -ceq '8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20' -and $s.WrapperSha256 -ceq $k) 'x'
$d=[ordered]@{};foreach($v in $s.PSObject.Properties){if($v.Name -cne 'OwnerSid'){$d[$v.Name]=$v.Value}}
A ((Get-FreshInitHash ([Text.Encoding]::UTF8.GetBytes(($d|ConvertTo-Json -Compress)))) -ceq '__REDACTED__') 'x'
P $s.SourceConfigPath $u;$b=B $s.SourceConfigPath;A ((Get-FreshInitHash $b) -ceq $s.SourceConfigSha256) 'x'
$z=[Text.Encoding]::UTF8.GetString($b)|ConvertFrom-Json;A ($z.ownerSid -ceq $u) 'x';$z=$null
$op=Join-Path ([IO.Path]::GetDirectoryName($s.PlanPath)) 'public-operations-inventory.json';P $op $u
A ((Get-FreshInitHash (B $op)) -ceq 'A02BDF0AA911AC89FE2B602705260D322750F8E962E5C669F41C439ABFE1BB20') 'x'
$l=@(& $w -SpecPath $p -SpecSha256 $h)
A ($l.Count -eq 1 -and $l[0] -is [string]) 'x'
$r=$l[0]|ConvertFrom-Json;A ($r.status -ceq 'prepared-unstarted' -and $r.specSha256 -ceq $h -and $r.requestId -ceq $s.RequestId -and $r.outerBudgetSeconds -eq 1200 -and $r.forcedOwnedController -is [bool] -and -not $r.forcedOwnedController) 'x'
$v=ConvertFrom-FreshInitPublicResult ($r.result|ConvertTo-Json -Compress);[Console]::Write(($v|ConvertTo-Json -Compress))
}catch{exit 1}
'@
 $body.Replace('__WRAPPER__',$E.spec.WrapperPath.Replace("'","''")).Replace('__SPEC__',$E.specPath.Replace("'","''")).Replace('__SHA__',$E.specSha256).Replace('__REDACTED__',(Get-InitializeMainRedactedHash $E.spec)).Replace("`r`n","`n")
}
function ConvertTo-InitializeMainEncoded([string]$Body) {
 $encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Body));Assert-FreshInit ((('powershell -NoProfile -NonInteractive -EncodedCommand '+$encoded).Length -le 7800)) 'MainInitDirectCommandBudget';$encoded
}
function Assert-InitializeMainFresh($E,[DateTime]$Now) {
 $created=[DateTime]::Parse($E.spec.CreatedUtc).ToUniversalTime();$end=[DateTime]::Parse($E.spec.StartNotAfterUtc).ToUniversalTime()
 Assert-FreshInit ($Now.Kind -eq [DateTimeKind]::Utc -and $Now -ge $created -and $Now -le $end) 'MainInitRequestExpiredOrClockRollback'
}
function Open-InitializeMainResult([string]$Path) {
 Assert-FreshInitPath $Path|Out-Null;Assert-FreshInitNoReparse $Path
 [IO.File]::Open($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
}
if($LibraryOnly){return}
Import-InitializeMainLibrary
Assert-FreshInit ($PSVersionTable.PSVersion.Major -ge 7 -and $env:COMPUTERNAME -ine 'NOTE-SERVER') 'MainInitMainPowerShell7'
$e=Read-InitializeMainPrepared $PreparedEvidencePath $PreparedEvidenceSha256;$body=New-InitializeMainRemote $e;$encoded=ConvertTo-InitializeMainEncoded $body
Assert-InitializeMainFresh $e ([DateTime]::UtcNow)
$reservation=Open-InitializeMainResult $OutputPath
try {
# No retry. The remote private evidence reservation is the frozen NOTE wrapper's responsibility.
$networkArgs=@('-i',"$env:USERPROFILE/.ssh/id_ed25519_startertown_note",'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','h2005@192.168.0.12','powershell','-NoProfile','-NonInteractive','-EncodedCommand',$encoded)
Assert-InitializeMainFresh $e ([DateTime]::UtcNow)
$record=Invoke-FreshInitOwnedController "$env:WINDIR/System32/OpenSSH/ssh.exe" $networkArgs 1230
$body=$null;$encoded=$null;$networkArgs=$null
$public=[ordered]@{status=$record.status;preparedEvidenceSha256=$PreparedEvidenceSha256;noteSpecSha256=$e.specSha256;requestId=$e.spec.RequestId;mainBudgetSeconds=1230;elapsedSeconds=$record.elapsedSeconds;forcedOwnedController=$record.forcedOwnedController;cleanupStatus='remote-target-and-utility-descendants-unknown';initializeRetry=0;gameHostForcedTermination=$false;sourceForcedTermination=$false;stage6Accepted=$false;stage7Accepted=$false;result=$record.result}
$bytes=[Text.Encoding]::UTF8.GetBytes(($public|ConvertTo-Json -Depth 7));$reservation.Write($bytes,0,$bytes.Length);$reservation.Flush()
} finally {$reservation.Dispose();$body=$null;$encoded=$null;$networkArgs=$null}
if($record.status -cne 'prepared-unstarted'){throw 'InitializeMainRejectedRetainUnknownRemoteState'}
$record.result|ConvertTo-Json -Compress|Write-Output
