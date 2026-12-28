[CmdletBinding()]
param([string]$PhaseEvidencePath,[string]$PhaseEvidenceSha256,[string]$ReviewedMainPath,[string]$ReviewedMainSha256,[string]$OutputDirectory,[switch]$LibraryOnly)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
function Assert-Replacement([bool]$Value){if(-not $Value){throw 'ReplacementInputBarrier'}}
function Assert-ReplacementFields($D,[string[]]$Fields){Assert-Replacement ((@($D.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (($Fields|Sort-Object)-join '|'))}
function Read-ReplacementPin([string]$Path,[string]$Hash){
 Assert-Replacement ($Hash -cmatch '\A[A-F0-9]{64}\z' -and $Hash -cne ('0'*64));$cursor=[IO.Path]::GetFullPath($Path)
 while($cursor){if(Test-Path -LiteralPath $cursor){Assert-Replacement (((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)-eq 0)};$cursor=[IO.Path]::GetDirectoryName($cursor)}
 $stream=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read);try{Assert-Replacement ($stream.Length -gt 0 -and $stream.Length -le 1048576);$bytes=[IO.BinaryReader]::new($stream).ReadBytes([int]$stream.Length);Assert-Replacement ($bytes.Length -eq $stream.Length -and $stream.ReadByte() -eq -1)}finally{$stream.Dispose()}
 $sha=[Security.Cryptography.SHA256]::Create();try{$actual=([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','')}finally{$sha.Dispose()};Assert-Replacement ($actual -ceq $Hash);,$bytes
}
function ConvertFrom-ReplacementJson([byte[]]$Bytes){$text=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes);if((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')){$text|ConvertFrom-Json -DateKind String}else{$text|ConvertFrom-Json}}
function Assert-ReplacementAliasProof($D){
 Assert-ReplacementFields $D @('status','observations','controllers','sourcePreservationEvidence','sourcePreservationSha256','sourcePreservationSameCut','historicalCauseConfirmed','crossAtomic','controllerSecondsEach','ownedCleanupSecondsEach','maximumControllers','maximumControllerBudgetSeconds','initializeRetried','writesOnNote','stage6Accepted','stage7Accepted')
 Assert-Replacement ($D.status -is [string] -and $D.status -ceq 'readonly-phase-observed' -and $D.initializeRetried -is [bool] -and -not $D.initializeRetried -and $D.writesOnNote -is [ValueType] -and $D.writesOnNote -eq 0 -and $D.sourcePreservationSameCut -is [bool] -and -not $D.sourcePreservationSameCut -and $D.crossAtomic -is [bool] -and -not $D.crossAtomic -and $D.sourcePreservationSha256 -ceq '303514F1933D44EC2010F32945E61811515B862BFAE02CFBB024BA99E4DAB272')
 Assert-Replacement (@($D.observations).Count -eq 1);$o=@($D.observations)[0]
 Assert-ReplacementFields $o @('part','phase','type','line','expired','withinWindow','subsetPassed','eligible','initializeRetried','writes')
 foreach($name in @('part','phase','type','line','writes')){Assert-Replacement (($o.$name -is [int] -or $o.$name -is [long]))}
 Assert-Replacement ($o.part -eq 1 -and $o.phase -eq 15 -and $o.type -eq 6 -and $o.line -ge 1 -and $o.line -le 10000 -and $o.writes -eq 0 -and $null -eq $o.expired -and $null -eq $o.withinWindow)
 foreach($name in @('subsetPassed','eligible','initializeRetried')){Assert-Replacement ($o.$name -is [bool] -and -not $o.$name)}
 Assert-Replacement ($D.stage6Accepted -is [bool] -and -not $D.stage6Accepted -and $D.stage7Accepted -is [bool] -and -not $D.stage7Accepted)
 Assert-Replacement ($D.historicalCauseConfirmed -is [bool] -and -not $D.historicalCauseConfirmed -and $D.sourcePreservationEvidence -ceq 'initialize-failure-readonly-v2/state-observation.json')
 foreach($pair in @(@('controllerSecondsEach',30),@('ownedCleanupSecondsEach',10),@('maximumControllers',2),@('maximumControllerBudgetSeconds',80),@('writesOnNote',0))){Assert-Replacement (($D.($pair[0]) -is [int] -or $D.($pair[0]) -is [long]) -and $D.($pair[0]) -eq $pair[1])}
 Assert-Replacement (@($D.controllers).Count -eq 1);$c=@($D.controllers)[0];Assert-ReplacementFields $c @('phase','ownerStarted','exitCode','completed','stdinClosed','nativeImageObserved')
 Assert-Replacement ($c.phase -ceq 'InitializeReadonlyPhase1' -and ($c.exitCode -is [int] -or $c.exitCode -is [long]) -and $c.exitCode -eq 0)
 foreach($name in @('ownerStarted','completed','stdinClosed','nativeImageObserved')){Assert-Replacement ($c.$name -is [bool] -and $c.$name)}
}
function Assert-ReplacementEntries([string[]]$Names){Assert-Replacement ($Names.Count -eq 1 -and $Names[0] -ceq 'initialize-spec-00b59825aaa44e06862cee8f7190bb33.json')}
function Assert-ReplacementPublishedEntries([string[]]$Names,[string]$NewName){
 Assert-Replacement ($NewName -cmatch '\Ainitialize-spec-[a-f0-9]{32}\.json\z' -and $NewName -cne 'initialize-spec-00b59825aaa44e06862cee8f7190bb33.json' -and $Names.Count -eq 2)
 $expected=[string[]]@('initialize-spec-00b59825aaa44e06862cee8f7190bb33.json',$NewName);$actual=[string[]]$Names.Clone();[Array]::Sort($expected,[StringComparer]::Ordinal);[Array]::Sort($actual,[StringComparer]::Ordinal)
 Assert-Replacement ([StringComparer]::Ordinal.Equals($expected[0],$actual[0]) -and [StringComparer]::Ordinal.Equals($expected[1],$actual[1]))
}
function New-ReplacementExecuteBody([string]$TransferRoot,[string]$Hash){
 Assert-Replacement ($TransferRoot -cmatch '\AC:\\Users\\h2005\\SeamlessMMO-rini-[a-f0-9]{32}\z' -and $Hash -cmatch '\A[A-F0-9]{64}\z')
 $text=@'
$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false);try{
$root='__ROOT__';$file=Join-Path $root 'preparer.ps1';$wrapper='C:\Users\h2005\SeamlessMMO-stage5\incoming-freshdiagnostic-55cefaab6c3a47ee9a549102c3321e65\operations\Invoke-FreshDiagnosticInitializeBounded.ps1'
foreach($path in @($wrapper,$file)){$cursor=$path;while($cursor){if(Test-Path -LiteralPath $cursor){if((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Reparse'}};$cursor=[IO.Path]::GetDirectoryName($cursor)}}
if((Get-FileHash -LiteralPath $wrapper).Hash -cne '09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79'){throw 'WrapperPin'}
. $wrapper -LibraryOnly
$owner=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
Assert-FreshInit ($env:COMPUTERNAME -ceq 'NOTE-SERVER') 'NoteOnly';Assert-FreshInitPrivateFile $wrapper $owner;Assert-FreshInitPrivateFile $file $owner
$entries=@(Get-ChildItem -LiteralPath $root -Force);Assert-FreshInit ($entries.Count -eq 1 -and $entries[0].Name -ceq 'preparer.ps1' -and -not $entries[0].PSIsContainer) 'OnePublicFile'
$bytes=Get-FreshInitBytes $file 65536;Assert-FreshInit ((Get-FreshInitHash $bytes) -ceq '__HASH__') 'PreparerPin'
& ([scriptblock]::Create([Text.UTF8Encoding]::new($false,$true).GetString($bytes)))
}catch{exit 1}
'@
 $text=$text.Replace('__ROOT__',$TransferRoot).Replace('__HASH__',$Hash);Assert-Replacement (54+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($text)).Length -le 7800);$text
}
function New-ReplacementPreparer([string]$PhaseHash,[string]$MainHash){
 Assert-Replacement ($PhaseHash -cmatch '\A[A-F0-9]{64}\z' -and $MainHash -cmatch '\A[A-F0-9]{64}\z')
 $path='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\prepare-initialize-input-remote.ps1'
 $bytes=Read-ReplacementPin $path 'B2D4C11C2B10642F4A97BB988D582A951627CFA8C6D6C90EAE10D1374794C522';$body=[Text.Encoding]::UTF8.GetString($bytes)
 $anchor="$"+'now=[DateTime]::UtcNow;'
 Assert-Replacement ($body.Contains($anchor))
 $gate=@'
$oldPath=Join-Path $op 'initialize-spec-00b59825aaa44e06862cee8f7190bb33.json'
$oldHash='9A3C151211AB252666BB4B139CDE22E6B599C171AF174ACF3951668988C140C4'
$entries=@(Get-ChildItem -LiteralPath $op -Force)
Assert-FreshInit ($entries.Count -eq 1 -and $entries[0].Name -ceq 'initialize-spec-00b59825aaa44e06862cee8f7190bb33.json' -and -not $entries[0].PSIsContainer) 'OldSpecOnly'
Assert-FreshInitPrivateFile $oldPath $sid
$old=Read-FreshInitSpec $oldPath $oldHash
 Assert-FreshInit ($old.OwnerSid -ceq $sid -and $old.RequestId -ceq '00b59825aaa44e06862cee8f7190bb33' -and $old.TargetId -ceq '55cefaab6c3a47ee9a549102c3321e65' -and $old.EvidencePath -ceq (Join-Path $op 'initialize-00b59825aaa44e06862cee8f7190bb33.json')) 'OldSpecBinding'
Assert-FreshInit (-not(Test-Path -LiteralPath $old.EvidencePath)) 'NoOldEvidence'
Assert-FreshInit ([DateTime]::UtcNow -gt [DateTime]::ParseExact($old.StartNotAfterUtc,'o',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind)) 'OldRequestExpired'
Assert-FreshInitNewTarget $old.TargetRoot
Assert-FreshInit (@(Get-ChildItem -LiteralPath $runtime -Force -File | Where-Object {$_.Extension -in @('.ps1','.cs')}).Count -eq 14) 'Runtime14'
'@
 $body=$body.Replace($anchor,$gate+"`n"+$anchor)
 $anchor='$path=Join-Path $op '
 $index=$body.IndexOf($anchor);Assert-Replacement ($index -gt 0)
 $before=@'
Assert-FreshInit ((Get-FreshInitHash (Get-FreshInitBytes $source)) -ceq '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA') 'SourceBeforePublish'
Assert-FreshInitPrivateFile $source $sid
$currentSource=[Text.Encoding]::UTF8.GetString((Get-FreshInitBytes $source))|ConvertFrom-Json
Assert-FreshInit ($currentSource.ownerSid -ceq $sid) 'SourceCurrentOwner'
Assert-FreshInit ((Get-FreshInitHash (Get-FreshInitBytes $oldPath)) -ceq $oldHash) 'OldSpecStillPinned'
Assert-FreshInitPrivateFile $oldPath $sid
Assert-FreshInit (@(Get-ChildItem -LiteralPath $op -Force).Count -eq 1 -and -not(Test-Path -LiteralPath $old.EvidencePath)) 'OldStateStillBound'
Assert-FreshInitNewTarget $spec.TargetRoot
$now=[DateTime]::UtcNow;$spec.CreatedUtc=$now.ToString('o');$spec.StartNotAfterUtc=$now.AddMinutes(30).ToString('o')
Assert-FreshInitSpec ([pscustomobject]$spec)
'@
 $body=$body.Insert($index,$before+"`n")
 $post=@'
Assert-FreshInitPrivateFile $source $sid
$sourceAfter=Get-FreshInitBytes $source
Assert-FreshInit ((Get-FreshInitHash $sourceAfter) -ceq '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA') 'PostSourcePin'
$sourceAfterDoc=[Text.Encoding]::UTF8.GetString($sourceAfter)|ConvertFrom-Json
Assert-FreshInit ($sourceAfterDoc.ownerSid -is [string] -and $sourceAfterDoc.ownerSid -ceq $sid) 'PostSourceOwner'
Assert-FreshInitPrivateFile $source $sid
Assert-FreshInitPrivateFile $oldPath $sid
$oldAfter=Read-FreshInitSpec $oldPath $oldHash
Assert-FreshInit ($oldAfter.OwnerSid -is [string] -and $oldAfter.OwnerSid -ceq $sid -and ($oldAfter|ConvertTo-Json -Compress) -ceq ($old|ConvertTo-Json -Compress)) 'PostOldSpecUnchanged'
Assert-FreshInitPrivateFile $oldPath $sid
$postEntries=@(Get-ChildItem -LiteralPath $op -Force)
Assert-FreshInit ($postEntries.Count -eq 2 -and @($postEntries|Where-Object {$_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)}).Count -eq 0) 'PostExactTwoFiles'
$actualNames=[string[]]@($postEntries.Name);$expectedNames=[string[]]@([IO.Path]::GetFileName($oldPath),[IO.Path]::GetFileName($path));[Array]::Sort($actualNames,[StringComparer]::Ordinal);[Array]::Sort($expectedNames,[StringComparer]::Ordinal)
Assert-FreshInit ([StringComparer]::Ordinal.Equals($actualNames[0],$expectedNames[0]) -and [StringComparer]::Ordinal.Equals($actualNames[1],$expectedNames[1])) 'PostOrdinalNames'
Assert-FreshInitNoReparse $op;Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath $op) $sid
Assert-FreshInit (-not(Test-Path -LiteralPath $old.EvidencePath) -and -not(Test-Path -LiteralPath $spec.EvidencePath)) 'PostBothEvidenceAbsent'
Assert-FreshInitNewTarget $spec.TargetRoot
Assert-FreshInitPrivateFile $path $sid
$publishedAfter=Read-FreshInitSpec $path $hash
Assert-FreshInit (($publishedAfter|ConvertTo-Json -Compress) -ceq (([pscustomobject]$spec)|ConvertTo-Json -Compress)) 'PostNewPrivate22'
Assert-FreshInitPrivateFile $path $sid
'@
 $anchor='$public=[ordered]@';Assert-Replacement ($body.Contains($anchor));$body=$body.Replace($anchor,$post+"`n"+$anchor)
 # Keep the original22/newpublic7 shape; bind all old fixed fields to the validated candidate.
 $body=$body.Replace('Assert-FreshInitSpec ([pscustomobject]$spec)',"Assert-FreshInitSpec ([pscustomobject]`$spec);foreach(`$name in @(`$spec.Keys)){if(`$name -notin @('RequestId','CreatedUtc','StartNotAfterUtc','EvidencePath')){Assert-FreshInit (`$old.`$name -ceq `$spec[`$name]) 'OldExactBinding'}}")
 $body="# Replacement admission: phaseSHA=$PhaseHash reviewedMainSHA=$MainHash`n# NextInitializeAttemptOrdinal=2;ActualInitializeAttemptsObservedBefore=1;NextRequestReason=ReviewedAliasFix;AutomaticRetry=false;OldRequestRetried=false;SourcePreservationSameCut=false`n"+$body
 Assert-Replacement ($body -notmatch '\bsal\b|Set-Alias|Get-.*Secret|DPAPI|GZip|StandardInput|Docker')
 $body
}
if($LibraryOnly){return}
Assert-Replacement ($PhaseEvidencePath -ceq 'P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\initialize-phase-actual-v1\phase-result.json' -and $PhaseEvidenceSha256 -ceq '05A455144C41493F4661E31F56662BE87CF8CBAE2B6BB46248FD3F0C0C038E34' -and $ReviewedMainPath -ceq (Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticInitializeMainR3.ps1') -and $ReviewedMainSha256 -ceq 'D3D826549550F1EB04E30B7877E5BB58299A6F879EA00DF2867926E3913E75AD')
$phase=ConvertFrom-ReplacementJson (Read-ReplacementPin $PhaseEvidencePath $PhaseEvidenceSha256);Assert-ReplacementAliasProof $phase
[void](Read-ReplacementPin $ReviewedMainPath $ReviewedMainSha256)
$sourceEvidence='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\initialize-failure-readonly-v2\state-observation.json';$sourceProof=ConvertFrom-ReplacementJson (Read-ReplacementPin $sourceEvidence '303514F1933D44EC2010F32945E61811515B862BFAE02CFBB024BA99E4DAB272')
Assert-Replacement ($sourceProof.crossAtomic -is [bool] -and -not $sourceProof.crossAtomic -and $sourceProof.initializeRetried -is [bool] -and -not $sourceProof.initializeRetried)
foreach($name in @('inputBinding','externalObservation','evidenceObservation')){$d=$sourceProof.$name;foreach($n in @('targetExists','sourceUnchanged','sourceOwnerBound')){Assert-Replacement ($d.$n -is [bool])};Assert-Replacement (-not $d.targetExists -and $d.sourceUnchanged -and $d.sourceOwnerBound -and $d.writes -eq 0)}
Assert-Replacement ($sourceProof.inputBinding.specPinned -is [bool] -and $sourceProof.inputBinding.specPinned -and $sourceProof.inputBinding.specOwnerBound -is [bool] -and $sourceProof.inputBinding.specOwnerBound -and $sourceProof.inputBinding.specFields -eq 22 -and $sourceProof.externalObservation.externalCount -eq 1 -and $sourceProof.evidenceObservation.evidenceExists -is [bool] -and -not $sourceProof.evidenceObservation.evidenceExists)
$wrapper=Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticInitializeBounded.ps1';[void](Read-ReplacementPin $wrapper '09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79');. $wrapper -LibraryOnly
$owner=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;foreach($path in @($PhaseEvidencePath,$sourceEvidence)){Assert-FreshInitPrivateFile $path $owner}
$body=New-ReplacementPreparer $PhaseEvidenceSha256 $ReviewedMainSha256
$tokens=$errors=$null;[void][Management.Automation.Language.Parser]::ParseInput($body,[ref]$tokens,[ref]$errors);Assert-Replacement ($errors.Count -eq 0)
Assert-Replacement ($OutputDirectory -ceq 'P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\replacement-initialize-input-candidate\prepared-r2' -and -not(Test-Path -LiteralPath $OutputDirectory));Assert-FreshInitNoReparse $OutputDirectory
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$acl=New-Object Security.AccessControl.DirectorySecurity;$ownerId=New-Object Security.Principal.SecurityIdentifier($owner);$acl.SetOwner($ownerId);$acl.SetAccessRuleProtection($true,$false)
foreach($id in @($ownerId,(New-Object Security.Principal.SecurityIdentifier('S-1-5-18')))){$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($id,'FullControl','Allow')))}
Set-Acl -LiteralPath $OutputDirectory -AclObject $acl;Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath $OutputDirectory) $owner
function Write-ReplacementNew([string]$Name,[string]$Text){$p=Join-Path $OutputDirectory $Name;$b=[Text.UTF8Encoding]::new($false).GetBytes($Text);$f=[IO.File]::Open($p,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None);try{$f.Write($b,0,$b.Length);$f.Flush($true)}finally{$f.Dispose()};Protect-FreshInitNewEvidence $p $owner}
Write-ReplacementNew 'preparer.ps1' $body
$preparerHash=(Get-FileHash -LiteralPath (Join-Path $OutputDirectory 'preparer.ps1')).Hash;$transferRoot='C:\Users\h2005\SeamlessMMO-rini-'+[Guid]::NewGuid().ToString('N');$executeBody=New-ReplacementExecuteBody $transferRoot $preparerHash;Write-ReplacementNew 'execute-body.ps1' $executeBody
$record=[ordered]@{kind='ReplacementInitializeInputCandidate';phaseEvidenceSha256=$PhaseEvidenceSha256;reviewedMainSha256=$ReviewedMainSha256;preparerSha256=$preparerHash;transferRoot=$transferRoot;executeCommandChars=(54+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($executeBody)).Length);NextInitializeAttemptOrdinal=2;ActualInitializeAttemptsObservedBefore=1;NextRequestReason='ReviewedAliasFix';AutomaticRetry=$false;OldRequestRetried=$false;SourcePreservationSameCut=$false;noteExecuted=$false;initializeExecuted=$false;transportRequired=$true}
Write-ReplacementNew 'prepared.json' ($record|ConvertTo-Json -Depth 5);'Replacement candidate prepared locally; transport and actual association require review.'
