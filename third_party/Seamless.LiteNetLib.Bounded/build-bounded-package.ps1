[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ScratchRoot,

    [Parameter(Mandatory = $true)]
    [string]$PackageCache
)

$ErrorActionPreference = 'Stop'

$packageId = 'Seamless.LiteNetLib.Bounded'
$packageVersion = '2.1.4-bounded-event-network.3'
$upstreamCommit = '4d3de1e93abaead30199bf572f4a3363f854e14b'
$forkRoot = (Resolve-Path $PSScriptRoot).Path
$repoRoot = (Resolve-Path (Join-Path $forkRoot '..\..')).Path
$scratch = [IO.Path]::GetFullPath($ScratchRoot)
$cache = [IO.Path]::GetFullPath($PackageCache)

if (Test-Path $scratch)
{
    throw "ScratchRoot must be a new empty directory: $scratch"
}

if (Test-Path $cache)
{
    throw "PackageCache must be a new empty directory: $cache"
}

New-Item -ItemType Directory -Path $scratch, $cache | Out-Null

function Invoke-DotNet([string[]]$Arguments)
{
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0)
    {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Copy-CleanFork([string]$Destination)
{
    & robocopy $forkRoot $Destination /E /XD bin obj | Out-Null
    if ($LASTEXITCODE -gt 7)
    {
        throw "robocopy failed with exit code $LASTEXITCODE."
    }
}

function Get-Sha256([string]$Path)
{
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

$copyA = Join-Path $scratch 'source-a'
$copyB = Join-Path $scratch 'source-b'
Copy-CleanFork $copyA
Copy-CleanFork $copyB

$config = Join-Path $repoRoot 'NuGet.Config'
$projectA = Join-Path $copyA 'LiteNetLib\LiteNetLib.csproj'
$projectB = Join-Path $copyB 'LiteNetLib\LiteNetLib.csproj'
$pathMapA = "$copyA=/_/"
$pathMapB = "$copyB=/_/"
$buildPropertiesA = @('-p:GeneratePackageOnBuild=false', '-p:ContinuousIntegrationBuild=true', '-p:Deterministic=true', "-p:PathMap=$pathMapA")
$buildPropertiesB = @('-p:GeneratePackageOnBuild=false', '-p:ContinuousIntegrationBuild=true', '-p:Deterministic=true', "-p:PathMap=$pathMapB")

foreach ($project in @($projectA, $projectB))
{
    Invoke-DotNet @('restore', $project, '--configfile', $config, '--packages', $cache)
}

foreach ($targetFramework in @('net8.0', 'netstandard2.1'))
{
    Invoke-DotNet (@('build', $projectA, '-f', $targetFramework, '--no-restore', '-t:Rebuild') + $buildPropertiesA)
    Invoke-DotNet (@('build', $projectB, '-f', $targetFramework, '--no-restore', '-t:Rebuild') + $buildPropertiesB)
}

$net8A = Join-Path $copyA 'LiteNetLib\bin\Debug\net8.0\LiteNetLib.dll'
$net8B = Join-Path $copyB 'LiteNetLib\bin\Debug\net8.0\LiteNetLib.dll'
$netStandardA = Join-Path $copyA 'LiteNetLib\bin\Debug\netstandard2.1\LiteNetLib.dll'
$netStandardB = Join-Path $copyB 'LiteNetLib\bin\Debug\netstandard2.1\LiteNetLib.dll'
$net8Hash = Get-Sha256 $net8A
$netStandardHash = Get-Sha256 $netStandardA
if ($net8Hash -ne (Get-Sha256 $net8B) -or $netStandardHash -ne (Get-Sha256 $netStandardB))
{
    throw 'Clean output DLL hashes are not deterministic. PathMap must map each clean source root to /_/. '
}

$packageOutput = Join-Path $scratch 'package'
Invoke-DotNet (@('pack', $projectA, '-c', 'Debug', '--no-restore', '--no-build', '-o', $packageOutput) + $buildPropertiesA)
$packageFile = Join-Path $packageOutput "$packageId.$packageVersion.nupkg"
if (-not (Test-Path $packageFile))
{
    throw "Expected package was not produced: $packageFile"
}

$extract = Join-Path $scratch 'package-extract'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::ExtractToDirectory($packageFile, $extract)
$packageNet8 = Join-Path $extract 'lib\net8.0\LiteNetLib.dll'
$packageNetStandard = Join-Path $extract 'lib\netstandard2.1\LiteNetLib.dll'
if ((Get-Sha256 $packageNet8) -ne $net8Hash -or (Get-Sha256 $packageNetStandard) -ne $netStandardHash)
{
    throw 'The package DLL hashes do not match the clean builds.'
}

$provenance = Get-Content -LiteralPath (Join-Path $extract 'PROVENANCE.json') -Raw | ConvertFrom-Json
if ($provenance.upstream.commit -ne $upstreamCommit -or
    $provenance.fork.packageId -ne $packageId -or
    $provenance.fork.version -ne $packageVersion -or
    -not (Test-Path (Join-Path $extract 'LICENSE.txt')))
{
    throw 'Package provenance, identity, or MIT license is missing or inconsistent.'
}

$localPackage = Join-Path $repoRoot "artifacts\nuget\$packageId.$packageVersion.nupkg"
$unityRoot = Join-Path $repoRoot "unity\Assets\Packages\$packageId.$packageVersion"
Copy-Item -LiteralPath $packageFile -Destination $localPackage -Force
Copy-Item -LiteralPath $packageNetStandard -Destination (Join-Path $unityRoot 'lib\netstandard2.1\LiteNetLib.dll') -Force
Copy-Item -LiteralPath (Join-Path $extract 'lib\netstandard2.1\LiteNetLib.xml') -Destination (Join-Path $unityRoot 'lib\netstandard2.1\LiteNetLib.xml') -Force
Copy-Item -LiteralPath (Join-Path $extract "$packageId.nuspec") -Destination (Join-Path $unityRoot 'LiteNetLib.nuspec') -Force
Copy-Item -LiteralPath (Join-Path $extract 'LNL.png') -Destination (Join-Path $unityRoot 'LNL.png') -Force
Copy-Item -LiteralPath (Join-Path $extract 'README.md') -Destination (Join-Path $unityRoot 'README.md') -Force
if (Test-Path (Join-Path $unityRoot '.signature.p7s'))
{
    throw 'An unsigned local package must not retain an upstream signature file.'
}

$sourceFiles = @(
    'LiteNetLib\NetPeer.cs',
    'LiteNetLib\LiteNetPeer.cs',
    'LiteNetLib\NetManager.cs',
    'LiteNetLib\LiteNetManager.cs',
    'LiteNetLib\NetPacketReader.cs',
    'LiteNetLib\NetEvent.cs',
    'LiteNetLib\ReliableChannel.cs',
    'LiteNetLib\BaseChannel.cs',
    'LiteNetLib\ChannelThreeFragmentPolicy.cs'
)
$sourceHashes = [ordered]@{}
foreach ($sourceFile in $sourceFiles)
{
    $sourceHashes[$sourceFile] = Get-Sha256 (Join-Path $forkRoot $sourceFile)
}

$unityDll = Join-Path $unityRoot 'lib\netstandard2.1\LiteNetLib.dll'
if ((Get-Sha256 $unityDll) -ne $netStandardHash)
{
    throw 'Unity LiteNetLib.dll does not match the package netstandard2.1 artifact.'
}

$manifest = [ordered]@{
    packageId = $packageId
    packageVersion = $packageVersion
    upstream = [ordered]@{
        repository = 'https://github.com/RevenantX/LiteNetLib'
        commit = $upstreamCommit
        version = '2.1.4'
        license = 'MIT'
    }
    forkSourceSha256 = $sourceHashes
    artifacts = [ordered]@{
        nupkg = Get-Sha256 $localPackage
        net8_0 = $net8Hash
        netstandard2_1 = $netStandardHash
        packageNetstandard2_1 = Get-Sha256 $packageNetStandard
        unityNetstandard2_1 = Get-Sha256 $unityDll
    }
    consumers = @(
        'backend/gateway/GatewayServer',
        'backend/gateway/GatewayServer.Tests',
        'backend/gateway/E2ETests',
        'backend/gateway/LoadTest',
        "unity/Assets/Packages/$packageId.$packageVersion"
    )
}
$manifestPath = Join-Path $repoRoot "artifacts\nuget\$packageId.$packageVersion.manifest.json"
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6) + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))

Write-Host "Deterministic net8.0 SHA256: $net8Hash"
Write-Host "Deterministic netstandard2.1 SHA256: $netStandardHash"
Write-Host "Package SHA256: $(Get-Sha256 $localPackage)"
