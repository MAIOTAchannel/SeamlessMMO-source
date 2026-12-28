# Dot-source only: no store, key, secret or host operation runs on import.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$script:MachineAuthPins=@{
    root='C:\Users\h2005\SeamlessMMO-stage5'; sid='S-1-5-21-443775696-1104650263-707380236-1001'
    runtime='585735609CFB81A6D801C3E776B8010F1B395740B5B033EFD2591D7BF15917F1'
    bundle='E39ECEE5190CFF0EDDA7B13DFB90D81C23E4C57C70B67846FAB0DF959E61C769'
    cer='AA70F9740EA3EB30A34334775AD5901F9B161B727F05E14099B528CFA820854A'
    thumb='6336D54A68C71DC217BB2015BFE9C43B8BA6AA76'; provider='Microsoft Software Key Storage Provider'
}
function Require-MachineAuth($Condition,[string]$Code){if(-not $Condition){throw $Code}}
function Initialize-MachineAuthTypes {
    if(-not ('Stage5MachineCertificate.PublicRsaIdentity' -as [type])){Add-Type -Path (Join-Path $PSScriptRoot 'PublicRsaIdentity.cs')}
}
function Assert-MachineAuthPath([string]$Path,[string]$Root) {
    $full=[IO.Path]::GetFullPath($Path);$prefix=[IO.Path]::GetFullPath($Root).TrimEnd('\')+'\'
    Require-MachineAuth ($full.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) 'PathOutsideOwnedRoot'
    $item=Get-Item -LiteralPath $full
    while($null -ne $item){
        Require-MachineAuth (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'ReparsePath'
        if($item -is [IO.FileInfo]){$item=$item.Directory}else{$item=$item.Parent}
    }
    $full
}
function Assert-MachineAuthDescriptor($Descriptor,[string]$Sid) {
    Require-MachineAuth ($Descriptor.Owner.Value -eq $Sid) 'KeyOwnerMismatch'
    Require-MachineAuth (($Descriptor.ControlFlags -band [Security.AccessControl.ControlFlags]::DiscretionaryAclProtected) -ne 0) 'KeyDaclUnprotected'
    Require-MachineAuth ($null -ne $Descriptor.DiscretionaryAcl -and $Descriptor.DiscretionaryAcl.Count -eq 2) 'KeyDaclCount'
    $seen=@{}
    foreach($ace in $Descriptor.DiscretionaryAcl){
        Require-MachineAuth ($ace -is [Security.AccessControl.CommonAce] -and -not $ace.IsCallback -and $ace.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessAllowed -and $ace.AceFlags -eq [Security.AccessControl.AceFlags]::None) 'KeyDaclAce'
        $id=$ace.SecurityIdentifier.Value
        Require-MachineAuth ($id -in @($Sid,'S-1-5-18') -and -not $seen.ContainsKey($id)) 'KeyDaclPrincipal'
        # Only for the caller's fixed MS KSP/machine/nonexportable key and exact full-control file.
        # Observed 0xD01F01FF is an exact alias, never a generic-bit containment rule.
        Require-MachineAuth ($ace.AccessMask -in @(2032127,268435456,-803274241)) 'KeyDaclRights'
        $seen[$id]=$true
    }
}
function Write-MachineAuthNewJson([string]$Path,$Value) {
    Require-MachineAuth (-not (Test-Path -LiteralPath $Path)) 'OutputAlreadyExists'
    $bytes=[Text.Encoding]::UTF8.GetBytes(($Value|ConvertTo-Json -Depth 12))
    $stream=[IO.File]::Open($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
    Protect-RuntimePath $Path;Assert-RuntimePrivateAcl $Path
}
function Write-MachineAuthJournalJson([string]$Path,$Value) {
    # Only the already-owned, existing provision journal may be updated.
    $full=[IO.Path]::GetFullPath($Path);$parent=[IO.Path]::GetDirectoryName($full)
    $id=[Guid]::Empty
    Require-MachineAuth ([Guid]::TryParseExact([string]$Value.provisionId,'D',[ref]$id) -and $id -ne [Guid]::Empty) 'JournalProvisionIdentity'
    Require-MachineAuth ([IO.Path]::GetFileName($full) -ceq ('auth-machine-provision-'+$id.ToString('D')+'.json')) 'JournalPathIdentity'
    [void](Assert-MachineAuthPath $full $parent)
    Assert-RuntimePrivateAcl $parent;Assert-RuntimePrivateAcl $full
    $old=Read-RuntimeJson $full
    Require-MachineAuth ($Value.schemaVersion -eq 1 -and $Value.deploymentId -ceq 'startertown-note-stage5' -and $Value.ownerSid -ceq (Get-RuntimeSid) -and $old.provisionId -ceq $Value.provisionId -and $old.ownerSid -ceq $Value.ownerSid -and $old.deploymentId -ceq $Value.deploymentId) 'JournalExistingIdentity'
    $bytes=[Text.Encoding]::UTF8.GetBytes(($Value|ConvertTo-Json -Depth 12))
    Require-MachineAuth ($bytes.Length -gt 0 -and $bytes.Length -le 65536) 'JournalSize'
    $nonce=[Guid]::NewGuid().ToString('N')
    $temporary=$full+'.'+$nonce+'.tmp';$backup=$full+'.'+$nonce+'.backup'
    # Never overwrite a recovery file, delete a failure artifact, or restore unknown bytes.
    $stream=[IO.File]::Open($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    $stream.Dispose()
    Protect-RuntimePath $temporary;Assert-RuntimePrivateAcl $temporary
    $stream=[IO.File]::Open($temporary,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
    Require-MachineAuth ([Stage5MachineCertificate.PublicRsaIdentity]::Sha256([IO.File]::ReadAllBytes($temporary)) -ceq [Stage5MachineCertificate.PublicRsaIdentity]::Sha256($bytes)) 'JournalTempReadback'
    Assert-RuntimePrivateAcl $temporary;Assert-RuntimePrivateAcl $full
    Require-MachineAuth (-not (Test-Path -LiteralPath $backup)) 'JournalBackupExists'
    [IO.File]::Replace($temporary,$full,$backup,$false)
    # Replace must not inherit the elevated token's Administrators owner.
    Assert-RuntimePrivateAcl $full
    Assert-RuntimePrivateAcl $backup
    Require-MachineAuth ([Stage5MachineCertificate.PublicRsaIdentity]::Sha256([IO.File]::ReadAllBytes($full)) -ceq [Stage5MachineCertificate.PublicRsaIdentity]::Sha256($bytes)) 'JournalFinalReadback'
    # Successful and failed backups are retained for explicit owned inspection.
}
function Get-MachineAuthSafeFailure($Record) {
    # Literal codes only. No raw exception, stack, environment or journal data is returned.
    $known=@('RecoveryJournalFields','RecoveryJournalIdentity','RecoveryJournalStage','RecoveryJournalTime','RecoveryNotDisabled','RecoveryRecordedKeyMismatch','RecoveryProviderMismatch','RecoverySharedPublicKey','RecoverySharedKey','RecoveryCurrentJournalPin','RecoveryExtraJournal','RecoveryOutputExists','RecoveryV2InventoryPin','RecoveryV2InventoryShape','RecoveryV2SourceChanged','RecoveryHistoryCount','RecoveryBackupName','RecoveryBackupPin','RecoveryMaterialPin','RecoveryManifestReadback','RecoveryJournalReadback','WrongHost','RuntimePinMismatch','RuntimeDirectoryMismatch','PathOutsideOwnedRoot','ReparsePath','WrongOwner','AdministratorRequired','ConfigurationPinMismatch','CertificatePinMismatch','S4UPolicyRequired','StartupMustBeDisabled','OwnedStartupTaskMissing','OwnedStartupTaskNotDisabled','ExistingProvisionManifest','ExistingProvisionJournal','PinnedMaterialMismatch','SecretShape','PfxMustContainExactLeafOnly','PfxPublicKeyMismatch','PfxSignatureMismatch','ExistingThumbRequiresInspection','MaterialChangedBeforeImport','StoreChangedBeforeImport','ImportResultMismatch','UnexpectedStoreDelta','StoredCertificateMismatch','CertificateValidity','NonCngKey','KeyPersistencePolicy','KeySizeMismatch','KeyPublicMismatch','KeyNameInvalid','KeyFileInvalid','PrivateKeySignature','ExistingKeyFileReused','KeyOwnerMismatch','KeyDaclUnprotected','KeyDaclCount','KeyDaclAce','KeyDaclPrincipal','KeyDaclRights','ReopenCertificateCount','ReopenIdentityChanged','OutputAlreadyExists','ManifestFields','ManifestIdentity','ManifestGeneration','ManifestKeyMismatch','ManifestPinMismatch','PublicCertificatePin','StoredCertificateCount','JournalProvisionIdentity','JournalPathIdentity','JournalExistingIdentity','JournalSize','JournalTempReadback','JournalBackupExists','JournalFinalReadback','Machine ciphertext/recovery owner or inheritance mismatch.','Machine ciphertext/recovery must grant only owner and SYSTEM.','Private DACL must have exactly two explicit full-control rules.','Private DACL rule differs from explicit full-control contract.')
    $code='UnexpectedException'
    if([string]$Record.Exception.Message -cin $known){$code=[string]$Record.Exception.Message}
    $type=$Record.Exception.GetType().Name
    if($type -cnotmatch '^[A-Za-z][A-Za-z0-9]{0,127}$'){$type='UnknownExceptionType'}
    $line=0;if($null -ne $Record.InvocationInfo){$line=[Math]::Max(0,[int]$Record.InvocationInfo.ScriptLineNumber)}
    [ordered]@{reasonCode=$code;exceptionType=$type;scriptLine=$line}
}
function Open-MachineAuthContext([string]$RuntimeDirectory,[switch]$RequireAdministrator) {
    Require-MachineAuth ($env:OS -eq 'Windows_NT' -and $env:COMPUTERNAME -ieq 'NOTE-SERVER') 'WrongHost'
    $runtimePath=Join-Path $RuntimeDirectory 'Runtime.ps1'
    Require-MachineAuth ((Get-FileHash -LiteralPath $runtimePath).Hash -ceq $script:MachineAuthPins.runtime) 'RuntimePinMismatch'
    Require-MachineAuth ([IO.Path]::GetFullPath($RuntimeDirectory) -ieq (Join-Path $script:MachineAuthPins.root 'tools/runtime-unattended-v5')) 'RuntimeDirectoryMismatch'
    [void](Assert-MachineAuthPath $runtimePath $script:MachineAuthPins.root)
    . $runtimePath
    Initialize-RuntimeTypes;Initialize-MachineAuthTypes
    Require-MachineAuth ((Get-RuntimeSid) -eq $script:MachineAuthPins.sid) 'WrongOwner'
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent();$principal=New-Object Security.Principal.WindowsPrincipal($identity)
    if($RequireAdministrator){Require-MachineAuth ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) 'AdministratorRequired'}
    $configPath=Join-Path $script:MachineAuthPins.root 'state/runtime.json'
    [void](Assert-MachineAuthPath $configPath $script:MachineAuthPins.root)
    $config=Read-RuntimeConfig $configPath
    Require-MachineAuth ($config.bundleId -ceq $script:MachineAuthPins.bundle -and $config.stateRoot -ieq (Join-Path $script:MachineAuthPins.root 'state')) 'ConfigurationPinMismatch'
    Require-MachineAuth ($config.tls.cerSha256 -ceq $script:MachineAuthPins.cer -and $config.tls.thumbprint -ceq $script:MachineAuthPins.thumb) 'CertificatePinMismatch'
    Require-MachineAuth ((Get-RuntimeLaunchPolicy $config).logonType -ceq 'S4U') 'S4UPolicyRequired'
    Assert-RuntimePrivateAcl $config.stateRoot;Assert-RuntimePrivateAcl (Join-Path $config.stateRoot 'private')
    # Dot-source into caller scope, since callers need the reviewed Runtime functions.
    [pscustomobject]@{config=$config;configPath=$configPath;runtimePath=$runtimePath}
}
function Assert-MachineAuthQuiescent($Context) {
    $config=$Context.config
    Require-MachineAuth ($config.startup.enabled -is [bool] -and -not $config.startup.enabled) 'StartupMustBeDisabled'
    Assert-RuntimeQuiescent $config $Context.configPath
    $spec=New-RuntimeStartupSpec $config $Context.configPath ([IO.Path]::GetDirectoryName($Context.runtimePath))
    $task=Get-RuntimeTask $spec
    Require-MachineAuth ($null -ne $task) 'OwnedStartupTaskMissing'
    Assert-RuntimeTask $task $spec -AllowDisabled
    Require-MachineAuth (-not $task.Settings.Enabled -and -not (Test-RuntimeTaskActive $task)) 'OwnedStartupTaskNotDisabled'
}
function Get-MachineAuthStore {
    $store=New-Object Security.Cryptography.X509Certificates.X509Store('My','LocalMachine')
    $store.Open([Security.Cryptography.X509Certificates.OpenFlags]'ReadOnly,OpenExistingOnly')
    $store
}
function Get-MachineAuthIdentity($Certificate,$PublicCertificate,[switch]$RequireProtectedAcl) {
    Require-MachineAuth ($Certificate.Thumbprint -ceq $script:MachineAuthPins.thumb -and $Certificate.HasPrivateKey -and [Stage5MachineCertificate.PublicRsaIdentity]::Sha256($Certificate.RawData) -ceq $script:MachineAuthPins.cer) 'StoredCertificateMismatch'
    Require-MachineAuth ($Certificate.NotBefore.ToUniversalTime() -le [DateTime]::UtcNow -and $Certificate.NotAfter.ToUniversalTime() -gt [DateTime]::UtcNow.AddDays(7)) 'CertificateValidity'
    $rsa=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($Certificate)
    $public=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($PublicCertificate)
    try{
        Require-MachineAuth ($rsa -is [Security.Cryptography.RSACng]) 'NonCngKey'
        $key=$rsa.Key
        Require-MachineAuth ($key.Provider.Provider -ceq $script:MachineAuthPins.provider -and $key.IsMachineKey -and -not $key.IsEphemeral -and $key.ExportPolicy -eq [Security.Cryptography.CngExportPolicies]::None) 'KeyPersistencePolicy'
        Require-MachineAuth ($rsa.KeySize -eq 3072 -and $public.KeySize -eq 3072) 'KeySizeMismatch'
        $spki=[Stage5MachineCertificate.PublicRsaIdentity]::SpkiSha256($rsa)
        Require-MachineAuth ($spki -ceq [Stage5MachineCertificate.PublicRsaIdentity]::SpkiSha256($public)) 'KeyPublicMismatch'
        Require-MachineAuth (-not [string]::IsNullOrWhiteSpace($key.KeyName) -and -not [string]::IsNullOrWhiteSpace($key.UniqueName) -and [IO.Path]::GetFileName($key.UniqueName) -ceq $key.UniqueName) 'KeyNameInvalid'
        $keyRoot=Join-Path $env:ProgramData 'Microsoft/Crypto/Keys'
        $keyFile=Assert-MachineAuthPath (Join-Path $keyRoot $key.UniqueName) $keyRoot
        Require-MachineAuth (-not (Get-Item -LiteralPath $keyFile).PSIsContainer) 'KeyFileInvalid'
        $challenge=New-Object byte[] 32;$rng=[Security.Cryptography.RandomNumberGenerator]::Create()
        try{$rng.GetBytes($challenge)}finally{$rng.Dispose()}
        $sig=$rsa.SignData($challenge,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
        Require-MachineAuth ($public.VerifyData($challenge,$sig,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)) 'PrivateKeySignature'
        $fileAcl=Get-Acl -LiteralPath $keyFile
        # NCrypt Security Descr requests OWNER_SECURITY_INFORMATION|DACL_SECURITY_INFORMATION.
        $property=$key.GetProperty('Security Descr',[Security.Cryptography.CngPropertyOptions]5)
        $sd=New-Object Security.AccessControl.RawSecurityDescriptor($property.GetValue(),0)
        if($RequireProtectedAcl){Assert-RuntimePrivateAcl $keyFile;Assert-MachineAuthDescriptor $sd $script:MachineAuthPins.sid}
        [ordered]@{thumbprint=$Certificate.Thumbprint;certificateSha256=[Stage5MachineCertificate.PublicRsaIdentity]::Sha256($Certificate.RawData);spkiSha256=$spki;provider=$key.Provider.Provider;keyName=$key.KeyName;uniqueName=$key.UniqueName;keyFile=$keyFile;keyFileSha256=(Get-FileHash -LiteralPath $keyFile).Hash;keyFileSddl=$fileAcl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]'Owner,Access');providerSddl=$sd.GetSddlForm([Security.AccessControl.AccessControlSections]'Owner,Access')}
    }finally{if($null -ne $rsa){$rsa.Dispose()};if($null -ne $public){$public.Dispose()}}
}
function Assert-MachineAuthManifest($Manifest,$Config,$Identity) {
    $names=@('schemaVersion','deploymentId','ownerSid','stateRoot','provisionId','createdUtc','storeLocation','storeName','thumbprint','certificateSha256','spkiSha256','provider','keyName','uniqueName','keyFile','keyFileSha256','keyFileSddl','providerSddl','fromBundleId')|Sort-Object
    Require-MachineAuth ((@($Manifest.PSObject.Properties.Name|Sort-Object)-join '|') -ceq ($names-join '|')) 'ManifestFields'
    Require-MachineAuth ($Manifest.schemaVersion -eq 1 -and $Manifest.deploymentId -ceq $Config.deploymentId -and $Manifest.ownerSid -ceq $script:MachineAuthPins.sid -and $Manifest.stateRoot -ieq $Config.stateRoot -and $Manifest.storeLocation -ceq 'LocalMachine' -and $Manifest.storeName -ceq 'My' -and $Manifest.fromBundleId -ceq $script:MachineAuthPins.bundle) 'ManifestIdentity'
    $guid=[Guid]::Empty;$time=[DateTime]::MinValue
    Require-MachineAuth ([Guid]::TryParseExact([string]$Manifest.provisionId,'D',[ref]$guid) -and $guid -ne [Guid]::Empty -and [DateTime]::TryParseExact([string]$Manifest.createdUtc,'o',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind,[ref]$time) -and $time.Kind -eq [DateTimeKind]::Utc -and $time -le [DateTime]::UtcNow) 'ManifestGeneration'
    foreach($name in $Identity.Keys){Require-MachineAuth ($Manifest.$name -ceq $Identity[$name]) 'ManifestKeyMismatch'}
}
function Assert-MachineAuthRecoveryHistory($Current,$Before,$Attempted,$Imported) {
    $base=@('schemaVersion','deploymentId','ownerSid','provisionId','createdUtc','thumbprint','certificateSha256','stage','importAttempted','success','automaticCleanup')
    $keyNames=@('keyFile','provider','keyName','uniqueName')
    $items=@(@{value=$Before;stage='BeforeImport';names=$base;attempt=$false},@{value=$Attempted;stage='ImportAttempted';names=$base;attempt=$true},@{value=$Imported;stage='ImportedIdentity';names=@($base+$keyNames);attempt=$true},@{value=$Current;stage='ProtectOwnedKey';names=@($base+$keyNames+'disabled');attempt=$true})
    foreach($item in $items){
        $value=$item.value
        Require-MachineAuth ((@($value.PSObject.Properties.Name|Sort-Object)-join '|') -ceq (@($item.names|Sort-Object)-join '|')) 'RecoveryJournalFields'
        Require-MachineAuth ($value.schemaVersion -eq 1 -and $value.deploymentId -ceq 'startertown-note-stage5' -and $value.ownerSid -ceq $script:MachineAuthPins.sid -and $value.provisionId -ceq '7fbdb3c6-51c0-4e52-bc61-38cd2ffeb5f9' -and $value.thumbprint -ceq $script:MachineAuthPins.thumb -and $value.certificateSha256 -ceq $script:MachineAuthPins.cer -and $value.createdUtc -ceq $Before.createdUtc) 'RecoveryJournalIdentity'
        Require-MachineAuth ($value.stage -ceq $item.stage -and $value.success -is [bool] -and -not $value.success -and $value.automaticCleanup -is [bool] -and -not $value.automaticCleanup -and $value.importAttempted -is [bool] -and $value.importAttempted -eq $item.attempt) 'RecoveryJournalStage'
    }
    $time=[DateTime]::MinValue
    Require-MachineAuth ([DateTime]::TryParseExact([string]$Before.createdUtc,'o',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind,[ref]$time) -and $time.Kind -eq [DateTimeKind]::Utc -and $time -le [DateTime]::UtcNow) 'RecoveryJournalTime'
    Require-MachineAuth ($Current.disabled -is [bool] -and $Current.disabled) 'RecoveryNotDisabled'
    foreach($name in $keyNames){Require-MachineAuth ($Current.$name -is [string] -and -not [string]::IsNullOrWhiteSpace($Current.$name) -and $Current.$name -ceq $Imported.$name) 'RecoveryRecordedKeyMismatch'}
    Require-MachineAuth ($Current.provider -ceq $script:MachineAuthPins.provider) 'RecoveryProviderMismatch'
}
function Assert-MachineAuthNoSharedKey($Store,$Identity) {
    foreach($cert in $Store.Certificates){
        if($cert.Thumbprint -ceq $script:MachineAuthPins.thumb -or -not $cert.HasPrivateKey){continue}
        $other=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
        try{
            if($null -eq $other){continue}
            Require-MachineAuth ([Stage5MachineCertificate.PublicRsaIdentity]::SpkiSha256($other) -cne $Identity.spkiSha256) 'RecoverySharedPublicKey'
            if($other -is [Security.Cryptography.RSACng]){
                $key=$other.Key
                Require-MachineAuth (-not ($key.Provider.Provider -ceq $Identity.provider -and ($key.KeyName -ceq $Identity.keyName -or $key.UniqueName -ceq $Identity.uniqueName))) 'RecoverySharedKey'
            }
        }finally{if($null -ne $other){$other.Dispose()}}
    }
}
