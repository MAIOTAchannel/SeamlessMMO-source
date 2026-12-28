[CmdletBinding()]
param([ValidateSet('Prepare','Stage')][string]$Action='Prepare',[string]$OutputDirectory,[string]$ReviewedSelfSha256,[string]$ReviewedMapSha256,[switch]$LibraryOnly)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
function Read-ResourceTransportPin([string]$Path,[string]$Hash){
 if($Hash -cnotmatch '\A[A-F0-9]{64}\z' -or $Path -notmatch '\A[A-Z]:[\\/]' -or $Path -match '[\x00-\x1F*?\[\]]'){throw 'ResourceTransportInput'}
 $cursor=[IO.Path]::GetFullPath($Path);while($cursor){if(Test-Path -LiteralPath $cursor){if(((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)-ne 0){throw 'ResourceTransportReparse'}};$cursor=[IO.Path]::GetDirectoryName($cursor)}
 $f=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read);try{if($f.Length -lt 1 -or $f.Length -gt 8388608){throw 'ResourceTransportSize'};$reader=New-Object IO.BinaryReader($f);$bytes=$reader.ReadBytes([int]$f.Length);if($bytes.Length -ne $f.Length){throw 'ResourceTransportRead'}}finally{$f.Dispose()}
 $sha=[Security.Cryptography.SHA256]::Create();try{$actual=([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','')}finally{$sha.Dispose()};if($actual -cne $Hash){throw 'ResourceTransportPin'};,$bytes
}
function Import-ResourceTransportLibraries {
 $remoteBytes=Read-ResourceTransportPin (Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicRemoteR7.ps1') '49805F5E453BA2E744AEE27FCD30D5A6C4FFEAE25CA4C5298CC642247AE78C46'
 $controllerBytes=Read-ResourceTransportPin (Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicIncomingR9.ps1') 'E0E11EB632BAF005AC6FEA32060A8AAC5F1F28D9F2423CC5BDFFD9C95D6BD2DF'
 $tokens=$null;$errors=$null;$script:resourceRemoteAst=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($remoteBytes),[ref]$tokens,[ref]$errors);if($errors.Count){throw 'ResourceTransportLibrarySyntax'}
 foreach($node in @($resourceRemoteAst.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst]},$false))){. ([scriptblock]::Create($node.Extent.Text));Set-Item ('Function:script:'+$node.Name) (Get-Item ('Function:'+$node.Name)).ScriptBlock}
 $ast=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($controllerBytes),[ref]$tokens,[ref]$errors);if($errors.Count){throw 'ResourceTransportControllerSyntax'};$nodes=@($ast.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Invoke-OwnedPublicController'},$false));Assert-Stage ($nodes.Count -eq 1);. ([scriptblock]::Create($nodes[0].Extent.Text));Set-Item 'Function:script:Invoke-OwnedPublicController' (Get-Item 'Function:Invoke-OwnedPublicController').ScriptBlock
}
function Get-ResourceTransportFiles {
 $root='P:\UnityProjects\SeamlessMMO';$tools=$root+'\tools\startertown-stage6\fresh-diagnostic';$out=$root+'\outputs\startertown-zone-stage6-20261001'
 @(
 [pscustomobject]@{name='Capture-FreshDiagnosticLoadResources.ps1';path=($tools+'\Capture-FreshDiagnosticLoadResources.ps1');sha256='91030A6107D90C60876772B1B3BF987244B76493F19824E15A21D38AFADA48B5'},
 [pscustomobject]@{name='Invoke-FreshDiagnosticEndurance.ps1';path=($tools+'\Invoke-FreshDiagnosticEndurance.ps1');sha256='527388922644A34BBE5F50FB9502895622A3DA184EED0949B464F8A504195832'},
 [pscustomobject]@{name='Invoke-FreshDiagnosticLoad.ps1';path=($tools+'\Invoke-FreshDiagnosticLoad.ps1');sha256='EE0F3F2071F2DAB00D4BB81A3AC1259E29AA7DF01AE14B5AEDA864D45C6BC475'},
 [pscustomobject]@{name='Invoke-FreshDiagnosticInitializeBounded.ps1';path=($tools+'\Invoke-FreshDiagnosticInitializeBounded.ps1');sha256='09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79'},
 [pscustomobject]@{name='Compare-FreshDiagnosticDatabase.ps1';path=($tools+'\Compare-FreshDiagnosticDatabase.ps1');sha256='99AEA9925947C8B69EF952121BFFAC75B1452ED8BF8EB842596C81DA2848B74C'},
 [pscustomobject]@{name='server16-files.json';path=($out+'\server16-files.json');sha256='E2351A22B0C9F1A61989B723BFF0E035A96B04FEF65B1A81C2715EE6D7FDFBB0'},
 [pscustomobject]@{name='backend-files.json';path=($out+'\backend-disconnect-1237f6ca4fe0b46f\backend-files.json');sha256='1237F6CA4FE0B46F8A764425D3CAE8776C9A8CD97333B8C27DF9884DF3150924'},
 [pscustomobject]@{name='original-native-preservation-20261003-0036.json';path=($out+'\original-native-preservation-20261003-0036.json');sha256='DA8721ADE18D90BF96B5FBEEAD7E40E607163A11DD6B1A0AB01B9C1ECF91C389'}
 )
}
function Assert-ResourceTransportInventory($Doc){
 Assert-StageFields $Doc @('schemaVersion','kind','files');Assert-Stage ($Doc.schemaVersion -is [int] -or $Doc.schemaVersion -is [long]);Assert-Stage ($Doc.schemaVersion -eq 1 -and $Doc.kind -ceq 'ResourcePublicFilesInventory' -and $Doc.files -is [array] -and $Doc.files.Count -eq 8)
 $actual=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal);$expected=Get-ResourceTransportFiles
 foreach($f in $Doc.files){Assert-StageFields $f @('name','sha256');Assert-Stage ($f.name -is [string] -and $f.sha256 -is [string] -and $actual.Add($f.name));$pin=@($expected|Where-Object name -CEQ $f.name);Assert-Stage ($pin.Count -eq 1 -and $pin[0].sha256 -ceq $f.sha256)}
}
function ConvertTo-ResourceTransportEncoded([string]$Body){$e=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Body));Assert-Stage (('powershell -NoProfile -NonInteractive -EncodedCommand '+$e).Length -le 7800);$e}
function Get-ResourceTransportCommon([string[]]$Names){
 $nodes=@($resourceRemoteAst.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -cin $Names},$false));Assert-Stage ($nodes.Count -eq $Names.Count)
 $text=($nodes.Extent.Text -join "`n")
 # Explicit enum numeric equivalents only; function names and variable scopes remain intact.
 $text=$text.Replace('[Security.AccessControl.FileSystemRights]::FullControl','2032127').Replace('[Security.AccessControl.InheritanceFlags]::None','0').Replace('[Security.AccessControl.PropagationFlags]::None','0').Replace('[Security.AccessControl.AccessControlType]::Allow','0').Replace("[Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'",'3').Replace('[IO.FileAttributes]::ReparsePoint','1024').Replace('[IO.FileMode]::Open','3').Replace('[IO.FileAccess]::Read','1').Replace('[IO.FileShare]::Read','1').Replace('-LiteralPath','-Lit').Replace(" -eq 'Allow'",' -eq 0')
 # Alias only call sites; the trusted function definition/name remains unchanged.
 $text=$text.Replace('Assert-Stage (','ST (')
 (($text -split '\r?\n'|ForEach-Object{$_.Trim()})-join "`n")
}
function New-ResourceTransportBody([string]$Phase,[string]$Root){
 Assert-Stage ($Root -cmatch '\AC:\\Users\\h2005\\SeamlessMMO-rpub-[a-f0-9]{32}\z')
 $names=@('Assert-Stage','Assert-StagePath','Assert-StagePrivateAcl')
 if($Phase -cin @('Create','Protect')){$names+='Protect-StageNewPath'}
 if($Phase -cin @('Verify1','Verify2','Verify3','Verify4')){$names+=@('Get-StageHash','Read-StagePinnedPublicSnapshot')}
 if($Phase -ceq 'Protect'){$names+='Get-StageHash'}
 $body='$ErrorActionPreference="Stop";Set-StrictMode -Version Latest;'+(Get-ResourceTransportCommon $names)+';$ownerSid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$root='''+$Root+''';[void](Assert-StagePath $root);Assert-Stage ($env:COMPUTERNAME -ceq ''NOTE-SERVER'');'
 if($Phase -ceq 'Create'){
  $native=@($resourceRemoteAst.FindAll({param($n)$n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq 'Add-Type' -and $n.Extent.Text.Contains('namespace PublicFileStaging')},$true));Assert-Stage ($native.Count -eq 1)
  $body+=$native[0].Extent.Text+';Assert-Stage (-not(Test-Path -LiteralPath $root));Assert-Stage ([PublicFileStaging.Native]::CreateDirectory($root,[IntPtr]::Zero));Protect-StageNewPath $root $ownerSid;Assert-Stage (@(Get-ChildItem -LiteralPath $root -Force).Count -eq 0);'
 }else{
  $body+='Assert-StagePrivateAcl $root $ownerSid;'
  if($Phase -ceq 'Check'){$body+='Assert-Stage (@(Get-ChildItem -LiteralPath $root -Force).Count -eq 0);'}else{
   $files=Get-ResourceTransportFiles;$sorted=[string[]]@($files.name);[Array]::Sort($sorted,[StringComparer]::Ordinal);$nameDigest=Get-StageHash ([Text.Encoding]::UTF8.GetBytes(($sorted -join '|')))
   $body+='$entries=@(Get-ChildItem -LiteralPath $root -Force);Assert-Stage ($entries.Count -eq 8);foreach($entry in $entries){Assert-Stage (-not $entry.PSIsContainer);[void](Assert-StagePath $entry.FullName)};$n=[string[]]$entries.Name;[Array]::Sort($n,[StringComparer]::Ordinal);Assert-Stage ((Get-StageHash ([Text.Encoding]::UTF8.GetBytes(($n -join ''|'')))) -ceq '''+$nameDigest+''');'
   if($Phase -ceq 'Protect'){$body+='foreach($entry in $entries){Protect-StageNewPath $entry.FullName $ownerSid;}'}elseif($Phase -cin @('Verify1','Verify2','Verify3','Verify4')){
    $first=([int]$Phase.Substring(6)-1)*2;$subset=$files[$first..($first+1)]
    $rows=(@($subset|ForEach-Object{"'"+$_.name+'|'+$_.sha256+"'"})-join ',')
    $body+='foreach($pair in @('+$rows+')){$parts=$pair.Split(''|'');[void](Read-StagePinnedPublicSnapshot (Join-Path $root $parts[0]) $parts[1] $ownerSid 8388608);}'
   }else{throw 'ResourceTransportPhase'}
  }
 }
 $body+='[Console]::Write(''{"phase":"'+$Phase+'","verified":true}'');'
 $body=$body.Replace(';'+(Get-ResourceTransportCommon $names)+';', ';'+(Get-ResourceTransportCommon $names)+';sal ST (Get-Item Function:Assert-Stage).Name;')
 $body.Replace('Assert-Stage (','ST (')
}
function Assert-ResourceTransportMap($Map){
 Assert-StageFields $Map @('schemaVersion','kind','nonce','transferRoot','inventorySha256');Assert-Stage (($Map.schemaVersion -is [int] -or $Map.schemaVersion -is [long]) -and $Map.schemaVersion -eq 1 -and $Map.kind -ceq 'ResourcePublicFilesTransfer' -and $Map.nonce -is [string] -and $Map.nonce -cmatch '\A[a-f0-9]{32}\z' -and $Map.transferRoot -is [string] -and $Map.transferRoot -ceq ('C:\Users\h2005\SeamlessMMO-rpub-'+$Map.nonce) -and $Map.inventorySha256 -is [string] -and $Map.inventorySha256 -cmatch '\A[A-F0-9]{64}\z')
}
function Read-ResourceTransportJson([byte[]]$Bytes){$raw=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes);$keys=@([regex]::Matches($raw,'"([^"\\]*)"\s*:')|ForEach-Object{$_.Groups[1].Value});Assert-Stage (@($keys|Select-Object -Unique).Count -eq $keys.Count);if((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')){$raw|ConvertFrom-Json -DateKind String}else{$raw|ConvertFrom-Json}}
if($LibraryOnly){return}
Import-ResourceTransportLibraries
Assert-Stage ($PSVersionTable.PSVersion.Major -ge 7 -and $env:COMPUTERNAME -ine 'NOTE-SERVER')
$localRoot='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\resource-public-transport-v1\prepared-'
Assert-Stage ($OutputDirectory -is [string] -and $OutputDirectory -cmatch ('\A'+[regex]::Escape($localRoot)+'[a-f0-9]{32}\z'))
$localOwnerSid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$files=Get-ResourceTransportFiles;$inventory=[pscustomobject]@{schemaVersion=1;kind='ResourcePublicFilesInventory';files=@($files|ForEach-Object{[pscustomobject]@{name=$_.name;sha256=$_.sha256}})};Assert-ResourceTransportInventory $inventory
$inventoryBytes=[Text.Encoding]::UTF8.GetBytes(($inventory|ConvertTo-Json -Depth 5 -Compress));$inventorySha=Get-StageHash $inventoryBytes
$mapPath=Join-Path $OutputDirectory 'map.json'
if($Action -ceq 'Prepare'){
 $nonce=[Guid]::NewGuid().ToString('N');$map=[pscustomobject]@{schemaVersion=1;kind='ResourcePublicFilesTransfer';nonce=$nonce;transferRoot=('C:\Users\h2005\SeamlessMMO-rpub-'+$nonce);inventorySha256=$inventorySha};Assert-ResourceTransportMap $map
 $native=@($resourceRemoteAst.FindAll({param($n)$n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq 'Add-Type' -and $n.Extent.Text.Contains('namespace PublicFileStaging')},$true));Assert-Stage ($native.Count -eq 1);. ([scriptblock]::Create($native[0].Extent.Text));New-StageDirectory $OutputDirectory $localOwnerSid
 foreach($file in $files){$bytes=Read-ResourceTransportPin $file.path $file.sha256;Write-StageNewFile (Join-Path $OutputDirectory $file.name) $bytes $localOwnerSid}
 Write-StageNewFile $mapPath ([Text.Encoding]::UTF8.GetBytes(($map|ConvertTo-Json -Compress))) $localOwnerSid
 Write-StageNewFile (Join-Path $OutputDirectory 'inventory.json') $inventoryBytes $localOwnerSid
}else{
 [void](Read-ResourceTransportPin $PSCommandPath $ReviewedSelfSha256);Assert-StagePrivateAcl $OutputDirectory $localOwnerSid;Assert-StagePrivateAcl $mapPath $localOwnerSid
 $map=Read-ResourceTransportJson (Read-ResourceTransportPin $mapPath $ReviewedMapSha256);Assert-ResourceTransportMap $map;Assert-Stage ($map.inventorySha256 -ceq $inventorySha)
 $inventoryPath=Join-Path $OutputDirectory 'inventory.json';Assert-StagePrivateAcl $inventoryPath $localOwnerSid
 # Exact known generated bytes are pinned first; repeated per-file name/sha256 keys are legitimate here.
 $actualInventory=[Text.Encoding]::UTF8.GetString((Read-ResourceTransportPin $inventoryPath $inventorySha))|ConvertFrom-Json;Assert-ResourceTransportInventory $actualInventory
 foreach($file in $files){$path=Join-Path $OutputDirectory $file.name;Assert-StagePrivateAcl $path $localOwnerSid;[void](Read-ResourceTransportPin $path $file.sha256)}
}
$bodies=[ordered]@{};foreach($phase in @('Create','Check','Protect','Verify1','Verify2','Verify3','Verify4')){$body=New-ResourceTransportBody $phase $map.transferRoot;$encoded=ConvertTo-ResourceTransportEncoded $body;$bodies[$phase]=[pscustomobject]@{encoded=$encoded;bodySha256=(Get-StageHash ([Text.Encoding]::UTF8.GetBytes($body)));actualCommandChars=54+$encoded.Length}}
if($Action -ceq 'Prepare'){
 $prepared=[pscustomobject]@{status='resource-public-files-prepared-unexecuted';selfSha256=(Get-FileHash -LiteralPath $PSCommandPath).Hash;mapSha256=(Get-FileHash -LiteralPath $mapPath).Hash;inventorySha256=$inventorySha;transferRoot=$map.transferRoot;fileCount=8;controllerCalls=15;controllerWholeSeconds=120;ownedCleanupSeconds=10;stageBudgetSeconds=1950;bodies=@($bodies.Keys|ForEach-Object{@{phase=$_;sha256=$bodies[$_].bodySha256;actualCommandChars=$bodies[$_].actualCommandChars}});noteExecuted=$false}
 Write-StageNewFile (Join-Path $OutputDirectory 'prepared.json') ([Text.Encoding]::UTF8.GetBytes(($prepared|ConvertTo-Json -Depth 6))) $localOwnerSid
 'Resource public files prepared locally; NOTE operations 0.';return
}
Write-StageNewFile (Join-Path $OutputDirectory 'run-once.json') ([Text.Encoding]::UTF8.GetBytes('{"attempted":true,"retryAllowed":false}')) $localOwnerSid
$script:controllerResults=New-Object Collections.Generic.List[object];$stageWatch=[Diagnostics.Stopwatch]::StartNew();$phase='Create';$calls=0;$status='failed-unknown-partial'
$networkArgs=@('-i',(Join-Path $env:USERPROFILE '.ssh/id_ed25519_startertown_note'),'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=10','-o','ServerAliveInterval=5','-o','ServerAliveCountMax=2')
function Invoke-ResourceTransportController([string]$Name,[string]$Exe,[string[]]$Arguments){Assert-Stage ($stageWatch.Elapsed.TotalSeconds+130 -le 1950 -and $script:calls -lt 15);$script:calls++;Invoke-OwnedPublicController $Name $Exe $Arguments}
function Invoke-ResourceTransportRemote([string]$Phase){
 $raw=Invoke-ResourceTransportController $Phase (Join-Path $env:WINDIR 'System32/OpenSSH/ssh.exe') ($networkArgs+@('h2005@192.168.0.12','powershell','-NoProfile','-NonInteractive','-EncodedCommand',$bodies[$Phase].encoded));$dto=Read-ResourceTransportJson ([Text.Encoding]::UTF8.GetBytes($raw));Assert-StageFields $dto @('phase','verified');Assert-Stage ($dto.phase -ceq $Phase -and $dto.verified -is [bool] -and $dto.verified)
}
try{
 foreach($phase in @('Create','Check')){Invoke-ResourceTransportRemote $phase}
 foreach($file in $files){$phase='SCP';$path=Join-Path $OutputDirectory $file.name;$guard=[IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read);try{
  Assert-StagePrivateAcl $path $localOwnerSid;[void](Read-ResourceTransportPin $path $file.sha256)
  $raw=Invoke-ResourceTransportController 'SCP' (Join-Path $env:WINDIR 'System32/OpenSSH/scp.exe') ($networkArgs+@($path,('h2005@192.168.0.12:'+($map.transferRoot.Replace('\','/')+'/'+$file.name))));Assert-Stage ([string]::IsNullOrWhiteSpace($raw))
 }finally{$guard.Dispose()}}
 foreach($phase in @('Protect','Verify1','Verify2','Verify3','Verify4')){Invoke-ResourceTransportRemote $phase}
 Assert-Stage ($calls -eq 15 -and $stageWatch.Elapsed.TotalSeconds -le 1950);$status='resource-public-files-staged'
}catch{$status='failed-unknown-partial'}finally{
 $result=[pscustomobject]@{status=$status;transferRoot=$map.transferRoot;inventorySha256=$inventorySha;expectedFileCount=8;verifiedFileCount=$(if($status -ceq 'resource-public-files-staged'){8}else{$null});controllerCalls=$calls;stageBudgetSeconds=1950;elapsedSeconds=$stageWatch.Elapsed.TotalSeconds;remoteResidualState='Unknown';retryAttempted=$false;resourceExecuted=$false;initializeExecuted=$false;loadExecuted=$false;sourceSecretRead=$false;stage6Accepted=$false;stage7Accepted=$false}
 Write-StageNewFile (Join-Path $OutputDirectory 'result.json') ([Text.Encoding]::UTF8.GetBytes(($result|ConvertTo-Json -Compress))) $localOwnerSid
 Write-StageNewFile (Join-Path $OutputDirectory 'controllers.json') ([Text.Encoding]::UTF8.GetBytes(($controllerResults.ToArray()|ConvertTo-Json -Depth 6))) $localOwnerSid
}
if($status -cne 'resource-public-files-staged'){throw 'Resource public transfer failed; retain partial state. No retry.'}
$result|ConvertTo-Json -Compress|Write-Output
