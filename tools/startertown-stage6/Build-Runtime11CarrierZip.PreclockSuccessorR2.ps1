[CmdletBinding()]
param(
 [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$ReviewedSelfSha256,
 [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$GenerationResultSha256,
 [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$GenerationPolicySha256,
 [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$OwnedGeneratedGateSha256
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if($env:COMPUTERNAME -cne 'MAIN' -or $PSVersionTable.PSVersion.Major -ne 7){throw 'Runtime11CarrierMainOnly'}
$base='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001'
$request='4274a69eed484733a303afd8c49346a8'
$generated=Join-Path $base ('runtime11-newnamespace-formal-adoption-impl-r4-fullbridge-candidate\runtime11-root-authorization-generated-'+$request)
$out=Join-Path $base ('runtime11-carrier-zip-'+$request)
$producer=Join-Path $base 'runtime11-note-contractaligned-r1-candidate\formal-code3\Prepare-Runtime11FormalSpec.ContractAlignedR1.Final.ps1'
$producerPin='31D22B8552D09C921376A3CED14CB85DC356EFE416A96CB475E11156983FFE44'
$control=Join-Path $base 'runtime11-bootstrap-admission-impl-r3-candidate\Invoke-FreshDiagnosticControlBounded-R10.ps1'
$controlPin='89B8B8A7EE9DC05CACBAC0D093B99470C1CD6BFF87FFEBBE3BE37BB6BDB354B7'
$verifier=Join-Path $base 'runtime11-newnamespace-formal-adoption-impl-r13-publication-candidate\Verify-Runtime11GeneratedAuthorization.PreclockSuccessorR2.ps1'
$verifierPin='1F2D4C78291E1C55513A2E5CB7F8F8D476B8DAFABFB07516B684F58C9467C2AB'
$held=[Collections.Generic.List[object]]::new()
function Assert([bool]$v,[string]$c){if(-not$v){throw ('Runtime11Carrier'+$c)}}
function Exact($a,$b,[string]$c){Assert ($a -ceq $b) $c}
function Hash([byte[]]$b){[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($b))}
function PrivateCarrier([string]$path,[bool]$parent=$true){
 Assert ([IO.Path]::GetFullPath($path)-ceq$path) 'CanonicalPath'
 for($c=$path;$c;$c=[IO.Path]::GetDirectoryName($c)){Assert (-not((Get-Item -LiteralPath $c -Force).Attributes-band1024)) 'Reparse'}
 $owner=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
 $paths=if($parent){@($path,[IO.Path]::GetDirectoryName($path))}else{@($path)}
 foreach($p in $paths){
  $a=Get-Acl -LiteralPath $p
  Assert ($a.AreAccessRulesProtected-and$a.GetOwner([Security.Principal.SecurityIdentifier]).Value-ceq$owner-and@($a.Access).Count-eq2) 'Acl'
  $ids=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  foreach($r in $a.Access){Assert (-not$r.IsInherited-and$r.AccessControlType-eq'Allow'-and$r.FileSystemRights-eq2032127-and$ids.Add($r.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value)) 'AclRule'}
  Assert ($ids.SetEquals([string[]]@($owner,'S-1-5-18'))) 'AclIds'
 }
}
function Hold([string]$path,[string]$pin,[long]$max=16777216){
 Assert ($pin-cmatch'\A[A-F0-9]{64}\z'-and$pin-cne('0'*64)) 'Input'
 PrivateCarrier $path
 $s=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read);$registered=$false
 try{
  Assert ($s.Length-ge1-and$s.Length-le$max) 'Bounds'
  Exact (Get-FileHash -InputStream $s).Hash $pin 'Pin'
  $s.Position=0
  $held.Add([pscustomobject]@{path=$path;pin=$pin;length=[long]$s.Length;stream=$s})
  $registered=$true
  return $s
 }finally{if(-not$registered){$s.Dispose()}}
}
function Bytes([IO.Stream]$s){$s.Position=0;$b=[byte[]]::new([int]$s.Length);$n=0;while($n -lt $b.Length){$got=$s.Read($b,$n,$b.Length-$n);Assert ($got -gt 0) 'ShortRead';$n+=$got};$s.Position=0;,$b}
function CloseHeld(){
 $okay=$true
 foreach($r in $held){try{if($r.stream.Length-ne$r.length){$okay=$false}}catch{$okay=$false}}
 foreach($r in $held){try{
  $r.stream.Position=0
  if((Get-FileHash -InputStream $r.stream).Hash-cne$r.pin){$okay=$false}
  PrivateCarrier $r.path
 }catch{$okay=$false}}
 foreach($r in $held){try{$r.stream.Dispose()}catch{$okay=$false}}
 $held.Clear()
 Assert $okay 'FinalHeld'
}
function ProtectNew([string]$path){
 $item=Get-Item -LiteralPath $path -Force;$isDir=$item.PSIsContainer;$sections=[Security.AccessControl.AccessControlSections]::Access -bor [Security.AccessControl.AccessControlSections]::Owner
 $a=if($isDir){[IO.FileSystemAclExtensions]::GetAccessControl([IO.DirectoryInfo]$item,$sections)}else{[IO.FileSystemAclExtensions]::GetAccessControl([IO.FileInfo]$item,$sections)}
 $owner=[Security.Principal.WindowsIdentity]::GetCurrent().User;Assert ($a.GetOwner([Security.Principal.SecurityIdentifier]).Value -ceq $owner.Value) 'NewOwner'
 $a.SetAccessRuleProtection($true,$false);foreach($r in @($a.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier]))){[void]$a.RemoveAccessRuleSpecific($r)}
 $flags=if($isDir){[Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'}else{[Security.AccessControl.InheritanceFlags]::None}
 foreach($sid in @($owner,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'))){$a.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,[Security.AccessControl.FileSystemRights]::FullControl,$flags,[Security.AccessControl.PropagationFlags]::None,[Security.AccessControl.AccessControlType]::Allow))}
 if($isDir){[IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]$item,$a)}else{[IO.FileSystemAclExtensions]::SetAccessControl([IO.FileInfo]$item,$a)}
}
function NewInitialCarrierStream([string]$path,[bool]$readWrite=$false){
 Assert (-not(Test-Path -LiteralPath $path)) 'ExistingFileReject'
 PrivateCarrier ([IO.Path]::GetDirectoryName($path)) $false
 $u=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
 $sd=[Security.AccessControl.FileSecurity]::new()
 $sd.SetSecurityDescriptorSddlForm(('O:'+$u+'D:P(A;;FA;;;'+$u+')(A;;FA;;;SY)'))
 $rights=if($readWrite){[Security.AccessControl.FileSystemRights]::Read -bor [Security.AccessControl.FileSystemRights]::Write}else{[Security.AccessControl.FileSystemRights]::Write}
 $s=[IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($path),[IO.FileMode]::CreateNew,$rights,[IO.FileShare]::None,4096,[IO.FileOptions]::None,$sd)
 $accepted=$false
 try{PrivateCarrier $path;$accepted=$true;return $s}finally{if(-not$accepted){$s.Dispose()}}
}
function WriteNew([string]$path,[byte[]]$b){
 $s=NewInitialCarrierStream $path
 try{$s.Write($b,0,$b.Length);$s.Flush($true)}finally{$s.Dispose()}
 PrivateCarrier $path
 $pin=Hash $b
 Exact (Get-FileHash -LiteralPath $path).Hash $pin 'NewReadback'
 return $pin
}
function NewInitialCarrierDirectory([string]$path){
 Assert (-not(Test-Path -LiteralPath $path)) 'ExistingDirectoryReject'
 Assert ($path-ceq'P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\runtime11-carrier-zip-4274a69eed484733a303afd8c49346a8') 'FixedOutputDirectory'
 $corePath='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\runtime11-atomic-directory-owner-r1-candidate\PublicStageAtomicDirectory.core.ps1.txt'
 $sharedPath='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\runtime11-atomic-directory-owner-r1-candidate\PublicStageAtomicDirectory.shared.ps1'
 $c=Hold $corePath '85661C67D86D9289F7351E005CAC03B96A162748F19D27E27DEAEF156927672F' 2239
 $s=Hold $sharedPath 'DFDE7FAB3E9F67DEF9328A1601CDB8CD94FAC1A54483ACED3C340116902510DD' 4015
 $t=$null;$e=$null;$a=[Management.Automation.Language.Parser]::ParseInput([Text.UTF8Encoding]::new($false,$true).GetString((Bytes $s)),[ref]$t,[ref]$e)
 Assert (@($e).Count-eq0) 'DirectoryExportParser'
 $f=@($a.FindAll({param($n)$n-is[Management.Automation.Language.FunctionDefinitionAst]-and$n.Name-ceq'InitializeStageNative'},$true))
 Assert ($f.Count-eq1) 'DirectoryExport'
 . ([ScriptBlock]::Create($f[0].Extent.Text))
 InitializeStageNative
 $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
 function Need-Series([bool]$v,[string]$why){Assert $v $why}
 & ([ScriptBlock]::Create([Text.UTF8Encoding]::new($false,$true).GetString((Bytes $c))))
 PrivateCarrier $path $false
}
$result=$null;$failure=$null
try{
 Assert ($producerPin -cmatch '\A[A-F0-9]{64}\z' -and $verifierPin -cmatch '\A[A-F0-9]{64}\z' -and '7D3F66039307000EDDA027876370402B1CB12D6E15006D93BDC06D0977109CD1' -cmatch '\A[A-F0-9]{64}\z') 'DependencyFutureNoGo'
 [void](Hold $PSCommandPath $ReviewedSelfSha256)
 [void](Hold $verifier $verifierPin)
 $verified=@(& $verifier -SelfSha256 $verifierPin -GenerationResultSha256 $GenerationResultSha256 -GenerationPolicySha256 $GenerationPolicySha256 -OwnedGeneratedGateSha256 $OwnedGeneratedGateSha256)
 Assert ($verified.Count -eq 1 -and $verified[0] -is [string]) 'VerifierOutput'
 $verification=$verified[0]|ConvertFrom-Json
 Assert ($verification.kind -ceq 'Runtime11GenerationVerified' -and $verification.verified -is [bool] -and $verification.verified -and $verification.generationResultSha256 -ceq $GenerationResultSha256 -and $verification.outputCount -eq 28 -and -not $verification.operationalAccepted) 'GenerationVerified'
 $resultStream=Hold (Join-Path $generated 'generation-result.json') $GenerationResultSha256 131072
 $result=[Text.UTF8Encoding]::new($false,$true).GetString((Bytes $resultStream))|ConvertFrom-Json
 Assert ($result.kind -ceq 'Runtime11GeneratedAuthorizationLocal' -and $result.outputDirectory -ceq $generated -and $result.outputFiles.Count -eq 28 -and $result.formalRequestId -ceq $request) 'Result'
 $rows=[Collections.Generic.List[object]]::new();$seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
 foreach($row in $result.outputFiles){
  if($row.name -ceq 'stage-evidence.json'){continue}
  $name=if($row.name -ceq 'Invoke-FreshDiagnosticInitializeBoundedUtc-R11.ps1'){'rini/'+$row.name}else{'carrier/'+$row.name}
  Assert ($name -cmatch '^(carrier|rini)/[A-Za-z0-9./-]+$' -and $name -cnotmatch '\.\.' -and $seen.Add($name)) 'EntryName'
  $path=Join-Path $generated $row.name.Replace('/','\');$stream=Hold $path $row.sha256
  $rows.Add([pscustomobject]@{name=$name;sha256=$row.sha256;length=[long]$stream.Length;stream=$stream})
 }
 foreach($pair in @(@('rini/Prepare-Runtime11FormalSpec.ps1',$producer,$producerPin),@('rini/Invoke-FreshDiagnosticControlBounded-R10.ps1',$control,$controlPin))){
  Assert ($seen.Add($pair[0])) 'EntryDuplicate';$stream=Hold $pair[1] $pair[2];$rows.Add([pscustomobject]@{name=$pair[0];sha256=$pair[2];length=[long]$stream.Length;stream=$stream})
 }
 Assert ($rows.Count -eq 29 -and @($rows|Where-Object{$_.name -like 'carrier/*'}).Count -eq 26 -and @($rows|Where-Object{$_.name -like 'rini/*'}).Count -eq 3) 'EntryCount'
 $sum=0L;foreach($row in $rows){Assert ($row.length -ge 1 -and $row.length -le 16777216) 'FileBound';$sum+=$row.length};Assert ($sum -le 67108864) 'TotalBound'
 Assert (-not(Test-Path -LiteralPath $out)) 'AlreadyBuilt'
 NewInitialCarrierDirectory $out
 $manifest=[ordered]@{schemaVersion=1;kind='Runtime11PublicCarrierManifest';formalRequestId=$request;gateRequestId='ebc3206779c345a78f61149e2e88d15b';generationResultSha256=$GenerationResultSha256;generatorSha256='7D3F66039307000EDDA027876370402B1CB12D6E15006D93BDC06D0977109CD1';specProducerSha256=$producerPin;controlSha256=$controlPin;entries=@($rows|ForEach-Object{[ordered]@{name=$_.name;sha256=$_.sha256;length=$_.length}});fileCount=29;totalLength=$sum;sourceJsonRead=$false;initializeExecuted=$false;automaticRetry=$false}
 $manifestBytes=[Text.UTF8Encoding]::new($false).GetBytes(($manifest|ConvertTo-Json -Depth 8 -Compress));Assert ($manifestBytes.Length -le 16384) 'ManifestBound'
 $manifestPin=WriteNew (Join-Path $out 'manifest.json') $manifestBytes
 $manifestHeld=Hold (Join-Path $out 'manifest.json') $manifestPin 16384
 $zipPath=Join-Path $out 'carrier.zip';$zipStream=NewInitialCarrierStream $zipPath $true
 try{
  $archive=[IO.Compression.ZipArchive]::new($zipStream,[IO.Compression.ZipArchiveMode]::Create,$true,[Text.UTF8Encoding]::new($false))
  try{
   $stamp=[DateTimeOffset]::new(1980,1,1,0,0,0,[TimeSpan]::Zero)
   $all=@([pscustomobject]@{name='manifest.json';bytes=$manifestBytes})+@($rows|ForEach-Object{[pscustomobject]@{name=$_.name;bytes=(Bytes $_.stream)}})
   foreach($row in $all){$entry=$archive.CreateEntry($row.name,[IO.Compression.CompressionLevel]::NoCompression);$entry.LastWriteTime=$stamp;$target=$entry.Open();try{$target.Write($row.bytes,0,$row.bytes.Length)}finally{$target.Dispose()}}
  }finally{$archive.Dispose()}
  $zipStream.Flush($true)
 }finally{$zipStream.Dispose()}
 PrivateCarrier $zipPath
 $zipItem=Get-Item -LiteralPath $zipPath;Assert ($zipItem.Length -ge 1 -and $zipItem.Length -le 67108864) 'ZipBound'
 $zipPin=(Get-FileHash -LiteralPath $zipPath).Hash
 $zipRead=Hold $zipPath $zipPin 67108864
 $archive=[IO.Compression.ZipArchive]::new($zipRead,[IO.Compression.ZipArchiveMode]::Read,$true,[Text.UTF8Encoding]::new($false))
 try{Assert ($archive.Entries.Count -eq 30) 'ZipCount';$expected=@('manifest.json')+@($rows|ForEach-Object name);for($i=0;$i-lt30;$i++){Exact $archive.Entries[$i].FullName $expected[$i] 'ZipOrder';$stream=$archive.Entries[$i].Open();try{$memory=[IO.MemoryStream]::new();try{$stream.CopyTo($memory);$b=$memory.ToArray()}finally{$memory.Dispose()}}finally{$stream.Dispose()};$pin=if($i-eq0){$manifestPin}else{$rows[$i-1].sha256};Exact (Hash $b) $pin 'ZipEntryPin'}}finally{$archive.Dispose()}
 CloseHeld
 $output=[ordered]@{kind='Runtime11CarrierZipBuilt';formalRequestId=$request;generationResultSha256=$GenerationResultSha256;zipPath=$zipPath;zipSha256=$zipPin;manifestPath=(Join-Path $out 'manifest.json');manifestSha256=$manifestPin;entryCount=30;fileCount=29;totalLength=$sum;sourceJsonRead=$false;initializeExecuted=$false;nativeExecuted=$false;automaticRetry=$false;operationalAccepted=$false}
 $bytes=[Text.UTF8Encoding]::new($false).GetBytes(($output|ConvertTo-Json -Compress));[void](WriteNew (Join-Path $out 'result.json') $bytes)
 $output|ConvertTo-Json -Compress
}catch{$failure=$_.Exception.GetType().Name;throw 'Runtime11CarrierNoGo'}finally{if($held.Count -gt 0){try{CloseHeld}catch{throw 'Runtime11CarrierHeldUnknown'}}}
