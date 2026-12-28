[CmdletBinding()]
param([ValidateSet('Prepare','Stage')][string]$Action='Prepare',[ValidatePattern('^[A-F0-9]{64}$')][string]$ReviewedSelfSha256,[ValidatePattern('^[A-F0-9]{64}$')][string]$ReviewedRemoteSha256)
# MAIN: package reviewed public bytes, then bounded SSH staging only. No credentials getter.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$outputRoot='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\public-staging-validation\payload-r5-r3'
$evidenceRoot='P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001'
$runtimeRoot=Join-Path $evidenceRoot 'fresh-diagnostic-runtime9-validation\revision2\candidate-runtime9-v2'
$runtimeInventoryPath=Join-Path $evidenceRoot 'fresh-diagnostic-runtime9-validation\revision2\runtime-candidate-inventory.json'
$opsZipPath=Join-Path $evidenceRoot 'fresh-diagnostic-public-operations-v1.zip'
$opsInventoryPath=Join-Path $evidenceRoot 'fresh-diagnostic-public-operations-inventory.json'
$remotePath=Join-Path $PSScriptRoot 'Stage-FreshDiagnosticPublicRemoteR5.ps1'
# Read a single readonly-share snapshot; hash, parse, and send the same bytes.
$remoteStream=[IO.File]::Open($remotePath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
try{
    if($remoteStream.Length -gt 1048576){throw 'Public staging source too large.'}
    $remoteCopy=New-Object IO.MemoryStream;$remoteStream.CopyTo($remoteCopy);$remoteBytes=$remoteCopy.ToArray();$remoteCopy.Dispose()
}finally{$remoteStream.Dispose()}
$remoteSha=[Security.Cryptography.SHA256]::Create();try{$remoteSnapshotSha256=([BitConverter]::ToString($remoteSha.ComputeHash($remoteBytes))).Replace('-','')}finally{$remoteSha.Dispose()}
if($Action -ceq 'Stage'){
    # Self hashing attests the launch file; it cannot attest the engine's prior read.
    if([string]::IsNullOrEmpty($ReviewedSelfSha256) -or [string]::IsNullOrEmpty($ReviewedRemoteSha256) -or (Get-FileHash -LiteralPath $PSCommandPath).Hash -cne $ReviewedSelfSha256 -or $remoteSnapshotSha256 -cne $ReviewedRemoteSha256){throw 'Reviewed public staging source differs.'}
}
Add-Type -AssemblyName System.IO.Compression
# Only pure function definitions are imported for zip validation. Remote body is never run here.
$tokens=$null;$errors=$null;$remoteAst=[Management.Automation.Language.Parser]::ParseInput([Text.Encoding]::UTF8.GetString($remoteBytes),[ref]$tokens,[ref]$errors)
if($errors.Count -ne 0){throw 'Public staging source parse failed.'}
$definitions=@($remoteAst.FindAll({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst]},$false)|ForEach-Object{$_.Extent.Text}) -join "`n"
. ([scriptblock]::Create($definitions))
function Write-StageLocalNew([string]$Path,[byte[]]$Bytes){$s=[IO.File]::Open($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None);try{$s.Write($Bytes,0,$Bytes.Length);$s.Flush($true)}finally{$s.Dispose()};Protect-StageNewPath $Path ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value)}
$mainPhase='MainPreflight';$ownerStarted=$false;$asyncTask=$null;$closed=$false;$remoteExitCode=$null
try{
    $runtimeInventoryBytes=[IO.File]::ReadAllBytes($runtimeInventoryPath);$opsInventoryBytes=[IO.File]::ReadAllBytes($opsInventoryPath)
    $runtimeInventory=Assert-StageInventory $runtimeInventoryBytes '8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20' 'RuntimeCandidateInventory' 14
    $opsInventory=Assert-StageInventory $opsInventoryBytes 'A02BDF0AA911AC89FE2B602705260D322750F8E962E5C669F41C439ABFE1BB20' 'PublicDiagnosticOperationsInventory' 7
    $opsZipBytes=[IO.File]::ReadAllBytes($opsZipPath);$opsPins=@($opsInventory.files)+@([pscustomobject]@{name='public-operations-inventory.json';sha256='A02BDF0AA911AC89FE2B602705260D322750F8E962E5C669F41C439ABFE1BB20'})
    [void](Read-StageArchive $opsZipBytes '39DE6BD053A368E2D80D0016679CD01564954FEEC46350D15D882080C73EA9D2' $opsPins)
    $runtimeZipPath=Join-Path $outputRoot 'runtime9-v2.zip'
    if($Action -ceq 'Prepare'){
        Assert-Stage (-not(Test-Path -LiteralPath $outputRoot));[void][IO.Directory]::CreateDirectory($outputRoot);Protect-StageNewPath $outputRoot ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
        $reuse=[IO.File]::ReadAllBytes('P:\UnityProjects\SeamlessMMO\outputs\startertown-zone-stage6-20261001\public-staging-validation\payload-r4\runtime9-v2.zip');Assert-Stage ((Get-StageHash $reuse) -ceq '0D5E8574118D3BCB086705D771BB7D3C7ED72AB888F366B215506F406C878CF3');Write-StageLocalNew $runtimeZipPath $reuse
        $zipBytes=[IO.File]::ReadAllBytes($runtimeZipPath);[void](Read-StageArchive $zipBytes (Get-StageHash $zipBytes) $runtimeInventory.files)
        $preparedDoc=[pscustomobject]@{schemaVersion=1;runtimeZipSha256=(Get-StageHash $zipBytes);runtimeInventorySha256='8497CDB0E3EFB81AC82E89798C58CE15909D7E61315518FF7AED54A1928E3B20';opsZipSha256='39DE6BD053A368E2D80D0016679CD01564954FEEC46350D15D882080C73EA9D2';opsInventorySha256='A02BDF0AA911AC89FE2B602705260D322750F8E962E5C669F41C439ABFE1BB20';remoteScriptSha256=$remoteSnapshotSha256;mainScriptSha256=(Get-FileHash -LiteralPath $PSCommandPath).Hash;runtimeFiles=14;runtimeHelpersExecuted=$false;noteOperations=0}
        Write-StageLocalNew (Join-Path $outputRoot 'prepared-manifest.json') ([Text.Encoding]::UTF8.GetBytes(($preparedDoc|ConvertTo-Json -Depth 8)))
        'Public package prepared; NOTE operations were not performed.';return
    }
    Assert-Stage (-not [string]::IsNullOrEmpty($ReviewedSelfSha256) -and -not [string]::IsNullOrEmpty($ReviewedRemoteSha256) -and (Get-FileHash -LiteralPath $PSCommandPath).Hash -ceq $ReviewedSelfSha256 -and $remoteSnapshotSha256 -ceq $ReviewedRemoteSha256)
    $prepared=Get-Content -LiteralPath (Join-Path $outputRoot 'prepared-manifest.json') -Raw|ConvertFrom-Json
    Assert-Stage ($prepared.remoteScriptSha256 -ceq $ReviewedRemoteSha256 -and $prepared.mainScriptSha256 -ceq $ReviewedSelfSha256)
    $runtimeZipBytes=[IO.File]::ReadAllBytes($runtimeZipPath);[void](Read-StageArchive $runtimeZipBytes $prepared.runtimeZipSha256 $runtimeInventory.files)
    Assert-Stage ((Get-StageHash $remoteBytes) -ceq $ReviewedRemoteSha256)
    $payload=[pscustomobject]@{runtimeZipBase64=[Convert]::ToBase64String($runtimeZipBytes);runtimeZipSha256=$prepared.runtimeZipSha256;runtimeInventoryBase64=[Convert]::ToBase64String($runtimeInventoryBytes);runtimeInventorySha256=$prepared.runtimeInventorySha256;opsZipBase64=[Convert]::ToBase64String($opsZipBytes);opsZipSha256=$prepared.opsZipSha256;opsInventoryBase64=[Convert]::ToBase64String($opsInventoryBytes);opsInventorySha256=$prepared.opsInventorySha256}|ConvertTo-Json -Compress
    Assert-Stage ((Get-StageHash ([Text.Encoding]::UTF8.GetBytes($payload))) -ceq '618B5043BD8C2AF747CAD23599CE67C3971E4353BB02C4250418EA78BA1B4551')
    # Tiny bootstrap hash-checks approved body bytes before invocation. Public body/payload
    # use stdin, avoiding Windows command-line limits; SSH has no interactive fallback.
    $bootstrap='$ErrorActionPreference="Stop";$b=[Convert]::FromBase64String([Console]::In.ReadLine());$s=[Security.Cryptography.SHA256]::Create();try{$h=([BitConverter]::ToString($s.ComputeHash($b))).Replace("-","")}finally{$s.Dispose()};if($h -cne "'+$ReviewedRemoteSha256+'"){throw "Public staging script pin failed."};& ([scriptblock]::Create([Text.Encoding]::UTF8.GetString($b)))'
    $info=New-Object Diagnostics.ProcessStartInfo;$info.FileName="$env:WINDIR\System32\OpenSSH\ssh.exe";$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardInput=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    foreach($arg in @('-i',(Join-Path $env:USERPROFILE '.ssh/id_ed25519_startertown_note'),'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','-o','ConnectTimeout=10','-o','ServerAliveInterval=5','-o','ServerAliveCountMax=2','h2005@192.168.0.12','powershell','-NoProfile','-NonInteractive','-EncodedCommand',[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($bootstrap)))){[void]$info.ArgumentList.Add($arg)}
    Assert-Stage (-not(Test-Path -LiteralPath (Join-Path $outputRoot 'note-public-staging.json')))
    $mainPhase='MainSshStart';$process=New-Object Diagnostics.Process;$process.StartInfo=$info;$timer=[Diagnostics.Stopwatch]::StartNew();[void]$process.Start();$ownerStarted=$true;$mainPhase='MainSshWait';$ownedId=$process.Id;$ownedStart=$process.StartTime.ToUniversalTime().ToString('o');$ownedExe=$process.MainModule.FileName;$ownedHandle=$process.Handle
    # Output is fixed public metadata from the pinned body. ReadToEndAsync is deadline-
    # bounded, not a hard byte-capped reader; the post-read 1MiB check is not a memory bound.
    $stdout=$process.StandardOutput.ReadToEndAsync();$stderr=$process.StandardError.ReadToEndAsync();$asyncTask=$process.StandardInput.WriteAsync(([Convert]::ToBase64String($remoteBytes)+"`n"+$payload.Length.ToString([Globalization.CultureInfo]::InvariantCulture)+"`n"+$payload));$closed=$false
    try{
        while($timer.Elapsed.TotalSeconds -lt 120){if($asyncTask.IsCompleted -and -not $closed){[void]$asyncTask.GetAwaiter().GetResult();$process.StandardInput.Close();$closed=$true};if($process.WaitForExit(50) -and $stdout.IsCompleted -and $stderr.IsCompleted){break}}
        if($process.HasExited){$remoteExitCode=$process.ExitCode};Assert-Stage ($timer.Elapsed.TotalSeconds -lt 120 -and $asyncTask.IsCompleted -and $stdout.IsCompleted -and $stderr.IsCompleted -and $process.HasExited -and $process.ExitCode -eq 0)
        $json=$stdout.GetAwaiter().GetResult();[void]$stderr.GetAwaiter().GetResult();Assert-Stage ($json.Length -le 1048576)
        $report=$json|ConvertFrom-Json;Assert-Stage ($report.status -ceq 'public-staged-unexecuted' -and $report.sourceUnchanged -and $report.allAclExactProtected -and -not $report.initializeExecuted -and -not $report.runtimeStarted -and -not $report.secretGetterCalled)
        $report|Add-Member sendTaskCompleted $asyncTask.IsCompleted;$report|Add-Member stdinClosed $closed;$report|Add-Member mainPhase 'MainRemoteCompleted';$json=$report|ConvertTo-Json -Depth 14 -Compress;Write-StageLocalNew (Join-Path $outputRoot 'note-public-staging.json') ([Text.Encoding]::UTF8.GetBytes($json))
        'Public staging completed; paths and owner metadata are saved in the evidence file.'
    }finally{
        if(-not $process.HasExited){$current=Get-Process -Id $ownedId -ErrorAction Stop;[void]$current.Handle;Assert-Stage ($current.Id -eq $ownedId -and $current.StartTime.ToUniversalTime().ToString('o') -ceq $ownedStart -and $current.Path -ieq $ownedExe -and $process.Handle -eq $ownedHandle);$process.Kill();[void]$process.WaitForExit(10000)}
        $process.Dispose()
    }
}catch{if($Action -ceq 'Stage'){$failure=[pscustomobject]@{schemaVersion=1;status='failed-unknown-partial';mainPhase=$mainPhase;ownerStarted=$ownerStarted;remoteExitCode=$remoteExitCode;exceptionType=$_.Exception.GetType().FullName;scriptLineNumber=$_.InvocationInfo.ScriptLineNumber;sendTaskCompleted=($null -ne $asyncTask -and $asyncTask.IsCompleted);sendTaskFaulted=($null -ne $asyncTask -and $asyncTask.IsFaulted);stdinClosed=$closed;retryAttempted=$false};Write-StageLocalNew (Join-Path $outputRoot 'stage-failure-r5.json') ([Text.Encoding]::UTF8.GetBytes(($failure|ConvertTo-Json -Compress)))};throw 'Public staging failed; retain new partial evidence. No runtime operation was authorized.'}
