[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$RuntimeDirectory,[Parameter(Mandatory=$true)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$ManifestSha256,[Parameter(Mandatory=$true)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$HelperManifestSha256)
try {
    $inventoryPath=Join-Path $PSScriptRoot 'helper-files.json'
    if((Get-FileHash -LiteralPath $inventoryPath).Hash -cne $HelperManifestSha256.ToUpperInvariant()){throw 'HelperInventoryPin'}
    $inventory=Get-Content -LiteralPath $inventoryPath -Raw -Encoding UTF8|ConvertFrom-Json
    $expected=@('Provision-NotebookMachineAuthCertificate.ps1','Inspect-NotebookMachineAuthCertificate.ps1','Complete-NotebookMachineAuthCertificate.ps1','MachineCertificate.Common.ps1','PublicRsaIdentity.cs','Test-MachineCertificatePure.ps1','README.md')|Sort-Object
    if($inventory.schemaVersion -ne 1 -or (@($inventory.files.path|Sort-Object)-join '|') -cne ($expected-join '|')){throw 'HelperInventoryShape'}
    foreach($entry in $inventory.files){if($entry.sha256 -cnotmatch '^[A-F0-9]{64}$' -or (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $entry.path)).Hash -cne $entry.sha256){throw 'HelperSourceChanged'}}
} catch {[Console]::Error.WriteLine('Reviewed helper source inventory mismatch; operation refused.');exit 1}
. (Join-Path $PSScriptRoot 'MachineCertificate.Common.ps1')
$store=$null;$public=$null;$supervisorLock=$null;$launcherLock=$null
try{
    $context=Open-MachineAuthContext $RuntimeDirectory;. $context.runtimePath
    $config=$context.config
    $supervisorLock=Enter-RuntimeLock (Join-Path $config.stateRoot 'supervisor.lock');$launcherLock=Enter-RuntimeLock (Join-Path $config.stateRoot 'launcher.lock')
    Assert-MachineAuthQuiescent $context;Assert-RuntimeBundle $config
    $path=Assert-MachineAuthPath (Join-Path $config.stateRoot 'private/auth-machine-certificate.json') $config.stateRoot
    Assert-RuntimePrivateAcl $path
    Require-MachineAuth ((Get-FileHash -LiteralPath $path).Hash -ceq $ManifestSha256.ToUpperInvariant()) 'ManifestPinMismatch'
    $manifest=Read-RuntimeJson $path
    $cer=Assert-MachineAuthPath (Join-Path $config.stateRoot 'public/auth.cer') $config.stateRoot
    Require-MachineAuth ((Get-FileHash -LiteralPath $cer).Hash -ceq $script:MachineAuthPins.cer) 'PublicCertificatePin'
    $public=New-Object Security.Cryptography.X509Certificates.X509Certificate2($cer)
    $store=Get-MachineAuthStore;$certs=@($store.Certificates|Where-Object Thumbprint -CEQ $script:MachineAuthPins.thumb)
    Require-MachineAuth ($certs.Count -eq 1) 'StoredCertificateCount'
    $identity=Get-MachineAuthIdentity $certs[0] $public -RequireProtectedAcl
    Assert-MachineAuthManifest $manifest $config $identity
    # No import, secret decryption, ACL update, provider mutation or cleanup.
    [pscustomobject]@{success=$true;manifestSha256=$ManifestSha256.ToUpperInvariant();provisionId=$manifest.provisionId;certificateSha256=$identity.certificateSha256;spkiSha256=$identity.spkiSha256;tlsVerified=$false;beforeOsLogonVerified=$false}|ConvertTo-Json -Compress
}catch{[Console]::Error.WriteLine(((Get-MachineAuthSafeFailure $_)|ConvertTo-Json -Compress));exit 1}
finally{if($null -ne $store){$store.Dispose()};if($null -ne $public){$public.Dispose()};if($null -ne $launcherLock){$launcherLock.Dispose()};if($null -ne $supervisorLock){$supervisorLock.Dispose()}}
