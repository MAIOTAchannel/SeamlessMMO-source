Set-StrictMode -Version Latest
function Read-PublicFramedPayload([IO.TextReader]$Reader,[string]$ExpectedSha256){
 if($ExpectedSha256 -cnotmatch '^[A-F0-9]{64}$'){throw 'Frame pin.'}
 # Bounded decimal header, including its newline. Never read until EOF.
 $digits=New-Object Text.StringBuilder
 while($true){$n=$Reader.Read();if($n -lt 0){throw 'Frame header incomplete.'};if($n -eq 10){break};if($n -lt 48 -or $n -gt 57 -or $digits.Length -ge 7){throw 'Frame length invalid.'};[void]$digits.Append([char]$n)}
 $header=$digits.ToString();if($header -cnotmatch '^[1-9][0-9]{0,6}$'){throw 'Frame length invalid.'};$length=[int]$header;if($length -gt 8388608){throw 'Frame length limit.'}
 $text=New-Object Text.StringBuilder;$buffer=New-Object char[] 8192
 while($text.Length -lt $length){$remaining=$length-$text.Length;$n=$Reader.Read($buffer,0,[Math]::Min($buffer.Length,$remaining));if($n -le 0){throw 'Frame payload incomplete.'};[void]$text.Append($buffer,0,$n)}
 $payload=$text.ToString();if($payload -cmatch '[^\x20-\x7E]'){throw 'Frame ASCII required.'}
 $sha=[Security.Cryptography.SHA256]::Create();try{$hash=([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($payload)))).Replace('-','')}finally{$sha.Dispose()};if($hash -cne $ExpectedSha256){throw 'Frame payload pin.'}
 $payload
}

