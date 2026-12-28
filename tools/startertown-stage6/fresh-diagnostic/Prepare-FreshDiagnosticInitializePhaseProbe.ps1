[CmdletBinding()]
param([string]$OutputDirectory,[switch]$LibraryOnly)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
function Import-InitializePhaseLibrary {
 $path=Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticInitializeMain.ps1';$cursor=Get-Item -LiteralPath $path -Force;while($cursor){if(($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint)-ne 0){throw 'PhaseLibraryReparse'};if($cursor -is [IO.FileInfo]){$cursor=$cursor.Directory}else{$cursor=$cursor.Parent}}
 if((Get-FileHash -LiteralPath $path).Hash -cne '26AC6A64E1010DFE31F5C9C0BB408F2DCFB52FD2C34914B707E6B34054D75496'){throw 'PhaseLibraryPin'}
 . $path -LibraryOnly;$t=$e=$null;$a=[Management.Automation.Language.Parser]::ParseFile($path,[ref]$t,[ref]$e);if($e.Count){throw 'PhaseLibrarySyntax'};foreach($n in @($a.EndBlock.Statements|Where-Object {$_ -is [Management.Automation.Language.FunctionDefinitionAst]})){Set-Item ('Function:script:'+$n.Name) (Get-Item ('Function:'+$n.Name)).ScriptBlock};Import-InitializeMainLibrary
}
function Read-InitializePhasePrepared {
 $p='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\prepare-input-corrected-recovery-v1\prepared-input-public.json'
 $e=Read-InitializeMainPrepared $p '411E7748DDACEE78ED2981C8EB60A324AEE408F71D25EE3F2841953B0218D922'
 Assert-FreshInit ($e.specSha256 -ceq '9A3C151211AB252666BB4B139CDE22E6B599C171AF174ACF3951668988C140C4' -and (Get-InitializeMainRedactedHash $e.spec) -ceq '967AE027369AF60E9CBEFB4AEA7155B074428D60B09ED35D273617BFA073C52A') 'PhaseActualAssociation';$e
}
function New-InitializePhaseBody($E,[ValidateSet(1,2)][int]$Part) {
 $b=New-InitializeMainRemote $E
 $cut=$b.IndexOf('$l=@(& $w -SpecPath');Assert-FreshInit ($cut -gt 0) 'PhaseWrapperCallBoundary';$b=$b.Substring(0,$cut)
 $b=$b.Replace('try{', '$phase=0;$expired=$null;$within=$null;$passed=$false;$type=0;$line=0;try{')
 $boundaries=@(@('$u=[Security.Principal.WindowsIdentity]',1),@('$i=gi -Lit $w',2),@('$c=$i;while($c)',3),@('foreach($q in @($w',4),@('if((Get-FileHash -Lit $w)',5),@('. $w -LibraryOnly;',6),@('P $p $u;',7),@('A ($env:COMPUTERNAME',8),@('$d=[ordered]',9),@('P $s.SourceConfigPath',10),@('$z=[Text.Encoding]',11),@('$op=Join-Path',12),@('A ((H (B $op))',13))
 foreach($pair in $boundaries){Assert-FreshInit ($b.Contains($pair[0])) 'PhaseBoundary';$b=$b.Replace($pair[0],('$phase='+$pair[1]+';'+$pair[0]))}
 $b=$b.Replace('$s=Read-FreshInitSpec $p $h','$s=Read-FreshInitSpec $p $h;$now=[DateTimeOffset]::UtcNow;$expired=$now -gt [DateTimeOffset]::Parse($s.StartNotAfterUtc);$within=$now -ge [DateTimeOffset]::Parse($s.CreatedUtc) -and -not $expired')
 $b=$b.Replace('. $w -LibraryOnly;sal A','. $w -LibraryOnly;$phase=15;sal A')
 $source=$b.IndexOf('$phase=10;');Assert-FreshInit ($source -gt 0) 'PhaseSourcePartition'
 if($Part -eq 1){$b=$b.Substring(0,$source)}else{
  $owner=$b.IndexOf('$phase=8;');Assert-FreshInit ($owner -gt 0 -and $owner -lt $source) 'PhaseOwnerPartition'
  # B revalidates the exact22 private byte SHA/current owner; candidate/public canonical predicates are in A.
  $b=$b.Substring(0,$owner)+'$phase=8;A ($s.OwnerSid -ceq $u) ''x'';'+$b.Substring($source)
 }
 $b+='$phase=14;$passed=$true}catch{$line=$_.InvocationInfo.ScriptLineNumber;$type=[Array]::IndexOf([string[]]@(''RuntimeException'',''IOException'',''UnauthorizedAccessException'',''ArgumentException'',''PSSecurityException'',''SessionStateUnauthorizedAccessException''),$_.Exception.GetType().Name)+1;if($type -eq 0){$type=7}};[pscustomobject]@{part='+$Part+';phase=$phase;type=$type;line=$line;expired=$expired;withinWindow=$within;subsetPassed=$passed;eligible=$false;initializeRetried=$false;writes=0}|ConvertTo-Json -Compress'
 $b
}
function Read-InitializePhaseResult([byte[]]$Bytes) {
 $raw=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes);$names=@('part','phase','type','line','expired','withinWindow','subsetPassed','eligible','initializeRetried','writes');$keys=@([regex]::Matches($raw,'"([^"\\]*)"\s*:')|ForEach-Object{$_.Groups[1].Value})
 Assert-FreshInit ((($keys|Sort-Object)-join '|') -ceq (($names|Sort-Object)-join '|')) 'PhaseResultKeys';$d=$raw|ConvertFrom-Json
 foreach($n in @('part','phase','type','line','writes')){Assert-FreshInit (($d.$n -is [int] -or $d.$n -is [long]) -and $d.$n -ge 0) 'PhaseResultNumber'}
 Assert-FreshInit ($d.part -in @(1,2) -and $d.phase -le 15 -and $d.type -le 7 -and $d.line -le 10000 -and $d.writes -eq 0 -and $d.subsetPassed -is [bool] -and $d.eligible -is [bool] -and -not $d.eligible -and $d.initializeRetried -is [bool] -and -not $d.initializeRetried) 'PhaseResultBoundary'
 foreach($n in @('expired','withinWindow')){Assert-FreshInit ($null -eq $d.$n -or $d.$n -is [bool]) 'PhaseExpiryNullable'}
 Assert-FreshInit ((($d.phase -eq 14 -and $d.type -eq 0 -and $d.line -eq 0) -eq $d.subsetPassed) -and -not ($d.expired -eq $true -and $d.withinWindow -eq $true)) 'PhaseResultConsistency';if($d.subsetPassed){Assert-FreshInit ($d.expired -is [bool] -and $d.withinWindow -is [bool]) 'PhasePassedExpiryKnown'}else{Assert-FreshInit ($d.type -gt 0) 'PhaseFailureTypeKnown'};$d
}
function Get-InitializePhaseTransport([byte[]]$Stdout,[byte[]]$Stderr,[int]$ExitCode) {
 if($Stdout.Length -gt 65536 -or $Stderr.Length -gt 65536){return 'ByteLimit'}
 try{$out=[Text.UTF8Encoding]::new($false,$true).GetString($Stdout);$err=[Text.UTF8Encoding]::new($false,$true).GetString($Stderr)}catch{return 'InvalidUtf8'}
 try{if($err -match '(?i)exec request failed on channel [0-9]+'){return 'ExecRequestRejected'};if($Stderr.Length -gt 0){return 'StderrPresent'};if($ExitCode -ne 0){return 'ExitNonzero'};if($Stdout.Length -eq 0){return 'MissingResult'};try{[void](Read-InitializePhaseResult $Stdout);return 'ValidatedPhaseResult'}catch{return 'ResultShapeUnknown'}}finally{$out=$null;$err=$null}
}
if($LibraryOnly){return}
Import-InitializePhaseLibrary;$e=Read-InitializePhasePrepared;$bodies=@();foreach($part in @(1,2)){$body=New-InitializePhaseBody $e $part;$encoded=ConvertTo-InitializeMainEncoded $body;$bodies+=@{part=$part;body=$body;actualCommandChars=54+$encoded.Length}}
# Preparation only: no remote entrypoint or invocation is offered before need/review approval.
Assert-FreshInit ($OutputDirectory -ceq 'P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\initialize-phase-diagnostic-candidate\prepared' -and -not(Test-Path -LiteralPath $OutputDirectory)) 'PhaseOutputNew'
[void][IO.Directory]::CreateDirectory($OutputDirectory);foreach($b in $bodies){[IO.File]::WriteAllText((Join-Path $OutputDirectory ('phase-body-'+$b.part+'.ps1')),$b.body,[Text.UTF8Encoding]::new($false))}
[pscustomobject]@{kind='InitializePhaseProbePrepared';bodies=@($bodies|ForEach-Object{@{part=$_.part;actualCommandChars=$_.actualCommandChars}});preparedEvidenceSha256='411E7748DDACEE78ED2981C8EB60A324AEE408F71D25EE3F2841953B0218D922';privateSpecSha256=$e.specSha256;redactedCanonicalSha256=(Get-InitializeMainRedactedHash $e.spec);noteExecuted=$false;initializeRetried=$false;writesOnNote=0;eligible=$false}|ConvertTo-Json -Depth 5 -Compress|Write-Output
