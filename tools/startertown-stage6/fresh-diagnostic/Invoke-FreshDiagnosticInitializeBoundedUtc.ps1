[CmdletBinding()]
param([string]$SpecPath,[string]$SpecSha256,[switch]$LibraryOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
function Assert-FreshInit([bool]$Value,[string]$Code){if(-not $Value){throw $Code}}
function Get-FreshInitHash([byte[]]$Bytes){$h=[Security.Cryptography.SHA256]::Create();try{([BitConverter]::ToString($h.ComputeHash($Bytes))).Replace('-','')}finally{$h.Dispose()}}
function Assert-FreshInitPath([string]$Path){Assert-FreshInit ($Path -cmatch '\A[A-Za-z]:[\\/]' -and $Path -notmatch '[\x00-\x1f*?]' -and $Path.Substring(2).IndexOf(':') -lt 0) 'InitLocalPathRequired';[IO.Path]::GetFullPath($Path)}
function Assert-FreshInitNoReparse([string]$Path){
    $full=Assert-FreshInitPath $Path;$cursor=$full
    while(-not(Test-Path -LiteralPath $cursor)){$parent=[IO.Path]::GetDirectoryName($cursor);Assert-FreshInit (-not[string]::IsNullOrEmpty($parent) -and $parent -ine $cursor) 'InitAncestorMissing';$cursor=$parent}
    $item=Get-Item -LiteralPath $cursor -Force
    while($null -ne $item){Assert-FreshInit (($item.Attributes -band [IO.FileAttributes]::ReparsePoint)-eq 0) 'InitReparseRejected';if($item -is [IO.FileInfo]){$item=$item.Directory}else{$item=$item.Parent}}
}
function Assert-FreshInitPrivateDescriptor($Acl,[string]$Sid){
    $owner=$Acl.Owner;if($owner -notmatch '^S-1-'){$owner=(New-Object Security.Principal.NTAccount($owner)).Translate([Security.Principal.SecurityIdentifier]).Value}
    Assert-FreshInit ($owner -ceq $Sid -and $Acl.AreAccessRulesProtected -and @($Acl.Access).Count -eq 2) 'InitPrivateAclRequired'
    $ids=@();foreach($r in $Acl.Access){Assert-FreshInit ($r.AccessControlType -eq 'Allow' -and -not $r.IsInherited -and $r.FileSystemRights -eq [Security.AccessControl.FileSystemRights]::FullControl) 'InitPrivateAclRequired';$ids += $r.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value}
    Assert-FreshInit ((($ids|Sort-Object)-join '|') -ceq ((@($Sid,'S-1-5-18')|Sort-Object)-join '|')) 'InitPrivateAclRequired'
}
function Assert-FreshInitPrivateFile([string]$Path,[string]$Sid){
    Assert-FreshInitNoReparse $Path;Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath $Path) $Sid
    Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Path)))) $Sid
}
function Assert-FreshInitNewTarget([string]$Path){Assert-FreshInitNoReparse $Path;Assert-FreshInit (-not(Test-Path -LiteralPath $Path)) 'InitTargetAlreadyExists'}
function Get-FreshInitBytes([string]$Path,[int]$Maximum=1048576){
    Assert-FreshInitNoReparse $Path;$s=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try{Assert-FreshInit ($s.Length -gt 0 -and $s.Length -le $Maximum) 'InitInputBounds';$b=New-Object byte[] ([int]$s.Length);$offset=0;while($offset -lt $b.Length){$n=$s.Read($b,$offset,$b.Length-$offset);Assert-FreshInit ($n -gt 0) 'InitInputReadIncomplete';$offset+=$n};Assert-FreshInit ($s.ReadByte() -eq -1) 'InitInputChanged';,$b}finally{$s.Dispose()}
}
function ConvertFrom-FreshInitFlatJson([byte[]]$Bytes,[string[]]$Fields){
    $raw=[Text.Encoding]::UTF8.GetString($Bytes);$keys=@([regex]::Matches($raw,'"([^"\\]*)"\s*:')|ForEach-Object{$_.Groups[1].Value})
    Assert-FreshInit ($keys.Count -eq $Fields.Count -and (($keys|Sort-Object)-join '|') -ceq (($Fields|Sort-Object)-join '|')) 'InitExactFieldsRequired'
    try{if((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')){$value=$raw|ConvertFrom-Json -DateKind String}else{$value=$raw|ConvertFrom-Json}}catch{throw 'InitJsonRejected'}
    Assert-FreshInit ((@($value.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (($Fields|Sort-Object)-join '|')) 'InitExactFieldsRequired';$value
}
function Assert-FreshInitSpec($S){
    $strings=@('kind','ComputerName','OwnerSid','TargetRoot','TargetId','RuntimeDirectory','CandidateInventoryPath','CandidateInventorySha256','SourceConfigPath','SourceConfigSha256','PlanPath','PlanSha256','ReviewedReleasePath','ReviewedReleaseSha256','WrapperPath','WrapperSha256','EvidencePath','RequestId','CreatedUtc','StartNotAfterUtc')
    foreach($n in $strings){Assert-FreshInit ($S.$n -is [string] -and -not[string]::IsNullOrWhiteSpace($S.$n)) 'InitSpecType'}
    Assert-FreshInit (($S.schemaVersion -is [int] -or $S.schemaVersion -is [long]) -and $S.schemaVersion -eq 1 -and ($S.OuterBudgetSeconds -is [int] -or $S.OuterBudgetSeconds -is [long]) -and $S.OuterBudgetSeconds -eq 1200) 'InitSpecType'
    Assert-FreshInit ($S.kind -ceq 'FreshDiagnosticInitializeSpec' -and $S.ComputerName -ceq 'NOTE-SERVER' -and $S.OwnerSid -cmatch '\AS-1-5-21-[0-9]+-[0-9]+-[0-9]+-[0-9]+\z' -and $S.TargetId -ceq '55cefaab6c3a47ee9a549102c3321e65' -and $S.RequestId -cmatch '\A[a-f0-9]{32}\z') 'InitFixedIdentity'
    foreach($n in @('CandidateInventorySha256','SourceConfigSha256','PlanSha256','ReviewedReleaseSha256','WrapperSha256')){Assert-FreshInit ($S.$n -cmatch '\A[A-F0-9]{64}\z' -and $S.$n -cne ('0'*64)) 'InitPinShape'}
    foreach($n in @('TargetRoot','RuntimeDirectory','CandidateInventoryPath','SourceConfigPath','PlanPath','ReviewedReleasePath','WrapperPath','EvidencePath')){[void](Assert-FreshInitPath $S.$n)}
    Assert-FreshInit ([IO.Path]::GetFullPath($S.TargetRoot) -ieq 'C:\Users\h2005\SeamlessMMO-stage6-diagnostic-55cefaab6c3a47ee9a549102c3321e65' -and [IO.Path]::GetFullPath($S.SourceConfigPath) -ieq 'C:\Users\h2005\SeamlessMMO-stage5\state\runtime.json') 'InitFixedPaths'
    Assert-FreshInit ($S.SourceConfigSha256 -ceq '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA' -and $S.PlanSha256 -ceq 'FC652E9A52977433DCD2FCF9E61E9E50EB28E3BEE0961FE1ACF65F74806CB65B' -and $S.ReviewedReleaseSha256 -ceq '37F1BFA7D66F0CFE045B3F4FF8E5184EA747686379E823E309BDF8A98826E84B') 'InitFixedPins'
    $created=[DateTime]::MinValue;$end=[DateTime]::MinValue
    foreach($n in @('CreatedUtc','StartNotAfterUtc')){$v=[DateTime]::MinValue;Assert-FreshInit ([DateTime]::TryParseExact($S.$n,'o',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind,[ref]$v) -and $v.Kind -eq [DateTimeKind]::Utc) 'InitUtcType';if($n -ceq 'CreatedUtc'){$created=$v}else{$end=$v}}
    Assert-FreshInit ($end -eq $created.AddMinutes(30)) 'InitRequestLifetime'
}
function Read-FreshInitSpec([string]$Path,[string]$Hash){
    $bytes=Get-FreshInitBytes $Path;Assert-FreshInit ($Hash -cmatch '\A[A-F0-9]{64}\z' -and (Get-FreshInitHash $bytes)-ceq $Hash) 'InitSpecHash'
    $fields=@('schemaVersion','kind','ComputerName','OwnerSid','TargetRoot','TargetId','RuntimeDirectory','CandidateInventoryPath','CandidateInventorySha256','SourceConfigPath','SourceConfigSha256','PlanPath','PlanSha256','ReviewedReleasePath','ReviewedReleaseSha256','WrapperPath','WrapperSha256','EvidencePath','RequestId','CreatedUtc','StartNotAfterUtc','OuterBudgetSeconds')
    $s=ConvertFrom-FreshInitFlatJson $bytes $fields;Assert-FreshInitSpec $s;$s
}
function Assert-FreshInitInventory([string]$Directory,[string]$Path,[string]$Hash){
    Assert-FreshInitNoReparse $Directory;Assert-FreshInitNoReparse $Path
    $bytes=Get-FreshInitBytes $Path;Assert-FreshInit ((Get-FreshInitHash $bytes)-ceq $Hash) 'InitInventoryHash'
    try{$doc=[Text.Encoding]::UTF8.GetString($bytes)|ConvertFrom-Json}catch{throw 'InitInventoryJson'}
    Assert-FreshInit ($doc.schemaVersion -eq 1 -and $doc.kind -ceq 'RuntimeCandidateInventory' -and (@($doc.PSObject.Properties.Name|Sort-Object)-join '|') -ceq 'files|kind|schemaVersion') 'InitInventorySchema'
    $pending=New-Object Collections.Generic.Stack[string];$pending.Push([IO.Path]::GetFullPath($Directory));$files=@()
    while($pending.Count -gt 0){foreach($item in Get-ChildItem -LiteralPath ($pending.Pop()) -Force){Assert-FreshInit (($item.Attributes -band [IO.FileAttributes]::ReparsePoint)-eq 0) 'InitReparseRejected';if($item.PSIsContainer){$pending.Push($item.FullName)}elseif($item.Extension -in @('.ps1','.cs')){$files += $item}}}
    Assert-FreshInit ($files.Count -gt 0 -and $files.Count -le 64 -and @($doc.files).Count -eq $files.Count -and @($doc.files.name|Sort-Object -Unique).Count -eq $files.Count -and (($doc.files.name|Sort-Object)-join '|') -ceq (($files.Name|Sort-Object)-join '|')) 'InitCompleteInventory'
    foreach($file in $files){Assert-FreshInit ($file.DirectoryName -ieq [IO.Path]::GetFullPath($Directory)) 'InitSupportNested';$pin=@($doc.files|Where-Object name -ceq $file.Name);Assert-FreshInit ($pin.Count -eq 1 -and (@($pin[0].PSObject.Properties.Name|Sort-Object)-join '|') -ceq 'name|sha256' -and $pin[0].sha256 -cmatch '\A[A-F0-9]{64}\z' -and (Get-FreshInitHash (Get-FreshInitBytes $file.FullName 16777216))-ceq $pin[0].sha256) 'InitSupportPin'}
    Assert-FreshInit (@($files|Where-Object Name -ceq 'FreshDiagnostic-NotebookRuntime.ps1').Count -eq 1 -and @($files|Where-Object Name -ceq 'Runtime.ps1').Count -eq 1) 'InitEntrypointRequired'
}
function Import-FreshInitControlLibrary{
    $path=Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticControlBounded.ps1';Assert-FreshInit ((Get-FreshInitHash (Get-FreshInitBytes $path))-ceq 'CA6297F5F3CD443971248840E23DAD1E1F939809B00F258B546E4702F8332D51') 'InitControlLibraryPin'
    . $path -LibraryOnly
    foreach($name in @('Assert-FreshLaunch','Quote-FreshControlArgument','Stop-FreshOwnedChild','Wait-FreshLaunchDeadline','Wait-FreshStreamDeadline')){Set-Item ('Function:script:'+$name) (Get-Item ('Function:'+$name)).ScriptBlock}
}
function Initialize-FreshInitBoundedIO{
    if('FreshDiagnosticInitialize.BoundedIO' -as [type]){return}
    Add-Type -TypeDefinition @'
using System; using System.IO; using System.Text; using System.Threading.Tasks;
namespace FreshDiagnosticInitialize {
 public static class BoundedIO {
  public static async Task<string> ReadAsync(StreamReader reader, int maximum) {
   var bytes=new byte[4096]; int total=0;
   using(var output=new MemoryStream()) {
    while(true) {
     // One detection byte distinguishes EOF at the exact limit from overflowing output.
     int count=await reader.BaseStream.ReadAsync(bytes,0,Math.Min(bytes.Length,maximum-total+1)).ConfigureAwait(false);
     if(count==0) return new UTF8Encoding(false,true).GetString(output.ToArray());
     total+=count; if(total>maximum) throw new InvalidDataException("InitStreamByteBudget");
     output.Write(bytes,0,count);
    }
   }
  }
 }
}
'@
}
function ConvertFrom-FreshInitPublicResult([string]$Text){
    Assert-FreshInit ([Text.Encoding]::UTF8.GetByteCount($Text) -le 65536 -and $Text.TrimStart().StartsWith('{') -and $Text.TrimEnd().EndsWith('}')) 'InitResultBounds'
    $v=ConvertFrom-FreshInitFlatJson ([Text.Encoding]::UTF8.GetBytes($Text)) @('status','configPath','targetConfigSha256','admissionPath','admissionSha256','bootId','runId','restoreAccepted','stage6Accepted','stage7Accepted')
    Assert-FreshInit ($v.status -is [string] -and $v.status -ceq 'prepared-unstarted') 'InitResultStatus'
    foreach($n in @('configPath','admissionPath','targetConfigSha256','admissionSha256','bootId','runId')){Assert-FreshInit ($v.$n -is [string]) 'InitResultType'}
    foreach($n in @('restoreAccepted','stage6Accepted','stage7Accepted')){Assert-FreshInit ($v.$n -is [bool] -and $v.$n -eq $false) 'InitResultAcceptance'}
    foreach($n in @('targetConfigSha256','admissionSha256')){Assert-FreshInit ($v.$n -cmatch '\A[A-F0-9]{64}\z') 'InitResultHash'}
    foreach($n in @('bootId','runId')){Assert-FreshInit ($v.$n -cmatch '\A[a-f0-9]{32}\z') 'InitResultIdentity'}
    Assert-FreshInit ([IO.Path]::GetFullPath($v.configPath) -ieq 'C:\Users\h2005\SeamlessMMO-stage6-diagnostic-55cefaab6c3a47ee9a549102c3321e65\runtime.json' -and [IO.Path]::GetFullPath($v.admissionPath) -ieq 'C:\Users\h2005\SeamlessMMO-stage6-diagnostic-55cefaab6c3a47ee9a549102c3321e65\public\diagnostic-admission.json') 'InitResultPaths';$v
}
function New-FreshInitChildCommand($Spec,[string]$SpecPathValue,[string]$SpecHash){
    $public=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($Spec|ConvertTo-Json -Compress)))
    $body=@'
$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)
try{
$s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__PUBLIC__'))|ConvertFrom-Json
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$item=Get-Item -LiteralPath $s.WrapperPath -Force
if($item.PSIsContainer -or $item.Length -lt 1 -or $item.Length -gt 16777216){throw 'WrapperBounds'}
$cursor=$item;while($null -ne $cursor){if(($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint)-ne 0){throw 'WrapperReparse'};if($cursor -is [IO.FileInfo]){$cursor=$cursor.Directory}else{$cursor=$cursor.Parent}}
foreach($path in @($s.WrapperPath,$item.DirectoryName)){$acl=Get-Acl -LiteralPath $path;$owner=$acl.Owner;if($owner -notmatch '^S-1-'){$owner=(New-Object Security.Principal.NTAccount($owner)).Translate([Security.Principal.SecurityIdentifier]).Value};if($owner -cne $sid -or -not $acl.AreAccessRulesProtected -or @($acl.Access).Count -ne 2){throw 'WrapperAcl'};$ids=@();foreach($rule in $acl.Access){if($rule.AccessControlType -ne 'Allow' -or $rule.IsInherited -or $rule.FileSystemRights -ne [Security.AccessControl.FileSystemRights]::FullControl){throw 'WrapperAcl'};$ids+=$rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value};if((($ids|Sort-Object)-join '|') -cne ((@($sid,'S-1-5-18')|Sort-Object)-join '|')){throw 'WrapperAcl'}}
$bytes=[IO.File]::ReadAllBytes($s.WrapperPath);$sha=[Security.Cryptography.SHA256]::Create();try{$hash=([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-','')}finally{$sha.Dispose()};if($hash -cne $s.WrapperSha256){throw 'WrapperPin'}
. $s.WrapperPath -LibraryOnly
Assert-FreshInitPrivateFile '__PATH__' $sid
$current=Read-FreshInitSpec '__PATH__' '__HASH__'
Assert-FreshInit (($current|ConvertTo-Json -Compress) -ceq ($s|ConvertTo-Json -Compress)) 'InitSpecChanged'
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
Assert-FreshInit ($env:COMPUTERNAME -ceq $s.ComputerName -and $sid -ceq $s.OwnerSid -and [DateTime]::UtcNow -ge [DateTime]::Parse($s.CreatedUtc).ToUniversalTime() -and [DateTime]::UtcNow -le [DateTime]::Parse($s.StartNotAfterUtc).ToUniversalTime()) 'InitRequestAdmission'
foreach($pair in @(@($s.CandidateInventoryPath,$s.CandidateInventorySha256),@($s.SourceConfigPath,$s.SourceConfigSha256),@($s.PlanPath,$s.PlanSha256),@($s.ReviewedReleasePath,$s.ReviewedReleaseSha256),@($s.WrapperPath,$s.WrapperSha256))){Assert-FreshInitPrivateFile $pair[0] $sid;Assert-FreshInit ((Get-FreshInitHash (Get-FreshInitBytes $pair[0] 16777216))-ceq $pair[1]) 'InitPublicInputPin'}
Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath $s.RuntimeDirectory) $sid
Assert-FreshInitInventory $s.RuntimeDirectory $s.CandidateInventoryPath $s.CandidateInventorySha256
Assert-FreshInitNewTarget $s.TargetRoot
$options=@{Action='Initialize';ReviewedRuntimeManifestPath=$s.CandidateInventoryPath;ReviewedRuntimeManifestSha256=$s.CandidateInventorySha256;SourceConfigPath=$s.SourceConfigPath;SourceConfigSha256=$s.SourceConfigSha256;PlanPath=$s.PlanPath;PlanSha256=$s.PlanSha256;ReviewedReleasePath=$s.ReviewedReleasePath;ReviewedReleaseSha256=$s.ReviewedReleaseSha256}
$lines=@(& (Join-Path $s.RuntimeDirectory 'FreshDiagnostic-NotebookRuntime.ps1') @options)
Assert-FreshInit (@($lines|Where-Object{$_ -isnot [string]}).Count -eq 0) 'InitProviderResultType'
$result=ConvertFrom-FreshInitPublicResult ($lines -join [Environment]::NewLine)
$inventory=[Text.Encoding]::UTF8.GetString((Get-FreshInitBytes $s.CandidateInventoryPath))|ConvertFrom-Json
$script:RuntimeReviewedCandidatePins=@($inventory.files|ForEach-Object{[pscustomobject]@{path=(Join-Path $s.RuntimeDirectory $_.name);sha256=$_.sha256}});$script:RuntimeReviewedCandidateBound=$true
. (Join-Path $s.RuntimeDirectory 'Runtime.ps1')
Assert-RuntimeFixedConfigHash $result.configPath $result.targetConfigSha256
$c=Read-RuntimeConfig $result.configPath;Assert-RuntimeBundle $c
$ctx=Read-RuntimeDiagnosticAdmission $c $result.configPath $result.admissionPath $result.admissionSha256 'Capture' 'BindingOnly'
Assert-FreshInit ((Get-RuntimeProfile $c).kind -ceq 'FreshDiagnostic' -and $c.stateRoot -ieq $s.TargetRoot -and $c.ownerSid -ceq $s.OwnerSid -and $c.bundleId -ceq '6DE685901B5371225FF58C4A9DD78B8B2AB65B378F52DE370BD9EF132A784882' -and $c.isolation.id -ceq $s.TargetId -and $c.isolation.sourceConfigSha256 -ceq $s.SourceConfigSha256 -and $c.isolation.reviewedReleaseSha256 -ceq $s.ReviewedReleaseSha256) 'InitPublishedConfigBinding'
Assert-FreshInit ($ctx.targetConfigSha256 -ceq $result.targetConfigSha256 -and $ctx.candidateRuntimeInventorySha256 -ceq $s.CandidateInventorySha256 -and $ctx.candidateRuntimeInventoryPath -ieq $s.CandidateInventoryPath -and $ctx.bootId -ceq $result.bootId -and $ctx.runId -ceq $result.runId) 'InitPublishedAdmissionBinding'
Assert-FreshInitInventory $s.RuntimeDirectory $s.CandidateInventoryPath $s.CandidateInventorySha256
foreach($pair in @(@($s.SourceConfigPath,$s.SourceConfigSha256),@($s.PlanPath,$s.PlanSha256),@($s.ReviewedReleasePath,$s.ReviewedReleaseSha256),@($result.configPath,$result.targetConfigSha256),@($result.admissionPath,$result.admissionSha256))){Assert-FreshInit ((Get-FreshInitHash (Get-FreshInitBytes $pair[0] 16777216))-ceq $pair[1]) 'InitPostPublicationChanged'}
[Console]::Write(($result|ConvertTo-Json -Compress))
}catch{exit 1}
'@
    # All interpolated values are public. Single quotes in paths are doubled as PowerShell literals.
    $body.Replace('__PUBLIC__',$public).Replace('__PATH__',$SpecPathValue.Replace("'","''")).Replace('__HASH__',$SpecHash)
}
function ConvertTo-FreshInitEncoded([string]$Body){
    $buffer=New-Object IO.MemoryStream;$zip=New-Object IO.Compression.GZipStream($buffer,[IO.Compression.CompressionMode]::Compress,$true)
    try{$bytes=[Text.Encoding]::UTF8.GetBytes($Body);$zip.Write($bytes,0,$bytes.Length)}finally{$zip.Dispose()}
    $payload=[Convert]::ToBase64String($buffer.ToArray());$buffer.Dispose()
    $stub='$m=New-Object IO.MemoryStream(,[Convert]::FromBase64String('''+$payload+'''));$z=New-Object IO.Compression.GZipStream($m,[IO.Compression.CompressionMode]::Decompress);$r=New-Object IO.StreamReader($z,[Text.Encoding]::UTF8);try{& ([ScriptBlock]::Create($r.ReadToEnd()))}finally{$r.Dispose();$z.Dispose();$m.Dispose()}'
    # Direct ProcessStartInfo launches CreateProcess without cmd.exe's 8191-character ceiling.
    # Reserve over 2 KiB below Windows' 32767-character command-line limit for exe/flags/quoting.
    $encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($stub));Assert-FreshInit ($encoded.Length -le 30000) 'InitCommandBudget';$encoded
}
function Invoke-FreshInitOwnedController([string]$Exe,[string[]]$Arguments,[double]$BudgetSeconds){
    Initialize-FreshInitBoundedIO;$p=$null;$started=$false;$forced=$false;$failure=$null;$result=$null;$start=$null;$elapsed=0
    try{
        $info=New-Object Diagnostics.ProcessStartInfo;$info.FileName=$Exe;$info.Arguments=(@($Arguments|ForEach-Object{Quote-FreshControlArgument $_})-join ' ');$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true;$info.StandardOutputEncoding=New-Object Text.UTF8Encoding($false);$info.StandardErrorEncoding=New-Object Text.UTF8Encoding($false)
        $p=New-Object Diagnostics.Process;$p.StartInfo=$info;[void]$p.Start();$watch=[Diagnostics.Stopwatch]::StartNew();$started=$true;$start=$p.StartTime.ToUniversalTime()
        $out=[FreshDiagnosticInitialize.BoundedIO]::ReadAsync($p.StandardOutput,65536);$err=[FreshDiagnosticInitialize.BoundedIO]::ReadAsync($p.StandardError,65536)
        while(-not $p.WaitForExit(100)){Assert-FreshInit ($watch.Elapsed.TotalSeconds -lt $BudgetSeconds -and -not $out.IsFaulted -and -not $err.IsFaulted) 'InitControllerDeadlineOrStreamBudget'}
        Wait-FreshStreamDeadline $out $watch $BudgetSeconds 'InitStreamDeadline';Wait-FreshStreamDeadline $err $watch $BudgetSeconds 'InitStreamDeadline'
        Assert-FreshInit ($watch.Elapsed.TotalSeconds -lt $BudgetSeconds -and $p.ExitCode -eq 0) 'InitControllerRejected'
        $stderrText=$err.GetAwaiter().GetResult();Assert-FreshInit ([string]::IsNullOrEmpty($stderrText)) 'InitProviderStderr';$result=ConvertFrom-FreshInitPublicResult ($out.GetAwaiter().GetResult())
    }catch{$failure='initialize-rejected-or-timed-out'}finally{
        if($started){$elapsed=$watch.Elapsed.TotalSeconds}
        try{if($started){$forced=Stop-FreshOwnedChild $p $start $Exe}}catch{$failure='initialize-controller-cleanup-unknown'}
    }
    $record=[pscustomobject]@{status=$(if($null -eq $failure){'prepared-unstarted'}else{$failure});childPid=$(if($started){$p.Id}else{0});childStartUtc=$(if($started){$start.ToString('o')}else{$null});childExe=$Exe;childExitCode=$(if($started -and $p.HasExited){$p.ExitCode}else{$null});elapsedSeconds=$elapsed;outerBudgetSeconds=$BudgetSeconds;forcedOwnedController=[bool]$forced;cleanupStatus='target-and-utility-descendants-unknown';gameHostForcedTermination=$false;sourceForcedTermination=$false;stage6Accepted=$false;stage7Accepted=$false;result=$result}
    if($null -ne $p){$p.Dispose()};$record
}
function Protect-FreshInitNewEvidence([string]$Path,[string]$Sid){
    $acl=New-Object Security.AccessControl.FileSecurity;$owner=New-Object Security.Principal.SecurityIdentifier($Sid);$acl.SetOwner($owner);$acl.SetAccessRuleProtection($true,$false)
    foreach($id in @($owner,(New-Object Security.Principal.SecurityIdentifier('S-1-5-18')))){$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($id,'FullControl','Allow')))}
    Set-Acl -LiteralPath $Path -AclObject $acl;Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath $Path) $Sid
}
if($LibraryOnly){return}
Import-FreshInitControlLibrary
$s=Read-FreshInitSpec $SpecPath $SpecSha256;$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
Assert-FreshInit ($env:COMPUTERNAME -ceq $s.ComputerName -and $sid -ceq $s.OwnerSid) 'InitNotebookOwnerRequired'
Assert-FreshInitPrivateFile $SpecPath $sid
Assert-FreshInit ([IO.Path]::GetFullPath($s.WrapperPath) -ieq $PSCommandPath -and (Get-FreshInitHash (Get-FreshInitBytes $s.WrapperPath 16777216))-ceq $s.WrapperSha256) 'InitWrapperPin'
Assert-FreshInit ([DateTime]::UtcNow -ge [DateTime]::Parse($s.CreatedUtc).ToUniversalTime() -and [DateTime]::UtcNow -le [DateTime]::Parse($s.StartNotAfterUtc).ToUniversalTime()) 'InitRequestExpired'
$evidence=Assert-FreshInitPath $s.EvidencePath;Assert-FreshInitNoReparse $evidence;$parent=[IO.Path]::GetDirectoryName($evidence);Assert-FreshInitPrivateDescriptor (Get-Acl -LiteralPath $parent) $sid
Assert-FreshInit ([IO.Path]::GetFileName($evidence) -ceq ('initialize-'+$s.RequestId+'.json') -and [IO.Path]::GetFullPath($evidence) -ine [IO.Path]::GetFullPath($SpecPath)) 'InitEvidenceRequestBinding'
foreach($root in @('C:\Users\h2005\SeamlessMMO-stage5',$s.TargetRoot,$s.RuntimeDirectory)){Assert-FreshInit (-not $evidence.StartsWith([IO.Path]::GetFullPath($root).TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) 'InitEvidenceOutsideTargetAndSource'}
$reservation=[IO.File]::Open($evidence,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
try{
    Protect-FreshInitNewEvidence $evidence $sid
    $command=New-FreshInitChildCommand $s ([IO.Path]::GetFullPath($SpecPath)) $SpecSha256;$encoded=ConvertTo-FreshInitEncoded $command
    $record=Invoke-FreshInitOwnedController (Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/powershell.exe') @('-NoProfile','-NonInteractive','-WindowStyle','Hidden','-EncodedCommand',$encoded) 1200
    $record|Add-Member requestId $s.RequestId;$record|Add-Member specSha256 $SpecSha256
    $bytes=[Text.Encoding]::UTF8.GetBytes(($record|ConvertTo-Json -Depth 6));$reservation.Write($bytes,0,$bytes.Length);$reservation.Flush($true)
}finally{$reservation.Dispose()}
$record|ConvertTo-Json -Depth 6 -Compress|Write-Output
if($record.status -cne 'prepared-unstarted'){throw 'InitializeRejectedRetainPartialTarget'}
