[CmdletBinding()]
param([switch]$LibraryOnly,[string]$RequestPath,[string]$RequestSha256,[switch]$InternalChild)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
# NOTE execution is delegated to Root after independent review; this worker never runs the CLI.
function Assert-SourceLease([bool]$Value,[string]$Code){if(-not $Value){throw $Code}}
function Assert-SourceLeaseNoReparse([string]$Path){
    $i=Get-Item -LiteralPath ([IO.Path]::GetFullPath($Path)) -Force
    while($null -ne $i){Assert-SourceLease (($i.Attributes -band [IO.FileAttributes]::ReparsePoint)-eq 0) 'SourceLeaseReparse';if($i -is [IO.FileInfo]){$i=$i.Directory}else{$i=$i.Parent}}
}
function Get-SourceLeaseFileBytes([string]$Path,[int]$Maximum=1048576){
    Assert-SourceLeaseNoReparse $Path
    $s=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try{Assert-SourceLease ($s.Length -gt 0 -and $s.Length -le $Maximum) 'SourceLeaseInputBounds';$b=New-Object byte[] ([int]$s.Length);$o=0;while($o -lt $b.Length){$n=$s.Read($b,$o,$b.Length-$o);Assert-SourceLease ($n -gt 0) 'SourceLeaseReadIncomplete';$o+=$n};Assert-SourceLease ($s.ReadByte() -eq -1) 'SourceLeaseInputChanged';,$b}finally{$s.Dispose()}
}
function Get-SourceLeaseHash([byte[]]$Bytes){$h=[Security.Cryptography.SHA256]::Create();try{([BitConverter]::ToString($h.ComputeHash($Bytes))).Replace('-','')}finally{$h.Dispose()}}
function ConvertFrom-SourceLeaseJson([string]$Text){try{if((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')){$Text|ConvertFrom-Json -DateKind String}else{$Text|ConvertFrom-Json}}catch{throw 'SourceLeaseShape'}}
function Assert-SourceLeasePrivateInput([string]$Path){
    Assert-SourceLeaseNoReparse $Path;$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$acl=Get-Acl -LiteralPath $Path
    $owner=$acl.Owner;if($owner -notmatch '^S-1-'){$owner=(New-Object Security.Principal.NTAccount($owner)).Translate([Security.Principal.SecurityIdentifier]).Value}
    Assert-SourceLease ($owner -ceq $sid -and $acl.AreAccessRulesProtected -and @($acl.Access).Count -eq 2) 'SourceLeasePrivateAcl'
    $ids=@();foreach($rule in $acl.Access){Assert-SourceLease ($rule.AccessControlType -eq 'Allow' -and -not $rule.IsInherited -and $rule.FileSystemRights -eq [Security.AccessControl.FileSystemRights]::FullControl) 'SourceLeasePrivateAcl';$ids+=$rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value}
    Assert-SourceLease ((($ids|Sort-Object)-join '|') -ceq ((@($sid,'S-1-5-18')|Sort-Object)-join '|')) 'SourceLeasePrivateAcl'
}
function Protect-SourceLeaseNewEvidence([string]$Path){
    Assert-SourceLeaseNoReparse $Path;$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl=New-Object Security.AccessControl.FileSecurity;$acl.SetOwner($sid);$acl.SetAccessRuleProtection($true,$false)
    foreach($identity in @($sid,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'))){$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($identity,[Security.AccessControl.FileSystemRights]::FullControl,[Security.AccessControl.AccessControlType]::Allow)))}
    Set-Acl -LiteralPath $Path -AclObject $acl;Assert-SourceLeasePrivateInput $Path
}
function ConvertFrom-SourceLeaseFlatJson([string]$Text,[string[]]$Fields){
    # Fixed flat grammar: escaped field names, duplicates, nested data and non-canonical shapes fail closed.
    Assert-SourceLease ($Text.Length -le 4096 -and $Text.Trim() -match '^\{.*\}$' -and $Text -notmatch '[\r\n]') 'SourceLeaseShape'
    $keys=@([regex]::Matches($Text,'"([^"\\]*)"\s*:')|ForEach-Object{$_.Groups[1].Value})
    Assert-SourceLease ($keys.Count -eq $Fields.Count -and (($keys|Sort-Object)-join '|') -ceq (($Fields|Sort-Object)-join '|')) 'SourceLeaseShape'
    $v=ConvertFrom-SourceLeaseJson $Text
    Assert-SourceLease ((@($v.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (($Fields|Sort-Object)-join '|')) 'SourceLeaseShape';$v
}
function ConvertTo-SourceLeaseIdentityField([string]$ZoneId,[long]$RuntimeGeneration,[string]$UserId,[long]$SessionEpoch,[string]$PlacementId){
    $g=[Guid]::Empty;Assert-SourceLease ([Guid]::TryParseExact($PlacementId,'D',[ref]$g) -and $PlacementId -ceq $g.ToString('D') -and $RuntimeGeneration -gt 0 -and $RuntimeGeneration -le 9000000000000 -and $SessionEpoch -gt 0) 'SourceLeaseIdentity'
    $utf8=New-Object Text.UTF8Encoding($false,$true);$s=New-Object IO.MemoryStream
    try{foreach($p in @(@{text=$ZoneId},@{number=$RuntimeGeneration},@{text=$UserId},@{number=$SessionEpoch},@{text=$PlacementId})){
        if($p.ContainsKey('text')){try{$b=$utf8.GetBytes($p.text)}catch{throw 'SourceLeaseIdentity'};Assert-SourceLease (-not [string]::IsNullOrWhiteSpace($p.text) -and $b.Length -le 128 -and $p.text.IndexOf([char]0xfffd) -lt 0) 'SourceLeaseIdentity';$l=[BitConverter]::GetBytes([int]$b.Length);if([BitConverter]::IsLittleEndian){[Array]::Reverse($l)};$s.Write($l,0,4);$s.Write($b,0,$b.Length)}else{$b=[BitConverter]::GetBytes([long]$p.number);if([BitConverter]::IsLittleEndian){[Array]::Reverse($b)};$s.Write($b,0,8)}
    };'i:'+(Get-SourceLeaseHash $s.ToArray()).ToLowerInvariant()}finally{$s.Dispose()}
}
function ConvertFrom-SourceLeaseTime([string]$Raw){
    Assert-SourceLease ($Raw.Length -le 128 -and $Raw -cmatch '\A([0-9]{1,11})\r?\n([0-9]{1,6})\r?\n?\z') 'SourceLeaseClock'
    $sec=[long]$Matches[1];$micro=[long]$Matches[2];Assert-SourceLease ($micro -le 999999) 'SourceLeaseClock';$sec*1000+[long][Math]::Floor($micro/1000.0)
}
function Get-SourceLeaseClassification([string]$Lease1,[string]$Guard1,[string]$Lease2,[string]$Guard2,[long]$T0,[long]$T1){
    if($T0 -lt 0 -or $T1 -lt $T0){return 'ClockUnknown'}
    if($Lease1 -ceq '' -or $Lease2 -ceq ''){return 'MissingLease'}
    if($Guard1 -ceq '' -or $Guard2 -ceq ''){return 'MissingGuard'}
    if($Lease1 -cne $Lease2 -or $Guard1 -cne $Guard2){return 'ChangedSample'}
    try{
        Assert-SourceLease ($Guard1.Length -le 1024) 'SourceLeaseShape';$l=ConvertFrom-SourceLeaseFlatJson $Lease1 @('h','q','m','t','e')
        foreach($f in @('h','q')){Assert-SourceLease ($l.$f -is [string] -and $l.$f -cmatch '\A[A-Fa-f0-9]{32}\z') 'SourceLeaseShape'}
        Assert-SourceLease ($l.m -is [string] -and $l.m -cin @('active','recovery') -and $l.t -is [string] -and $l.t -cmatch '\A[1-9][0-9]{0,18}\z') 'SourceLeaseShape'
        $token=0L;Assert-SourceLease ([long]::TryParse($l.t,[ref]$token) -and $token -gt 0) 'SourceLeaseShape'
        Assert-SourceLease (($l.e -is [int] -or $l.e -is [long] -or $l.e -is [double]) -and -not [double]::IsNaN([double]$l.e) -and -not [double]::IsInfinity([double]$l.e) -and $l.e -gt 0 -and $l.e -le 9007199254740991 -and [Math]::Floor([double]$l.e) -eq $l.e) 'SourceLeaseShape'
        Assert-SourceLease ($Guard1 -ceq ($l.h+'|'+$l.q+'|'+$l.m+'|'+$l.t)) 'SourceLeaseShape'
        if($l.e -le $T0){return 'ExpiredStableHint'};if($l.e -gt $T1){return 'UnexpiredAtSampleHint'};return 'BoundaryUnknown'
    }catch{return 'Malformed'}
}
function Get-SourceLeaseHints([string[]]$Roots,[Diagnostics.Stopwatch]$Watch){
    Assert-SourceLease ($Roots.Count -eq 4 -and @($Roots|Sort-Object -Unique).Count -eq 4) 'SourceLeaseRoots'
    $hints=New-Object Collections.Generic.List[string];$entries=0
    foreach($root in $Roots){[void](Get-SourceLeaseRemaining $Watch);Assert-SourceLeaseNoReparse $root;Assert-SourceLease ((Get-Item -LiteralPath $root -Force).PSIsContainer) 'SourceLeaseRoots'
        # Metadata enumeration only: no file handle/content/hash/header/sidecar/Probe call.
        foreach($entry in [IO.Directory]::EnumerateFileSystemEntries($root)){
            [void](Get-SourceLeaseRemaining $Watch);$entries++;Assert-SourceLease ($entries -le 256) 'SourceLeaseMetadataLimit';$attributes=[IO.File]::GetAttributes($entry);Assert-SourceLease (($attributes -band [IO.FileAttributes]::ReparsePoint)-eq 0) 'SourceLeaseReparse'
            $name=[IO.Path]::GetFileName($entry)
            if(($attributes -band [IO.FileAttributes]::Directory)-eq 0 -and $name -cmatch '\A[0-9a-f]{64}\.outbox\z'){$hints.Add('i:'+$name.Substring(0,64));Assert-SourceLease ($hints.Count -le 64) 'SourceLeaseHintLimit'}
        }
    };Assert-SourceLease (@($hints|Sort-Object -Unique).Count -eq $hints.Count) 'SourceLeaseDuplicateHint';,$hints.ToArray()
}
function New-SourceLeaseQuery([string]$ContainerId,[string]$RegistryPrefix,[ValidateSet('TIME','HGET','HLEN')][string]$Command,[ValidateSet('Lease','Guard')][string]$Key='Lease',[string]$Field=''){
    Assert-SourceLease ($ContainerId -cmatch '\A[0-9a-f]{64}\z' -and $RegistryPrefix -cmatch '\A[A-Za-z0-9:_-]{1,128}\z') 'SourceLeaseQueryBinding'
    $root=$RegistryPrefix+':{zone-registry}';$suffix=':outbox-leases';if($Key -ceq 'Guard'){$suffix=':outbox-lease-guards'}
    if($Command -ceq 'HGET'){Assert-SourceLease ($Field -cmatch '\Ai:[0-9a-f]{64}\z') 'SourceLeaseQueryField';[pscustomobject]@{Arguments=@('exec','-i',$ContainerId,'redis-cli','--raw','-x','HGET',($root+$suffix));PrivateStdin=$Field;Maximum=4096;Command=$Command}}
    elseif($Command -ceq 'TIME'){Assert-SourceLease ($Field -ceq '') 'SourceLeaseQueryField';[pscustomobject]@{Arguments=@('exec',$ContainerId,'redis-cli','--raw','TIME');PrivateStdin='';Maximum=128;Command=$Command}}
    else{Assert-SourceLease ($Field -ceq '') 'SourceLeaseQueryField';[pscustomobject]@{Arguments=@('exec',$ContainerId,'redis-cli','--raw','HLEN',($root+$suffix));PrivateStdin='';Maximum=32;Command=$Command}}
}
function Get-SourceLeaseRemaining([Diagnostics.Stopwatch]$Watch){Assert-SourceLease ($Watch.IsRunning -and $Watch.Elapsed.TotalSeconds -lt 30) 'SourceLeaseDeadline';[Math]::Min(5.0,30.0-$Watch.Elapsed.TotalSeconds)}
function New-SourceLeaseAggregate {
    $counts=[ordered]@{};foreach($e in @('ExpiredStableHint','UnexpiredAtSampleHint','BoundaryUnknown','MissingLease','MissingGuard','ChangedSample','Malformed','ClockUnknown','OwnershipMismatch','Incomplete')){$counts[$e]=0}
    [ordered]@{schemaVersion=1;kind='Source15LeaseMetadataObservation';status='Incomplete';actualEligibility=$false;counts=$counts;hintCount=0;headersVerified=$false;exactOld8Cohort=$false;authoritySnapshot=$false;abaExcluded=$false;saveConfirmed=$false;stage6=$false;gameCleanupConfirmed=$false}
}
function Invoke-SourceLeaseSamples([string[]]$Hints,[scriptblock]$Query,[scriptblock]$Ownership,[Diagnostics.Stopwatch]$Watch){
    Assert-SourceLease ($Hints.Count -le 64 -and @($Hints|Sort-Object -Unique).Count -eq $Hints.Count) 'SourceLeaseHintLimit';foreach($hint in $Hints){Assert-SourceLease ($hint -cmatch '\Ai:[0-9a-f]{64}\z') 'SourceLeaseQueryField'}
    $result=New-SourceLeaseAggregate;$result.hintCount=$Hints.Count
    try{foreach($hint in $Hints){
        [void](Get-SourceLeaseRemaining $Watch);Assert-SourceLease ([bool](& $Ownership)) 'SourceLeaseOwnership'
        $t0=ConvertFrom-SourceLeaseTime (& $Query 'TIME' 'Lease' '' (Get-SourceLeaseRemaining $Watch))
        $l1=& $Query 'HGET' 'Lease' $hint (Get-SourceLeaseRemaining $Watch);$g1=& $Query 'HGET' 'Guard' $hint (Get-SourceLeaseRemaining $Watch)
        $l2=& $Query 'HGET' 'Lease' $hint (Get-SourceLeaseRemaining $Watch);$g2=& $Query 'HGET' 'Guard' $hint (Get-SourceLeaseRemaining $Watch)
        $t1=ConvertFrom-SourceLeaseTime (& $Query 'TIME' 'Lease' '' (Get-SourceLeaseRemaining $Watch));Assert-SourceLease ([bool](& $Ownership)) 'SourceLeaseOwnership'
        $enum=Get-SourceLeaseClassification $l1 $g1 $l2 $g2 $t0 $t1;$result.counts[$enum]++
        $l1=$null;$l2=$null;$g1=$null;$g2=$null
    };[void](Get-SourceLeaseRemaining $Watch);$result.status='LimitedObservationComplete'}catch{$result.counts.Incomplete++;if($_.Exception.Message -ceq 'SourceLeaseOwnership'){$result.counts.OwnershipMismatch++};$result.status='Incomplete'}finally{$l1=$null;$l2=$null;$g1=$null;$g2=$null};$result
}
function Import-SourceLeaseRuntime([string]$ConfigPath,[string]$RuntimePath,[scriptblock]$Work){
    # The fixed config supplies the complete seven-code pins; no secrets/TLS/store startup APIs run.
    $configBytes=Get-SourceLeaseFileBytes $ConfigPath;Assert-SourceLease ((Get-SourceLeaseHash $configBytes) -ceq '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA') 'SourceLeaseConfigPin'
    try{$config=[Text.Encoding]::UTF8.GetString($configBytes)|ConvertFrom-Json}catch{throw 'SourceLeaseConfigShape'}
    $expected=@('ComponentHost.ps1','Control-NotebookRuntime.ps1','MachineCertificateIdentity.cs','ProcessIO.cs','Runtime.ps1','Setup-NotebookRuntime.ps1','Test-RuntimePure.ps1')
    Assert-SourceLease ($config.runtimeFiles.Count -eq 7) 'SourceLeaseRuntimePins';$names=@()
    foreach($pin in $config.runtimeFiles){$name=[IO.Path]::GetFileName($pin.path);$names+=$name;Assert-SourceLease ($pin.sha256 -cmatch '\A[A-Fa-f0-9]{64}\z') 'SourceLeaseRuntimePins';Assert-SourceLease ((Get-SourceLeaseHash (Get-SourceLeaseFileBytes $pin.path)) -ceq $pin.sha256.ToUpperInvariant()) 'SourceLeaseRuntimePins'}
    Assert-SourceLease ((($names|Sort-Object)-join '|') -ceq (($expected|Sort-Object)-join '|')) 'SourceLeaseRuntimePins'
    Assert-SourceLease (@($config.runtimeFiles|Where-Object{$_.path -ceq $RuntimePath -and [IO.Path]::GetFileName($_.path) -ceq 'Runtime.ps1'}).Count -eq 1) 'SourceLeaseRuntimePins'
    . $RuntimePath
    $validated=Read-RuntimeConfig $ConfigPath
    Assert-SourceLease (($validated|ConvertTo-Json -Depth 30 -Compress) -ceq ($config|ConvertTo-Json -Depth 30 -Compress)) 'SourceLeaseConfigChanged'
    if($null -ne $Work){& $Work $validated;return}
    # Imported helpers remain scoped here; no defaults acquire or read secrets.
    [pscustomobject]@{Config=$validated;ActualEligibility=$false;Reason='IndependentReviewAndNoteOwnershipRequired'}
}
function Initialize-SourceLeaseProcessType {
    if('SourceLeaseObservation.BoundedProcess' -as [type]){return}
    Add-Type -TypeDefinition @'
using System;using System.IO;using System.Text;using System.Diagnostics;using System.Threading;using System.Threading.Tasks;
namespace SourceLeaseObservation {
 public sealed class Result { public bool Complete; public byte[] Output; }
 public static class BoundedProcess {
  static byte[] Read(Stream s,int max){using(var m=new MemoryStream()){byte[] b=new byte[1024];while(true){int n=s.Read(b,0,Math.Min(b.Length,max+1-(int)m.Length));if(n==0)return m.ToArray();m.Write(b,0,n);if(m.Length>max)throw new Exception("Bounds");}}}
  public static Result Run(string exe,string args,string input,double seconds,int max){
   var r=new Result();var p=new Process();p.StartInfo=new ProcessStartInfo(exe,args){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
   DateTime start=DateTime.MinValue;var w=Stopwatch.StartNew();
   try{if(!p.Start())return r;start=p.StartTime.ToUniversalTime();
    var o=Task.Factory.StartNew(()=>Read(p.StandardOutput.BaseStream,max));var e=Task.Factory.StartNew(()=>Read(p.StandardError.BaseStream,1024));
    var i=Task.Factory.StartNew(()=>{if(input.Length>0){byte[] b=new UTF8Encoding(false,true).GetBytes(input);p.StandardInput.BaseStream.Write(b,0,b.Length);}p.StandardInput.Close();});
    while(w.Elapsed.TotalSeconds<seconds){if(o.IsFaulted||e.IsFaulted||i.IsFaulted)break;if(p.HasExited&&o.IsCompleted&&e.IsCompleted&&i.IsCompleted){if(p.ExitCode==0&&e.Result.Length==0){r.Complete=true;r.Output=o.Result;}break;}Thread.Sleep(5);}
   }catch{r.Complete=false;}
   finally{try{if(!p.HasExited&&p.StartTime.ToUniversalTime()==start&&String.Equals(p.MainModule.FileName,exe,StringComparison.OrdinalIgnoreCase))p.Kill();}catch{}p.Dispose();}
   // No descendant/server-side cleanup claim. Arbitrary stderr/exception messages never leave this boundary.
   return r;
  }
 }
}
'@ | Out-Null
}
function ConvertTo-SourceLeaseArguments([string[]]$Arguments){
    $parts=@();foreach($a in $Arguments){Assert-SourceLease ($null -ne $a -and $a.IndexOf([char]0) -lt 0 -and $a -notmatch '[\r\n]') 'SourceLeaseArgument';$escaped=[regex]::Replace($a,'(\\*)"','$1$1\"');$escaped=[regex]::Replace($escaped,'(\\+)$','$1$1');$parts+='"'+$escaped+'"'};$parts -join ' '
}
function Invoke-SourceLeaseProcess([string]$Exe,[string[]]$Arguments,[string]$PrivateStdin,[double]$Seconds,[int]$Maximum){
    Assert-SourceLease ($Seconds -gt 0 -and $Seconds -le 30 -and $Maximum -le 65536) 'SourceLeaseDeadline';Initialize-SourceLeaseProcessType
    $r=[SourceLeaseObservation.BoundedProcess]::Run($Exe,(ConvertTo-SourceLeaseArguments $Arguments),$PrivateStdin,$Seconds,$Maximum)
    Assert-SourceLease $r.Complete 'SourceLeaseQueryIncomplete'
    try{(New-Object Text.UTF8Encoding($false,$true)).GetString($r.Output)}catch{throw 'SourceLeaseEncoding'}
}
function Invoke-SourceLeaseReadonlyQuery([string]$Docker,[string]$DockerSha,[string]$ContainerId,[string]$Prefix,[string]$Command,[string]$Key,[string]$Field,[Diagnostics.Stopwatch]$Watch){
    Assert-SourceLease ((Get-SourceLeaseHash (Get-SourceLeaseFileBytes $Docker 104857600)) -ceq $DockerSha) 'SourceLeaseDockerPin'
    $q=New-SourceLeaseQuery $ContainerId $Prefix $Command $Key $Field;$max=$q.Maximum;if($Key -ceq 'Guard'){$max=1024}
    $raw=Invoke-SourceLeaseProcess $Docker $q.Arguments $q.PrivateStdin (Get-SourceLeaseRemaining $Watch) ($max+2)
    if($Command -ceq 'TIME'){return $raw}
    Assert-SourceLease ($raw.EndsWith("`n")) 'SourceLeaseFraming';$raw=$raw.Substring(0,$raw.Length-1);if($raw.EndsWith("`r")){$raw=$raw.Substring(0,$raw.Length-1)}
    Assert-SourceLease ((New-Object Text.UTF8Encoding($false,$true)).GetByteCount($raw) -le $max -and $raw -notmatch '[\r\n]') 'SourceLeaseFraming';$raw
}
function Read-SourceLeaseRequest([string]$Path,[string]$Sha){
    Assert-SourceLease ($Sha -cmatch '\A[A-F0-9]{64}\z') 'SourceLeaseRequestPin';Assert-SourceLeasePrivateInput $Path;Assert-SourceLeasePrivateInput ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Path)));$b=Get-SourceLeaseFileBytes $Path;Assert-SourceLease ((Get-SourceLeaseHash $b) -ceq $Sha) 'SourceLeaseRequestPin'
    $fields=@('Kind','OperationId','SourceConfigPath','RuntimePath','BackendManifestPath','NativeProofPath','NativeProofSha256','ZMDllPath','PdbProofPath','PdbProofSha256','DockerPath','DockerSha256','HelperSha256','ControllerPath','ControllerSha256','OperationDirectory','OutputPath','StartNotAfterUtc')
    $r=ConvertFrom-SourceLeaseFlatJson ([Text.Encoding]::UTF8.GetString($b)) $fields
    foreach($f in $fields){Assert-SourceLease ($r.$f -is [string] -and -not [string]::IsNullOrWhiteSpace($r.$f)) 'SourceLeaseRequestShape'}
    Assert-SourceLease ($r.Kind -ceq 'Source15LeaseMetadataObservation' -and $r.OperationId -cmatch '\A[a-f0-9]{32}\z') 'SourceLeaseRequestShape'
    foreach($f in @('NativeProofSha256','PdbProofSha256','DockerSha256','HelperSha256','ControllerSha256')){Assert-SourceLease ($r.$f -cmatch '\A[A-F0-9]{64}\z') 'SourceLeaseRequestShape'}
    $deadline=[DateTime]::MinValue;Assert-SourceLease ([DateTime]::TryParseExact($r.StartNotAfterUtc,'yyyy-MM-ddTHH:mm:ss.fffffffZ',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::AdjustToUniversal,[ref]$deadline) -and $deadline -gt [DateTime]::UtcNow -and $deadline -le [DateTime]::UtcNow.AddMinutes(30)) 'SourceLeaseAdmissionExpired'
    foreach($f in @('SourceConfigPath','RuntimePath','BackendManifestPath','NativeProofPath','ZMDllPath','PdbProofPath','DockerPath','ControllerPath','OperationDirectory')){Assert-SourceLease ([IO.Path]::IsPathRooted($r.$f)) 'SourceLeasePath';Assert-SourceLeaseNoReparse $r.$f}
    Assert-SourceLease ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Path)) -ceq [IO.Path]::GetFullPath($r.OperationDirectory) -and [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($r.OutputPath)) -ceq [IO.Path]::GetFullPath($r.OperationDirectory) -and -not(Test-Path -LiteralPath $r.OutputPath)) 'SourceLeaseOutputBoundary'
    Assert-SourceLeasePrivateInput $r.NativeProofPath;Assert-SourceLeasePrivateInput $r.PdbProofPath
    Assert-SourceLease ((Get-SourceLeaseHash (Get-SourceLeaseFileBytes $r.DockerPath 104857600)) -ceq $r.DockerSha256) 'SourceLeaseDockerPin'
    Assert-SourceLease ((Get-SourceLeaseHash (Get-SourceLeaseFileBytes $PSCommandPath)) -ceq $r.HelperSha256 -and (Get-SourceLeaseHash (Get-SourceLeaseFileBytes $r.ControllerPath 104857600)) -ceq $r.ControllerSha256) 'SourceLeaseHelperPin';$r
}
function Assert-SourceLeaseNative($Config,$Proof){
    Assert-SourceLease ($Proof.kind -ceq 'Source15ExactNativeOwnerProof' -and $Proof.sourceConfigSha256 -ceq '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA' -and $Proof.bundleId -ceq '654AAD6EEF583845746C536CA6C9704BA9DE84CE1FD15E8A50B4D9968D5F802C' -and $Proof.runtimeCodeDigest -ceq '36FC4DF303B5898D82E57A0F77AB96C0752CD28F9ADBAA7203B42C99903044F4' -and $Proof.ownerSid -ceq $Config.ownerSid -and @($Proof.processes).Count -eq 8) 'SourceLeaseNativeProof'
    $expected=@('Auth','ZoneManager','Progress','Gateway','StarterTown','StarterTownWest','StarterTownEast','StarterTownSouth');Assert-SourceLease ((@($Proof.processes.component|Sort-Object)-join '|') -ceq (($expected|Sort-Object)-join '|')) 'SourceLeaseNativeProof'
    foreach($record in $Proof.processes){
        Assert-SourceLease ($record.pid -is [int] -and $record.pid -gt 0 -and $record.hostPid -is [int] -and $record.hostPid -gt 0 -and $record.taskName -is [string] -and $record.taskName -cmatch '\ASeamlessMMO-stage5-s4u-654AAD6EEF58-[a-f0-9]{32}-(Auth|ZoneManager|Progress|Gateway|StarterTown(?:West|East|South)?)\z') 'SourceLeaseNativeProof'
        $spec=New-RuntimeTaskSpec $Config $Request.SourceConfigPath $record.component $record.bootId ([IO.Path]::GetDirectoryName($Request.RuntimePath));Assert-SourceLease ($spec.name -ceq $record.taskName -and $spec.executable -ceq $record.hostExe) 'SourceLeaseNativeMismatch'
        $expectedExe=$Config.dotnet
        if($record.component -notin @('Auth','ZoneManager','Progress','Gateway')){$zone=@($Config.zones|Where-Object{$_.name -ceq $record.component});Assert-SourceLease ($zone.Count -eq 1) 'SourceLeaseNativeProof';$expectedExe=Join-Path $Config.serverRoot ($zone[0].folder+'/ZoneServer.exe');$relative=$zone[0].folder+'/ZoneServer.exe';$exePin=@($Config.serverFiles|Where-Object{$_.path -ceq $relative});Assert-SourceLease ($exePin.Count -eq 1 -and (Get-SourceLeaseHash (Get-SourceLeaseFileBytes $expectedExe 104857600)) -ceq $exePin[0].sha256.ToUpperInvariant()) 'SourceLeaseNativeBinary'}
        Assert-SourceLease ($record.exe -ceq $expectedExe) 'SourceLeaseNativeBinary'
        foreach($pair in @(@{pid=$record.pid;exe=$record.exe;start=$record.startUtc},@{pid=$record.hostPid;exe=$record.hostExe;start=$record.hostStartUtc})){
            $p=Get-CimInstance Win32_Process -Filter ('ProcessId='+$pair.pid);Assert-SourceLease ($null -ne $p -and $p.ExecutablePath -ceq $pair.exe -and $p.CreationDate.ToUniversalTime().ToString('o') -ceq $pair.start) 'SourceLeaseNativeMismatch';$owner=Invoke-CimMethod -InputObject $p -MethodName GetOwnerSid;Assert-SourceLease ($owner.ReturnValue -eq 0 -and $owner.Sid -ceq $Proof.ownerSid) 'SourceLeaseNativeMismatch'
            if($pair.pid -eq $record.pid){Assert-SourceLease ($p.ParentProcessId -eq $record.hostPid) 'SourceLeaseNativeMismatch'}
            else{$argv=[Stage5Runtime.ProcessIO]::SplitCommandLine($p.CommandLine);Assert-SourceLease ($argv.Count -ge 2 -and $argv[0] -ceq $spec.executable -and (@($argv[1..($argv.Count-1)]|ForEach-Object{[Stage5Runtime.ProcessIO]::Quote($_)}) -join ' ') -ceq $spec.arguments) 'SourceLeaseNativeMismatch'}
        }
        $task=Get-RuntimeTask $spec;Assert-RuntimeTask $task $spec;Assert-SourceLease ($task.State -eq 'Running') 'SourceLeaseNativeMismatch'
    }
}
function Invoke-SourceLeaseObservation($Request,[Diagnostics.Stopwatch]$watch){
    $result=New-SourceLeaseAggregate
    $work={param($config)
        Assert-RuntimePrivateAcl $Request.OperationDirectory;Assert-RuntimePrivateAcl $RequestPath;Assert-RuntimePrivateAcl $Request.NativeProofPath
        Assert-SourceLease ((Get-SourceLeaseHash (Get-SourceLeaseFileBytes $Request.PdbProofPath)) -ceq $Request.PdbProofSha256) 'SourceLeasePdbProof'
        $pdbProof=ConvertFrom-SourceLeaseJson ([Text.Encoding]::UTF8.GetString((Get-SourceLeaseFileBytes $Request.PdbProofPath)))
        Assert-SourceLease ($pdbProof.kind -ceq 'LocalPortablePdbSourceCorrespondence' -and $pdbProof.codeViewMatchesPortablePdb -eq $true -and $pdbProof.manifestEntriesMatch -eq $true -and $pdbProof.releaseManifestSha256 -ceq '1237F6CA4FE0B46F8A764425D3CAE8776C9A8CD97333B8C27DF9884DF3150924' -and $pdbProof.dllSha256 -ceq '67AFB334BD8789235A159F8F0E0EAD4815CF99EF1312CD14D344DAA0AC15BF25' -and @($pdbProof.documents).Count -eq 2 -and @($pdbProof.documents|Where-Object{$_.matches -ne $true}).Count -eq 0) 'SourceLeasePdbProof'
        Assert-SourceLease ((Get-SourceLeaseHash (Get-SourceLeaseFileBytes $Request.BackendManifestPath)) -ceq '1237F6CA4FE0B46F8A764425D3CAE8776C9A8CD97333B8C27DF9884DF3150924') 'SourceLeaseBackendManifest'
        Assert-SourceLease ((Get-SourceLeaseHash (Get-SourceLeaseFileBytes $Request.ZMDllPath 104857600)) -ceq '67AFB334BD8789235A159F8F0E0EAD4815CF99EF1312CD14D344DAA0AC15BF25') 'SourceLeaseBackendDll'
        Assert-SourceLease ((Get-SourceLeaseHash (Get-SourceLeaseFileBytes ([IO.Path]::ChangeExtension($Request.ZMDllPath,'.pdb')) 104857600)) -ceq 'DD8033E0A5525F4334DB4893A0F7E7F6549F4B1A9C0F2EEB204F9BCE49F0020D') 'SourceLeaseBackendPdb'
        Assert-SourceLease ($Request.ZMDllPath -ceq (Join-Path $config.backendRoot 'ZM/ZoneManagerServer.dll')) 'SourceLeaseBackendPath'
        Assert-SourceLease ((Get-SourceLeaseHash (Get-SourceLeaseFileBytes $Request.NativeProofPath)) -ceq $Request.NativeProofSha256) 'SourceLeaseNativePin';$proof=ConvertFrom-SourceLeaseJson ([Text.Encoding]::UTF8.GetString((Get-SourceLeaseFileBytes $Request.NativeProofPath)));Assert-SourceLeaseNative $config $proof
        $store=@($config.stores|Where-Object{$_.name -ceq 'startertown-stage5-redis'});Assert-SourceLease ($store.Count -eq 1 -and $config.docker -ceq $Request.DockerPath) 'SourceLeaseRedisProfile'
        # Override only the R7 read-only command dependency in this local import scope.
        function Invoke-RuntimeCommand($File,[string[]]$Arguments,[hashtable]$Environment=@{},[int]$TimeoutSeconds=40){
            Assert-SourceLease ($File -ceq $Request.DockerPath -and $Environment.Count -eq 0) 'SourceLeaseMetadataCommand'
            $valid=($Arguments.Count -eq 5 -and ($Arguments -join '|') -ceq 'container|ls|-a|--format|{{.Names}}') -or ($Arguments.Count -eq 2 -and $Arguments[0] -ceq 'inspect' -and $Arguments[1] -ceq $store[0].name) -or ($Arguments.Count -eq 3 -and $Arguments[0] -ceq 'volume' -and $Arguments[1] -ceq 'inspect' -and $Arguments[2] -ceq $store[0].volume)
            Assert-SourceLease $valid 'SourceLeaseMetadataCommand';Invoke-SourceLeaseProcess $File $Arguments '' (Get-SourceLeaseRemaining $watch) 32768
        }
        $container=Get-RuntimeContainer $config $store[0].name;Assert-SourceLease ($null -ne $container -and $container.State.Running -eq $true -and $container.Id -cmatch '\A[0-9a-f]{64}\z') 'SourceLeaseOwnership';Assert-RuntimeContainer $config $container $store[0] $null;$id=$container.Id
        $ownership={ $c=Get-RuntimeContainer $config $store[0].name;if($null -eq $c -or $c.Id -cne $id -or -not $c.State.Running){return $false};Assert-RuntimeContainer $config $c $store[0] $null;return $true }
        $query={param($command,$key,$field,$seconds)
            Assert-SourceLease ([bool](& $ownership)) 'SourceLeaseOwnership'
            $value=Invoke-SourceLeaseReadonlyQuery $Request.DockerPath $Request.DockerSha256 $id $config.registryPrefix $command $key $field $watch
            Assert-SourceLease ([bool](& $ownership)) 'SourceLeaseOwnership';$value
        }
        $roots=@(21..24|ForEach-Object{Join-Path $config.stateRoot ('outbox/'+$_)});$hints=Get-SourceLeaseHints $roots $watch
        $aggregate=Invoke-SourceLeaseSamples $hints $query $ownership $watch;Assert-SourceLeaseNative $config $proof;[void](Get-SourceLeaseRemaining $watch)
        $aggregate.actualEligibility=$aggregate.status -ceq 'LimitedObservationComplete';$aggregate['nativeOwnerProofSha256']=$Request.NativeProofSha256;$aggregate['sourceConfigSha256']='71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA';$aggregate['bundleId']='654AAD6EEF583845746C536CA6C9704BA9DE84CE1FD15E8A50B4D9968D5F802C';$aggregate['runtimeCodeDigest']='36FC4DF303B5898D82E57A0F77AB96C0752CD28F9ADBAA7203B42C99903044F4';$aggregate
    }
    try{$result=Import-SourceLeaseRuntime $Request.SourceConfigPath $Request.RuntimePath $work}catch{$result.counts.Incomplete++;$result.status='Incomplete';$result.actualEligibility=$false};$result
}
if(-not $LibraryOnly){
    try{
        if($InternalChild){
            $whole=[Diagnostics.Stopwatch]::StartNew();$request=Read-SourceLeaseRequest $RequestPath $RequestSha256
            Assert-SourceLease ($request.ControllerPath -ceq [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName) 'SourceLeaseControllerPin'
            # Every attempt consumes a CreateNew operation marker; timeout/partial capture cannot be retried.
            $marker=Join-Path $request.OperationDirectory ($request.OperationId+'.started');$m=[IO.File]::Open($marker,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None);$m.Dispose();Protect-SourceLeaseNewEvidence $marker
            $public=Invoke-SourceLeaseObservation $request $whole;[void](Get-SourceLeaseRemaining $whole)
            $bytes=(New-Object Text.UTF8Encoding($false)).GetBytes(($public|ConvertTo-Json -Depth 8 -Compress));$f=[IO.File]::Open($request.OutputPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None);try{$f.Write($bytes,0,$bytes.Length)}finally{$f.Dispose()};Protect-SourceLeaseNewEvidence $request.OutputPath;[void](Get-SourceLeaseRemaining $whole);'SourceLeaseEvidenceCreated'
        }
        else{
            # Outer controller bounds provider/filesystem/pipes even if an internal native call hangs.
            $args=@('-NoProfile','-NonInteractive','-File',$PSCommandPath,'-RequestPath',$RequestPath,'-RequestSha256',$RequestSha256,'-InternalChild')
            $raw=Invoke-SourceLeaseProcess ([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName) $args '' 30 128
            Assert-SourceLease ($raw.Trim() -ceq 'SourceLeaseEvidenceCreated') 'SourceLeasePublicResult';'SourceLeaseEvidenceCreated'
        }
    }catch{throw 'SourceLeaseObservationRejected'}
}
