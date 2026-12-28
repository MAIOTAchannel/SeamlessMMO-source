Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
function Assert-Stage($Value){if(-not $Value){throw 'Public staging invariant failed.'}}
function Assert-StageFields($Value,[string[]]$Names){Assert-Stage ((@($Value.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (@($Names|Sort-Object)-join '|'))}
function Get-StageHash([byte[]]$Bytes){$sha=[Security.Cryptography.SHA256]::Create();try{([BitConverter]::ToString($sha.ComputeHash($Bytes))).Replace('-','')}finally{$sha.Dispose()}}
function Assert-StagePath([string]$Path){
    $full=[IO.Path]::GetFullPath($Path);Assert-Stage ($full -ceq $Path -and $Path -notmatch '(\\\\|(^|\\)\.\.($|\\))')
    $cursor=$full
    while(-not [string]::IsNullOrEmpty($cursor)){
        if(Test-Path -LiteralPath $cursor){Assert-Stage (((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0)}
        $cursor=[IO.Path]::GetDirectoryName($cursor)
    }
    $full
}
function Assert-StagePrivateAcl([string]$Path,[string]$Sid){
    $acl=Get-Acl -LiteralPath $Path;$owner=$acl.Owner
    if($owner -notmatch '^S-1-'){$owner=(New-Object Security.Principal.NTAccount($owner)).Translate([Security.Principal.SecurityIdentifier]).Value}
    Assert-Stage ($owner -ceq $Sid -and $acl.AreAccessRulesProtected -and @($acl.Access).Count -eq 2)
    $ids=@();foreach($rule in $acl.Access){Assert-Stage ($rule.AccessControlType -eq 'Allow' -and -not $rule.IsInherited -and $rule.FileSystemRights -eq [Security.AccessControl.FileSystemRights]::FullControl);$ids+=$rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value}
    Assert-Stage ((($ids|Sort-Object)-join '|') -ceq ((@($Sid,'S-1-5-18')|Sort-Object)-join '|'))
}
function Protect-StageNewPath([string]$Path,[string]$Sid){
    [void](Assert-StagePath $Path)
    $directory=(Get-Item -LiteralPath $Path).PSIsContainer
    $acl=if($directory){New-Object Security.AccessControl.DirectorySecurity}else{New-Object Security.AccessControl.FileSecurity}
    $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier($Sid)));$acl.SetAccessRuleProtection($true,$false)
    $inheritance=if($directory){[Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'}else{[Security.AccessControl.InheritanceFlags]::None}
    foreach($id in @($Sid,'S-1-5-18')){$rule=New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($id)),[Security.AccessControl.FileSystemRights]::FullControl,$inheritance,[Security.AccessControl.PropagationFlags]::None,[Security.AccessControl.AccessControlType]::Allow);[void]$acl.AddAccessRule($rule)}
    Set-Acl -LiteralPath $Path -AclObject $acl;Assert-StagePrivateAcl $Path $Sid
}
function Assert-StageInventory([byte[]]$Bytes,[string]$Hash,[string]$Kind,[int]$Count){
    Assert-Stage ((Get-StageHash $Bytes) -ceq $Hash)
    $doc=[Text.Encoding]::UTF8.GetString($Bytes)|ConvertFrom-Json;Assert-StageFields $doc @('schemaVersion','kind','files')
    Assert-Stage ($doc.schemaVersion -eq 1 -and $doc.kind -ceq $Kind -and @($doc.files).Count -eq $Count)
    $seen=@{};foreach($pin in $doc.files){Assert-StageFields $pin @('name','sha256');Assert-Stage ($pin.name -cmatch '^[A-Za-z0-9][A-Za-z0-9_.-]*$' -and $pin.sha256 -cmatch '^[A-F0-9]{64}$' -and -not $seen.ContainsKey($pin.name));$seen[$pin.name]=$true}
    $doc
}
function Read-StageArchive([byte[]]$Bytes,[string]$Hash,$Pins){
    Assert-Stage ($Bytes.Length -le 4194304 -and (Get-StageHash $Bytes) -ceq $Hash)
    $memory=New-Object IO.MemoryStream(,$Bytes);$archive=$null;$content=@{}
    try{
        $archive=New-Object IO.Compression.ZipArchive($memory,[IO.Compression.ZipArchiveMode]::Read,$false)
        Assert-Stage ($archive.Entries.Count -eq @($Pins).Count)
        foreach($entry in $archive.Entries){
            Assert-Stage ($entry.FullName -cmatch '^[A-Za-z0-9][A-Za-z0-9_.-]*$' -and -not $content.ContainsKey($entry.FullName) -and $entry.Length -ge 0 -and $entry.Length -le 1048576)
            Assert-Stage (($entry.ExternalAttributes -band 1024) -eq 0 -and (($entry.ExternalAttributes -shr 16) -band 61440) -ne 40960)
            $pin=@($Pins|Where-Object name -ceq $entry.FullName);Assert-Stage ($pin.Count -eq 1)
            $stream=$entry.Open();$copy=New-Object IO.MemoryStream
            try{$buffer=New-Object byte[] 8192;while(($read=$stream.Read($buffer,0,$buffer.Length)) -gt 0){Assert-Stage (($copy.Length+$read) -le 1048576);$copy.Write($buffer,0,$read)};$file=$copy.ToArray()}finally{$copy.Dispose();$stream.Dispose()}
            Assert-Stage ($file.Length -eq $entry.Length -and (Get-StageHash $file) -ceq $pin[0].sha256);$content[$entry.FullName]=$file
        }
        Assert-Stage ((@($content.Keys|Sort-Object)-join '|') -ceq (@($Pins.name|Sort-Object)-join '|'))
        $content
    }finally{if($null -ne $archive){$archive.Dispose()};$memory.Dispose()}
}
function New-StageDirectory([string]$Path,[string]$Sid){
    [void](Assert-StagePath $Path);Assert-Stage (-not(Test-Path -LiteralPath $Path))
    Assert-Stage ([PublicFileStaging.Native]::CreateDirectory($Path,[IntPtr]::Zero))
    Protect-StageNewPath $Path $Sid
}
function Write-StageNewFile([string]$Path,[byte[]]$Bytes,[string]$Sid){
    [void](Assert-StagePath $Path);Assert-Stage (-not(Test-Path -LiteralPath $Path))
    $stream=[IO.File]::Open($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try{$stream.Write($Bytes,0,$Bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
    Protect-StageNewPath $Path $Sid;Assert-Stage ((Get-StageHash ([IO.File]::ReadAllBytes($Path))) -ceq (Get-StageHash $Bytes))
}
function Assert-StageSourceCodeCount($Config){Assert-Stage (@($Config.runtimeFiles).Count -eq 7)}
function Get-StageSource([string]$Sid){
    $script:phase='SourcePath';$path='C:\Users\h2005\SeamlessMMO-stage5\state\runtime.json';[void](Assert-StagePath $path)
    $script:phase='SourceAcl';Assert-StagePrivateAcl $path $Sid;Assert-StagePrivateAcl ([IO.Path]::GetDirectoryName($path)) $Sid
    $script:phase='SourceConfigHash';$hash=Get-StageHash ([IO.File]::ReadAllBytes($path));Assert-Stage ($hash -ceq '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA')
    $script:phase='SourceConfigParse';$config=Get-Content -LiteralPath $path -Raw -Encoding UTF8|ConvertFrom-Json
    Assert-StageSourceCodeCount $config
    Assert-Stage ($config.deploymentId -ceq 'startertown-note-stage5' -and $config.ownerSid -ceq $Sid -and $config.bundleId -ceq '654AAD6EEF583845746C536CA6C9704BA9DE84CE1FD15E8A50B4D9968D5F802C' -and $null -eq $config.PSObject.Properties['isolation'])
    $script:phase='SourceRuntimePins';$seen=@{};$pins=@(foreach($pin in $config.runtimeFiles){[void](Assert-StagePath $pin.path);Assert-Stage (-not $seen.ContainsKey($pin.path) -and (Get-StageHash ([IO.File]::ReadAllBytes($pin.path))) -ceq $pin.sha256);$seen[$pin.path]=$true;[pscustomobject]@{path=$pin.path;sha256=$pin.sha256}})
    $script:phase='SourceRuntimeDigest';$digest=Get-StageHash ([Text.Encoding]::UTF8.GetBytes((@($pins|Sort-Object path|ForEach-Object{$_.path.ToLowerInvariant()+'|'+$_.sha256.ToUpperInvariant()}) -join "`n")))
    Assert-Stage ($digest -ceq '36FC4DF303B5898D82E57A0F77AB96C0752CD28F9ADBAA7203B42C99903044F4')
    [pscustomobject]@{configSha256=$hash;bundleId=$config.bundleId;runtimePinDigest=$digest;runtimeFiles=$pins;configAclSha256=(Get-StageHash ([Text.Encoding]::UTF8.GetBytes((Get-Acl -LiteralPath $path).Sddl)));stateAclSha256=(Get-StageHash ([Text.Encoding]::UTF8.GetBytes((Get-Acl -LiteralPath ([IO.Path]::GetDirectoryName($path))).Sddl)))}
}
# READONLY diagnostic: return before the original first New-StageDirectory call.
$phase='Environment';$pinComparison=$false
try{
 Assert-Stage ($env:COMPUTERNAME -ceq 'NOTE-SERVER');Add-Type -AssemblyName System.IO.Compression
 $phase='PayloadRead';$buffer=New-Object char[] 8192;$text=New-Object Text.StringBuilder
 while(($read=[Console]::In.Read($buffer,0,$buffer.Length)) -gt 0){Assert-Stage (($text.Length+$read) -le 8388608);[void]$text.Append($buffer,0,$read)}
 $phase='PayloadParse';$payload=$text.ToString()|ConvertFrom-Json;Assert-StageFields $payload @('runtimeZipBase64','runtimeZipSha256','runtimeInventoryBase64','runtimeInventorySha256','opsZipBase64','opsZipSha256','opsInventoryBase64','opsInventorySha256')
 $phase='PayloadPins';$pinComparison=($payload.runtimeInventorySha256 -ceq '8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20' -and $payload.opsZipSha256 -ceq '39DE6BD053A368E2D80D0016679CD01564954FEEC46350D15D882080C73EA9D2' -and $payload.opsInventorySha256 -ceq 'A02BDF0AA911AC89FE2B602705260D322750F8E962E5C669F41C439ABFE1BB20');Assert-Stage $pinComparison
 $runtimeInventoryBytes=[Convert]::FromBase64String($payload.runtimeInventoryBase64);$opsInventoryBytes=[Convert]::FromBase64String($payload.opsInventoryBase64)
 $phase='RuntimeInventory';$runtimeInventory=Assert-StageInventory $runtimeInventoryBytes $payload.runtimeInventorySha256 'RuntimeCandidateInventory' 14
 $phase='OpsInventory';$opsInventory=Assert-StageInventory $opsInventoryBytes $payload.opsInventorySha256 'PublicDiagnosticOperationsInventory' 7
 $phase='RuntimeArchive';$runtime=Read-StageArchive ([Convert]::FromBase64String($payload.runtimeZipBase64)) $payload.runtimeZipSha256 $runtimeInventory.files
 $phase='OpsArchive';$opsPins=@($opsInventory.files)+@([pscustomobject]@{name='public-operations-inventory.json';sha256=$payload.opsInventorySha256});$operations=Read-StageArchive ([Convert]::FromBase64String($payload.opsZipBase64)) $payload.opsZipSha256 $opsPins
 $phase='Source';$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$before=Get-StageSource $sid
 $phase='TargetsAbsent';foreach($path in @('C:\Users\h2005\SeamlessMMO-stage5\incoming-freshdiagnostic-55cefaab6c3a47ee9a549102c3321e65','C:\Users\h2005\SeamlessMMO-stage6-operations-55cefaab6c3a47ee9a549102c3321e65')){[void](Assert-StagePath $path);Assert-Stage (-not(Test-Path -LiteralPath $path))}
 [pscustomobject]@{schemaVersion=1;status='readonly-ready';phase='BeforeNewDirectories';exceptionType=$null;scriptLineNumber=0;expectedPinsMatched=$pinComparison;sourcePinsMatched=$true;newDirectories=0;runtimeOperations=0}|ConvertTo-Json -Compress
 return
}catch{[pscustomobject]@{schemaVersion=1;status='readonly-failed';phase=$phase;exceptionType=$_.Exception.GetType().FullName;scriptLineNumber=$_.InvocationInfo.ScriptLineNumber;expectedPinsMatched=$pinComparison;sourcePinsMatched=$null;newDirectories=0;runtimeOperations=0}|ConvertTo-Json -Compress;return}