# Standalone public-file staging only. No runtime helper imports or application operations.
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
    $path='C:\Users\h2005\SeamlessMMO-stage5\state\runtime.json';[void](Assert-StagePath $path)
    Assert-StagePrivateAcl $path $Sid;Assert-StagePrivateAcl ([IO.Path]::GetDirectoryName($path)) $Sid
    $hash=Get-StageHash ([IO.File]::ReadAllBytes($path));Assert-Stage ($hash -ceq '71E2948ABF0D44E12AA07D5629A967AF797EA715E682FB8A963050A0E04D05AA')
    $config=Get-Content -LiteralPath $path -Raw -Encoding UTF8|ConvertFrom-Json
    Assert-StageSourceCodeCount $config
    Assert-Stage ($config.deploymentId -ceq 'startertown-note-stage5' -and $config.ownerSid -ceq $Sid -and $config.bundleId -ceq '654AAD6EEF583845746C536CA6C9704BA9DE84CE1FD15E8A50B4D9968D5F802C' -and $null -eq $config.PSObject.Properties['isolation'])
    $seen=@{};$pins=@(foreach($pin in $config.runtimeFiles){[void](Assert-StagePath $pin.path);Assert-Stage (-not $seen.ContainsKey($pin.path) -and (Get-StageHash ([IO.File]::ReadAllBytes($pin.path))) -ceq $pin.sha256);$seen[$pin.path]=$true;[pscustomobject]@{path=$pin.path;sha256=$pin.sha256}})
    $digest=Get-StageHash ([Text.Encoding]::UTF8.GetBytes((@($pins|Sort-Object path|ForEach-Object{$_.path.ToLowerInvariant()+'|'+$_.sha256.ToUpperInvariant()}) -join "`n")))
    Assert-Stage ($digest -ceq '36FC4DF303B5898D82E57A0F77AB96C0752CD28F9ADBAA7203B42C99903044F4')
    [pscustomobject]@{configSha256=$hash;bundleId=$config.bundleId;runtimePinDigest=$digest;runtimeFiles=$pins;configAclSha256=(Get-StageHash ([Text.Encoding]::UTF8.GetBytes((Get-Acl -LiteralPath $path).Sddl)));stateAclSha256=(Get-StageHash ([Text.Encoding]::UTF8.GetBytes((Get-Acl -LiteralPath ([IO.Path]::GetDirectoryName($path))).Sddl)))}
}
try{
    Assert-Stage ($env:COMPUTERNAME -ceq 'NOTE-SERVER')
    $payloadText=Read-PublicFramedPayload ([Console]::In) '618B5043BD8C2AF747CAD23599CE67C3971E4353BB02C4250418EA78BA1B4551';
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -TypeDefinition 'namespace PublicFileStaging { public static class Native { [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint="CreateDirectoryW", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)] [return:System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] public static extern bool CreateDirectory(string path, System.IntPtr attributes); } }'
$payload=$payloadText|ConvertFrom-Json;Assert-StageFields $payload @('runtimeZipBase64','runtimeZipSha256','runtimeInventoryBase64','runtimeInventorySha256','opsZipBase64','opsZipSha256','opsInventoryBase64','opsInventorySha256')
    Assert-Stage ($payload.runtimeInventorySha256 -ceq '8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20' -and $payload.opsZipSha256 -ceq '39DE6BD053A368E2D80D0016679CD01564954FEEC46350D15D882080C73EA9D2' -and $payload.opsInventorySha256 -ceq 'A02BDF0AA911AC89FE2B602705260D322750F8E962E5C669F41C439ABFE1BB20')
    $runtimeInventoryBytes=[Convert]::FromBase64String($payload.runtimeInventoryBase64);$opsInventoryBytes=[Convert]::FromBase64String($payload.opsInventoryBase64)
    $runtimeInventory=Assert-StageInventory $runtimeInventoryBytes $payload.runtimeInventorySha256 'RuntimeCandidateInventory' 14
    $opsInventory=Assert-StageInventory $opsInventoryBytes $payload.opsInventorySha256 'PublicDiagnosticOperationsInventory' 7
    $runtime=Read-StageArchive ([Convert]::FromBase64String($payload.runtimeZipBase64)) $payload.runtimeZipSha256 $runtimeInventory.files
    $opsPins=@($opsInventory.files)+@([pscustomobject]@{name='public-operations-inventory.json';sha256=$payload.opsInventorySha256})
    $operations=Read-StageArchive ([Convert]::FromBase64String($payload.opsZipBase64)) $payload.opsZipSha256 $opsPins
    $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$before=Get-StageSource $sid
    $incoming='C:\Users\h2005\SeamlessMMO-stage5\incoming-freshdiagnostic-55cefaab6c3a47ee9a549102c3321e65'
    $externalOps='C:\Users\h2005\SeamlessMMO-stage6-operations-55cefaab6c3a47ee9a549102c3321e65'
    foreach($path in @($incoming,$externalOps)){[void](Assert-StagePath $path);Assert-Stage (-not(Test-Path -LiteralPath $path))}
    New-StageDirectory $incoming $sid;New-StageDirectory (Join-Path $incoming 'runtime9-v2') $sid;New-StageDirectory (Join-Path $incoming 'operations') $sid;New-StageDirectory $externalOps $sid
    Write-StageNewFile (Join-Path $incoming 'runtime-candidate-inventory.json') $runtimeInventoryBytes $sid
    $files=@(foreach($name in @($runtime.Keys|Sort-Object)){$path=Join-Path (Join-Path $incoming 'runtime9-v2') $name;Write-StageNewFile $path $runtime[$name] $sid;[pscustomobject]@{path=$path;sha256=(Get-StageHash $runtime[$name])}};foreach($name in @($operations.Keys|Sort-Object)){$path=Join-Path (Join-Path $incoming 'operations') $name;Write-StageNewFile $path $operations[$name] $sid;[pscustomobject]@{path=$path;sha256=(Get-StageHash $operations[$name])}})
    foreach($group in @(@{path=(Join-Path $incoming 'runtime9-v2');names=$runtime.Keys},@{path=(Join-Path $incoming 'operations');names=$operations.Keys})){Assert-Stage ((@(Get-ChildItem -LiteralPath $group.path -Force|ForEach-Object{$_.Name}|Sort-Object)-join '|') -ceq (@($group.names|Sort-Object)-join '|'))}
    Assert-Stage ((@(Get-ChildItem -LiteralPath $incoming -Force|ForEach-Object{$_.Name}|Sort-Object)-join '|') -ceq 'operations|runtime-candidate-inventory.json|runtime9-v2')
    Assert-Stage (@(Get-ChildItem -LiteralPath $externalOps -Force).Count -eq 0)
    foreach($path in @($incoming,(Join-Path $incoming 'runtime9-v2'),(Join-Path $incoming 'operations'),$externalOps,(Join-Path $incoming 'runtime-candidate-inventory.json'))+@($files.path)){[void](Assert-StagePath $path);Assert-StagePrivateAcl $path $sid}
    $after=Get-StageSource $sid;Assert-Stage (($before|ConvertTo-Json -Depth 12 -Compress) -ceq ($after|ConvertTo-Json -Depth 12 -Compress))
    [pscustomobject]@{schemaVersion=1;status='public-staged-unexecuted';ownerSid=$sid;incomingPath=$incoming;externalOperationsPath=$externalOps;runtimePath=(Join-Path $incoming 'runtime9-v2');runtimeInventoryPath=(Join-Path $incoming 'runtime-candidate-inventory.json');runtimeInventorySha256=$payload.runtimeInventorySha256;operationsPath=(Join-Path $incoming 'operations');files=$files;sourceBefore=$before;sourceAfter=$after;allAclExactProtected=$true;sourceUnchanged=$true;initializeExecuted=$false;runtimeStarted=$false;storesAccessed=$false;secretGetterCalled=$false;secretFilesRead=$false;tasksChanged=$false}|ConvertTo-Json -Depth 14 -Compress
}catch{throw 'Public staging failed; retain partial new directories. No source modification or runtime execution was requested.'}
