[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$RuntimeDirectory,[Parameter(Mandatory=$true)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$HelperManifestSha256)
try{
    $inventoryPath=Join-Path $PSScriptRoot 'helper-files.json'
    if((Get-FileHash -LiteralPath $inventoryPath).Hash -cne $HelperManifestSha256.ToUpperInvariant()){throw 'HelperInventoryPin'}
    $inventory=Get-Content -LiteralPath $inventoryPath -Raw -Encoding UTF8|ConvertFrom-Json
    $expected=@('Provision-NotebookMachineAuthCertificate.ps1','Inspect-NotebookMachineAuthCertificate.ps1','Complete-NotebookMachineAuthCertificate.ps1','MachineCertificate.Common.ps1','PublicRsaIdentity.cs','Test-MachineCertificatePure.ps1','README.md')|Sort-Object
    if($inventory.schemaVersion -ne 1 -or (@($inventory.files.path|Sort-Object)-join '|') -cne ($expected-join '|')){throw 'HelperInventoryShape'}
    foreach($entry in $inventory.files){if($entry.sha256 -cnotmatch '^[A-F0-9]{64}$' -or (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $entry.path)).Hash -cne $entry.sha256){throw 'HelperSourceChanged'}}
}catch{[Console]::Error.WriteLine('Reviewed helper source inventory mismatch; operation refused.');exit 1}
. (Join-Path $PSScriptRoot 'MachineCertificate.Common.ps1')
$store=$null;$public=$null;$collection=$null;$secret=$null;$supervisorLock=$null;$launcherLock=$null
try{
    $context=Open-MachineAuthContext $RuntimeDirectory -RequireAdministrator;. $context.runtimePath
    $config=$context.config
    $supervisorLock=Enter-RuntimeLock (Join-Path $config.stateRoot 'supervisor.lock');$launcherLock=Enter-RuntimeLock (Join-Path $config.stateRoot 'launcher.lock')
    Assert-MachineAuthQuiescent $context;Assert-RuntimeBundle $config
    $private=Join-Path $config.stateRoot 'private';$id='7fbdb3c6-51c0-4e52-bc61-38cd2ffeb5f9'
    $path=Assert-MachineAuthPath (Join-Path $private ('auth-machine-provision-'+$id+'.json')) $config.stateRoot
    Assert-RuntimePrivateAcl $path
    Require-MachineAuth ((Get-FileHash -LiteralPath $path).Hash -ceq '98CDF59EA79511FBD78B38B460CE9C8C793796434797E6A6889187300CD7F869') 'RecoveryCurrentJournalPin'
    Require-MachineAuth (@(Get-ChildItem -LiteralPath $private -Filter 'auth-machine-provision-*.json' -File).Count -eq 1) 'RecoveryExtraJournal'
    $manifestPath=Join-Path $private 'auth-machine-certificate.json';$auditPath=Join-Path $private ('auth-machine-recovery-'+$id+'.json')
    Require-MachineAuth (-not (Test-Path -LiteralPath $manifestPath) -and -not (Test-Path -LiteralPath $auditPath)) 'RecoveryOutputExists'
    $v2=Join-Path $script:MachineAuthPins.root 'tools/machine-auth-certificate-v2'
    $v2Inventory=Assert-MachineAuthPath (Join-Path $v2 'helper-files.json') $script:MachineAuthPins.root
    Require-MachineAuth ((Get-FileHash -LiteralPath $v2Inventory).Hash -ceq '3A7D7EA534CD18EFB13886481CE3F506FDA3551D664CDF7106261024C193838A') 'RecoveryV2InventoryPin'
    $v2Entries=(Read-RuntimeJson $v2Inventory).files
    $v2Names=@('Provision-NotebookMachineAuthCertificate.ps1','Inspect-NotebookMachineAuthCertificate.ps1','MachineCertificate.Common.ps1','PublicRsaIdentity.cs','Test-MachineCertificatePure.ps1','README.md')|Sort-Object
    Require-MachineAuth ((@($v2Entries.path|Sort-Object)-join '|') -ceq ($v2Names-join '|')) 'RecoveryV2InventoryShape'
    foreach($entry in $v2Entries){$source=Assert-MachineAuthPath (Join-Path $v2 $entry.path) $v2;Require-MachineAuth ((Get-FileHash -LiteralPath $source).Hash -ceq $entry.sha256) 'RecoveryV2SourceChanged'}
    $backupPins=@{BeforeImport='ACAAE09F4E36651F72BCD149A3DAB7A538448783164EEE8B0724B18309DB24E6';ImportAttempted='E2489D80267DE8CBF57736F712719E463FE25176AD13675F03CCE3F0FA0EDC1C';ImportedIdentity='927B34ED503120CFD45C5E02F7DB8959C2581003786FB8D52780B65FDC2578E3'}
    $backups=@(Get-ChildItem -LiteralPath $private -Filter ('auth-machine-provision-'+$id+'.json.*.backup') -File)
    Require-MachineAuth ($backups.Count -eq 3 -and @(Get-ChildItem -LiteralPath $private -Filter ('auth-machine-provision-'+$id+'.json.*.tmp') -File).Count -eq 0) 'RecoveryHistoryCount'
    $history=@{}
    foreach($file in $backups){
        Require-MachineAuth ($file.Name -cmatch ('^auth-machine-provision-'+[regex]::Escape($id)+'\.json\.[a-f0-9]{32}\.backup$')) 'RecoveryBackupName'
        [void](Assert-MachineAuthPath $file.FullName $private);Assert-RuntimePrivateAcl $file.FullName
        $value=Read-RuntimeJson $file.FullName
        Require-MachineAuth ($backupPins.ContainsKey([string]$value.stage) -and -not $history.ContainsKey([string]$value.stage) -and (Get-FileHash -LiteralPath $file.FullName).Hash -ceq $backupPins[[string]$value.stage]) 'RecoveryBackupPin'
        $history[[string]$value.stage]=$value
    }
    $journal=Read-RuntimeJson $path
    Assert-MachineAuthRecoveryHistory $journal $history.BeforeImport $history.ImportAttempted $history.ImportedIdentity
    $pfx=Assert-MachineAuthPath (Join-Path $private 'auth.pfx') $config.stateRoot;$cer=Assert-MachineAuthPath (Join-Path $config.stateRoot 'public/auth.cer') $config.stateRoot
    Assert-RuntimePrivateAcl $pfx
    Require-MachineAuth ((Get-FileHash -LiteralPath $pfx).Hash -ceq $config.tls.pfxSha256 -and (Get-FileHash -LiteralPath $cer).Hash -ceq $script:MachineAuthPins.cer) 'RecoveryMaterialPin'
    $secret=Get-RuntimeSecret $config;Require-MachineAuth (Test-RuntimeSecretEqual $secret $secret) 'SecretShape'
    Assert-RuntimeTls $config $secret;Assert-RuntimeSchema $config $secret
    $public=New-Object Security.Cryptography.X509Certificates.X509Certificate2($cer)
    $collection=New-Object Security.Cryptography.X509Certificates.X509Certificate2Collection
    $collection.Import($pfx,$secret.Certificate,[Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    Require-MachineAuth ($collection.Count -eq 1 -and $collection[0].HasPrivateKey -and $collection[0].Thumbprint -ceq $script:MachineAuthPins.thumb -and [Stage5MachineCertificate.PublicRsaIdentity]::Sha256($collection[0].RawData) -ceq $script:MachineAuthPins.cer) 'PfxMustContainExactLeafOnly'
    $store=Get-MachineAuthStore;$certs=@($store.Certificates|Where-Object Thumbprint -CEQ $script:MachineAuthPins.thumb)
    Require-MachineAuth ($certs.Count -eq 1) 'StoredCertificateCount'
    $identity=Get-MachineAuthIdentity $certs[0] $public -RequireProtectedAcl
    foreach($name in @('keyFile','provider','keyName','uniqueName')){Require-MachineAuth ($journal.$name -ceq $identity[$name]) 'RecoveryRecordedKeyMismatch'}
    $sourceRsa=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($collection[0])
    try{Require-MachineAuth ($sourceRsa.KeySize -eq 3072 -and [Stage5MachineCertificate.PublicRsaIdentity]::SpkiSha256($sourceRsa) -ceq $identity.spkiSha256) 'PfxPublicKeyMismatch'}finally{$sourceRsa.Dispose()}
    Assert-MachineAuthNoSharedKey $store $identity
    foreach($cert in $certs){$cert.Dispose()};$store.Dispose();$store=$null
    $store=Get-MachineAuthStore;$certs=@($store.Certificates|Where-Object Thumbprint -CEQ $script:MachineAuthPins.thumb)
    Require-MachineAuth ($certs.Count -eq 1) 'ReopenCertificateCount'
    $reopened=Get-MachineAuthIdentity $certs[0] $public -RequireProtectedAcl
    foreach($name in $identity.Keys){Require-MachineAuth ($identity[$name] -ceq $reopened[$name]) 'ReopenIdentityChanged'}
    Assert-MachineAuthNoSharedKey $store $reopened
    Assert-MachineAuthQuiescent $context;Assert-RuntimeBundle $config
    Require-MachineAuth ((Get-FileHash -LiteralPath $path).Hash -ceq '98CDF59EA79511FBD78B38B460CE9C8C793796434797E6A6889187300CD7F869') 'RecoveryCurrentJournalPin'
    $manifest=[ordered]@{schemaVersion=1;deploymentId=$config.deploymentId;ownerSid=$config.ownerSid;stateRoot=$config.stateRoot;provisionId=$id;createdUtc=$journal.createdUtc;storeLocation='LocalMachine';storeName='My'}
    foreach($name in $identity.Keys){$manifest[$name]=$identity[$name]};$manifest.fromBundleId=$config.bundleId
    Assert-MachineAuthManifest ([pscustomobject]$manifest) $config $identity
    Write-MachineAuthNewJson $manifestPath $manifest
    $bytes=[Text.Encoding]::UTF8.GetBytes(($manifest|ConvertTo-Json -Depth 12))
    Require-MachineAuth ((Get-FileHash -LiteralPath $manifestPath).Hash -ceq [Stage5MachineCertificate.PublicRsaIdentity]::Sha256($bytes)) 'RecoveryManifestReadback'
    $journal.stage='Complete';$journal.success=$true;$journal.disabled=$false

    $audit=[ordered]@{schemaVersion=1;provisionId=$id;completedUtc=[DateTime]::UtcNow.ToString('o');sourceInventorySha256=$HelperManifestSha256.ToUpperInvariant();originSourceInventorySha256='3A7D7EA534CD18EFB13886481CE3F506FDA3551D664CDF7106261024C193838A';beforeJournalSha256='98CDF59EA79511FBD78B38B460CE9C8C793796434797E6A6889187300CD7F869';backupPins=$backupPins;plannedAfterJournalSha256=[Stage5MachineCertificate.PublicRsaIdentity]::Sha256([Text.Encoding]::UTF8.GetBytes(($journal|ConvertTo-Json -Depth 12)));stage='ManifestCreatedBeforeJournalComplete';manifestSha256=(Get-FileHash -LiteralPath $manifestPath).Hash;storeImportCount=0;newKeyCount=0;keyDeleteCount=0;providerAclWrites=0;keyFileAclWrites=0;tlsVerified=$false;beforeOsLogonVerified=$false}
    Write-MachineAuthNewJson $auditPath $audit
    Write-MachineAuthJournalJson $path $journal
    $finished=Read-RuntimeJson $path;Require-MachineAuth ($finished.stage -ceq 'Complete' -and $finished.success -eq $true -and $finished.disabled -eq $false -and (Get-FileHash -LiteralPath $path).Hash -ceq $audit.plannedAfterJournalSha256) 'RecoveryJournalReadback'
    [pscustomobject]@{success=$true;manifestSha256=$audit.manifestSha256;provisionId=$id;tlsVerified=$false;beforeOsLogonVerified=$false}|ConvertTo-Json -Compress
}catch{[Console]::Error.WriteLine(((Get-MachineAuthSafeFailure $_)|ConvertTo-Json -Compress));exit 1}
finally{if($null -ne $store){$store.Dispose()};if($null -ne $public){$public.Dispose()};if($null -ne $collection){foreach($cert in $collection){$cert.Dispose()}};$secret=$null;if($null -ne $launcherLock){$launcherLock.Dispose()};if($null -ne $supervisorLock){$supervisorLock.Dispose()}}
