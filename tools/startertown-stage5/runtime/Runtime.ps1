# Windows PowerShell 5.1. Dot-source only: importing this file performs no host operations.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Initialize-RuntimeTypes {
    if (-not ('Stage5Runtime.ProcessIO' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'ProcessIO.cs') }
}
function Write-RuntimeJson($Path, $Value) {
    $temporary = $Path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($temporary, ($Value | ConvertTo-Json -Depth 30), (New-Object Text.UTF8Encoding($false)))
    # File.Replace can retain the replacement file's owner. Protect before publication,
    # then verify the final object before discarding the recoverable old bytes.
    Protect-RuntimePath $temporary
    Assert-RuntimePrivateAcl $temporary
    if (Test-Path -LiteralPath $Path) {
        $backup=$temporary+'.backup'
        [IO.File]::Replace($temporary, $Path, $backup)
        Assert-RuntimePrivateAcl $Path
        [IO.File]::Delete($backup)
    }
    else { [IO.File]::Move($temporary, $Path); Assert-RuntimePrivateAcl $Path }
}
function Read-RuntimeJson($Path) {
    # Windows PowerShell 5.1 emits a parsed JSON array as one pipeline object.
    # Output the assigned value to enumerate file inventories while retaining objects.
    $parsed = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
    $parsed
}
function Get-RuntimeSid { [Security.Principal.WindowsIdentity]::GetCurrent().User.Value }
function Protect-RuntimePath($Path) {
    $sid = New-Object Security.Principal.SecurityIdentifier((Get-RuntimeSid))
    if ((Get-Item -LiteralPath $Path).PSIsContainer) {
        $acl = New-Object Security.AccessControl.DirectorySecurity
        $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
    } else { $acl = New-Object Security.AccessControl.FileSecurity; $inherit = [Security.AccessControl.InheritanceFlags]::None }
    $acl.SetOwner($sid); $acl.SetAccessRuleProtection($true, $false)
    foreach ($identity in @($sid, (New-Object Security.Principal.SecurityIdentifier('S-1-5-18')))) {
        $rule = New-Object Security.AccessControl.FileSystemAccessRule($identity, 'FullControl', $inherit, 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function Assert-RuntimeAcl($Path) {
    $acl = Get-Acl -LiteralPath $Path
    foreach ($rule in $acl.Access) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -notin @((Get-RuntimeSid), 'S-1-5-18')) {
            throw 'Private runtime path grants access to another identity.'
        }
    }
}
function Enter-RuntimeLock($Path) {
    try { [IO.File]::Open($Path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
    catch { throw 'Another owned launcher operation or component host is active.' }
}
function Get-RuntimeSecret($Config) {
    Add-Type -AssemblyName System.Security
    Assert-RuntimeAcl $Config.stateRoot
    $policy=Get-RuntimeLaunchPolicy $Config
    $path = Join-Path $Config.stateRoot $policy.secretFile
    Assert-RuntimeAcl $path
    if($policy.secretScope -eq 'LocalMachine'){Assert-RuntimePrivateAcl $path}
    $scope=[Enum]::Parse([Security.Cryptography.DataProtectionScope],$policy.secretScope)
    $plain = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($path), [Text.Encoding]::UTF8.GetBytes($Config.deploymentId), $scope)
    try { [Text.Encoding]::UTF8.GetString($plain) | ConvertFrom-Json } finally { [Array]::Clear($plain, 0, $plain.Length) }
}
function New-RuntimeRandom {
    $bytes = New-Object byte[] 32; $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes); [Convert]::ToBase64String($bytes) } finally { $rng.Dispose(); [Array]::Clear($bytes, 0, $bytes.Length) }
}
function Get-RuntimeConnection($Config, $Secrets) {
    # Random values are Base64, and therefore contain no connection-string delimiters.
    'Host=127.0.0.1;Port=15432;Database=startertown_stage5;Username=stage5;Password=' + $Secrets.Postgres
}
function Read-RuntimeConfig($Path) {
    $config = Read-RuntimeJson $Path
    if ($config.schemaVersion -ne 1 -or $config.ownerSid -ne (Get-RuntimeSid) -or $config.deploymentId -ne 'startertown-note-stage5') { throw 'Runtime config identity mismatch.' }
    if ([IO.Path]::GetFullPath($Path) -ne (Join-Path $config.stateRoot 'runtime.json')) { throw 'Config must reside in its protected state root.' }
    Assert-RuntimeAcl $config.stateRoot
    Assert-RuntimeAcl $Path
    [void](Get-RuntimeLaunchPolicy $config)
    [void](Get-RuntimeCertificateMode $config)
    foreach ($entry in $config.runtimeFiles) {
        if ((Get-FileHash -LiteralPath $entry.path).Hash -ne $entry.sha256) { throw 'Reviewed launcher source changed after setup.' }
    }
    $config
}
function Assert-RuntimeBundle($Config) {
    foreach ($group in @(@{ root=$Config.serverRoot; files=$Config.serverFiles }, @{ root=$Config.backendRoot; files=$Config.backendFiles })) {
        $root = [IO.Path]::GetFullPath($group.root).TrimEnd('\') + '\'
        $actual = @(Get-ChildItem -LiteralPath $group.root -File -Recurse | ForEach-Object { $_.FullName.Substring($root.Length).Replace('\','/') } | Sort-Object)
        $expected = @($group.files.path | Sort-Object)
        if (($actual -join '|') -ne ($expected -join '|')) { throw 'Release file inventory differs from pinned manifest.' }
        foreach ($entry in $group.files) {
            $path = [IO.Path]::GetFullPath((Join-Path $root $entry.path))
            if (-not $path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw 'Manifest path escapes release root.' }
            if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.sha256) { throw 'Pinned release hash mismatch.' }
        }
    }
}
function Invoke-RuntimeCommand($File, [string[]]$Arguments, [hashtable]$Environment=@{}, [int]$TimeoutSeconds=40) {
    Initialize-RuntimeTypes
    $process = [Stage5Runtime.ProcessIO]::Start($File, $Arguments, $Environment, [IO.Path]::GetDirectoryName($File))
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync(); $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) { $process.Kill(); throw 'Owned utility deadline exceeded.' }
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw ('Owned utility failed with exit code ' + $process.ExitCode + '; output withheld.') }
        $stdout.Result
    } finally { $process.Dispose() }
}
function Assert-RuntimeSchema($Config, $Secrets) {
    $result = Invoke-RuntimeCommand $Config.dotnet @('exec', (Join-Path $Config.backendRoot 'Migration/ProgressSchemaMigration.dll'), 'status', '--expect-version', '6') @{ PROGRESS_POSTGRES_CONNECTION_STRING=(Get-RuntimeConnection $Config $Secrets) }
    if ($result.Trim() -ne 'SchemaReady') { throw 'Formal schema V6 status did not report SchemaReady.' }
}
function Assert-RuntimeTls($Config, $Secrets) {
    Initialize-RuntimeTypes
    $pfx = Join-Path $Config.stateRoot 'private/auth.pfx'; $cer = Join-Path $Config.stateRoot 'public/auth.cer'
    Assert-RuntimeAcl $pfx
    Assert-RuntimeAcl $Config.tls.certificateKeyPath
    if ((Get-FileHash -LiteralPath $pfx).Hash -ne $Config.tls.pfxSha256 -or (Get-FileHash -LiteralPath $cer).Hash -ne $Config.tls.cerSha256) { throw 'Pinned TLS material differs.' }
    $certificate = New-Object Security.Cryptography.X509Certificates.X509Certificate2($pfx, $Secrets.Certificate, [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    try {
        if (-not $certificate.HasPrivateKey -or $certificate.Thumbprint -ne $Config.tls.thumbprint -or $certificate.NotAfter.ToUniversalTime() -lt [DateTime]::UtcNow.AddDays(7) -or $certificate.NotBefore.ToUniversalTime() -gt [DateTime]::UtcNow) { throw 'Auth certificate is unusable or near expiry.' }
        if (-not [Stage5Runtime.ProcessIO]::HasSan($certificate, 'Note-server', ([Net.IPAddress]::Parse('192.168.0.12')).GetAddressBytes())) { throw 'Auth DNS/IP SAN mismatch.' }
        if ((Get-RuntimeCertificateMode $Config) -eq 'MachineStore') { Assert-RuntimeMachineCertificate $Config $certificate }
    } finally { $certificate.Dispose() }
}
function Get-RuntimeCertificateMode($Config) {
    if ($null -eq $Config.PSObject.Properties['tls']) { return 'File' }
    if ($null -eq $Config.tls.PSObject.Properties['certificateMode']) {
        foreach($field in @('storeManifestPath','storeManifestSha256')) {
            if ($null -ne $Config.tls.PSObject.Properties[$field] -and -not [string]::IsNullOrEmpty($Config.tls.$field)) { throw 'Machine certificate mode is incomplete.' }
        }
        return 'File'
    }
    $mode=$Config.tls.certificateMode
    if ($mode -cnotin @('File','MachineStore')) { throw 'Unknown TLS certificate mode.' }
    if ($mode -ceq 'MachineStore') {
        foreach($field in @('storeManifestPath','storeManifestSha256','thumbprint')) {
            if ($null -eq $Config.tls.PSObject.Properties[$field] -or $Config.tls.$field -isnot [string]) { throw 'Machine certificate mode is incomplete.' }
        }
        if ($Config.tls.thumbprint -cnotmatch '^[A-F0-9]{40}$' -or $Config.tls.storeManifestSha256 -cnotmatch '^[A-F0-9]{64}$' -or
            $Config.tls.storeManifestPath -ine (Join-Path $Config.stateRoot 'private/auth-machine-certificate.json')) { throw 'Machine certificate manifest pin/path mismatch.' }
    } elseif (($null -ne $Config.tls.PSObject.Properties['storeManifestPath'] -and -not [string]::IsNullOrEmpty($Config.tls.storeManifestPath)) -or
        ($null -ne $Config.tls.PSObject.Properties['storeManifestSha256'] -and -not [string]::IsNullOrEmpty($Config.tls.storeManifestSha256))) { throw 'File certificate mode contains machine manifest fields.' }
    $mode
}
function Assert-RuntimeNoReparse([string]$Path,[string]$Root) {
    $full=[IO.Path]::GetFullPath($Path);$prefix=[IO.Path]::GetFullPath($Root).TrimEnd('\')+'\'
    if (-not $full.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) { throw 'Certificate path escapes its owned root.' }
    $item=Get-Item -LiteralPath $full
    while($null -ne $item) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Certificate path contains a reparse point.' }
        if ($item -is [IO.FileInfo]) { $item=$item.Directory } else { $item=$item.Parent }
    }
    $full
}
function Assert-RuntimeCertificateDescriptor($Descriptor,[string]$Sid,[string]$Provider='', [switch]$MachineKeyFileVerified) {
    if ($Descriptor.Owner.Value -ne $Sid -or ($Descriptor.ControlFlags -band [Security.AccessControl.ControlFlags]::DiscretionaryAclProtected) -eq 0 -or
        $null -eq $Descriptor.DiscretionaryAcl -or $Descriptor.DiscretionaryAcl.Count -ne 2) { throw 'Machine certificate key descriptor differs.' }
    $seen=@{}
    foreach($ace in $Descriptor.DiscretionaryAcl) {
        if ($ace -isnot [Security.AccessControl.CommonAce] -or $ace.IsCallback -or $ace.AceQualifier -ne [Security.AccessControl.AceQualifier]::AccessAllowed -or
            $ace.AceFlags -ne [Security.AccessControl.AceFlags]::None) { throw 'Machine certificate key ACE differs.' }
        $sidValue=$ace.SecurityIdentifier.Value
        # Exact software KSP alias, only after machine/persisted/nonexportable policy
        # and the key file's strict owner/SYSTEM FullControl ACL were verified.
        $knownKspAlias=$MachineKeyFileVerified -and $Provider -ceq 'Microsoft Software Key Storage Provider' -and $ace.AccessMask -eq -803274241
        if ($sidValue -notin @($Sid,'S-1-5-18') -or $seen.ContainsKey($sidValue) -or ($ace.AccessMask -notin @(2032127,268435456) -and -not $knownKspAlias)) { throw 'Machine certificate key identity/rights differ.' }
        $seen[$sidValue]=$true
    }
}
function Assert-RuntimeCertificateManifest($Manifest,$Config,$Identity) {
    $names=@('schemaVersion','deploymentId','ownerSid','stateRoot','provisionId','createdUtc','storeLocation','storeName','thumbprint','certificateSha256','spkiSha256','provider','keyName','uniqueName','keyFile','keyFileSha256','keyFileSddl','providerSddl','fromBundleId')|Sort-Object
    if ((@($Manifest.PSObject.Properties.Name|Sort-Object)-join '|') -cne ($names-join '|')) { throw 'Machine certificate manifest fields differ.' }
    if (($Manifest.schemaVersion -isnot [int] -and $Manifest.schemaVersion -isnot [long]) -or $Manifest.schemaVersion -ne 1 -or
        $Manifest.deploymentId -cne $Config.deploymentId -or $Manifest.ownerSid -cne $Config.ownerSid -or $Manifest.stateRoot -ine $Config.stateRoot -or
        $Manifest.storeLocation -cne 'LocalMachine' -or $Manifest.storeName -cne 'My') { throw 'Machine certificate manifest identity differs.' }
    foreach($name in @('fromBundleId','certificateSha256','spkiSha256','keyFileSha256')) {
        if ($Manifest.$name -isnot [string] -or $Manifest.$name -cnotmatch '^[A-F0-9]{64}$') { throw 'Machine certificate manifest hash shape differs.' }
    }
    if ($Manifest.thumbprint -cne $Config.tls.thumbprint -or $Manifest.thumbprint -cnotmatch '^[A-F0-9]{40}$') { throw 'Machine certificate manifest thumbprint differs.' }
    $guid=[Guid]::Empty;$time=[DateTime]::MinValue
    if (-not [Guid]::TryParseExact([string]$Manifest.provisionId,'D',[ref]$guid) -or $guid -eq [Guid]::Empty -or $guid.ToString('D') -cne $Manifest.provisionId -or
        -not [DateTime]::TryParseExact([string]$Manifest.createdUtc,'o',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind,[ref]$time) -or
        $time.Kind -ne [DateTimeKind]::Utc -or $time -gt [DateTime]::UtcNow) { throw 'Machine certificate manifest generation differs.' }
    foreach($name in $Identity.Keys) { if ($Manifest.$name -cne $Identity[$name]) { throw 'Machine certificate manifest key differs.' } }
}
function Assert-RuntimeMachineCertificate($Config,$PublicCertificate) {
    if (-not ('Stage5Runtime.MachineCertificateIdentity' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'MachineCertificateIdentity.cs') }
    $path=Assert-RuntimeNoReparse $Config.tls.storeManifestPath $Config.stateRoot
    Assert-RuntimePrivateAcl $path
    if ((Get-FileHash -LiteralPath $path).Hash -cne $Config.tls.storeManifestSha256) { throw 'Machine certificate manifest hash differs.' }
    $manifest=Read-RuntimeJson $path
    $store=New-Object Security.Cryptography.X509Certificates.X509Store('My','LocalMachine')
    $certificates=@();$rsa=$null;$public=$null
    try {
        $store.Open([Security.Cryptography.X509Certificates.OpenFlags]'ReadOnly,OpenExistingOnly')
        $certificates=@($store.Certificates)
        $matches=@($certificates|Where-Object {$_.Thumbprint -ceq $Config.tls.thumbprint})
        if ($matches.Count -ne 1) { throw 'Machine certificate store must contain exactly one pinned identity.' }
        $certificate=$matches[0]
        if (-not $certificate.HasPrivateKey -or $certificate.NotBefore.ToUniversalTime() -gt [DateTime]::UtcNow -or $certificate.NotAfter.ToUniversalTime() -le [DateTime]::UtcNow.AddDays(7)) { throw 'Machine certificate is unusable or near expiry.' }
        $rsa=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate)
        $public=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($PublicCertificate)
        if ($rsa -isnot [Security.Cryptography.RSACng]) { throw 'Machine certificate requires RSA CNG.' }
        $key=$rsa.Key
        if ($key.Provider.Provider -cne 'Microsoft Software Key Storage Provider' -or -not $key.IsMachineKey -or $key.IsEphemeral -or $key.ExportPolicy -ne [Security.Cryptography.CngExportPolicies]::None -or $rsa.KeySize -ne 3072 -or $public.KeySize -ne 3072) { throw 'Machine certificate key policy differs.' }
        $spki=[Stage5Runtime.MachineCertificateIdentity]::SpkiSha256($rsa)
        if ($spki -cne [Stage5Runtime.MachineCertificateIdentity]::SpkiSha256($public) -or [Stage5Runtime.MachineCertificateIdentity]::Sha256($certificate.RawData) -cne $Config.tls.cerSha256 -or
            [Stage5Runtime.MachineCertificateIdentity]::Sha256($certificate.RawData) -cne [Stage5Runtime.MachineCertificateIdentity]::Sha256($PublicCertificate.RawData)) { throw 'Machine certificate public identity differs from retained PFX/CER.' }
        $eku=@($certificate.Extensions|Where-Object {$_.Oid.Value -eq '2.5.29.37'})
        if ($eku.Count -ne 1 -or '1.3.6.1.5.5.7.3.1' -notin @($eku[0].EnhancedKeyUsages|ForEach-Object Value)) { throw 'Machine certificate server EKU differs.' }
        if ([string]::IsNullOrWhiteSpace($key.KeyName) -or [string]::IsNullOrWhiteSpace($key.UniqueName) -or [IO.Path]::GetFileName($key.UniqueName) -cne $key.UniqueName) { throw 'Machine certificate key name differs.' }
        $keyRoot=Join-Path $env:ProgramData 'Microsoft/Crypto/Keys';$keyFile=Assert-RuntimeNoReparse (Join-Path $keyRoot $key.UniqueName) $keyRoot
        if ((Get-Item -LiteralPath $keyFile).PSIsContainer) { throw 'Machine certificate key file is invalid.' }
        Assert-RuntimePrivateAcl $keyFile
        $sd=New-Object Security.AccessControl.RawSecurityDescriptor($key.GetProperty('Security Descr',[Security.Cryptography.CngPropertyOptions]5).GetValue(),0)
        Assert-RuntimeCertificateDescriptor $sd $Config.ownerSid $key.Provider.Provider -MachineKeyFileVerified
        $challenge=New-Object byte[] 32;$rng=[Security.Cryptography.RandomNumberGenerator]::Create()
        try {$rng.GetBytes($challenge)} finally {$rng.Dispose()}
        $signature=$rsa.SignData($challenge,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
        if (-not $public.VerifyData($challenge,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)) { throw 'Machine certificate private-key signature differs.' }
        $identity=@{thumbprint=$certificate.Thumbprint;certificateSha256=[Stage5Runtime.MachineCertificateIdentity]::Sha256($certificate.RawData);spkiSha256=$spki;provider=$key.Provider.Provider;keyName=$key.KeyName;uniqueName=$key.UniqueName;keyFile=$keyFile;keyFileSha256=(Get-FileHash -LiteralPath $keyFile).Hash;keyFileSddl=(Get-Acl -LiteralPath $keyFile).GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]'Owner,Access');providerSddl=$sd.GetSddlForm([Security.AccessControl.AccessControlSections]'Owner,Access')}
        Assert-RuntimeCertificateManifest $manifest $Config $identity
    } finally { if($null -ne $rsa){$rsa.Dispose()};if($null -ne $public){$public.Dispose()};foreach($certificate in $certificates){$certificate.Dispose()};$store.Dispose() }
}
function Assert-RuntimePortFree([int]$Port, [string]$Protocol) {
    $properties=[Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties()
    if ($Protocol -eq 'TCP') { $occupied = @($properties.GetActiveTcpListeners() | Where-Object Port -eq $Port) }
    else { $occupied = @($properties.GetActiveUdpListeners() | Where-Object Port -eq $Port) }
    if ($occupied.Count -gt 0) { throw ('Proposed ' + $Protocol + ' port is occupied: ' + $Port) }
}
function Get-RuntimeContainer($Config, $Name) {
    $names = @(Invoke-RuntimeCommand $Config.docker @('container','ls','-a','--format','{{.Names}}') | ForEach-Object { $_ -split '\r?\n' })
    if ($Name -notin $names) { return $null }
    @(Invoke-RuntimeCommand $Config.docker @('inspect',$Name) | ConvertFrom-Json)[0]
}
function Assert-RuntimeContainer($Config, $Container, $Store, $Secrets=$null) {
    if ($Container.Config.Labels.'seamless.deployment' -ne $Config.deploymentId -or $Container.Config.Image -ne $Store.image -or $Container.HostConfig.RestartPolicy.Name -ne 'unless-stopped') { throw 'Existing container ownership/image/restart mismatch.' }
    if($null -ne $Container.HostConfig.PSObject.Properties['AutoRemove'] -and $Container.HostConfig.AutoRemove){throw 'Disposable existing container cannot own durable runtime state.'}
    $mounts = @($Container.Mounts)
    if ($mounts.Count -ne 1 -or $mounts[0].Type -ne 'volume' -or $mounts[0].Name -ne $Store.volume -or $mounts[0].Destination -ne $Store.mount -or -not $mounts[0].RW) { throw 'Existing container durable mount mismatch.' }
    $bindings = @($Container.HostConfig.PortBindings.PSObject.Properties)
    if ($bindings.Count -ne 1 -or $bindings[0].Name -ne $Store.containerPort -or @($bindings[0].Value).Count -ne 1 -or $bindings[0].Value[0].HostIp -ne '127.0.0.1' -or $bindings[0].Value[0].HostPort -ne [string]$Store.hostPort) { throw 'Existing container port boundary mismatch.' }
    if ($Store.name -eq 'startertown-stage5-redis') {
        if (($Container.Config.Cmd -join '|') -ne 'redis-server|--appendonly|yes|--save||--maxmemory|256mb|--maxmemory-policy|noeviction') { throw 'Existing Redis persistence/eviction mismatch.' }
    } else {
        if ('POSTGRES_USER=stage5' -notin $Container.Config.Env -or 'POSTGRES_DB=startertown_stage5' -notin $Container.Config.Env) { throw 'Existing PostgreSQL identity mismatch.' }
        if ($null -ne $Secrets -and ('POSTGRES_PASSWORD='+$Secrets.Postgres) -notin $Container.Config.Env) { throw 'Existing PostgreSQL password differs from protected credential; do not recreate.' }
    }
    $volume = @(Invoke-RuntimeCommand $Config.docker @('volume','inspect',$Store.volume) | ConvertFrom-Json)[0]
    if ($volume.Labels.'seamless.deployment' -ne $Config.deploymentId) { throw 'Existing volume owner mismatch.' }
}
function Start-RuntimeStores($Config, $Secrets) {
    foreach ($store in $Config.stores) {
        $container = Get-RuntimeContainer $Config $store.name
        if ($null -eq $container) {
            Assert-RuntimePortFree $store.hostPort 'TCP'
            $volumes = (Invoke-RuntimeCommand $Config.docker @('volume','ls','--format','{{.Name}}')) -split '\r?\n'
            # Orphaned volume cannot be safely paired with a newly generated database password.
            if ($store.volume -in $volumes) { throw 'Existing volume has no matching owned container; manual recovery required.' }
            [void](Invoke-RuntimeCommand $Config.docker @('volume','create','--label',('seamless.deployment='+$Config.deploymentId),$store.volume))
            $args = @('run','-d','--name',$store.name,'--label',('seamless.deployment='+$Config.deploymentId),'--restart','unless-stopped','-p',('127.0.0.1:'+ $store.hostPort + ':' + $store.containerPort.Split('/')[0]),'-v',($store.volume+':'+$store.mount))
            $envForStore = @{}
            if ($store.name -eq 'startertown-stage5-postgres') {
                $args += @('-e','POSTGRES_USER','-e','POSTGRES_DB','-e','POSTGRES_PASSWORD')
                $envForStore = @{ POSTGRES_USER='stage5';POSTGRES_DB='startertown_stage5';POSTGRES_PASSWORD=$Secrets.Postgres }
            }
            $args += $store.image
            if ($store.name -eq 'startertown-stage5-redis') { $args += @('redis-server','--appendonly','yes','--save','','--maxmemory','256mb','--maxmemory-policy','noeviction') }
            [void](Invoke-RuntimeCommand $Config.docker $args $envForStore)
            $container = Get-RuntimeContainer $Config $store.name
        }
        Assert-RuntimeContainer $Config $container $store $Secrets
        if (-not $container.State.Running) { Assert-RuntimePortFree $store.hostPort 'TCP'; [void](Invoke-RuntimeCommand $Config.docker @('start',$store.name)) }
    }
    $ready = $false
    for ($attempt=0; $attempt -lt 20; $attempt++) {
        try {
            [void](Invoke-RuntimeCommand $Config.docker @('exec','startertown-stage5-postgres','pg_isready','-U','stage5','-d','startertown_stage5') @{} 5)
            if ((Invoke-RuntimeCommand $Config.docker @('exec','startertown-stage5-redis','redis-cli','PING') @{} 5).Trim() -ne 'PONG') { throw 'Redis not ready.' }
            $ready=$true; break
        } catch { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'Owned stores did not become ready before the deadline.' }
}
function Get-RuntimeSpec($Config, $Secrets, [string]$Component) {
    $backend=$Config.backendRoot; $zm='http://127.0.0.1:7060'; $progress='http://127.0.0.1:7080/'
    $gatewayCatalog=@{ITEM_CATALOG_PATH=(Join-Path $backend 'Gateway/items.json');QUEST_CATALOG_PATH=(Join-Path $backend 'Gateway/quests.json');SKILL_CATALOG_PATH=(Join-Path $backend 'Gateway/skills.json')}
    $file=$Config.dotnet; $port=0; $protocol='TCP';$extraPorts=@()
    switch ($Component) {
        'Auth' { $args=@('exec',(Join-Path $backend 'Auth/AuthServer.dll'));$port=7070
            $environment=@{AUTH_ENVIRONMENT='Production';AUTH_REQUIRE_HTTPS='true';AUTH_TOKEN_SECRET=$Secrets.AuthToken;AUTH_DB_PATH=(Join-Path $Config.stateRoot 'auth/auth.db');AUTH_PORT='7070'}
            if ((Get-RuntimeCertificateMode $Config) -eq 'MachineStore') { $environment.AUTH_TLS_CERT_STORE_THUMBPRINT=$Config.tls.thumbprint }
            else { $environment.AUTH_TLS_CERT_PATH=(Join-Path $Config.stateRoot 'private/auth.pfx');$environment.AUTH_TLS_CERT_PASSWORD=$Secrets.Certificate } }
        'ZoneManager' { $args=@('exec',(Join-Path $backend 'ZM/ZoneManagerServer.dll'));$port=7060
            $environment=@{ZONEMANAGER_GRPC_PORT='7060';ZONE_REGISTRY_STORE='redis';ZONE_REGISTRY_REDIS_CONNECTION='127.0.0.1:16379';ZONE_REGISTRY_PREFIX=$Config.registryPrefix;ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID='true';ZONE_OUTBOX_LEASE_ACTIVE_SECRET=$Secrets.LeaseActive;ZONE_OUTBOX_LEASE_RECOVERY_SECRET=$Secrets.LeaseRecovery;ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$Secrets.LeaseValidator} }
        'Progress' { $args=@('exec',(Join-Path $backend 'Progress/ProgressServer.dll'));$port=7080
            $extraPorts=@(@{port=9185;protocol='TCP'})
            $environment=@{ASPNETCORE_URLS=$progress;PROGRESS_RUNTIME_MODE='Canonical';PROGRESS_METRICS_HOST='127.0.0.1';PROGRESS_METRICS_PORT='9185';PROGRESS_POSTGRES_CONNECTION_STRING=(Get-RuntimeConnection $Config $Secrets);PROGRESS_SERVICE_SECRET=$Secrets.Progress;PROGRESS_ITEM_CATALOG_PATH=$gatewayCatalog.ITEM_CATALOG_PATH;PROGRESS_QUEST_CATALOG_PATH=$gatewayCatalog.QUEST_CATALOG_PATH;PROGRESS_SKILL_CATALOG_PATH=$gatewayCatalog.SKILL_CATALOG_PATH;PROGRESS_REWARD_CATALOG_PATH=(Join-Path $backend 'Progress/reward-catalog.json')} }
        'Gateway' { $args=@('exec',(Join-Path $backend 'Gateway/GatewayServer.dll'));$port=9050;$protocol='UDP'
            $extraPorts=@(@{port=9051;protocol='UDP'},@{port=9184;protocol='TCP'})
            $environment=@{GATEWAY_ENVIRONMENT='Production';GATEWAY_PROGRESS_MODE='remote';GATEWAY_ID=$Config.gatewayId;AUTH_TOKEN_SECRET=$Secrets.AuthToken;GATEWAY_SERVER_SECRET=$Secrets.Server;GATEWAY_CONNECTION_KEY=$Secrets.Connection;GATEWAY_UDP_PORT='9050';GATEWAY_ZONE_UDP_PORT='9051';GATEWAY_METRICS_PORT='9184';ZONEMANAGER_ADDRESS=$zm;GATEWAY_REALTIME_STORE='redis';GATEWAY_REDIS_CONNECTION_STRING='127.0.0.1:16379';GATEWAY_REDIS_PREFIX=$Config.registryPrefix;PROGRESS_SERVICE_ADDRESS=$progress;PROGRESS_SERVICE_SECRET=$Secrets.Progress;ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$Secrets.LeaseValidator;ZONE_TRANSFER_HANDOFF_SECRET=$Secrets.Handoff;ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS='16';GATEWAY_MAX_REGISTERED_ZONES='4'} + $gatewayCatalog }
        default {
            $zone=@($Config.zones|Where-Object name -eq $Component)
            if ($zone.Count -ne 1) { throw 'Unknown component.' };$zone=$zone[0]
            $file=Join-Path $Config.serverRoot ($zone.folder+'/ZoneServer.exe');$port=$zone.port;$protocol='UDP'
            $extraPorts=@(@{port=$zone.metrics;protocol='TCP'})
            $args=@('-batchmode','-nographics','-zoneName',$zone.name,'-zoneIntId',[string]$zone.id,'-zonePort',[string]$zone.port,'-metricsPort',[string]$zone.metrics,'-logFile','-')
            $environment=@{GATEWAY_SERVER_SECRET=$Secrets.Server;GATEWAY_CONNECTION_KEY=$Secrets.Connection;ZONEMANAGER_ADDRESS=$zm;ZONE_ADVERTISE_HOST='127.0.0.1';ZONE_OUTBOX_LEASE_ADDRESS=$zm;ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL=$Secrets.LeaseActive;ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL=$Secrets.LeaseRecovery;ZONE_TRANSFER_HANDOFF_SECRET=$Secrets.Handoff;SKILL_CATALOG_PATH=$gatewayCatalog.SKILL_CATALOG_PATH;ZONE_OUTBOX_STORAGE_ROOT=(Join-Path $Config.stateRoot ('outbox/'+$zone.id));ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS='16';ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS='4';ZONE_OUTBOX_MAX_PENDING_EVENTS='256';ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES='262144';ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS='300';ZONE_OUTBOX_MAX_JOURNAL_BYTES='1048576'}
        }
    }
    @{file=$file;args=$args;environment=$environment;port=$port;protocol=$protocol;extraPorts=$extraPorts}
}
function Get-RuntimeRecordPath($Config, $Component) { Join-Path $Config.stateRoot ('processes/'+$Component+'.json') }
function Test-RuntimeOwnedProcess($Record, $Config, [switch]$HostProcess) {
    if ($Record.ownerSid -ne $Config.ownerSid -or $Record.bundleId -ne $Config.bundleId -or $Record.deploymentId -ne $Config.deploymentId) { return $false }
    $number=$Record.pid; $start=$Record.startUtc; $exe=$Record.exe
    if ($HostProcess) { $number=$Record.hostPid;$start=$Record.hostStartUtc;$exe=$Record.hostExe }
    try {
        $process=Get-Process -Id $number -ErrorAction Stop
        if ($process.StartTime.ToUniversalTime().ToString('o') -ne $start -or $process.Path -ne $exe) { return $false }
        $cim=Get-CimInstance Win32_Process -Filter ('ProcessId='+$number)
        $owner=Invoke-CimMethod -InputObject $cim -MethodName GetOwnerSid
        if ($owner.ReturnValue -ne 0 -or $owner.Sid -ne $Config.ownerSid -or $cim.CommandLine -ne $(if($HostProcess){$Record.hostCommandLine}else{$Record.commandLine})) { return $false }
        return $true
    } catch { return $false }
}
function Get-RuntimeProgressHealth($Secrets) {
    Invoke-RestMethod -Uri 'http://127.0.0.1:7080/health' -Headers @{'X-Progress-Secret'=$Secrets.Progress} -TimeoutSec 3
}
function Get-RuntimeRegistry { Invoke-RestMethod -Uri 'http://127.0.0.1:7060/api/zones' -TimeoutSec 3 }
function Get-RuntimeGenerations($Config) {
    $store=@($Config.stores|Where-Object name -eq 'startertown-stage5-redis')[0]
    Assert-RuntimeContainer $Config (Get-RuntimeContainer $Config $store.name) $store
    # Only the confirmed registry hash is read. Never enumerate keys or read lease credentials.
    $text=Invoke-RuntimeCommand $Config.docker @('exec',$store.name,'redis-cli','--raw','HVALS',($Config.registryPrefix+':{zone-registry}:zones')) @{} 5
    @($text -split '\r?\n' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_ | ConvertFrom-Json })
}
function Test-RuntimeGenerations($Config, $Snapshot, $Entries) {
    if(-not(Test-RuntimeRegistrations $Config $Snapshot)){return $false}
    if(@($Entries).Count -ne 4){return $false}
    foreach($zone in $Config.zones){
        $entry=@($Entries|Where-Object{$_.z -eq $zone.id -and $_.n -eq $zone.name -and $_.p -eq $zone.port})
        $server=@($Snapshot.zones|ForEach-Object{$_.servers}|Where-Object runtimeZoneId -eq $zone.id)
        if($entry.Count -ne 1 -or $entry[0].id -ne $server[0].zoneId -or $entry[0].g -le 0 -or $entry[0].r -le 1 -or $null -eq $entry[0].PSObject.Properties['hs'] -or $entry[0].hs -le 0 -or $entry[0].d){return $false}
    };return $true
}
function Assert-RuntimeAuthTls($Config) {
    $tcp=New-Object Net.Sockets.TcpClient
    try {
        $task=$tcp.ConnectAsync('127.0.0.1',7070)
        if (-not $task.Wait(3000)) { throw 'Auth TCP deadline exceeded.' }
        $ssl=New-Object Net.Security.SslStream($tcp.GetStream(),$false)
        try {
            # Default Windows chain + hostname validation. No callback and no validation override.
            $auth=$ssl.AuthenticateAsClientAsync('Note-server')
            if (-not $auth.Wait(3000)) { throw 'Auth TLS deadline exceeded.' }
            if ($ssl.RemoteCertificate.GetCertHashString() -ne $Config.tls.thumbprint) { throw 'Auth presented another certificate.' }
        } finally { $ssl.Dispose() }
    } finally { $tcp.Dispose() }
}
function Test-RuntimeManagerId([string]$Value) {
    $identity=[Guid]::Empty
    if (-not [Guid]::TryParseExact($Value,'N',[ref]$identity) -and -not [Guid]::TryParseExact($Value,'D',[ref]$identity)) { return $false }
    $identity -ne [Guid]::Empty
}
function Test-RuntimeRegistrations($Config, $Snapshot) {
    $servers=@($Snapshot.zones | ForEach-Object { $_.servers } | Where-Object expiresInSec -gt 0)
    if ($servers.Count -ne 4) { return $false }
    foreach ($zone in $Config.zones) {
        $matches=@($servers | Where-Object { $_.runtimeZoneId -eq $zone.id -and $_.zoneName -eq $zone.name -and $_.port -eq $zone.port -and -not $_.draining -and $_.ip -in @('127.0.0.1','192.168.0.12') })
        if ($matches.Count -ne 1) { return $false }
        if (-not (Test-RuntimeManagerId ([string]$matches[0].zoneId))) { return $false }
    }; return $true
}
function Test-RuntimeDependencies($Config, $Secrets, $Component) {
    if ($Component -eq 'Auth') { Assert-RuntimeTls $Config $Secrets }
    Assert-RuntimeSchema $Config $Secrets
    if ((Invoke-RuntimeCommand $Config.docker @('exec','startertown-stage5-redis','redis-cli','PING') @{} 5).Trim() -ne 'PONG') { throw 'Redis dependency unavailable.' }
    if ($Component -in @('Auth','ZoneManager','Progress')) { return }
    if ((Get-RuntimeProgressHealth $Secrets).Status -ne 'ready') { throw 'Progress dependency unavailable.' }
    [void](Get-RuntimeRegistry)
    if ($Component -ne 'Gateway') {
        $record=Read-RuntimeJson (Get-RuntimeRecordPath $Config 'Gateway')
        if (-not (Test-RuntimeOwnedProcess $record $Config)) { throw 'Owned Gateway dependency is absent.' }
    }
}

function New-RuntimeTaskSpec($Config, [string]$ConfigPath, [string]$Component, [string]$BootId, [string]$RuntimeDirectory=$PSScriptRoot) {
    if($BootId -notmatch '^[a-f0-9]{32}$' -or $Config.bundleId -notmatch '^[A-Fa-f0-9]{64}$' -or $Component -notin @('Auth','ZoneManager','Progress','Gateway','StarterTown','StarterTownWest','StarterTownEast','StarterTownSouth')){throw 'Invalid owned task identity.'}
    if($Config.deploymentId -ne 'startertown-note-stage5' -or $Config.ownerSid -notmatch '^S-1-[0-9-]+$'){throw 'Invalid task owner/deployment.'}
    Initialize-RuntimeTypes
    $policy=Get-RuntimeLaunchPolicy $Config
    $prefix=$(if($policy.logonType -eq 'S4U'){'SeamlessMMO-stage5-s4u-'}else{'SeamlessMMO-stage5-'})
    $name=$prefix+$Config.bundleId.Substring(0,12).ToUpperInvariant()+'-'+$BootId+'-'+$Component
    $configFull=[IO.Path]::GetFullPath($ConfigPath)
    $runtimeFull=[IO.Path]::GetFullPath($RuntimeDirectory)
    $executable=Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/powershell.exe'
    $arguments=@('-NoProfile','-NonInteractive','-WindowStyle','Hidden','-File',(Join-Path $runtimeFull 'ComponentHost.ps1'),'-ConfigPath',$configFull,'-Component',$Component,'-BootId',$BootId,'-TaskName',$name)
    $description=([ordered]@{schemaVersion=1;deploymentId=$Config.deploymentId;bundleId=$Config.bundleId;ownerSid=$Config.ownerSid;configPath=$configFull;bootId=$BootId;component=$Component}|ConvertTo-Json -Compress)
    $spec=[pscustomobject]@{name=$name;taskPath='\';description=$description;executable=$executable;arguments=(@($arguments|ForEach-Object{[Stage5Runtime.ProcessIO]::Quote($_)}) -join ' ');workingDirectory=$runtimeFull;ownerSid=$Config.ownerSid;deploymentId=$Config.deploymentId;bundleId=$Config.bundleId;configPath=$configFull;bootId=$BootId;component=$Component}
    if($policy.logonType -eq 'S4U'){$spec|Add-Member logonType 'S4U';$spec.description=$description.Substring(0,$description.Length-1)+',"logonType":"S4U","secretScope":"LocalMachine"}'}
    $spec
}
function Assert-RuntimeTask($Task, $Spec, [switch]$AllowDisabled) {
    if($null -eq $Task -or $Task.TaskName -ne $Spec.name -or $Task.TaskPath -ne $Spec.taskPath -or $Task.Description -cne $Spec.description){throw 'Scheduled task ownership/boot/config metadata mismatch.'}
    if(@($Task.Actions).Count -ne 1 -or $Task.Actions[0].Execute -ne $Spec.executable -or $Task.Actions[0].Arguments -cne $Spec.arguments -or $Task.Actions[0].WorkingDirectory -ne $Spec.workingDirectory){throw 'Scheduled task action mismatch.'}
    $user=[string]$Task.Principal.UserId
    if($user -notmatch '^S-1-') {try{$user=(New-Object Security.Principal.NTAccount($user)).Translate([Security.Principal.SecurityIdentifier]).Value}catch{throw 'Task principal SID cannot be verified.'}}
    $expectedLogon=$(if($null -ne $Spec.PSObject.Properties['logonType'] -and $Spec.logonType -eq 'S4U'){@('S4U','2')}else{@('Interactive','3')})
    if($user -ne $Spec.ownerSid -or [string]$Task.Principal.LogonType -notin $expectedLogon -or [string]$Task.Principal.RunLevel -notin @('Limited','0')){throw 'Task principal differs from the exact limited owner policy.'}
    $settings=$Task.Settings
    $triggers=@($Task.Triggers|Where-Object{$null -ne $_})
    if($null -ne $Spec.PSObject.Properties['startupId']){
        if($triggers.Count -ne 1){throw 'Startup task requires one exact boot trigger.'}
        $trigger=$triggers[0]
        if($trigger.CimClass.CimClassName -ne 'MSFT_TaskBootTrigger' -or -not $trigger.Enabled -or $trigger.StartBoundary -or $trigger.EndBoundary -or $trigger.Delay -or $trigger.ExecutionTimeLimit){throw 'Startup trigger differs from boot-only contract.'}
        if($null -ne $trigger.Repetition -and ($trigger.Repetition.Interval -or $trigger.Repetition.Duration -or $trigger.Repetition.StopAtDurationEnd)){throw 'Startup trigger repetition is forbidden.'}
    }elseif($triggers.Count -ne 0){throw 'Component task cannot have triggers.'}
    if(((-not $settings.Enabled) -and (-not $AllowDisabled)) -or -not $settings.AllowDemandStart -or -not $settings.Hidden -or $settings.ExecutionTimeLimit -ne 'PT0S' -or [string]$settings.MultipleInstances -notin @('IgnoreNew','2') -or $settings.RestartCount -ne 0 -or $settings.DisallowStartIfOnBatteries -or $settings.StopIfGoingOnBatteries -or $settings.RunOnlyIfIdle -or $settings.RunOnlyIfNetworkAvailable){throw 'Task settings differ from reviewed persistent contract.'}
}
function Get-RuntimeTask($Spec) {
    # Enumerating only root metadata prevents absence from being confused with permission/provider failure.
    $matches=@(Get-ScheduledTask -TaskPath $Spec.taskPath -ErrorAction Stop | Where-Object TaskName -eq $Spec.name)
    if($matches.Count -gt 1){throw 'Duplicate scheduled task identity.'}
    if($matches.Count -eq 0){return $null};$matches[0]
}
function Test-RuntimeTaskActive($Task){[string]$Task.State -in @('Running','Queued','4','2')}
function Start-RuntimeTask($Config, $ConfigPath, $Component, $BootId) {
    $spec=New-RuntimeTaskSpec $Config $ConfigPath $Component $BootId
    $task=Get-RuntimeTask $spec
    if($null -eq $task){
        $action=New-ScheduledTaskAction -Execute $spec.executable -Argument $spec.arguments -WorkingDirectory $spec.workingDirectory
        $principal=New-ScheduledTaskPrincipal -UserId $spec.ownerSid -LogonType (Get-RuntimeLaunchPolicy $Config).logonType -RunLevel Limited
        $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Hidden
        $definition=New-ScheduledTask -Action $action -Principal $principal -Settings $settings -Description $spec.description
        # No Force, password, trigger or automatic OS startup. A collision is a refusal.
        [void](Register-ScheduledTask -TaskName $spec.name -TaskPath $spec.taskPath -InputObject $definition -ErrorAction Stop)
        $task=Get-RuntimeTask $spec
    }
    Assert-RuntimeTask $task $spec
    if(Test-RuntimeTaskActive $task){throw 'Owned scheduled task is already active.'}
    $directory=Join-Path $Config.stateRoot 'tasks';[void][IO.Directory]::CreateDirectory($directory)
    Write-RuntimeJson (Join-Path $directory ($spec.name+'.json')) $spec
    Assert-RuntimeTask (Get-RuntimeTask $spec) $spec
    Start-ScheduledTask -TaskName $spec.name -TaskPath $spec.taskPath -ErrorAction Stop
    $spec
}
function Test-RuntimeTaskRecord($Record, $Spec) {
    $property=$Record.PSObject.Properties['taskName']
    if($null -eq $property){return $false}
    if(-not($Record.taskName -eq $Spec.name -and $Record.taskPath -eq $Spec.taskPath -and $Record.bootId -eq $Spec.bootId -and $Record.component -eq $Spec.component -and $Record.ownerSid -eq $Spec.ownerSid -and $Record.bundleId -eq $Spec.bundleId -and $Record.deploymentId -eq $Spec.deploymentId)){return $false}
    if($Record.hostExe -ne $Spec.executable){return $false}
    $argv=[Stage5Runtime.ProcessIO]::SplitCommandLine($Record.hostCommandLine)
    if($argv.Count -lt 2 -or $argv[0] -ne $Spec.executable){return $false}
    (@($argv[1..($argv.Count-1)]|ForEach-Object{[Stage5Runtime.ProcessIO]::Quote($_)}) -join ' ') -ceq $Spec.arguments
}
function Stop-RuntimeTaskAfterChildren($Config, $Record) {
    if($null -eq $Record.PSObject.Properties['taskName']){return 'legacy-host-no-scheduler-task'}
    if($Record.taskName -notmatch '^SeamlessMMO-stage5-(s4u-)?[A-F0-9]{12}-[a-f0-9]{32}-(Auth|ZoneManager|Progress|Gateway|StarterTown|StarterTownWest|StarterTownEast|StarterTownSouth)$'){throw 'Invalid scheduler record name.'}
    $specPath=Join-Path $Config.stateRoot ('tasks/'+$Record.taskName+'.json')
    $spec=Read-RuntimeJson $specPath
    $expected=New-RuntimeTaskSpec $Config $spec.configPath $Record.component $Record.bootId $spec.workingDirectory
    if(-not(Test-RuntimeTaskRecord $Record $expected) -or ($spec|ConvertTo-Json -Compress) -cne ($expected|ConvertTo-Json -Compress)){throw 'Task sidecar no longer matches expected boot ownership.'}
    $task=Get-RuntimeTask $expected;Assert-RuntimeTask $task $expected
    # No scheduler stop while any recorded child is alive, even if its current PID identity is unknown.
    if(Get-Process -Id $Record.pid -ErrorAction SilentlyContinue){throw 'Scheduled task cannot stop before its child has exited.'}
    foreach($component in @('Auth','ZoneManager','Progress','Gateway')+@($Config.zones.name)){
        $path=Get-RuntimeRecordPath $Config $component
        if(Test-Path -LiteralPath $path){$childRecord=Read-RuntimeJson $path;if(Get-Process -Id $childRecord.pid -ErrorAction SilentlyContinue){throw 'Scheduled task stop requires all recorded runtime children to be absent.'}}
    }
    $stop=Read-RuntimeJson (Join-Path $Config.stateRoot ('processes/'+$Record.component+'.stop'))
    if($stop.bootId -ne $Record.bootId){throw 'Task stop marker belongs to another boot.'}
    if(Test-RuntimeTaskActive $task){
        if(-not(Test-RuntimeOwnedProcess $Record $Config -HostProcess)){throw 'Task host is not an exact owned process; refusing scheduler stop.'}
        Assert-RuntimeTask (Get-RuntimeTask $expected) $expected
        Stop-ScheduledTask -TaskName $expected.name -TaskPath $expected.taskPath -ErrorAction Stop
        return 'owned-host-task-stop-requested-after-child-exit'
    }
    if([string]$task.State -notin @('Ready','3')){throw 'Scheduled task state is uncertain; no stop attempted.'}
    'owned-task-already-idle'
}
function Get-RuntimeControlSpec($Config, [string]$Component, [string]$BootId) {
    if($Component -notin @('Gateway','ZoneManager','Progress','Auth') -or $BootId -notmatch '^[a-f0-9]{32}$' -or $Config.deploymentId -ne 'startertown-note-stage5'){throw 'Invalid private runtime control identity.'}
    [pscustomobject]@{pipeName=('seamless-stage5-'+$Component+'-'+$BootId);controlId=($Config.deploymentId+'.'+$Component+'.'+$BootId)}
}
function Invoke-RuntimeNormalStop($Config, $Secrets, $Record) {
    if(-not(Test-RuntimeOwnedProcess $Record $Config)){throw 'Backend process ownership not established for normal stop.'}
    $expected=Get-RuntimeControlSpec $Config $Record.component $Record.bootId
    if($null -eq $Record.PSObject.Properties['controlId'] -or $Record.controlId -ne $expected.controlId -or $Record.controlPipe -ne $expected.pipeName){throw 'Backend control pipe is absent or belongs to another boot.'}
    $request=[ordered]@{protocolVersion=1;command='Stop';controlId=$expected.controlId;processId=[int]$Record.pid;processStartUtc=$Record.startUtc;token=$Secrets.Server}
    $bytes=[Text.Encoding]::UTF8.GetBytes(($request|ConvertTo-Json -Compress)+"`n")
    try{$reply=[Stage5Runtime.ProcessIO]::RequestStop($expected.pipeName,[int]$Record.pid,$bytes)|ConvertFrom-Json}finally{[Array]::Clear($bytes,0,$bytes.Length)}
    if(-not(Test-RuntimeStopReply $reply $Record $expected)){throw 'Private normal-stop acceptance did not match exact owned process.'}
    # Acceptance is separate from process exit and durable save verification.
    $true
}
function Test-RuntimeStopReply($Reply, $Record, $Control) {
    $names=@($Reply.PSObject.Properties.Name)
    if($names.Count -ne 4){return $false}
    foreach($name in @('accepted','saveConfirmed','processId','controlId')){if($name -cnotin $names){return $false}}
    ($Reply.accepted -is [bool]) -and $Reply.accepted -and ($Reply.saveConfirmed -is [bool]) -and -not $Reply.saveConfirmed -and $Reply.processId -eq $Record.pid -and $Reply.controlId -ceq $Control.controlId
}

# Unattended preparation is explicit. Loading this library never migrates or registers anything.
function Get-RuntimeLaunchPolicy($Config) {
    if($null -eq $Config.PSObject.Properties['launchPolicy']){return [pscustomobject]@{logonType='Interactive';secretScope='CurrentUser';secretFile='private/credentials.dpapi'}}
    $policy=$Config.launchPolicy
    if($policy.logonType -ceq 'Interactive' -and $policy.secretScope -ceq 'CurrentUser'){return [pscustomobject]@{logonType='Interactive';secretScope='CurrentUser';secretFile='private/credentials.dpapi'}}
    if($policy.logonType -ceq 'S4U' -and $policy.secretScope -ceq 'LocalMachine'){return [pscustomobject]@{logonType='S4U';secretScope='LocalMachine';secretFile='private/credentials.machine.dpapi'}}
    throw 'Unsupported logon/secret policy; no implicit scope fallback is allowed.'
}
function Assert-RuntimePrivateAcl($Path) {
    Assert-RuntimeAcl $Path
    $acl=Get-Acl -LiteralPath $Path
    Assert-RuntimePrivateDescriptor $acl (Get-RuntimeSid)
}
function Assert-RuntimePrivateDescriptor($Acl,[string]$Sid) {
    $owner=$Acl.Owner
    if($owner -notmatch '^S-1-'){$owner=(New-Object Security.Principal.NTAccount($owner)).Translate([Security.Principal.SecurityIdentifier]).Value}
    if($owner -ne $Sid -or -not $Acl.AreAccessRulesProtected){throw 'Machine ciphertext/recovery owner or inheritance mismatch.'}
    $allowed=@($Acl.Access|Where-Object AccessControlType -eq Allow|ForEach-Object{$_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value}|Sort-Object -Unique)
    $required=@($Sid,'S-1-5-18')|Sort-Object -Unique
    if(($allowed -join '|') -ne ($required -join '|')){throw 'Machine ciphertext/recovery must grant only owner and SYSTEM.'}
    if(@($Acl.Access).Count -ne 2){throw 'Private DACL must have exactly two explicit full-control rules.'}
    foreach($rule in $Acl.Access){if($rule.AccessControlType -ne 'Allow' -or $rule.IsInherited -or $rule.FileSystemRights -ne [Security.AccessControl.FileSystemRights]::FullControl){throw 'Private DACL rule differs from explicit full-control contract.'}}
}
function Test-RuntimeSecretEqual($Left,$Right) {
    $expected=@('AuthToken','Server','Connection','Progress','LeaseActive','LeaseRecovery','LeaseValidator','Handoff','Postgres','Certificate')|Sort-Object
    foreach($item in @($Left,$Right)){
        if((@($item.PSObject.Properties.Name|Sort-Object)-join '|') -cne ($expected -join '|')){return $false}
        foreach($name in $expected){if($item.$name -isnot [string] -or [string]::IsNullOrEmpty($item.$name)){return $false}}
    }
    foreach($name in $expected){if($Left.$name -cne $Right.$name){return $false}}
    $true
}
function Test-RuntimeRecordBeforeOsBoot($Record,[DateTime]$OsBootUtc) {
    # Both timestamps and full ownership are checked by the caller before archiving.
    foreach($name in @('startUtc','hostStartUtc')){
        if($null -eq $Record.PSObject.Properties[$name] -or $Record.$name -notmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{7}Z$'){return $false}
        $parsed=[DateTime]::MinValue
        if(-not [DateTime]::TryParseExact($Record.$name,'o',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind,[ref]$parsed) -or $parsed.ToUniversalTime() -ge $OsBootUtc.ToUniversalTime()){return $false}
    }
    $true
}
function Move-RuntimeStaleRecords($Config) {
    $os=Get-CimInstance Win32_OperatingSystem -ErrorAction Stop
    $boot=$os.LastBootUpTime.ToUniversalTime()
    foreach($component in @('Auth','ZoneManager','Progress','Gateway')+@($Config.zones.name)){
        $path=Get-RuntimeRecordPath $Config $component
        if(-not(Test-Path -LiteralPath $path)){continue}
        $record=Read-RuntimeJson $path
        if($record.ownerSid -ne $Config.ownerSid -or $record.deploymentId -ne $Config.deploymentId -or $record.bundleId -ne $Config.bundleId){throw 'Prior record ownership mismatch.'}
        if(Test-RuntimeRecordBeforeOsBoot $record $boot){
            $directory=Join-Path $Config.stateRoot 'operations/stale';[void][IO.Directory]::CreateDirectory($directory)
            Move-Item -LiteralPath $path -Destination (Join-Path $directory ($component+'-'+[Guid]::NewGuid().ToString('N')+'.json')) -ErrorAction Stop
        }
    }
}
function New-RuntimeStartupSpec($Config,$ConfigPath,[string]$RuntimeDirectory=$PSScriptRoot) {
    if((Get-RuntimeLaunchPolicy $Config).logonType -ne 'S4U' -or $Config.startup.id -notmatch '^[a-f0-9]{32}$' -or $Config.bundleId -notmatch '^[A-Fa-f0-9]{64}$'){throw 'Startup S4U identity is invalid.'}
    Initialize-RuntimeTypes
    $name='SeamlessMMO-stage5-boot-'+$Config.bundleId.Substring(0,12).ToUpperInvariant()+'-'+$Config.startup.id
    $full=[IO.Path]::GetFullPath($ConfigPath);$runtimeFull=[IO.Path]::GetFullPath($RuntimeDirectory)
    $args=@('-NoProfile','-NonInteractive','-WindowStyle','Hidden','-File',(Join-Path $runtimeFull 'Control-NotebookRuntime.ps1'),'-Action','Supervise','-ConfigPath',$full,'-StartupId',$Config.startup.id,'-TaskName',$name)
    $description=([ordered]@{schemaVersion=1;deploymentId=$Config.deploymentId;bundleId=$Config.bundleId;ownerSid=$Config.ownerSid;configPath=$full;startupId=$Config.startup.id;logonType='S4U';secretScope='LocalMachine';role='boot-supervisor'}|ConvertTo-Json -Compress)
    [pscustomobject]@{name=$name;taskPath='\';description=$description;executable=(Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/powershell.exe');arguments=(@($args|ForEach-Object{[Stage5Runtime.ProcessIO]::Quote($_)})-join ' ');workingDirectory=$runtimeFull;ownerSid=$Config.ownerSid;deploymentId=$Config.deploymentId;bundleId=$Config.bundleId;configPath=$full;startupId=$Config.startup.id;logonType='S4U'}
}
function Assert-RuntimeSupervisorInvocation($Config,$Spec) {
    $hostCim=Get-CimInstance Win32_Process -Filter ('ProcessId='+$PID) -ErrorAction Stop
    $owner=Invoke-CimMethod -InputObject $hostCim -MethodName GetOwnerSid -ErrorAction Stop
    $argv=[Stage5Runtime.ProcessIO]::SplitCommandLine($hostCim.CommandLine)
    if($owner.ReturnValue -ne 0 -or $owner.Sid -ne $Config.ownerSid -or $hostCim.ExecutablePath -ne $Spec.executable -or $argv.Count -lt 2 -or $argv[0] -ne $Spec.executable -or (@($argv[1..($argv.Count-1)]|ForEach-Object{[Stage5Runtime.ProcessIO]::Quote($_)})-join ' ') -cne $Spec.arguments){throw 'Actual supervisor command/SID/executable mismatch.'}
}
function Get-RuntimeOwnedTaskMetadata($Task,$Config,[string]$ConfigPath) {
    $componentPattern='^SeamlessMMO-stage5-(?:s4u-)?[A-F0-9]{12}-[a-f0-9]{32}-(Auth|ZoneManager|Progress|Gateway|StarterTown(?:West|East|South)?)$'
    $supervisorPattern='^SeamlessMMO-stage5-boot-[A-F0-9]{12}-[a-f0-9]{32}$'
    $kind=$null
    if($Task.TaskName -match $componentPattern){$kind='component'}
    elseif($Task.TaskName -match $supervisorPattern){$kind='supervisor'}
    try{$metadata=$Task.Description|ConvertFrom-Json}catch{
        if($null -ne $kind){throw 'Runtime task name has non-JSON ownership metadata.'}
        # Probe and other task namespaces do not belong to the runtime launcher.
        return $null
    }
    $complete=$null -ne $metadata
    foreach($name in @('deploymentId','ownerSid','configPath')){
        if($null -eq $metadata -or $null -eq $metadata.PSObject.Properties[$name]){$complete=$false;continue}
        if($metadata.$name -isnot [string] -or [string]::IsNullOrEmpty($metadata.$name)){$complete=$false}
    }
    if(-not $complete){if($null -ne $kind){throw 'Runtime task ownership fields are incomplete.'};return $null}
    $owned=$metadata.deploymentId -ceq $Config.deploymentId -and $metadata.ownerSid -eq $Config.ownerSid -and $metadata.configPath -eq [IO.Path]::GetFullPath($ConfigPath)
    if(-not $owned){return $null}
    if($null -eq $kind){throw 'Owned runtime metadata uses an unexpected task-name namespace.'}
    [pscustomobject]@{kind=$kind;metadata=$metadata}
}
function Assert-RuntimeQuiescent($Config,$ConfigPath,[switch]$AllowCurrentSupervisor) {
    foreach($component in @('Auth','ZoneManager','Progress','Gateway')+@($Config.zones.name)){
        $path=Get-RuntimeRecordPath $Config $component
        if(Test-Path -LiteralPath $path){$record=Read-RuntimeJson $path;foreach($id in @($record.pid,$record.hostPid)){if(Get-Process -Id $id -ErrorAction SilentlyContinue){throw 'Migration/recovery requires all recorded host and child PIDs absent.'}}}
    }
    foreach($task in @(Get-ScheduledTask -TaskPath '\' -ErrorAction Stop)){
        $ownership=Get-RuntimeOwnedTaskMetadata $task $Config $ConfigPath
        if($null -eq $ownership -or -not(Test-RuntimeTaskActive $task)){continue}
        if($AllowCurrentSupervisor -and $ownership.kind -eq 'supervisor'){
            $spec=New-RuntimeStartupSpec $Config $ConfigPath
            Assert-RuntimeTask $task $spec;Assert-RuntimeSupervisorInvocation $Config $spec
        }else{throw 'Operation requires all deployment component tasks idle.'}
    }
}
function Invoke-RuntimeUnattendedSetup($Action,$ConfigPath,[switch]$PrivateNetworkReady) {
    $config=Read-RuntimeConfig $ConfigPath
    $supervisorLock=Enter-RuntimeLock (Join-Path $config.stateRoot 'supervisor.lock')
    $lock=$null
    try{
        $lock=Enter-RuntimeLock (Join-Path $config.stateRoot 'launcher.lock')
        Assert-RuntimeBundle $config
        if($Action -eq 'Prepare'){
            if((Get-RuntimeLaunchPolicy $config).logonType -ne 'Interactive'){throw 'Prepare requires the original CurrentUser manual policy.'}
            Assert-RuntimeQuiescent $config $ConfigPath
            $secret=Get-RuntimeSecret $config;Assert-RuntimeTls $config $secret
            $recovery=Join-Path $config.stateRoot ('private/recovery-'+[Guid]::NewGuid().ToString('N'))
            [void][IO.Directory]::CreateDirectory($recovery);Protect-RuntimePath $recovery;Assert-RuntimePrivateAcl $recovery
            Copy-Item -LiteralPath $ConfigPath -Destination (Join-Path $recovery 'runtime.before.json');Protect-RuntimePath (Join-Path $recovery 'runtime.before.json')
            $old=Join-Path $config.stateRoot 'private/credentials.dpapi';Assert-RuntimeAcl $old
            Copy-Item -LiteralPath $old -Destination (Join-Path $recovery 'credentials.currentuser.dpapi');Protect-RuntimePath (Join-Path $recovery 'credentials.currentuser.dpapi')
            Assert-RuntimePrivateAcl (Join-Path $recovery 'credentials.currentuser.dpapi')
            $machine=Join-Path $config.stateRoot 'private/credentials.machine.dpapi'
            if(Test-Path -LiteralPath $machine){throw 'Existing machine ciphertext requires explicit recovery inspection; no overwrite.'}
            $plain=[Text.Encoding]::UTF8.GetBytes(($secret|ConvertTo-Json -Compress))
            try{
                $encrypted=[Security.Cryptography.ProtectedData]::Protect($plain,[Text.Encoding]::UTF8.GetBytes($config.deploymentId),[Security.Cryptography.DataProtectionScope]::LocalMachine)
                [IO.File]::WriteAllBytes($machine,$encrypted);Protect-RuntimePath $machine;Assert-RuntimePrivateAcl $machine
            }finally{[Array]::Clear($plain,0,$plain.Length)}
            $candidate=Read-RuntimeJson $ConfigPath
            $candidate|Add-Member launchPolicy ([pscustomobject]@{logonType='S4U';secretScope='LocalMachine'}) -Force
            $candidate|Add-Member startup ([pscustomobject]@{id=[Guid]::NewGuid().ToString('N');enabled=$false;privateNetworkReady=$false;recoveryPath=$recovery;beforeOsLogonVerified=$false}) -Force
            if(-not(Test-RuntimeSecretEqual $secret (Get-RuntimeSecret $candidate))){throw 'Protected migration failed exact 11-value comparison.'}
            Write-RuntimeJson (Join-Path $recovery 'migration.json') @{deploymentId=$config.deploymentId;ownerSid=$config.ownerSid;bundleId=$config.bundleId;valuesCompared=11;valuesUnchanged=$true;machineCiphertextSha256=(Get-FileHash -LiteralPath $machine).Hash;beforeConfigSha256=(Get-FileHash -LiteralPath (Join-Path $recovery 'runtime.before.json')).Hash;oldCiphertextSha256=(Get-FileHash -LiteralPath (Join-Path $recovery 'credentials.currentuser.dpapi')).Hash}
            Protect-RuntimePath (Join-Path $recovery 'migration.json')
            Write-RuntimeJson $ConfigPath $candidate
        }elseif($Action -in @('Register','Disable','RestoreManual')){
            $spec=New-RuntimeStartupSpec $config $ConfigPath
            $task=Get-RuntimeTask $spec
            if($Action -eq 'Register'){
                if(-not $PrivateNetworkReady){throw 'Register requires explicit reviewed private-network readiness.'}
                Assert-RuntimeQuiescent $config $ConfigPath
                $secret=Get-RuntimeSecret $config;Assert-RuntimeTls $config $secret
                if($null -eq $task){
                    $actionSpec=New-ScheduledTaskAction -Execute $spec.executable -Argument $spec.arguments -WorkingDirectory $spec.workingDirectory
                    $principal=New-ScheduledTaskPrincipal -UserId $spec.ownerSid -LogonType S4U -RunLevel Limited
                    $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Hidden
                    $definition=New-ScheduledTask -Action $actionSpec -Principal $principal -Settings $settings -Trigger (New-ScheduledTaskTrigger -AtStartup) -Description $spec.description
                    [void](Register-ScheduledTask -TaskName $spec.name -TaskPath $spec.taskPath -InputObject $definition -ErrorAction Stop)
                }else{Assert-RuntimeTask $task $spec -AllowDisabled;if(-not $task.Settings.Enabled){[void](Enable-ScheduledTask -TaskName $spec.name -TaskPath $spec.taskPath -ErrorAction Stop)}}
                Assert-RuntimeTask (Get-RuntimeTask $spec) $spec
                Write-RuntimeJson (Join-Path $config.stateRoot 'private/startup-task.json') $spec
                $config.startup.enabled=$true;$config.startup.privateNetworkReady=$true
                Write-RuntimeJson $ConfigPath $config
            }else{
                if($null -eq $task -and $Action -eq 'RestoreManual' -and -not $config.startup.enabled){
                    # Prepare may be rolled back before any startup task was registered.
                    Assert-RuntimeQuiescent $config $ConfigPath
                }else{
                Assert-RuntimeTask $task $spec -AllowDisabled
                if(Test-RuntimeTaskActive $task){throw 'Active supervisor cannot be disabled/restored; wait for bounded completion.'}
                [void](Disable-ScheduledTask -TaskName $spec.name -TaskPath $spec.taskPath -ErrorAction Stop)
                $task=Get-RuntimeTask $spec;Assert-RuntimeTask $task $spec -AllowDisabled
                if($task.Settings.Enabled){throw 'Startup disable was not confirmed.'}
                }
                $config.startup.enabled=$false;$config.startup.privateNetworkReady=$false
                Write-RuntimeJson $ConfigPath $config
                if($Action -eq 'RestoreManual'){
                    Assert-RuntimeQuiescent $config $ConfigPath
                    $recovery=$config.startup.recoveryPath
                    if([IO.Path]::GetFullPath($recovery) -notlike ([IO.Path]::GetFullPath((Join-Path $config.stateRoot 'private/recovery-'))+'*')){throw 'Recovery directory escaped private state.'}
                    Assert-RuntimePrivateAcl $recovery
                    $backup=Join-Path $recovery 'credentials.currentuser.dpapi';Assert-RuntimePrivateAcl $backup
                    $auditPath=Join-Path $recovery 'migration.json';Assert-RuntimePrivateAcl $auditPath;$audit=Read-RuntimeJson $auditPath
                    if($audit.ownerSid -ne $config.ownerSid -or $audit.deploymentId -ne $config.deploymentId -or $audit.bundleId -ne $config.bundleId -or (Get-FileHash -LiteralPath $backup).Hash -ne $audit.oldCiphertextSha256){throw 'Recovery backup identity/hash mismatch.'}
                    $machineSecret=Get-RuntimeSecret $config
                    $plain=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($backup),[Text.Encoding]::UTF8.GetBytes($config.deploymentId),[Security.Cryptography.DataProtectionScope]::CurrentUser)
                    try{$oldSecret=[Text.Encoding]::UTF8.GetString($plain)|ConvertFrom-Json}finally{[Array]::Clear($plain,0,$plain.Length)}
                    if(-not(Test-RuntimeSecretEqual $machineSecret $oldSecret)){throw 'Recovery would change stable credentials.'}
                    $old=Join-Path $config.stateRoot 'private/credentials.dpapi'
                    if((Get-FileHash -LiteralPath $old).Hash -ne $audit.oldCiphertextSha256){throw 'Original CurrentUser ciphertext changed; refusing replacement.'}
                    $config.launchPolicy=[pscustomobject]@{logonType='Interactive';secretScope='CurrentUser'}
                    Write-RuntimeJson $ConfigPath $config
                }
            }
        }
        [pscustomobject]@{action=$Action;status='completed';beforeOsLogonVerified=$false;stage5Accepted=$false;productionAccepted=$false;saveConfirmed=$false;credentialsRegenerated=$false;databaseReinitialized=$false}
    }catch{
        Write-RuntimeJson (Join-Path $config.stateRoot ('operations/unattended-'+[Guid]::NewGuid().ToString('N')+'-failed.json')) @{action=$Action;status='failed';exceptionType=$_.Exception.GetType().FullName;beforeOsLogonVerified=$false;saveConfirmed=$false}
        throw 'Unattended operation failed; inspect redacted operation record and protected recovery state.'
    }finally{if($null -ne $lock){$lock.Dispose()};$supervisorLock.Dispose()}
}
function Wait-RuntimeDocker($Config) {
    # Docker Desktop itself is shared. Never stop/reconfigure it or any WSL distribution.
    try{[void](Invoke-RuntimeCommand $Config.docker @('info','--format','{{.ServerVersion}}') @{} 10);return}catch{}
    for($attempt=0;$attempt -lt 2;$attempt++){
        try{[void](Invoke-RuntimeCommand $Config.docker @('desktop','start','--detach','--timeout','60') @{} 70)}catch{}
        $deadline=[DateTime]::UtcNow.AddSeconds(90)
        while([DateTime]::UtcNow -lt $deadline){try{[void](Invoke-RuntimeCommand $Config.docker @('info','--format','{{.ServerVersion}}') @{} 10);return}catch{};Start-Sleep -Seconds 3}
        if($attempt -eq 0){Start-Sleep -Seconds 5}
    }
    throw 'Docker cold-start availability was not established within the finite budget.'
}
