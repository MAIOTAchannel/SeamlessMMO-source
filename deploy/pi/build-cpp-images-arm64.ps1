[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\Acpp-[a-z0-9][a-z0-9_.-]{0,123}\z')]
    [string]$Tag,
    [Parameter(Mandatory)]
    [string]$OutputDirectory,
    [ValidatePattern('\A[0-9a-f]{40}\z')]
    [string]$ExpectedCommit,
    [switch]$EmulateCompiler,
    [switch]$ValidateOnly
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/cpp-build-source.ps1"
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$source = Get-VerifiedCppBuildSource -Root $root -ExpectedCommit $ExpectedCommit
if ($ValidateOnly) {
    "Validated $($source.Files.Count) C++ build input files at $($source.Commit)"
    return
}

$services = 'auth', 'zonemanager', 'progress', 'gateway'
$toolchain = if ($EmulateCompiler) { 'toolchain' } else { 'arm64-cross' }
$output = New-Item -ItemType Directory -Path $OutputDirectory
Push-Location $root
try {
    if ((docker context show) -ne 'desktop-linux') {
        throw 'Select the local Docker Desktop Linux context before building.'
    }
    $source.Commit | Set-Content (Join-Path $output.FullName 'source-head.txt')
    Set-Content (Join-Path $output.FullName 'source-status.txt') -Value ''
    # Use the verified commit even if the worktree changes after preflight.
    $context = New-Item -ItemType Directory -Path (Join-Path $output.FullName 'build-context')
    $paths = $source.Paths
    $sourceArchive = Join-Path $output.FullName 'build-context.tar'
    try {
        git archive --format=tar "--output=$sourceArchive" $source.Commit -- @paths
        tar -xf $sourceArchive -C $context.FullName
    } finally {
        if (Test-Path -LiteralPath $sourceArchive) { Remove-Item -LiteralPath $sourceArchive }
    }
    $source.Files | Sort-Object | ForEach-Object {
        $destination = Join-Path $context.FullName $_
        $hash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $_"
    } | Set-Content (Join-Path $output.FullName 'source-files.sha256') -Encoding utf8
    foreach ($service in $services) {
        $image = "ghcr.io/maiotachannel/seamless-cpp-${service}:$Tag"
        $metadata = Join-Path $output.FullName "$service-build.json"
        docker --context desktop-linux buildx build --builder desktop-linux --progress plain `
            --platform linux/arm64 --file (Join-Path $context.FullName 'deploy/docker/cpp.Dockerfile') `
            --build-arg "BACKEND_TOOLCHAIN=$toolchain" `
            --target "seamless-$service" --tag $image --load --provenance=false `
            --metadata-file $metadata $context.FullName
        $identity = Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json
        $manifestDigest = $identity.'containerimage.digest'
        $configDigest = $identity.'containerimage.config.digest'
        if ($manifestDigest -cnotmatch '\Asha256:[a-f0-9]{64}\z' -or $configDigest -cnotmatch '\Asha256:[a-f0-9]{64}\z') {
            throw "Missing manifest or config digest for $image"
        }
        $archive = Join-Path $output.FullName "$service.tar"
        docker --context desktop-linux image save --platform linux/arm64 -o $archive $image
        $info = docker --context desktop-linux image inspect --format '{{.Os}}/{{.Architecture}} {{.Size}} {{.Id}}' $image
        if ($info -notlike 'linux/arm64 *') { throw "Unexpected architecture for $image" }
        $loadedId = ($info -split ' ')[-1]
        if ($loadedId -notin @($manifestDigest, $configDigest)) { throw "Unexpected loaded image ID for $image" }
        $size = (Get-Item -LiteralPath $archive).Length
        $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $service.tar" | Set-Content (Join-Path $output.FullName "$service.tar.sha256") -Encoding ascii
        "$image $info manifest=$manifestDigest config=$configDigest archive_bytes=$size archive_sha256=$hash" |
            Add-Content (Join-Path $output.FullName 'images.txt')
    }
} finally {
    Pop-Location
}
