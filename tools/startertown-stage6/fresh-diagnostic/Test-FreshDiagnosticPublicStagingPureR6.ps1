[CmdletBinding()]param([Parameter(Mandatory=$true)][string]$OutputPath)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.IO.Compression
$remote=Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicRemoteR6.ps1'
$t=$null;$e=$null;$ast=[Management.Automation.Language.Parser]::ParseFile($remote,[ref]$t,[ref]$e);if($e.Count){throw 'parse'}
. ([scriptblock]::Create((@($ast.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst]},$false)|ForEach-Object{$_.Extent.Text}) -join "`n")))
$results=New-Object Collections.Generic.List[object]
function Check([string]$Name,[scriptblock]$Body,[bool]$Reject=$false){$failed=$false;try{& $Body|Out-Null}catch{$failed=$true};if($failed -ne $Reject){throw ('Fixture failed: '+$Name)};$results.Add([pscustomobject]@{name=$Name;passed=$true})}
function Bytes($Object){,[Text.Encoding]::UTF8.GetBytes(($Object|ConvertTo-Json -Depth 10 -Compress))}
function Archive([string[]]$Names,[int]$Attributes=0,[int]$Length=3){$m=New-Object IO.MemoryStream;$z=New-Object IO.Compression.ZipArchive($m,[IO.Compression.ZipArchiveMode]::Create,$true);try{foreach($name in $Names){$entry=$z.CreateEntry($name);$entry.ExternalAttributes=$Attributes;$s=$entry.Open();try{$b=New-Object byte[] $Length;$s.Write($b,0,$b.Length)}finally{$s.Dispose()}}}finally{$z.Dispose()};$b=$m.ToArray();$m.Dispose();,$b}
$root='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001'
$ri=[IO.File]::ReadAllBytes((Join-Path $root 'fresh-diagnostic-runtime9-validation\revision2\runtime-candidate-inventory.json'))
$oi=[IO.File]::ReadAllBytes((Join-Path $root 'fresh-diagnostic-public-operations-inventory.json'))
$r=Assert-StageInventory $ri '8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20' 'RuntimeCandidateInventory' 14
$o=Assert-StageInventory $oi 'A02BDF0AA911AC89FE2B602705260D322750F8E962E5C669F41C439ABFE1BB20' 'PublicDiagnosticOperationsInventory' 7
Check 'reviewed-runtime14' {$b=[IO.File]::ReadAllBytes((Join-Path $root 'public-staging-validation\payload-r6\runtime9-v2.zip'));Read-StageArchive $b (Get-StageHash $b) $r.files}
Check 'reviewed-ops8' {$b=[IO.File]::ReadAllBytes((Join-Path $root 'fresh-diagnostic-public-operations-v1.zip'));Read-StageArchive $b '39DE6BD053A368E2D80D0016679CD01564954FEEC46350D15D882080C73EA9D2' (@($o.files)+@([pscustomobject]@{name='public-operations-inventory.json';sha256=(Get-StageHash $oi)}))}
$meta=Get-Content -LiteralPath (Join-Path $root 'fresh-diagnostic-source-public-metadata.json') -Raw|ConvertFrom-Json
Check 'actual-source7' {Assert-StageSourceCodeCount ([pscustomobject]@{runtimeFiles=$meta.sourceRuntimeFiles})}
Check 'source8-rejected' {Assert-StageSourceCodeCount ([pscustomobject]@{runtimeFiles=@(1,2,3,4,5,6,7,8)})} $true
Check 'wrong-inventory-hash' {Assert-StageInventory $ri ('0'*64) 'RuntimeCandidateInventory' 14} $true
Check 'wrong-kind' {Assert-StageInventory $ri (Get-StageHash $ri) 'Other' 14} $true
Check 'wrong-count' {Assert-StageInventory $ri (Get-StageHash $ri) 'RuntimeCandidateInventory' 15} $true
$pin=[pscustomobject]@{name='a.ps1';sha256=(Get-StageHash (New-Object byte[] 3))}
foreach($case in @(@{name='traversal';names=@('../a.ps1')},@{name='case-alias';names=@('a.ps1','A.ps1')},@{name='extra';names=@('a.ps1','b.ps1')},@{name='missing';names=@()},@{name='symlink';names=@('a.ps1');attrs=([int]40960 -shl 16)},@{name='reparse';names=@('a.ps1');attrs=1024},@{name='oversize';names=@('a.ps1');length=1048577})){
 $attr=0;$length=3;if($case.ContainsKey('attrs')){$attr=$case.attrs};if($case.ContainsKey('length')){$length=$case.length};$b=Archive $case.names $attr $length
 Check $case.name {Read-StageArchive $b (Get-StageHash $b) @($pin)} $true
}
$b=Archive @('a.ps1');Check 'wrong-zip-hash' {Read-StageArchive $b ('0'*64) @($pin)} $true
foreach($name in @('unknown-field','duplicate-alias','bad-pin','unsafe-name')){
 $doc=[pscustomobject]@{schemaVersion=1;kind='RuntimeCandidateInventory';files=@($pin)}
 switch($name){'unknown-field'{$doc|Add-Member extra 1};'duplicate-alias'{$doc.files=@($pin,[pscustomobject]@{name='A.ps1';sha256=$pin.sha256})};'bad-pin'{$doc.files=@([pscustomobject]@{name='a.ps1';sha256='bad'})};'unsafe-name'{$doc.files=@([pscustomobject]@{name='a/b.ps1';sha256=$pin.sha256})}}
 $b=Bytes $doc;Check $name {Assert-StageInventory $b (Get-StageHash $b) 'RuntimeCandidateInventory' @($doc.files).Count} $true
}
Check 'unnormalized-path' {Assert-StagePath 'C:\a\..\b'} $true
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$fixture=Join-Path ([IO.Path]::GetDirectoryName($OutputPath)) ('local-'+[guid]::NewGuid().ToString('N'));[void][IO.Directory]::CreateDirectory($fixture);Protect-StageNewPath $fixture $sid
Check 'protected-local-acl' {Assert-StagePrivateAcl $fixture $sid}
$file=Join-Path $fixture 'new.json';Check 'create-new-file' {Write-StageNewFile $file ([byte[]]@(1,2,3)) $sid}
Check 'existing-file-rejected' {Write-StageNewFile $file ([byte[]]@(4)) $sid} $true
Check 'foreign-owner-rejected' {Assert-StagePrivateAcl $fixture 'S-1-5-21-1-2-3-1000'} $true
Check 'source-byte-preserved' {Assert-Stage ((Get-StageHash ([IO.File]::ReadAllBytes($file))) -ceq (Get-StageHash ([byte[]]@(1,2,3))))}
foreach($path in @($remote,(Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicIncomingR6.ps1'),$PSCommandPath)){$tokens=$null;$errors=$null;[void][Management.Automation.Language.Parser]::ParseFile($path,[ref]$tokens,[ref]$errors);Check ('parser-'+[IO.Path]::GetFileName($path)) {Assert-Stage ($errors.Count -eq 0)}}
$incoming=Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicIncomingR6.ps1'
Check 'stage-wrong-pin-before-import' {& $incoming -Action Stage -ReviewedSelfSha256 ('0'*64) -ReviewedRemoteSha256 ('0'*64)} $true
Check 'same-snapshot-parse-send' {$text=[IO.File]::ReadAllText($incoming);Assert-Stage ($text.Contains('ParseInput([Text.Encoding]::UTF8.GetString($remoteBytes)') -and $text.Contains('ToBase64String($remoteBytes)') -and -not $text.Contains('ReadAllBytes($remotePath)') -and -not $text.Contains('ParseFile($remotePath'))}
Check 'frame-before-native-exact' {$text=[IO.File]::ReadAllText($remote);$start=$text.LastIndexOf("try{");if($start -lt 0){throw 'body'};$tail=$text.Substring($start);if($tail.IndexOf('$payloadText=Read-PublicFramedPayload') -ge $tail.IndexOf('Add-Type -AssemblyName') -or $tail.IndexOf('Add-Type -TypeDefinition') -ge $tail.IndexOf('$payload=$payloadText|ConvertFrom-Json')){throw 'sequence'}}
$report=[pscustomobject]@{schemaVersion=1;passed=$results.Count;failed=0;powerShell=$PSVersionTable.PSVersion.ToString();noteOperations=0;runtimeHelpersExecuted=$false;cases=$results.ToArray()}
$bytes=Bytes $report;$s=[IO.File]::Open($OutputPath,[IO.FileMode]::CreateNew);try{$s.Write($bytes,0,$bytes.Length)}finally{$s.Dispose()};Protect-StageNewPath $OutputPath $sid
'result: '+$results.Count+' passed; NOTE operations 0'
