[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$RuntimeDirectory,[Parameter(Mandatory=$true)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$HelperManifestSha256)
try {
    $inventoryPath=Join-Path $PSScriptRoot 'helper-files.json'
    if((Get-FileHash -LiteralPath $inventoryPath).Hash -cne $HelperManifestSha256.ToUpperInvariant()){throw 'HelperInventoryPin'}
    $inventory=Get-Content -LiteralPath $inventoryPath -Raw -Encoding UTF8|ConvertFrom-Json
    $expected=@('Provision-NotebookMachineAuthCertificate.ps1','Inspect-NotebookMachineAuthCertificate.ps1','Complete-NotebookMachineAuthCertificate.ps1','MachineCertificate.Common.ps1','PublicRsaIdentity.cs','Test-MachineCertificatePure.ps1','README.md')|Sort-Object
    if($inventory.schemaVersion -ne 1 -or (@($inventory.files.path|Sort-Object)-join '|') -cne ($expected-join '|')){throw 'HelperInventoryShape'}
    foreach($entry in $inventory.files){if($entry.sha256 -cnotmatch '^[A-F0-9]{64}$' -or (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $entry.path)).Hash -cne $entry.sha256){throw 'HelperSourceChanged'}}
} catch {[Console]::Error.WriteLine('Reviewed helper source inventory mismatch; operation refused.');exit 1}
. (Join-Path $PSScriptRoot 'MachineCertificate.Common.ps1')
$supervisorLock=$null;$launcherLock=$null;$store=$null;$public=$null;$collection=$null;$secret=$null;$password=$null;$journalPath=$null;$stage='Preflight';$mutated=$false
try{
    $context=Open-MachineAuthContext $RuntimeDirectory -RequireAdministrator
    . $context.runtimePath
    $config=$context.config
    $supervisorLock=Enter-RuntimeLock (Join-Path $config.stateRoot 'supervisor.lock')
    $launcherLock=Enter-RuntimeLock (Join-Path $config.stateRoot 'launcher.lock')
    Assert-MachineAuthQuiescent $context
    Assert-RuntimeBundle $config
    $manifestPath=Join-Path $config.stateRoot 'private/auth-machine-certificate.json'
    Require-MachineAuth (-not (Test-Path -LiteralPath $manifestPath)) 'ExistingProvisionManifest'
    # Failed/partial provisioning is deliberately blocked until explicit inspection.
    Require-MachineAuth (@(Get-ChildItem -LiteralPath (Join-Path $config.stateRoot 'private') -Filter 'auth-machine-provision-*.json' -File).Count -eq 0) 'ExistingProvisionJournal'
    $pfx=Assert-MachineAuthPath (Join-Path $config.stateRoot 'private/auth.pfx') $config.stateRoot
    $cer=Assert-MachineAuthPath (Join-Path $config.stateRoot 'public/auth.cer') $config.stateRoot
    Assert-RuntimePrivateAcl $pfx
    Require-MachineAuth ((Get-FileHash -LiteralPath $cer).Hash -ceq $script:MachineAuthPins.cer -and (Get-FileHash -LiteralPath $pfx).Hash -ceq $config.tls.pfxSha256) 'PinnedMaterialMismatch'
    $secret=Get-RuntimeSecret $config
    Require-MachineAuth (Test-RuntimeSecretEqual $secret $secret) 'SecretShape'
    Assert-RuntimeTls $config $secret
    Assert-RuntimeSchema $config $secret
    $public=New-Object Security.Cryptography.X509Certificates.X509Certificate2($cer)
    $collection=New-Object Security.Cryptography.X509Certificates.X509Certificate2Collection
    $collection.Import($pfx,$secret.Certificate,[Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    Require-MachineAuth ($collection.Count -eq 1 -and $collection[0].HasPrivateKey -and $collection[0].Thumbprint -ceq $script:MachineAuthPins.thumb -and [Stage5MachineCertificate.PublicRsaIdentity]::Sha256($collection[0].RawData) -ceq $script:MachineAuthPins.cer) 'PfxMustContainExactLeafOnly'
    $sourceRsa=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($collection[0])
    $publicRsa=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($public)
    try{
        Require-MachineAuth ($sourceRsa.KeySize -eq 3072 -and $publicRsa.KeySize -eq 3072 -and [Stage5MachineCertificate.PublicRsaIdentity]::SpkiSha256($sourceRsa) -ceq [Stage5MachineCertificate.PublicRsaIdentity]::SpkiSha256($publicRsa)) 'PfxPublicKeyMismatch'
        $challenge=[Guid]::NewGuid().ToByteArray()
        $signature=$sourceRsa.SignData($challenge,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
        Require-MachineAuth ($publicRsa.VerifyData($challenge,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)) 'PfxSignatureMismatch'
    }finally{$sourceRsa.Dispose();$publicRsa.Dispose()}
    $store=Get-MachineAuthStore
    $beforeThumbs=@($store.Certificates|ForEach-Object{$_.Thumbprint}|Sort-Object)
    Require-MachineAuth ($script:MachineAuthPins.thumb -notin $beforeThumbs) 'ExistingThumbRequiresInspection'
    $store.Close();$store.Dispose();$store=$null
    $keyRoot=Join-Path $env:ProgramData 'Microsoft/Crypto/Keys'
    $beforeKeyFiles=@(Get-ChildItem -LiteralPath $keyRoot -File|ForEach-Object{$_.FullName})
    $provisionId=[Guid]::NewGuid().ToString('D')
    $journalPath=Join-Path $config.stateRoot ('private/auth-machine-provision-'+$provisionId+'.json')
    $journal=[ordered]@{schemaVersion=1;deploymentId=$config.deploymentId;ownerSid=$config.ownerSid;provisionId=$provisionId;createdUtc=[DateTime]::UtcNow.ToString('o');thumbprint=$script:MachineAuthPins.thumb;certificateSha256=$script:MachineAuthPins.cer;stage='BeforeImport';importAttempted=$false;success=$false;automaticCleanup=$false}
    Write-MachineAuthNewJson $journalPath $journal
    # Revalidate all mutable gates immediately before the sole mutation.
    Assert-MachineAuthQuiescent $context;Assert-RuntimeBundle $config
    Require-MachineAuth ((Get-FileHash -LiteralPath $pfx).Hash -ceq $config.tls.pfxSha256 -and (Get-FileHash -LiteralPath $cer).Hash -ceq $script:MachineAuthPins.cer) 'MaterialChangedBeforeImport'
    $store=Get-MachineAuthStore
    Require-MachineAuth ((@($store.Certificates|ForEach-Object{$_.Thumbprint}|Sort-Object)-join '|') -ceq ($beforeThumbs-join '|')) 'StoreChangedBeforeImport'
    $store.Close();$store.Dispose();$store=$null
    $password=ConvertTo-SecureString $secret.Certificate -AsPlainText -Force
    $stage='ImportAttempted';$journal.stage=$stage;$journal.importAttempted=$true
    Write-MachineAuthJournalJson $journalPath $journal
    $mutated=$true
    # Never use Exportable, key regeneration, profile loading or an import fallback.
    $imported=@(Import-PfxCertificate -FilePath $pfx -CertStoreLocation 'Cert:\LocalMachine\My' -Password $password -ErrorAction Stop)
    Require-MachineAuth ($imported.Count -eq 1 -and $imported[0].Thumbprint -ceq $script:MachineAuthPins.thumb) 'ImportResultMismatch'
    foreach($cert in $imported){$cert.Dispose()}
    $store=Get-MachineAuthStore
    $certs=@($store.Certificates|Where-Object Thumbprint -CEQ $script:MachineAuthPins.thumb)
    $afterThumbs=@($store.Certificates|ForEach-Object{$_.Thumbprint}|Sort-Object)
    $expectedThumbs=@($beforeThumbs+$script:MachineAuthPins.thumb|Sort-Object)
    Require-MachineAuth ($certs.Count -eq 1 -and ($afterThumbs-join '|') -ceq ($expectedThumbs-join '|')) 'UnexpectedStoreDelta'
    $stage='ImportedIdentity';$identity=Get-MachineAuthIdentity $certs[0] $public
    Require-MachineAuth ($identity.keyFile -notin $beforeKeyFiles) 'ExistingKeyFileReused'
    $journal.stage=$stage;$journal.keyFile=$identity.keyFile;$journal.provider=$identity.provider;$journal.keyName=$identity.keyName;$journal.uniqueName=$identity.uniqueName
    Write-MachineAuthJournalJson $journalPath $journal
    $stage='ProtectOwnedKey';Protect-RuntimePath $identity.keyFile
    $identity=Get-MachineAuthIdentity $certs[0] $public -RequireProtectedAcl
    foreach($cert in $certs){$cert.Dispose()};$certs=@()
    $store.Close();$store.Dispose();$store=$null
    # Fresh reopen proves the key survives certificate/RSACng handle disposal.
    $stage='Reopen';$store=Get-MachineAuthStore
    $certs=@($store.Certificates|Where-Object Thumbprint -CEQ $script:MachineAuthPins.thumb)
    Require-MachineAuth ($certs.Count -eq 1) 'ReopenCertificateCount'
    $reopened=Get-MachineAuthIdentity $certs[0] $public -RequireProtectedAcl
    foreach($name in $identity.Keys){Require-MachineAuth ($identity[$name] -ceq $reopened[$name]) 'ReopenIdentityChanged'}
    $manifest=[ordered]@{schemaVersion=1;deploymentId=$config.deploymentId;ownerSid=$config.ownerSid;stateRoot=$config.stateRoot;provisionId=$provisionId;createdUtc=[DateTime]::UtcNow.ToString('o');storeLocation='LocalMachine';storeName='My'}
    foreach($name in $identity.Keys){$manifest[$name]=$identity[$name]};$manifest.fromBundleId=$config.bundleId
    Assert-MachineAuthManifest ([pscustomobject]$manifest) $config $identity
    Assert-MachineAuthQuiescent $context
    Write-MachineAuthNewJson $manifestPath $manifest
    $journal.stage='Complete';$journal.success=$true;Write-MachineAuthJournalJson $journalPath $journal
    [pscustomobject]@{success=$true;manifestPath=$manifestPath;manifestSha256=(Get-FileHash -LiteralPath $manifestPath).Hash;provisionId=$provisionId;tlsVerified=$false;beforeOsLogonVerified=$false}|ConvertTo-Json -Compress
}catch{
    $safeFailure=Get-MachineAuthSafeFailure $_
    # Do not expose provider/PFX/credential exception messages or automatically delete anything.
    if($null -ne $journalPath){try{$journal.stage=$stage;$journal.success=$false;$journal.disabled=$true;Write-MachineAuthJournalJson $journalPath $journal}catch{$safeFailure.reasonCode='JournalUpdateUnknown'}}
    [Console]::Error.WriteLine(($safeFailure|ConvertTo-Json -Compress));exit 1
}finally{
    if($null -ne $store){$store.Dispose()};if($null -ne $public){$public.Dispose()}
    if($null -ne $collection){foreach($cert in $collection){$cert.Dispose()}}
    if($null -ne $password){$password.Dispose()};$secret=$null
    if($null -ne $launcherLock){$launcherLock.Dispose()};if($null -ne $supervisorLock){$supervisorLock.Dispose()}
}
