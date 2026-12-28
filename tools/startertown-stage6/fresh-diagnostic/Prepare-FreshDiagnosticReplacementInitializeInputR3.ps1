[CmdletBinding()]
param([string]$PrecallEvidencePath,[string]$PrecallEvidenceSha256,[string]$ReviewedMainSha256,[string]$RequestedTransferRoot,[string]$OutputDirectory,[switch]$LibraryOnly)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
function Assert-ReplacementR3([bool]$Value){if(-not $Value){throw 'ReplacementR3Barrier'}}
function Read-ReplacementR3Pin([string]$Path,[string]$Hash){
 Assert-ReplacementR3 ($Hash -cmatch '\A[A-F0-9]{64}\z' -and [IO.Path]::GetFullPath($Path) -ceq $Path)
 $cursor=$Path;while($cursor){if(Test-Path -LiteralPath $cursor){Assert-ReplacementR3 (((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)-eq 0)};$cursor=[IO.Path]::GetDirectoryName($cursor)}
 $stream=[IO.File]::Open($Path,3,1,1);try{Assert-ReplacementR3 ($stream.Length -gt 0 -and $stream.Length -le 1048576);$bytes=([IO.BinaryReader]::new($stream)).ReadBytes([int]$stream.Length);Assert-ReplacementR3 ($bytes.Length -eq $stream.Length -and $stream.ReadByte()-eq-1)}finally{$stream.Dispose()}
 $sha=[Security.Cryptography.SHA256]::Create();try{Assert-ReplacementR3 (([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','') -ceq $Hash)}finally{$sha.Dispose()};,$bytes
}
function Assert-ReplacementR3Root([string]$Root){Assert-ReplacementR3 ($Root -cmatch '\AC:\\Users\\h2005\\SeamlessMMO-rini-[a-f0-9]{32}\z' -and $Root -cne 'C:\Users\h2005\SeamlessMMO-rini-4a88d45272094e409712cef87c5d36cd')}
function Assert-ReplacementR3Names([string[]]$Names,[string]$NewName){
 $expected=[string[]]@('initialize-spec-00b59825aaa44e06862cee8f7190bb33.json','initialize-spec-d4cda914b3674acba18751084b95cee6.json')
 if($NewName){Assert-ReplacementR3 ($NewName -cmatch '\Ainitialize-spec-[a-f0-9]{32}\.json\z' -and $NewName -cnotin $expected);$expected+=$NewName}
 $set=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal);Assert-ReplacementR3 ($Names.Count -eq $expected.Count);foreach($n in $Names){Assert-ReplacementR3 ($set.Add($n))};Assert-ReplacementR3 ($set.SetEquals([string[]]$expected))
}
function New-ReplacementR3Preparer([string]$Root){
 Assert-ReplacementR3Root $Root
 $body=@'
param([string]$ExpectedPreparerSha256)
$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)
try{
$newRoot='__ROOT__';$currentPreparationOwner=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
function Read-PreparationBootstrap([string]$Path,[string]$Pin){
 $cursor=$Path;while($cursor){if(Test-Path -LiteralPath $cursor){if((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'PreparationReparse'}};$cursor=[IO.Path]::GetDirectoryName($cursor)}
 foreach($p in @($Path,[IO.Path]::GetDirectoryName($Path))){$a=Get-Acl -LiteralPath $p;if($a.GetOwner([Security.Principal.SecurityIdentifier]).Value-cne$currentPreparationOwner-or-not$a.AreAccessRulesProtected-or@($a.Access).Count-ne2){throw 'PreparationAcl'};$ids=@();foreach($r in $a.Access){if($r.IsInherited-or$r.AccessControlType-ne'Allow'-or$r.FileSystemRights-ne2032127){throw 'PreparationAcl'};$ids+=$r.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value};[Array]::Sort($ids,[StringComparer]::Ordinal);$expected=[string[]]@($currentPreparationOwner,'S-1-5-18');[Array]::Sort($expected,[StringComparer]::Ordinal);if(($ids-join'|')-cne($expected-join'|')){throw 'PreparationAcl'}}
 $stream=[IO.File]::Open($Path,3,1,1);try{if($stream.Length-le0-or$stream.Length-gt1048576){throw 'PreparationBounds'};$value=([IO.BinaryReader]::new($stream)).ReadBytes([int]$stream.Length);if($value.Length-ne$stream.Length-or$stream.ReadByte()-ne-1){throw 'PreparationRead'}}finally{$stream.Dispose()};$sha=[Security.Cryptography.SHA256]::Create();try{if(([BitConverter]::ToString($sha.ComputeHash($value))).Replace('-','')-cne$Pin){throw 'PreparationPin'}}finally{$sha.Dispose()};,$value
}
$incoming='C:\Users\h2005\SeamlessMMO-stage5\incoming-freshdiagnostic-55cefaab6c3a47ee9a549102c3321e65';$operations=Join-Path $incoming 'operations'
$legacyWrapper=Join-Path $operations 'Invoke-FreshDiagnosticInitializeBounded.ps1'
$legacyBytes=Read-PreparationBootstrap $legacyWrapper '09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79'
. ([scriptblock]::Create([Text.UTF8Encoding]::new($false,$true).GetString($legacyBytes))) -LibraryOnly
$legacyReadSpec=(Get-Command Read-FreshInitSpec -CommandType Function).ScriptBlock
$newWrapper=Join-Path $newRoot 'Invoke-FreshDiagnosticInitializeBoundedUtc.ps1';$newWrapperHash='7D04ED287FD53D3BCB61E926B4D9D80F59644D4770E6BBD76A4DAF9C55F527A6'
$control=Join-Path $newRoot 'Invoke-FreshDiagnosticControlBounded.ps1';$controlHash='CA6297F5F3CD443971248840E23DAD1E1F939809B00F258B546E4702F8332D51'
$newWrapperBytes=Read-PreparationBootstrap $newWrapper $newWrapperHash
[void](Read-PreparationBootstrap $control $controlHash)
$sid=$currentPreparationOwner;$op='C:\Users\h2005\SeamlessMMO-stage6-operations-55cefaab6c3a47ee9a549102c3321e65';$source='C:\Users\h2005\SeamlessMMO-stage5\state\runtime.json'
$runtime=Join-Path $incoming 'runtime9-v2';$inventory=Join-Path $incoming 'runtime-candidate-inventory.json'
$oldIds=@('00b59825aaa44e06862cee8f7190bb33','d4cda914b3674acba18751084b95cee6');$oldHashes=@('9A3C151211AB252666BB4B139CDE22E6B599C171AF174ACF3951668988C140C4','0EE75514ED6C6DC8268AF3FDDA0F941008C7EE081AB9BE2A6484324580B4F253');$oldSpecs=@()
function Assert-PreparationState([string]$PublishedPath,[string]$PublishedHash){
 Assert-FreshInit ($env:COMPUTERNAME -ceq 'NOTE-SERVER') 'PreparationNote'
 Assert-FreshInitNoReparse $op;Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath $op) $sid
 $sourceBytes=Read-PreparationBootstrap $source '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA';$doc=[Text.UTF8Encoding]::new($false,$true).GetString($sourceBytes)|ConvertFrom-Json
 Assert-FreshInit ($doc.ownerSid -is [string] -and $doc.ownerSid -ceq $sid) 'PreparationSourceOwner'
 $entries=@(Get-ChildItem -LiteralPath $op -Force);$expected=[string[]]@($oldIds|ForEach-Object{'initialize-spec-'+$_+'.json'});if($PublishedPath){$expected+=[IO.Path]::GetFileName($PublishedPath)}
 Assert-FreshInit ($entries.Count-eq$expected.Count -and @($entries|Where-Object{$_.PSIsContainer-or($_.Attributes-band[IO.FileAttributes]::ReparsePoint)}).Count-eq0) 'PreparationEntries'
 $actual=[string[]]@($entries.Name);[Array]::Sort($actual,[StringComparer]::Ordinal);[Array]::Sort($expected,[StringComparer]::Ordinal);Assert-FreshInit (($actual-join'|')-ceq($expected-join'|')) 'PreparationOrdinal'
 for($i=0;$i-lt2;$i++){$oldPath=Join-Path $op ('initialize-spec-'+$oldIds[$i]+'.json');Assert-FreshInitPrivateFile $oldPath $sid;$oldDoc=& $legacyReadSpec $oldPath $oldHashes[$i]
  Assert-FreshInit ($oldDoc.OwnerSid-ceq$sid-and$oldDoc.RequestId-ceq$oldIds[$i]-and$oldDoc.WrapperPath-ceq$legacyWrapper-and$oldDoc.WrapperSha256-ceq'09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79'-and$oldDoc.EvidencePath-ceq(Join-Path $op ('initialize-'+$oldIds[$i]+'.json'))) 'PreparationOldBinding'
  Assert-FreshInit (-not(Test-Path -LiteralPath $oldDoc.EvidencePath)) 'PreparationNoOldEvidence';Assert-FreshInitNewTarget $oldDoc.TargetRoot
  Assert-FreshInit ([DateTime]::UtcNow-gt[DateTime]::ParseExact($oldDoc.StartNotAfterUtc,'o',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()) 'PreparationOldExpired'
  if($oldSpecs.Count-eq2){Assert-FreshInit (($oldDoc|ConvertTo-Json -Compress)-ceq($oldSpecs[$i]|ConvertTo-Json -Compress)) 'PreparationOldUnchanged'}
 }
 Assert-FreshInitInventory $runtime $inventory '8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20';Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath $runtime) $sid
 Assert-FreshInit (@(Get-ChildItem -LiteralPath $runtime -Force -File|Where-Object{$_.Extension-in@('.ps1','.cs')}).Count-eq14) 'PreparationRuntime14'
 foreach($file in Get-ChildItem -LiteralPath $runtime -Force -File){Assert-FreshInitPrivateFile $file.FullName $sid}
 foreach($pair in @(@((Join-Path $operations 'fresh-diagnostic-actual-target-plan.json'),'FC652E9A52977433DCD2FCF9E61E9E50EB28E3BEE0961FE1ACF65F74806CB65B'),@((Join-Path $operations 'fresh-diagnostic-release-binding.json'),'37F1BFA7D66F0CFE045B3F4FF8E5184EA747686379E823E309BDF8A98826E84B'))){[void](Read-PreparationBootstrap $pair[0] $pair[1])}
 $publicInventoryBytes=Read-PreparationBootstrap (Join-Path $operations 'public-operations-inventory.json') 'A02BDF0AA911AC89FE2B602705260D322750F8E962E5C669F41C439ABFE1BB20'
 $publicInventory=[Text.UTF8Encoding]::new($false,$true).GetString($publicInventoryBytes)|ConvertFrom-Json
 Assert-FreshInit ($publicInventory.schemaVersion-eq1-and$publicInventory.kind-ceq'PublicDiagnosticOperationsInventory'-and@($publicInventory.files).Count-eq7) 'PreparationPublicInventory'
 foreach($pin in $publicInventory.files){Assert-FreshInit ($pin.name-is[string]-and$pin.name-cmatch'\A[A-Za-z0-9._-]+\z'-and$pin.sha256-is[string]-and$pin.sha256-cmatch'\A[A-F0-9]{64}\z') 'PreparationPublicPin';[void](Read-PreparationBootstrap (Join-Path $operations $pin.name) $pin.sha256)}
 Assert-FreshInitNoReparse $newRoot;Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath $newRoot) $sid
 $packEntries=@(Get-ChildItem -LiteralPath $newRoot -Force);Assert-FreshInit ($packEntries.Count-eq3-and@($packEntries|Where-Object{$_.PSIsContainer}).Count-eq0) 'PreparationPackCount'
 $packActual=[string[]]@($packEntries.Name);$packExpected=[string[]]@('preparer.ps1','Invoke-FreshDiagnosticInitializeBoundedUtc.ps1','Invoke-FreshDiagnosticControlBounded.ps1');[Array]::Sort($packActual,[StringComparer]::Ordinal);[Array]::Sort($packExpected,[StringComparer]::Ordinal);Assert-FreshInit (($packActual-join'|')-ceq($packExpected-join'|')) 'PreparationPackOrdinal'
 foreach($packFile in $packEntries){Assert-FreshInitPrivateFile $packFile.FullName $sid}
 Assert-FreshInit ($ExpectedPreparerSha256-cmatch'\A[A-F0-9]{64}\z') 'PreparationSelfPin';[void](Read-PreparationBootstrap (Join-Path $newRoot 'preparer.ps1') $ExpectedPreparerSha256)
 [void](Read-PreparationBootstrap $legacyWrapper '09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79');[void](Read-PreparationBootstrap $newWrapper $newWrapperHash);[void](Read-PreparationBootstrap $control $controlHash)
 if($PublishedPath){Assert-FreshInitPrivateFile $PublishedPath $sid;$published=Read-FreshInitSpec $PublishedPath $PublishedHash;Assert-FreshInit (($published|ConvertTo-Json -Compress)-ceq(([pscustomobject]$spec|ConvertTo-Json -Compress))) 'PreparationPublished22';Assert-FreshInit (-not(Test-Path -LiteralPath $published.EvidencePath)) 'PreparationNoNewEvidence';Assert-FreshInitNewTarget $published.TargetRoot}
 $sourceFinalBytes=Read-PreparationBootstrap $source '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA';$sourceFinal=[Text.UTF8Encoding]::new($false,$true).GetString($sourceFinalBytes)|ConvertFrom-Json;Assert-FreshInit ($sourceFinal.ownerSid-is[string]-and$sourceFinal.ownerSid-ceq$sid) 'PreparationSourceFinalOwner'
}
Assert-PreparationState '' ''
foreach($id in $oldIds){$index=[Array]::IndexOf($oldIds,$id);$oldSpecs+=,(& $legacyReadSpec (Join-Path $op ('initialize-spec-'+$id+'.json')) $oldHashes[$index])}
foreach($name in $oldSpecs[0].PSObject.Properties.Name){if($name-cnotin@('RequestId','CreatedUtc','StartNotAfterUtc','EvidencePath')){Assert-FreshInit ($oldSpecs[0].$name-ceq$oldSpecs[1].$name) 'PreparationOldCommon'}}
. ([scriptblock]::Create([Text.UTF8Encoding]::new($false,$true).GetString($newWrapperBytes))) -LibraryOnly
$request=[Guid]::NewGuid().ToString('N');Assert-FreshInit ($request-cnotin$oldIds) 'PreparationNewRequest'
$spec=[ordered]@{};foreach($property in $oldSpecs[0].PSObject.Properties){$spec[$property.Name]=$property.Value}
$spec.RequestId=$request;$spec.WrapperPath=$newWrapper;$spec.WrapperSha256=$newWrapperHash;$spec.EvidencePath=Join-Path $op ('initialize-'+$request+'.json')
Assert-PreparationState '' ''
$now=[DateTime]::UtcNow;$spec.CreatedUtc=$now.ToString('o');$spec.StartNotAfterUtc=$now.AddMinutes(30).ToString('o');Assert-FreshInitSpec ([pscustomobject]$spec)
 foreach($name in $spec.Keys){if($name-cnotin@('RequestId','CreatedUtc','StartNotAfterUtc','EvidencePath','WrapperPath','WrapperSha256')){foreach($oldSpec in $oldSpecs){Assert-FreshInit ($spec[$name]-ceq$oldSpec.$name) 'PreparationRemaining16'}}}
 Assert-FreshInit ($spec.RequestId-cnotin$oldIds-and$spec.WrapperPath-ceq$newWrapper-and$spec.WrapperSha256-ceq$newWrapperHash-and$spec.EvidencePath-ceq(Join-Path $op ('initialize-'+$request+'.json'))) 'PreparationNewSixBinding'
$path=Join-Path $op ('initialize-spec-'+$request+'.json');$bytes=[Text.UTF8Encoding]::new($false).GetBytes(($spec|ConvertTo-Json -Depth 5));$stream=[IO.File]::Open($path,1,2,0)
try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()};Protect-FreshInitNewEvidence $path $sid;$hash=Get-FreshInitHash (Get-FreshInitBytes $path)
Assert-PreparationState $path $hash
$redacted=[ordered]@{};foreach($p in ([pscustomobject]$spec).PSObject.Properties){if($p.Name-cne'OwnerSid'){$redacted[$p.Name]=$p.Value}}
[ordered]@{status='initialize-input-prepared-unexecuted';specPath=$path;specSha256=$hash;ownerSidExactCurrentAndSource=$true;exact22FieldCount=22;spec=$redacted;initializeExecuted=$false}|ConvertTo-Json -Depth 6 -Compress
}catch{exit 1}
'@
 $body=$body.Replace('__ROOT__',$Root);$tokens=$errors=$null;[void][Management.Automation.Language.Parser]::ParseInput($body,[ref]$tokens,[ref]$errors);Assert-ReplacementR3 ($errors.Count-eq0);$body
}
function New-ReplacementR3ExecuteBody([string]$Root,[string]$Hash){
 Assert-ReplacementR3Root $Root;Assert-ReplacementR3 ($Hash-cmatch'\A[A-F0-9]{64}\z')
 $factoryPath=Join-Path $PSScriptRoot 'Prepare-FreshDiagnosticReplacementInitializeInputR2.ps1';$factoryBytes=Read-ReplacementR3Pin $factoryPath '75E0685B71B1DAB6FCFB635BC5581058E62261CBA88956792A104FB3986C7988'
 $tokens=$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($factoryBytes),[ref]$tokens,[ref]$errors);Assert-ReplacementR3 ($errors.Count-eq0)
 foreach($name in @('Assert-Replacement','New-ReplacementExecuteBody')){$nodes=@($ast.EndBlock.Statements|Where-Object{$_-is[Management.Automation.Language.FunctionDefinitionAst]-and$_.Name-ceq$name});Assert-ReplacementR3 ($nodes.Count-eq1);. ([scriptblock]::Create($nodes[0].Extent.Text))}
 # Original thin executor keeps its full private/bootstrap gates. Pack count is now three.
 $body=New-ReplacementExecuteBody $Root $Hash
 $body=$body.Replace("`$entries.Count -eq 1 -and `$entries[0].Name -ceq 'preparer.ps1' -and -not `$entries[0].PSIsContainer","`$entries.Count -eq 3 -and @(`$entries|Where-Object{`$_.PSIsContainer}).Count -eq 0 -and @(`$entries|Where-Object Name -CEQ 'preparer.ps1').Count -eq 1")
 $body=$body.Replace("& ([scriptblock]::Create([Text.UTF8Encoding]::new(`$false,`$true).GetString(`$bytes)))","& ([scriptblock]::Create([Text.UTF8Encoding]::new(`$false,`$true).GetString(`$bytes))) -ExpectedPreparerSha256 '$Hash'")
 Assert-ReplacementR3 (54+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body)).Length-le7800);$body
}
if($LibraryOnly){return}
Assert-ReplacementR3 ($PrecallEvidencePath-ceq'P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\initialize-precall-diagnostic-actual-r4\precall-result.json'-and$PrecallEvidenceSha256-ceq'395CD87357C3B89DEBFEB40C0DC7A4508F914953B3B60D2990D3E92500E9F5E5')
$proofBytes=Read-ReplacementR3Pin $PrecallEvidencePath $PrecallEvidenceSha256;$proof=[Text.Encoding]::UTF8.GetString($proofBytes)|ConvertFrom-Json
Assert-ReplacementR3 ($proof.status-ceq'readonly-precall-observed'-and$proof.automaticRetry-is[bool]-and-not$proof.automaticRetry-and$proof.initializeInvoked-is[bool]-and-not$proof.initializeInvoked-and$proof.writesOnNote-eq0-and$proof.crossAtomic-is[bool]-and-not$proof.crossAtomic)
Assert-ReplacementR3 (@($proof.observations).Count-eq2);foreach($o in $proof.observations){Assert-ReplacementR3 ($o.passed-is[bool]-and$o.passed-and$o.targetExists-is[bool]-and-not$o.targetExists-and$o.externalEvidenceExists-is[bool]-and-not$o.externalEvidenceExists-and$o.initializeInvoked-is[bool]-and-not$o.initializeInvoked-and$o.writes-eq0)};Assert-ReplacementR3 ($proof.observations[1].sourceMatch-is[bool]-and$proof.observations[1].sourceMatch)
Assert-ReplacementR3 ($ReviewedMainSha256-ceq'5241B99F455BB00431FAD365FF5DCC4F96E10F4EF500519836084067E5CC1B4B');[void](Read-ReplacementR3Pin (Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticInitializeMainR4.ps1') $ReviewedMainSha256)
Assert-ReplacementR3Root $RequestedTransferRoot
$base='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\replacement-initialize-input-candidate\prepared-r3-';Assert-ReplacementR3 ($OutputDirectory-cmatch('\A'+[regex]::Escape($base)+'[a-f0-9]{32}\z')-and-not(Test-Path -LiteralPath $OutputDirectory))
$localWrapper=Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticInitializeBounded.ps1';[void](Read-ReplacementR3Pin $localWrapper '09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79');. $localWrapper -LibraryOnly
$owner=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;Assert-FreshInitPrivateFile $PrecallEvidencePath $owner;Assert-FreshInitNoReparse $OutputDirectory;[void][IO.Directory]::CreateDirectory($OutputDirectory)
$acl=New-Object Security.AccessControl.DirectorySecurity;$id=New-Object Security.Principal.SecurityIdentifier($owner);$acl.SetOwner($id);$acl.SetAccessRuleProtection($true,$false);foreach($i in @($id,(New-Object Security.Principal.SecurityIdentifier('S-1-5-18')))){$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($i,'FullControl','Allow')))};Set-Acl -LiteralPath $OutputDirectory -AclObject $acl
function Write-ReplacementR3New([string]$Name,[byte[]]$Bytes){$p=Join-Path $OutputDirectory $Name;$f=[IO.File]::Open($p,1,2,0);try{$f.Write($Bytes,0,$Bytes.Length);$f.Flush($true)}finally{$f.Dispose()};Protect-FreshInitNewEvidence $p $owner}
$preparer=New-ReplacementR3Preparer $RequestedTransferRoot;Write-ReplacementR3New 'preparer.ps1' ([Text.UTF8Encoding]::new($false).GetBytes($preparer));$publicHash=(Get-FileHash -LiteralPath (Join-Path $OutputDirectory 'preparer.ps1')).Hash
$execute=New-ReplacementR3ExecuteBody $RequestedTransferRoot $publicHash;Write-ReplacementR3New 'execute-body.ps1' ([Text.UTF8Encoding]::new($false).GetBytes($execute))
$record=[ordered]@{kind='ReplacementInitializeInputCandidate';precallEvidenceSha256=$PrecallEvidenceSha256;reviewedMainSha256=$ReviewedMainSha256;preparerSha256=$publicHash;transferRoot=$RequestedTransferRoot;executeBodySha256=(Get-FileHash -LiteralPath (Join-Path $OutputDirectory 'execute-body.ps1')).Hash;executeCommandChars=(54+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($execute)).Length);wrapperSha256='7D04ED287FD53D3BCB61E926B4D9D80F59644D4770E6BBD76A4DAF9C55F527A6';controlSha256='CA6297F5F3CD443971248840E23DAD1E1F939809B00F258B546E4702F8332D51';NextInitializeAttemptOrdinal=3;ActualInitializeAttemptsObservedBefore=2;AutomaticRetry=$false;OldRequestRetried=$false;SourcePreservationSameCut=$false;noteExecuted=$false;initializeExecuted=$false;transportRequired=$true}
Write-ReplacementR3New 'prepared.json' ([Text.UTF8Encoding]::new($false).GetBytes(($record|ConvertTo-Json -Depth 5)));'Replacement R3 prepared locally; NOTE execution requires separate review.'
