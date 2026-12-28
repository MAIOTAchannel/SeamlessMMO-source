[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A[0-9a-f]{40}\z')]
    [string]$ExpectedCommit,
    [Parameter(Mandatory)] [string]$WorldPack,
    [Parameter(Mandatory)] [string]$OutputDirectory,
    [string]$ScenarioDriver = "$PSScriptRoot/cpp-cutover-scenarios.ps1",
    [string]$FixtureDirectory,
    [switch]$KeepFixture,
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

if (!$FixtureDirectory) { $FixtureDirectory = "$root/outputs/cpp-prod-prep-20261201" }
$sourceFixture = (Resolve-Path -LiteralPath $FixtureDirectory).Path
$driver = (Resolve-Path -LiteralPath $ScenarioDriver).Path
$pack = (Resolve-Path -LiteralPath $WorldPack).Path
foreach ($file in 'manifest.json','world.json','geometry.bin') {
    if (!(Test-Path -LiteralPath "$pack/$file" -PathType Leaf)) { throw "Incomplete world pack: $file" }
}
if ((docker context show) -ne 'desktop-linux') { throw 'Expected local Docker Desktop Linux.' }
$services = 'auth','zonemanager','progress','gateway'
foreach ($service in $services) {
    $id = docker --context desktop-linux image inspect --format '{{.Id}}' "seamless-prep-cs-$($service):20261201"
    if (!$id) { throw "Missing frozen C# image: $service" }
}
Push-Location $root
try {
    $out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
    $fixture = (New-Item -ItemType Directory -Path "$out/fixture").FullName
    $null = New-Item -ItemType Directory -Path "$fixture/tls", "$fixture/zone-bundle"
    $project = 'cppfinal' + [guid]::NewGuid().ToString('N').Substring(0,12)
    $runId = $ExpectedCommit.Substring(0,12)
    $tag = "cpp-$runId-arm64"
    $zoneTag = "seamless-zone:cpp-$runId-amd64"
    $files = 'compose.yaml','compose-cs.yaml','init.sql','verify-schema.py','auth-loopback-relay.cjs',
        'clients.psd1','launch-client.ps1','test-client.ps1','observe.ps1','rehearse.ps1',
        'movement-route.json','movement-hold-route.json','progress-evidence.sql'
    foreach ($file in $files) {
        $content = Get-Content -LiteralPath "$sourceFixture/$file" -Raw
        $content.Replace('cppprep261201', $project).Replace('cpp-prep-20261201-a', $tag).
            Replace('seamless-zone:cpp-deploy-local', $zoneTag) | Set-Content -LiteralPath "$fixture/$file" -Encoding utf8
    }
    Copy-Item -LiteralPath $driver -Destination "$fixture/scenario-driver.ps1"
    Get-FileHash -LiteralPath $driver, "$pack/manifest.json", "$pack/world.json", "$pack/geometry.bin" |
        Format-Table -AutoSize | Out-String -Width 500 | Set-Content "$out/rehearsal-inputs.sha256"
    if (Test-Path -LiteralPath "$pack/admin-catalog.json") {
        Get-FileHash -LiteralPath "$pack/admin-catalog.json" | Out-String | Add-Content "$out/rehearsal-inputs.sha256"
    }
    $previousRoot = $env:CPP_PREP_REPO_ROOT
    $previousDriver = $env:CPP_REHEARSAL_CLIENT_DLL
    $env:CPP_PREP_REPO_ROOT = $root
    try {
        dotnet build "$PSScriptRoot/rehearsal-client/RehearsalClient.csproj" --artifacts-path "$out/client-build" --output "$out/client" --ignore-failed-sources
        $env:CPP_REHEARSAL_CLIENT_DLL = "$out/client/RehearsalClient.dll"
        & "$PSScriptRoot/build-cpp-images-arm64.ps1" -Tag $tag -OutputDirectory "$out/arm64" -ExpectedCommit $ExpectedCommit
        $context = "$out/arm64/build-context"
        $dockerfile = "$context/deploy/docker/cpp.Dockerfile"
        docker --context desktop-linux buildx build --builder desktop-linux --platform linux/amd64 --load --provenance=false --file $dockerfile --target seamless-zone --build-context "world-pack=$pack" --metadata-file "$out/zone-build.json" --tag $zoneTag $context
        $extract = docker --context desktop-linux create --pull=never --network none $zoneTag
        try {
            docker --context desktop-linux cp "$($extract):/app/seamless-zone" "$fixture/zone-bundle/seamless-zone"
        } finally {
            docker --context desktop-linux rm $extract | Out-Null
        }
        Copy-Item -LiteralPath "$root/deploy/k8s-cpp-prod/kustomization.yaml" -Destination "$out/kustomization.yaml"
        python "$root/deploy/k8s-cpp-prod/prepare.py" pin --build "$out/arm64" --overlay "$out/kustomization.yaml" |
            Tee-Object -FilePath "$out/cpp-manifests.txt"
        & "$fixture/rehearse.ps1" -RunId $runId -ReleaseAcceptance -ScenarioDriver "$fixture/scenario-driver.ps1" |
            Tee-Object -FilePath "$out/rehearsal.log"
    } finally {
        $env:CPP_PREP_REPO_ROOT = $previousRoot
        $env:CPP_REHEARSAL_CLIENT_DLL = $previousDriver
        if (!$KeepFixture) {
            docker --context desktop-linux compose -p $project -f "$fixture/compose-cs.yaml" down --remove-orphans
        }
    }
} finally {
    Pop-Location
}

