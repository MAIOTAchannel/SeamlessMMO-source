#requires -Version 5.1
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z]$')][string]$DriveLetter = 'C',
    [string]$OutputPath
)

# Read-only inventory. This script installs nothing and changes no machine settings.
$ErrorActionPreference = 'Stop'
$os = Get-CimInstance Win32_OperatingSystem
$processors = @(Get-CimInstance Win32_Processor)
$dimms = @(Get-CimInstance Win32_PhysicalMemory)
$disk = Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='$($DriveLetter.ToUpperInvariant()):' AND DriveType=3"
if ($null -eq $disk) { throw 'Selected fixed local drive was not found.' }

$runtimeNames = @()
$dotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue
$runtimeQuerySucceeded = $false
if ($null -ne $dotnet) {
    $runtimeLines = @(& $dotnet.Source --list-runtimes 2>$null)
    $runtimeQuerySucceeded = $LASTEXITCODE -eq 0
    if ($runtimeQuerySucceeded) {
        # Only return runtime names and versions; do not include installation paths.
        $runtimeNames = @($runtimeLines | ForEach-Object {
            if ($_ -match '^(\S+)\s+(\S+)\s+\[') {
                [ordered]@{ name = $Matches[1]; version = $Matches[2] }
            }
        })
    }
}

$result = [ordered]@{
    schemaVersion = 1
    capturedUtc = [DateTime]::UtcNow.ToString('o')
    machine = $env:COMPUTERNAME
    operatingSystem = [ordered]@{
        caption = $os.Caption
        version = $os.Version
        buildNumber = $os.BuildNumber
        architecture = $os.OSArchitecture
    }
    processors = @($processors | ForEach-Object {
        [ordered]@{ name = $_.Name; architectureCode = $_.Architecture;
            cores = $_.NumberOfCores; logicalProcessors = $_.NumberOfLogicalProcessors }
    })
    memory = [ordered]@{
        installedGiB = [Math]::Round(($dimms | Measure-Object Capacity -Sum).Sum / 1GB, 2)
        visibleGiB = [Math]::Round([double]$os.TotalVisibleMemorySize / 1MB, 2)
        availableGiB = [Math]::Round([double]$os.FreePhysicalMemory / 1MB, 2)
    }
    storage = [ordered]@{ drive = $disk.DeviceID;
        totalGiB = [Math]::Round([double]$disk.Size / 1GB, 2);
        availableGiB = [Math]::Round([double]$disk.FreeSpace / 1GB, 2) }
    dependencies = [ordered]@{
        powerShellVersion = $PSVersionTable.PSVersion.ToString()
        dotnetRuntimeQuerySucceeded = $runtimeQuerySucceeded
        dotnetRuntimes = $runtimeNames
        net10RuntimePresent = @($runtimeNames | Where-Object {
            $_.name -eq 'Microsoft.NETCore.App' -and $_.version -match '^10\.' }).Count -gt 0
        aspNet10RuntimePresent = @($runtimeNames | Where-Object {
            $_.name -eq 'Microsoft.AspNetCore.App' -and $_.version -match '^10\.' }).Count -gt 0
        dockerCliPresent = $null -ne (Get-Command docker -CommandType Application -ErrorAction SilentlyContinue)
        nodeCliPresent = $null -ne (Get-Command node -CommandType Application -ErrorAction SilentlyContinue)
    }
    verification = [ordered]@{
        scope = 'Read-only local inventory; no service, Docker daemon, network, or credential access'
        fourZoneMemoryBudgetVerified = $false
        thermalSustainedPerformanceVerified = $false
        persistentStorageVerified = $false
        hostRestartRecoveryVerified = $false
        productionReady = $false
    }
}
$json = $result | ConvertTo-Json -Depth 8
if ($OutputPath) {
    $destination = [IO.Path]::GetFullPath($OutputPath)
    if (Test-Path -LiteralPath $destination) { throw 'Output already exists; choose a new filename.' }
    # CreateNew also prevents overwriting a file created after the preceding check.
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($json + [Environment]::NewLine)
    $stream = [IO.FileStream]::new($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
}
$json
