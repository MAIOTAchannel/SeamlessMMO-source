[CmdletBinding(DefaultParameterSetName='Setup')]
param(
    [string]$StateRoot='C:\Users\h2005\SeamlessMMO-stage5\state',
    [string]$ServerRoot='C:\Users\h2005\SeamlessMMO-stage5\build14\Server',
    [string]$BackendRoot='C:\Users\h2005\SeamlessMMO-stage5\backend-current\backend',
    [Parameter(Mandatory=$true,ParameterSetName='Setup')][string]$ServerManifest,
    [Parameter(Mandatory=$true,ParameterSetName='Setup')][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$ServerManifestSha256,
    [Parameter(Mandatory=$true,ParameterSetName='Setup')][string]$BackendManifest,
    [Parameter(Mandatory=$true,ParameterSetName='Setup')][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$BackendManifestSha256,
    [Parameter(Mandatory=$true,ParameterSetName='Unattended')][ValidateSet('Prepare','Register','Disable','RestoreManual')][string]$UnattendedAction,
    [Parameter(ParameterSetName='Unattended')][string]$ConfigPath='C:\Users\h2005\SeamlessMMO-stage5\state\runtime.json',
    [Parameter(ParameterSetName='Unattended')][switch]$PrivateNetworkReady
)
. (Join-Path $PSScriptRoot 'Runtime.ps1')
Initialize-RuntimeTypes
if ($env:COMPUTERNAME -ne 'NOTE-SERVER') { throw 'Setup is restricted to NOTE-SERVER.' }
if($PSCmdlet.ParameterSetName -eq 'Unattended'){Invoke-RuntimeUnattendedSetup $UnattendedAction $ConfigPath -PrivateNetworkReady:$PrivateNetworkReady|ConvertTo-Json;return}
foreach ($manifest in @(@{path=$ServerManifest;hash=$ServerManifestSha256},@{path=$BackendManifest;hash=$BackendManifestSha256})) {
    if ((Get-FileHash -LiteralPath $manifest.path).Hash -ne $manifest.hash) { throw 'Input manifest hash differs from reviewed hash.' }
}
$StateRoot=[IO.Path]::GetFullPath($StateRoot).TrimEnd('\'); $ServerRoot=[IO.Path]::GetFullPath($ServerRoot).TrimEnd('\');$BackendRoot=[IO.Path]::GetFullPath($BackendRoot).TrimEnd('\')
foreach ($release in @($ServerRoot,$BackendRoot)) {
    if ($StateRoot.StartsWith($release+'\',[StringComparison]::OrdinalIgnoreCase) -or $release.StartsWith($StateRoot+'\',[StringComparison]::OrdinalIgnoreCase) -or $StateRoot -eq $release) { throw 'State and release directories must be separate.' }
}
$sha=[Security.Cryptography.SHA256]::Create()
try { $bundleId=([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($ServerManifestSha256.ToUpperInvariant()+$BackendManifestSha256.ToUpperInvariant())))).Replace('-','') } finally { $sha.Dispose() }
$configPath=Join-Path $StateRoot 'runtime.json'
if (Test-Path -LiteralPath $configPath) {
    $config=Read-RuntimeConfig $configPath
    if ($config.serverRoot -ne $ServerRoot -or $config.backendRoot -ne $BackendRoot -or $config.bundleId -ne $bundleId) { throw 'Existing configuration is pinned to another release; use reviewed update/recovery procedure.' }
    $lock=Enter-RuntimeLock (Join-Path $StateRoot 'launcher.lock')
    try { Assert-RuntimeBundle $config; $secrets=Get-RuntimeSecret $config; Assert-RuntimeTls $config $secrets; Start-RuntimeStores $config $secrets; Write-Output 'Existing runtime identity and stores verified; credentials retained.' } finally { $lock.Dispose() }
    return
}
if ((Test-Path -LiteralPath $StateRoot) -and @(Get-ChildItem -LiteralPath $StateRoot -Force).Count -gt 0) { throw 'Unconfigured state root is not empty; partial setup requires explicit recovery, never secret regeneration.' }
[void][IO.Directory]::CreateDirectory($StateRoot); Protect-RuntimePath $StateRoot
$lock=Enter-RuntimeLock (Join-Path $StateRoot 'launcher.lock')
try {
    foreach ($directory in @('private','public','auth','outbox/21','outbox/22','outbox/23','outbox/24','processes','logs','operations')) { [void][IO.Directory]::CreateDirectory((Join-Path $StateRoot $directory)) }
    $serverFiles=@(Read-RuntimeJson $ServerManifest | ForEach-Object {
        if (-not $_.path.StartsWith('Server/')) { throw 'Server manifest includes non-server artifacts.' }
        [pscustomobject]@{path=$_.path.Substring(7);sha256=$_.sha256}
    })
    $backendFiles=@(Read-RuntimeJson $BackendManifest)
    if ($serverFiles.Count -eq 0 -or $backendFiles.Count -eq 0) { throw 'Empty release manifests are forbidden.' }
    foreach($folder in @('StarterTownCore','StarterTownWest','StarterTownEast','StarterTownSouth')) {
        if(@($serverFiles|Where-Object path -eq ($folder+'/ZoneServer.exe')).Count -ne 1){throw 'Four exact Dedicated executables must be pinned in the manifest.'}
    }
    foreach($file in @('Auth/AuthServer.dll','ZM/ZoneManagerServer.dll','Progress/ProgressServer.dll','Migration/ProgressSchemaMigration.dll','Gateway/GatewayServer.dll')) {
        if(@($backendFiles|Where-Object path -eq $file).Count -ne 1){throw 'Required backend executable missing from pinned manifest.'}
    }
    $config=[pscustomobject]@{schemaVersion=1;deploymentId='startertown-note-stage5';ownerSid=(Get-RuntimeSid);bundleId=$bundleId;stateRoot=$StateRoot;serverRoot=$ServerRoot;backendRoot=$BackendRoot;dotnet=(Get-Command dotnet.exe -ErrorAction Stop).Source;docker=(Get-Command docker.exe -ErrorAction Stop).Source;registryPrefix='startertown-note-stage5';gatewayId='startertown-note-stage5-gateway';serverFiles=$serverFiles;backendFiles=$backendFiles;runtimeFiles=@();tls=$null;
        stores=@(@{name='startertown-stage5-postgres';image='postgres:16-alpine';volume='startertown-stage5-pg16';mount='/var/lib/postgresql/data';containerPort='5432/tcp';hostPort=15432},@{name='startertown-stage5-redis';image='redis:7.4-alpine';volume='startertown-stage5-redis74';mount='/data';containerPort='6379/tcp';hostPort=16379});
        zones=@(@{name='StarterTown';folder='StarterTownCore';id=21;port=10021;metrics=11021},@{name='StarterTownWest';folder='StarterTownWest';id=22;port=10022;metrics=11022},@{name='StarterTownEast';folder='StarterTownEast';id=23;port=10023;metrics=11023},@{name='StarterTownSouth';folder='StarterTownSouth';id=24;port=10024;metrics=11024})}
    Assert-RuntimeBundle $config
    if (-not ((Invoke-RuntimeCommand $config.dotnet @('--list-runtimes')) -match 'Microsoft.AspNetCore.App 10\.0\.12') -or -not ((Invoke-RuntimeCommand $config.dotnet @('--list-runtimes')) -match 'Microsoft.NETCore.App 10\.0\.12')) { throw 'Accepted .NET/ASP.NET 10.0.12 runtime required.' }
    $secrets=[ordered]@{}
    foreach ($name in @('AuthToken','Server','Connection','Progress','LeaseActive','LeaseRecovery','LeaseValidator','Handoff','Postgres','Certificate')) { $secrets[$name]=New-RuntimeRandom }
    Add-Type -AssemblyName System.Security
    $plain=[Text.Encoding]::UTF8.GetBytes(($secrets|ConvertTo-Json))
    try { $encrypted=[Security.Cryptography.ProtectedData]::Protect($plain,[Text.Encoding]::UTF8.GetBytes($config.deploymentId),[Security.Cryptography.DataProtectionScope]::CurrentUser);[IO.File]::WriteAllBytes((Join-Path $StateRoot 'private/credentials.dpapi'),$encrypted) } finally { [Array]::Clear($plain,0,$plain.Length) }
    $certificate=New-SelfSignedCertificate -Subject 'CN=Note-server' -CertStoreLocation 'Cert:\CurrentUser\My' -Type SSLServerAuthentication -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy Exportable -Provider 'Microsoft Software Key Storage Provider' -NotAfter (Get-Date).AddYears(1) -TextExtension @('2.5.29.17={text}DNS=Note-server&IPAddress=192.168.0.12')
    $key=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($certificate)
    try { $keyPath=Join-Path $env:APPDATA ('Microsoft/Crypto/Keys/'+$key.Key.UniqueName); Protect-RuntimePath $keyPath } finally { $key.Dispose() }
    $password=ConvertTo-SecureString $secrets.Certificate -AsPlainText -Force
    [void](Export-PfxCertificate -Cert $certificate -FilePath (Join-Path $StateRoot 'private/auth.pfx') -Password $password)
    [void](Export-Certificate -Cert $certificate -FilePath (Join-Path $StateRoot 'public/auth.cer'))
    $config.tls=@{thumbprint=$certificate.Thumbprint;pfxSha256=(Get-FileHash -LiteralPath (Join-Path $StateRoot 'private/auth.pfx')).Hash;cerSha256=(Get-FileHash -LiteralPath (Join-Path $StateRoot 'public/auth.cer')).Hash;certificateKeyPath=$keyPath;expiresUtc=$certificate.NotAfter.ToUniversalTime().ToString('o');san=@('Note-server','192.168.0.12')}
    $config.runtimeFiles=@(Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object Extension -in @('.ps1','.cs') | ForEach-Object { [pscustomobject]@{path=$_.FullName;sha256=(Get-FileHash -LiteralPath $_.FullName).Hash} })
    Write-RuntimeJson $configPath $config
    Assert-RuntimeTls $config ([pscustomobject]$secrets)
    Start-RuntimeStores $config ([pscustomobject]$secrets)
    Write-Output 'Runtime identity, direct Auth TLS and owned persistent stores prepared. Formal bootstrap is required before Start.'
} finally { $lock.Dispose() }
