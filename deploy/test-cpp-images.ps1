[CmdletBinding()]
param(
    [ValidatePattern('\A[a-z0-9][a-z0-9_.-]*\z')]
    [string]$Tag = 'cpp-deploy-local',
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9_-]*\z')]
    [string]$RunName = 'deploy-local'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$services = @('auth', 'zonemanager', 'progress', 'gateway')
$temp = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "seamless-cpp-$([guid]::NewGuid())")
try {
    foreach ($service in $services) {
        $container = docker create "seamless-${service}:$Tag"
        try {
            $destination = New-Item -ItemType Directory -Path (Join-Path $temp.FullName $service)
            docker cp "${container}:/app/." $destination.FullName
        } finally {
            docker rm $container | Out-Null
        }
    }
    $paths = @'
set -eu
root="/build/deploy/$1"
mkdir -p "$root/images" "$root/e2e"
cp -a /images/. "$root/images/"
for service in auth zonemanager progress gateway; do
    chmod +x "$root/images/$service/seamless-$service"
done
if [ ! -e "/build/$1" ]; then
    ln -s "$root/e2e" "/build/$1"
fi
test "$(readlink "/build/$1")" = "$root/e2e"
'@
    # Use the same Linux volume and dependencies as run-e2e.ps1.
    docker run --rm --mount "type=bind,source=$($temp.FullName),target=/images,readonly" `
        --mount 'type=volume,source=seamless-cpp-build,target=/build' `
        seamless-cpp-dev:latest sh -c ($paths -replace "`r", '') stage-e2e $RunName
    $root = "/build/deploy/$RunName/images"
    & (Join-Path $PSScriptRoot '../server-cpp/tools/run-e2e.ps1') `
        -AuthExe "$root/auth/seamless-auth" -ZoneManagerExe "$root/zonemanager/seamless-zonemanager" `
        -ProgressExe "$root/progress/seamless-progress" -GatewayExe "$root/gateway/seamless-gateway" `
        -ArtifactsName $RunName -Filter 'Hosting!=ManagedArtifact'
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} finally {
    # Created by this invocation, and only used to preserve docker cp output.
    $resolved = (Resolve-Path -LiteralPath $temp.FullName).Path
    if ($resolved -eq $temp.FullName -and $temp.Name -like 'seamless-cpp-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
