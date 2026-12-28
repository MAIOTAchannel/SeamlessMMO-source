[CmdletBinding()]
param([ValidateSet('Prepare','Stage')][string]$Action='Prepare',[string]$PublicPreparerPath,[string]$PublicPreparerSha256,[string]$OutputDirectory,[string]$RequestedTransferRoot,[string]$ReviewedSelfSha256,[string]$ReviewedMapSha256,[switch]$LibraryOnly)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
function Read-ReplacementTransportPin([string]$Path,[string]$Hash){
 if($Hash -cnotmatch '\A[A-F0-9]{64}\z' -or $Path -notmatch '\A[A-Z]:[\\/]' -or $Path -match '[\x00-\x1F*?\[\]]'){throw 'ReplacementTransportInput'}
 $cursor=[IO.Path]::GetFullPath($Path);while($cursor){if(Test-Path -LiteralPath $cursor){if(((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)-ne 0){throw 'ReplacementTransportReparse'}};$cursor=[IO.Path]::GetDirectoryName($cursor)}
 $f=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read);try{if($f.Length -lt 1 -or $f.Length -gt 8388608){throw 'ReplacementTransportSize'};$reader=New-Object IO.BinaryReader($f);$bytes=$reader.ReadBytes([int]$f.Length);if($bytes.Length -ne $f.Length){throw 'ReplacementTransportRead'}}finally{$f.Dispose()}
 $sha=[Security.Cryptography.SHA256]::Create();try{$actual=([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','')}finally{$sha.Dispose()};if($actual -cne $Hash){throw 'ReplacementTransportPin'};,$bytes
}
function Import-ReplacementTransportLibraries {
 $remoteBytes=Read-ReplacementTransportPin (Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicRemoteR7.ps1') '49805F5E453BA2E744AEE27FCD30D5A6C4FFEAE25CA4C5298CC642247AE78C46'
 $controllerBytes=Read-ReplacementTransportPin (Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicIncomingR9.ps1') 'E0E11EB632BAF005AC6FEA32060A8AAC5F1F28D9F2423CC5BDFFD9C95D6BD2DF'
 $tokens=$null;$errors=$null;$script:replacementRemoteAst=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($remoteBytes),[ref]$tokens,[ref]$errors);if($errors.Count){throw 'ReplacementTransportLibrarySyntax'}
 foreach($node in @($replacementRemoteAst.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst]},$false))){. ([scriptblock]::Create($node.Extent.Text));Set-Item ('Function:script:'+$node.Name) (Get-Item ('Function:'+$node.Name)).ScriptBlock}
 $ast=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($controllerBytes),[ref]$tokens,[ref]$errors);if($errors.Count){throw 'ReplacementTransportControllerSyntax'};$nodes=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Invoke-OwnedPublicController'},$false));Assert-Stage ($nodes.Count -eq 1);. ([scriptblock]::Create($nodes[0].Extent.Text));Set-Item 'Function:script:Invoke-OwnedPublicController' (Get-Item 'Function:Invoke-OwnedPublicController').ScriptBlock
}
function ConvertTo-ReplacementTransportEncoded([string]$Body){$e=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Body));Assert-Stage (('powershell -NoProfile -NonInteractive -EncodedCommand '+$e).Length -le 7800);$e}
function Get-ReplacementTransportCommon([string[]]$Names){
 $nodes=@($replacementRemoteAst.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -cin $Names},$false));Assert-Stage ($nodes.Count -eq $Names.Count)
 $text=($nodes.Extent.Text -join "`n")
 # Explicit enum numeric equivalents only; function names and variable scopes remain intact.
 $text=$text.Replace('[Security.AccessControl.FileSystemRights]::FullControl','2032127').Replace('[Security.AccessControl.InheritanceFlags]::None','0').Replace('[Security.AccessControl.PropagationFlags]::None','0').Replace('[Security.AccessControl.AccessControlType]::Allow','0').Replace("[Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'",'3').Replace('[IO.FileAttributes]::ReparsePoint','1024').Replace('[IO.FileMode]::Open','3').Replace('[IO.FileAccess]::Read','1').Replace('[IO.FileShare]::Read','1').Replace('-LiteralPath','-Lit').Replace(" -eq 'Allow'",' -eq 0')
 # Alias only call sites; the trusted function definition/name remains unchanged.
 $text=$text.Replace('Assert-Stage (','ST (')
 (($text -split '\r?\n'|ForEach-Object{$_.Trim()})-join "`n")
}
function Read-ReplacementTransportJson([byte[]]$Bytes){$raw=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes);$keys=@([regex]::Matches($raw,'"([^"\\]*)"\s*:')|ForEach-Object{$_.Groups[1].Value});Assert-Stage (@($keys|Select-Object -Unique).Count -eq $keys.Count);if((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')){$raw|ConvertFrom-Json -DateKind String}else{$raw|ConvertFrom-Json}}
function Assert-ReplacementPreparedObject($Element,[string[]]$Names){
 Assert-Stage ($Element.ValueKind -eq [System.Text.Json.JsonValueKind]::Object)
 $allowed=[Collections.Generic.HashSet[string]]::new([string[]]$Names,[StringComparer]::Ordinal);$seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
 foreach($property in $Element.EnumerateObject()){Assert-Stage ($allowed.Contains($property.Name) -and $seen.Add($property.Name))}
 Assert-Stage ($seen.SetEquals($allowed))
}
function Read-ReplacementPreparedJson([byte[]]$Bytes){
 Assert-Stage ($PSVersionTable.PSVersion.Major -ge 7 -and $Bytes.Length -gt 0 -and $Bytes.Length -le 65536)
 $raw=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes)
 # Property spellings are canonical and unescaped; arrays retain their object boundary.
 foreach($match in [regex]::Matches($raw,'"((?:\\.|[^"\\])*)"\s*:')){Assert-Stage (-not $match.Groups[1].Value.Contains('\'))}
 $document=[System.Text.Json.JsonDocument]::Parse($raw)
 try{
  $root=$document.RootElement;Assert-ReplacementPreparedObject $root @('selfSha256','mapSha256','publicSha256','fileCount','controllerCalls','seriesBudgetSeconds','bodies','noteOperations','dataOnly')
  $value=[ordered]@{}
  foreach($name in @('selfSha256','mapSha256','publicSha256')){$element=$root.GetProperty($name);Assert-Stage ($element.ValueKind -eq [System.Text.Json.JsonValueKind]::String);$text=$element.GetString();Assert-Stage ($text -cmatch '\A[A-F0-9]{64}\z');$value[$name]=$text}
  foreach($pair in @(@('fileCount',3),@('controllerCalls',7),@('seriesBudgetSeconds',910),@('noteOperations',0))){$element=$root.GetProperty($pair[0]);$number=[long]0;Assert-Stage ($element.ValueKind -eq [System.Text.Json.JsonValueKind]::Number -and $element.TryGetInt64([ref]$number) -and $number -eq $pair[1]);$value[$pair[0]]=$number}
  $flag=$root.GetProperty('dataOnly');Assert-Stage ($flag.ValueKind -eq [System.Text.Json.JsonValueKind]::True);$value.dataOnly=$true
  $array=$root.GetProperty('bodies');Assert-Stage ($array.ValueKind -eq [System.Text.Json.JsonValueKind]::Array -and $array.GetArrayLength() -eq 6)
  $phases=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal);$rows=@()
  foreach($row in $array.EnumerateArray()){
   Assert-ReplacementPreparedObject $row @('phase','sha256','actualCommandChars');$phase=$row.GetProperty('phase');$hash=$row.GetProperty('sha256');$chars=$row.GetProperty('actualCommandChars');$length=[long]0
   Assert-Stage ($phase.ValueKind -eq [System.Text.Json.JsonValueKind]::String -and $hash.ValueKind -eq [System.Text.Json.JsonValueKind]::String -and $chars.ValueKind -eq [System.Text.Json.JsonValueKind]::Number -and $chars.TryGetInt64([ref]$length) -and $length -ge 54 -and $length -le 7800)
   $name=$phase.GetString();$pin=$hash.GetString();Assert-Stage ($name -cin @('Create','EmptyCheck','ProtectPreparer','ProtectWrapper','ProtectControl','VerifyAll') -and $phases.Add($name) -and $pin -cmatch '\A[A-F0-9]{64}\z');$rows+=,[pscustomobject]@{phase=$name;sha256=$pin;actualCommandChars=$length}
  }
  $value.bodies=[object[]]$rows;[pscustomobject]$value
 }finally{$document.Dispose();$raw=$null}
}
function New-ReplacementTransportBody([string]$Phase,[string]$Root,[string]$Hash){
 Assert-Stage ($Root-cmatch'\AC:\\Users\\h2005\\SeamlessMMO-rini-[a-f0-9]{32}\z'-and$Hash-cmatch'\A[A-F0-9]{64}\z'-and$Phase-cin@('Create','EmptyCheck','ProtectPreparer','ProtectWrapper','ProtectControl','VerifyAll'))
 $protect=$Phase.StartsWith('Protect',[StringComparison]::Ordinal)
 $names=@('Assert-Stage','Assert-StagePath','Assert-StagePrivateAcl');if($Phase-ceq'Create'-or$protect){$names+='Protect-StageNewPath'}
 $body='$ErrorActionPreference="Stop";Set-StrictMode -Version Latest;'+(Get-ReplacementTransportCommon $names)+';sal ST (Get-Item Function:Assert-Stage).Name;$u=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$root='''+$Root+''';[void](Assert-StagePath $root);ST ($env:COMPUTERNAME-ceq''NOTE-SERVER'');'
 if($Phase-ceq'Create'){
  $native=@($replacementRemoteAst.FindAll({param($n)$n-is[Management.Automation.Language.CommandAst]-and$n.GetCommandName()-ceq'Add-Type'-and$n.Extent.Text.Contains('namespace PublicFileStaging')},$true));Assert-Stage ($native.Count-eq1-and(Get-StageHash ([Text.Encoding]::UTF8.GetBytes($native[0].Extent.Text)))-ceq'80A285BE56BFA8646267B09ABD50F532830299FDC00DEB6071B33C04AC7DAF4D')
  $body+=$native[0].Extent.Text+';ST (-not(Test-Path -Lit $root));ST ([PublicFileStaging.Native]::CreateDirectory($root,[IntPtr]::Zero));Protect-StageNewPath $root $u;ST (@(Get-ChildItem -Lit $root -Force).Count-eq0);'
 }else{
  $body+='Assert-StagePrivateAcl $root $u;$entries=@(Get-ChildItem -Lit $root -Force);'
  if($Phase-ceq'EmptyCheck'){$body+='ST ($entries.Count-eq0);'}else{
   $rows=@(@('preparer.ps1',$Hash),@('Invoke-FreshDiagnosticInitializeBoundedUtc.ps1','7D04ED287FD53D3BCB61E926B4D9D80F59644D4770E6BBD76A4DAF9C55F527A6'),@('Invoke-FreshDiagnosticControlBounded.ps1','CA6297F5F3CD443971248840E23DAD1E1F939809B00F258B546E4702F8332D51'))
   $allNames="@('preparer.ps1','Invoke-FreshDiagnosticInitializeBoundedUtc.ps1','Invoke-FreshDiagnosticControlBounded.ps1')"
   if($protect){$body+='ST ($entries.Count-eq3);foreach($entry in $entries){ST (-not$entry.PSIsContainer);[void](Assert-StagePath $entry.FullName)};'}else{$body+='$set=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal);ST ($entries.Count-eq3);foreach($entry in $entries){ST (-not$entry.PSIsContainer-and$set.Add($entry.Name));[void](Assert-StagePath $entry.FullName)};ST ($set.SetEquals([string[]]'+$allNames+'));'}
   if($protect){$index=@('ProtectPreparer','ProtectWrapper','ProtectControl').IndexOf($Phase);$rows=@(,$rows[$index])}
   $literals=@();foreach($row in $rows){$digest=[byte[]](0..31|ForEach-Object{[Convert]::ToByte($row[1].Substring($_*2,2),16)});$literals+="@('"+$row[0]+"','"+[Convert]::ToBase64String($digest)+"')"}
   $rowPrefix=if($protect){','}else{''};$body+='$pins=@('+$rowPrefix+($literals-join',')+');foreach($pin in $pins){$file=Join-Path $root $pin[0];'
   if($protect){$body+='Protect-StageNewPath $file $u;'}else{$body+='Assert-StagePrivateAcl $file $u;'}
   $body+='$f=[IO.File]::Open($file,3,1,1);try{ST ($f.Length-gt0-and$f.Length-le1048576);$bytes=([IO.BinaryReader]::new($f)).ReadBytes([int]$f.Length);ST ($bytes.Length-eq$f.Length-and$f.ReadByte()-eq-1)}finally{$f.Dispose()};$sha=[Security.Cryptography.SHA256]::Create();try{ST ([Convert]::ToBase64String($sha.ComputeHash($bytes))-ceq$pin[1])}finally{$sha.Dispose()}};ST (@(Get-ChildItem -Lit $root -Force).Count-eq3);'
  }
 }
 $body+='[Console]::Write(''{"phase":"'+$Phase+'","verified":true}'');'
 $body=$body.Replace('Assert-Stage (','ST (').Replace("throw 'Public staging invariant failed.'",'throw').Replace('Set-StrictMode -Version Latest;','Set-StrictMode -Vers Latest;')
 # Remove only spaces immediately beside explicit operators; names, typed parameters, and scopes are unchanged.
 foreach($operator in @('-eq','-ceq','-and','-notmatch','-not','-band','-gt')){$body=$body.Replace(' '+$operator+' ',$operator)}
 $body
}
function Assert-ReplacementTransportMap($Map,[string]$Path,[string]$Hash){
 Assert-StageFields $Map @('schemaVersion','kind','nonce','transferRoot','publicPath','publicSha256');Assert-Stage (($Map.schemaVersion-is[int]-or$Map.schemaVersion-is[long])-and$Map.schemaVersion-eq1-and$Map.kind-is[string]-and$Map.kind-ceq'ReplacementPreparerPublicTransfer'-and$Map.nonce-is[string]-and$Map.nonce-cmatch'\A[a-f0-9]{32}\z'-and$Map.transferRoot-is[string]-and$Map.transferRoot-ceq('C:\Users\h2005\SeamlessMMO-rini-'+$Map.nonce)-and$Map.publicPath-is[string]-and$Map.publicPath-ceq$Path-and$Map.publicSha256-is[string]-and$Map.publicSha256-ceq$Hash)
}
if($LibraryOnly){return}
if($Action-ceq'Stage'){if(-not[string]::IsNullOrEmpty($RequestedTransferRoot)){throw 'ReplacementTransportOverride'};[void](Read-ReplacementTransportPin $PSCommandPath $ReviewedSelfSha256)}
Import-ReplacementTransportLibraries
Assert-Stage ($PSVersionTable.PSVersion.Major-ge7-and$env:COMPUTERNAME-ine'NOTE-SERVER')
Assert-Stage ($PublicPreparerPath-is[string]-and$PublicPreparerPath-cmatch'\AP:\\UnityProjects\\SeamlessMMO\\outputs\\startertown-zone-stage6-20261001\\replacement-initialize-input-candidate\\prepared-r3-[a-f0-9]{32}\\preparer\.ps1\z'-and$PublicPreparerSha256-is[string]-and$PublicPreparerSha256-cmatch'\A[A-F0-9]{64}\z');
$allowedPublic='P:\UnityProjects\SeamlessMMO\outputs\';Assert-Stage ($PublicPreparerPath-is[string]-and$PublicPreparerPath.StartsWith($allowedPublic,[StringComparison]::Ordinal)-and$PublicPreparerPath.EndsWith('.ps1',[StringComparison]::Ordinal)-and[IO.Path]::GetFullPath($PublicPreparerPath)-ceq$PublicPreparerPath-and$PublicPreparerPath-notmatch'[\x00-\x1F*?\[\]]'-and$PublicPreparerSha256-cmatch'\A[A-F0-9]{64}\z')
$publicBytes=Read-ReplacementTransportPin $PublicPreparerPath $PublicPreparerSha256;Assert-Stage ($publicBytes.Length-le1048576)
$packSources=@(@('preparer.ps1',$PublicPreparerPath,$PublicPreparerSha256),@('Invoke-FreshDiagnosticInitializeBoundedUtc.ps1',(Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticInitializeBoundedUtc.ps1'),'7D04ED287FD53D3BCB61E926B4D9D80F59644D4770E6BBD76A4DAF9C55F527A6'),@('Invoke-FreshDiagnosticControlBounded.ps1',(Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticControlBounded.ps1'),'CA6297F5F3CD443971248840E23DAD1E1F939809B00F258B546E4702F8332D51'))
$localBase='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\replacement-preparer-public-transport-candidate\revision5\prepared-r5-';Assert-Stage ($OutputDirectory-cmatch('\A'+[regex]::Escape($localBase)+'[a-f0-9]{32}\z'))
$localOwner=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$mapPath=Join-Path $OutputDirectory 'map.json';$publicCopy=Join-Path $OutputDirectory 'preparer.ps1'
if($Action-ceq'Prepare'){
 Assert-Stage ($RequestedTransferRoot-is[string]-and$RequestedTransferRoot-cmatch'\AC:\\Users\\h2005\\SeamlessMMO-rini-[a-f0-9]{32}\z');$nonce=$RequestedTransferRoot.Substring($RequestedTransferRoot.Length-32);$map=[pscustomobject]@{schemaVersion=1;kind='ReplacementPreparerPublicTransfer';nonce=$nonce;transferRoot=$RequestedTransferRoot;publicPath=$PublicPreparerPath;publicSha256=$PublicPreparerSha256};Assert-ReplacementTransportMap $map $PublicPreparerPath $PublicPreparerSha256
 Assert-Stage (-not(Test-Path -Lit $OutputDirectory));[void](Assert-StagePath $OutputDirectory);[void][IO.Directory]::CreateDirectory($OutputDirectory);Protect-StageNewPath $OutputDirectory $localOwner;Write-StageNewFile $mapPath ([Text.Encoding]::UTF8.GetBytes(($map|ConvertTo-Json -Compress))) $localOwner
 foreach($packSource in $packSources){$packBytes=Read-ReplacementTransportPin $packSource[1] $packSource[2];Write-StageNewFile (Join-Path $OutputDirectory $packSource[0]) $packBytes $localOwner}
}else{Assert-StagePrivateAcl $OutputDirectory $localOwner;Assert-StagePrivateAcl $mapPath $localOwner;$map=Read-ReplacementTransportJson (Read-ReplacementTransportPin $mapPath $ReviewedMapSha256);Assert-ReplacementTransportMap $map $PublicPreparerPath $PublicPreparerSha256;Assert-StagePrivateAcl $publicCopy $localOwner;[void](Read-ReplacementTransportPin $publicCopy $PublicPreparerSha256)}
$bodies=[ordered]@{};foreach($phase in @('Create','EmptyCheck','ProtectPreparer','ProtectWrapper','ProtectControl','VerifyAll')){$body=New-ReplacementTransportBody $phase $map.transferRoot $PublicPreparerSha256;$encoded=ConvertTo-ReplacementTransportEncoded $body;$tokens=$null;$errors=$null;[void][Management.Automation.Language.Parser]::ParseInput($body,[ref]$tokens,[ref]$errors);Assert-Stage ($errors.Count-eq0);$bodies[$phase]=[pscustomobject]@{encoded=$encoded;sha256=(Get-StageHash ([Text.Encoding]::UTF8.GetBytes($body)));actualCommandChars=('powershell -NoProfile -NonInteractive -EncodedCommand '+$encoded).Length}}
$preparedPath=Join-Path $OutputDirectory 'prepared.json'
if($Action-ceq'Prepare'){$prepared=[pscustomobject]@{selfSha256=(Get-FileHash -Lit $PSCommandPath).Hash;mapSha256=(Get-StageHash ([IO.File]::ReadAllBytes($mapPath)));publicSha256=$PublicPreparerSha256;fileCount=3;controllerCalls=7;seriesBudgetSeconds=910;bodies=@($bodies.Keys|ForEach-Object{[pscustomobject]@{phase=$_;sha256=$bodies[$_].sha256;actualCommandChars=$bodies[$_].actualCommandChars}});noteOperations=0;dataOnly=$true};Write-StageNewFile $preparedPath ([Text.Encoding]::UTF8.GetBytes(($prepared|ConvertTo-Json -Depth 5))) $localOwner;'Public replacement preparer prepared locally; no NOTE execution.';return}
Assert-StagePrivateAcl $preparedPath $localOwner;$prepared=Read-ReplacementPreparedJson (Read-StagePinnedPublicSnapshot $preparedPath (Get-StageHash ([IO.File]::ReadAllBytes($preparedPath))) $localOwner 65536)
Assert-StageFields $prepared @('selfSha256','mapSha256','publicSha256','fileCount','controllerCalls','seriesBudgetSeconds','bodies','noteOperations','dataOnly');Assert-Stage ($prepared.selfSha256-ceq$ReviewedSelfSha256-and$prepared.mapSha256-ceq$ReviewedMapSha256-and$prepared.publicSha256-ceq$PublicPreparerSha256-and$prepared.fileCount-eq3-and$prepared.controllerCalls-eq7-and$prepared.seriesBudgetSeconds-eq910-and$prepared.bodies-is[array]-and$prepared.bodies.Count-eq6-and$prepared.noteOperations-eq0-and$prepared.dataOnly-is[bool]-and$prepared.dataOnly)
foreach($phase in $bodies.Keys){$row=@($prepared.bodies|Where-Object phase -CEQ $phase);Assert-Stage ($row.Count-eq1-and$row[0].sha256-ceq$bodies[$phase].sha256-and$row[0].actualCommandChars-eq$bodies[$phase].actualCommandChars)}
Write-StageNewFile (Join-Path $OutputDirectory 'run-once.json') ([Text.Encoding]::UTF8.GetBytes('{"attempted":true,"retryAllowed":false}')) $localOwner
$script:controllerResults=New-Object Collections.Generic.List[object];$seriesWatch=[Diagnostics.Stopwatch]::StartNew();$script:controllerCalls=0;$phase='Create';$status='failed-unknown-partial'
$networkArgs=@('-i',(Join-Path $env:USERPROFILE '.ssh/id_ed25519_startertown_note'),'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=10','-o','ServerAliveInterval=5','-o','ServerAliveCountMax=2')
function Invoke-ReplacementTransportController([string]$Name,[string]$Exe,[string[]]$Arguments){Assert-Stage ($seriesWatch.Elapsed.TotalSeconds+130-le910-and$script:controllerCalls-lt7);$script:controllerCalls++;Invoke-OwnedPublicController $Name $Exe $Arguments}
function Invoke-ReplacementTransportRemote([string]$Phase){$raw=Invoke-ReplacementTransportController $Phase (Join-Path $env:WINDIR 'System32/OpenSSH/ssh.exe') ($networkArgs+@('h2005@192.168.0.12','powershell','-NoProfile','-NonInteractive','-EncodedCommand',$bodies[$Phase].encoded));$dto=Read-ReplacementTransportJson ([Text.Encoding]::UTF8.GetBytes($raw));Assert-StageFields $dto @('phase','verified');Assert-Stage ($dto.phase-is[string]-and$dto.phase-ceq$Phase-and$dto.verified-is[bool]-and$dto.verified)}
try{
 foreach($phase in @('Create','EmptyCheck')){Invoke-ReplacementTransportRemote $phase}
 $phase='SCP';$copyHandles=New-Object Collections.Generic.List[object];$copyPaths=@();try{
  foreach($packSource in $packSources){$copy=Join-Path $OutputDirectory $packSource[0];$copyHandles.Add([IO.File]::Open($copy,3,1,1));Assert-StagePrivateAcl $copy $localOwner;[void](Read-ReplacementTransportPin $copy $packSource[2]);$copyPaths+=$copy}
  $raw=Invoke-ReplacementTransportController 'SCP' (Join-Path $env:WINDIR 'System32/OpenSSH/scp.exe') ($networkArgs+$copyPaths+@('h2005@192.168.0.12:'+($map.transferRoot.Replace('\','/')+'/')));Assert-Stage ([string]::IsNullOrWhiteSpace($raw))
  foreach($packSource in $packSources){[void](Read-ReplacementTransportPin (Join-Path $OutputDirectory $packSource[0]) $packSource[2])}
 }finally{foreach($copyHandle in $copyHandles){$copyHandle.Dispose()}}
 foreach($phase in @('ProtectPreparer','ProtectWrapper','ProtectControl','VerifyAll')){Invoke-ReplacementTransportRemote $phase};Assert-Stage ($controllerCalls-eq7-and$seriesWatch.Elapsed.TotalSeconds-le910);$status='replacement-preparer-public-staged-unexecuted'
}catch{$status='failed-unknown-partial'}finally{$result=[pscustomobject]@{status=$status;transferRoot=$map.transferRoot;publicSha256=$PublicPreparerSha256;expectedFileCount=3;verifiedFileCount=$(if($status-ceq'replacement-preparer-public-staged-unexecuted'){3}else{$null});controllerCalls=$controllerCalls;seriesBudgetSeconds=910;elapsedSeconds=$seriesWatch.Elapsed.TotalSeconds;remoteResidualState='Unknown';retryAttempted=$false;preparerExecuted=$false;initializeExecuted=$false;copyNoSourceWrite=$true;sourceUnchanged=$null;stage6Accepted=$false;stage7Accepted=$false};Write-StageNewFile (Join-Path $OutputDirectory 'result.json') ([Text.Encoding]::UTF8.GetBytes(($result|ConvertTo-Json -Compress))) $localOwner;Write-StageNewFile (Join-Path $OutputDirectory 'controllers.json') ([Text.Encoding]::UTF8.GetBytes(($controllerResults.ToArray()|ConvertTo-Json -Depth 5))) $localOwner}
if($status-cne'replacement-preparer-public-staged-unexecuted'){throw 'Public replacement transfer failed; retain partial state. No retry.'};'Replacement public file staged; preparer unexecuted.'
