[CmdletBinding()]param([switch]$Prepare,[switch]$LibraryOnly)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
function Assert-Precall([bool]$Value){if(-not $Value){throw 'InitializePrecallBarrier'}}
function Read-PrecallPin([string]$Path,[string]$Hash){
 Assert-Precall ($Hash -cmatch '\A[A-F0-9]{64}\z' -and [IO.Path]::GetFullPath($Path) -ceq $Path)
 $cursor=$Path;while($cursor){if(Test-Path -LiteralPath $cursor){Assert-Precall (((Get-Item -LiteralPath $cursor -Force).Attributes -band 1024)-eq 0)};$cursor=[IO.Path]::GetDirectoryName($cursor)}
 $stream=[IO.File]::Open($Path,3,1,1);try{Assert-Precall ($stream.Length -gt 0 -and $stream.Length -le 1048576);$bytes=([IO.BinaryReader]::new($stream)).ReadBytes([int]$stream.Length);Assert-Precall ($bytes.Length -eq $stream.Length -and $stream.ReadByte()-eq-1)}finally{$stream.Dispose()}
 $sha=[Security.Cryptography.SHA256]::Create();try{Assert-Precall (([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','') -ceq $Hash)}finally{$sha.Dispose()};,$bytes
}
function Import-PrecallLibraries {
 foreach($pair in @(@('Invoke-FreshDiagnosticInitializeBounded.ps1','09880AF339363A969071F9FA46BC96436ED1BE6789363021D7A09AB1717E7C79'),@('Invoke-FreshDiagnosticInitializeMainR3.ps1','D3D826549550F1EB04E30B7877E5BB58299A6F879EA00DF2867926E3913E75AD'))){
  $bytes=Read-PrecallPin (Join-Path $PSScriptRoot $pair[0]) $pair[1];$tokens=$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseInput([Text.UTF8Encoding]::new($false,$true).GetString($bytes),[ref]$tokens,[ref]$errors);Assert-Precall ($errors.Count -eq 0)
  foreach($node in @($ast.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst]})){. ([scriptblock]::Create($node.Extent.Text));Set-Item ('Function:script:'+$node.Name) (Get-Item ('Function:'+$node.Name)).ScriptBlock}
 }
}
function Read-PrecallActualPrepared {
 $path='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\replacement-initialize-input-candidate\execute-candidate\revision2\run-980d302de4a841c3aa9eb7b31feb52ff\prepared-input-public.json'
 $bytes=Read-PrecallPin $path '4032548CEBA11A9637268817F49858A066812E9BAEA54E6771E34A7A46C4D5EF'
 $prepared=Read-InitializeMainPrepared $path '4032548CEBA11A9637268817F49858A066812E9BAEA54E6771E34A7A46C4D5EF'
 Assert-Precall ($prepared.specSha256 -ceq '0EE75514ED6C6DC8268AF3FDDA0F941008C7EE081AB9BE2A6484324580B4F253' -and $prepared.spec.RequestId -ceq 'd4cda914b3674acba18751084b95cee6')
 $failure=Read-PrecallPin (Join-Path ([IO.Path]::GetDirectoryName($path)) 'initialize-main-result.json') 'FCD412DA55BA5A2EF34E7EE6D51FAC9D978A1CB58B0219D058D63444AE9E745E'
 $doc=[Text.UTF8Encoding]::new($false,$true).GetString($failure)|ConvertFrom-Json
 Assert-Precall ($doc.status -is [string] -and $doc.status -ceq 'initialize-rejected-or-timed-out' -and $null -eq $doc.result -and $doc.requestId -ceq $prepared.spec.RequestId -and $doc.noteSpecSha256 -ceq $prepared.specSha256)
 $prepared
}
function New-PrecallBody($Prepared,[ValidateSet(1,2)][int]$Part){
 $body=New-InitializeMainRemote $Prepared;$boundary='$l=@(& $w -SpecPath';Assert-Precall ([regex]::Matches($body,[regex]::Escape($boundary)).Count -eq 1)
 $body=$body.Substring(0,$body.IndexOf($boundary));Assert-Precall (-not $body.Contains('& $w'))
 $body=$body.Replace('try{','$phase=0;$type=0;$line=0;$passed=$false;$sm=$null;try{')
 $boundaries=@(@('$u=[Security.Principal.WindowsIdentity]',1),@('$i=gi -Lit $w',2),@('$c=$i;while($c)',3),@('foreach($q in @($w',4),@('if((Get-FileHash -Lit $w)',5),@('. $w -LibraryOnly;',6),@('sal A Assert-FreshInit;',7),@('P $p $u;',8),@('$s=Read-FreshInitSpec',9),@('A ($env:COMPUTERNAME',10),@('$d=[ordered]',11),@('P $s.SourceConfigPath',12),@('$z=[Text.Encoding]',13),@('$op=Join-Path',14),@('A ((Get-FreshInitHash (B $op))',15))
 foreach($pair in $boundaries){Assert-Precall ([regex]::Matches($body,[regex]::Escape($pair[0])).Count -eq 1);$body=$body.Replace($pair[0],('$phase='+$pair[1]+';'+$pair[0]))}
 $canonical='A ((Get-FreshInitHash ([Text.Encoding]::UTF8.GetBytes(($d|ConvertTo-Json -Compress))))';Assert-Precall ([regex]::Matches($body,[regex]::Escape($canonical)).Count -eq 1);$body=$body.Replace($canonical,('$phase=17;'+$canonical))
 $partition=$body.IndexOf('$phase=12;');Assert-Precall ($partition -gt 0)
 if($Part -eq 1){$body=$body.Substring(0,$partition)}else{
  $owner=$body.IndexOf('$phase=10;');Assert-Precall ($owner -gt 0 -and $owner -lt $partition)
  # Part2 repeats bootstrap/private22/current owner; Part1 alone checks the public canonical predicates.
  $body=$body.Substring(0,$owner)+'$phase=10;A ($s.OwnerSid -ceq $u) ''x'';'+$body.Substring($partition)
  $body=$body.Replace('$b=B $s.SourceConfigPath;','$b=B $s.SourceConfigPath;$sm=(Get-FreshInitHash $b) -ceq $s.SourceConfigSha256;')
 }
 $body+='$phase=__DONE__;$passed=$true}catch{$line=$_.InvocationInfo.ScriptLineNumber;$type=[Array]::IndexOf([string[]]@(''RuntimeException'',''IOException'',''UnauthorizedAccessException'',''ArgumentException'',''PSSecurityException'',''SessionStateUnauthorizedAccessException'',''ParameterBindingException'',''InvalidOperationException''),$_.Exception.GetType().Name)+1;if($type-eq0){$type=9}};$te=$null;$ee=$null;try{$te=Test-Path -Lit $s.TargetRoot;$ee=Test-Path -Lit $s.EvidencePath}catch{};[Console]::Write(([ordered]@{part='+$Part+';phase=$phase;type=$type;line=$line;passed=$passed;targetExists=$te;externalEvidenceExists=$ee;sourceMatch=$sm;eligible=$false;initializeInvoked=$false;writes=0}|ConvertTo-Json -Compress))'
 $body=$body.Replace('__DONE__',$(if($Part-eq1){'18'}else{'16'}))
 Assert-Precall (-not $body.Contains('__TARGET__') -and -not $body.Contains('__EVIDENCE__') -and $body.Contains('$te=Test-Path -Lit $s.TargetRoot;$ee=Test-Path -Lit $s.EvidencePath'))
 Assert-Precall (-not $body.Contains('& $w') -and -not $body.Contains('sal H') -and $body.Contains('sal A Assert-FreshInit;sal P Assert-FreshInitPrivateFile;sal B Get-FreshInitBytes'))
 $command='powershell -NoProfile -NonInteractive -EncodedCommand '+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body));Assert-Precall ($command.Length -le 7800);$body
}
function Read-PrecallResult([byte[]]$Bytes){
 Assert-Precall ($Bytes.Length -gt 0 -and $Bytes.Length -le 4096);$raw=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes)
 $fields=@('part','phase','type','line','passed','targetExists','externalEvidenceExists','sourceMatch','eligible','initializeInvoked','writes');$keys=@();foreach($match in [regex]::Matches($raw,'"((?:\\.|[^"\\])*)"\s*:')){Assert-Precall (-not $match.Groups[1].Value.Contains('\'));$keys+=$match.Groups[1].Value}
 $set=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal);foreach($key in $keys){Assert-Precall ($set.Add($key))};Assert-Precall ($keys.Count -eq 11 -and $set.SetEquals([string[]]$fields));$doc=$raw|ConvertFrom-Json
 foreach($name in @('part','phase','type','line','writes')){Assert-Precall (($doc.$name -is [int] -or $doc.$name -is [long]) -and $doc.$name -ge 0)}
 Assert-Precall ($doc.part -in @(1,2) -and $doc.phase -le 18 -and $doc.type -le 9 -and $doc.line -le 10000 -and $doc.writes -eq 0)
 foreach($name in @('passed','eligible','initializeInvoked')){Assert-Precall ($doc.$name -is [bool])};Assert-Precall (-not $doc.eligible -and -not $doc.initializeInvoked)
 foreach($name in @('targetExists','externalEvidenceExists','sourceMatch')){Assert-Precall ($null -eq $doc.$name -or $doc.$name -is [bool])}
 if($doc.phase -le 9){Assert-Precall ($null -eq $doc.targetExists -and $null -eq $doc.externalEvidenceExists)}
 $done=if($doc.part -eq 1){18}else{16};Assert-Precall (($doc.passed -and $doc.phase -eq $done -and $doc.type -eq 0 -and $doc.line -eq 0) -or (-not $doc.passed -and $doc.phase -ne $done -and $doc.type -gt 0 -and $doc.line -gt 0))
 if($doc.part -eq 1){Assert-Precall ($null -eq $doc.sourceMatch)}elseif($doc.passed){Assert-Precall ($doc.sourceMatch -is [bool] -and $doc.sourceMatch)}
 [pscustomobject][ordered]@{part=[int]$doc.part;phase=[int]$doc.phase;type=[int]$doc.type;line=[int]$doc.line;passed=[bool]$doc.passed;targetExists=$doc.targetExists;externalEvidenceExists=$doc.externalEvidenceExists;sourceMatch=$doc.sourceMatch;eligible=$false;initializeInvoked=$false;writes=0}
}
if($LibraryOnly -or -not $Prepare){return}
Import-PrecallLibraries;$prepared=Read-PrecallActualPrepared
$directory='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\initialize-precall-diagnostic-candidate\prepared-v3';Assert-Precall (-not(Test-Path -LiteralPath $directory));[void][IO.Directory]::CreateDirectory($directory)
foreach($part in @(1,2)){$bytes=[Text.Encoding]::UTF8.GetBytes((New-PrecallBody $prepared $part));$file=[IO.File]::Open((Join-Path $directory ('body-'+$part+'.ps1')),1,2,0);try{$file.Write($bytes,0,$bytes.Length)}finally{$file.Dispose()}}
'Precall bodies prepared; NOTE writes and Init invocation 0.'
