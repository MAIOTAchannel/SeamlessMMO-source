param(
    [switch]$SkipUnity,
    [switch]$SkipBackend,
    [switch]$IncludeEditor,
    [switch]$IncludeTests,
    [switch]$Watch,
    [int]$DebounceSeconds = 2
)

$ErrorActionPreference = 'Stop'

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$outputRoot = Join-Path $PSScriptRoot 'generated'
New-Item -ItemType Directory -Force -Path $outputRoot | Out-Null

$backendProjects = @(
    'backend\gateway\GatewayServer\GatewayServer.csproj',
    'backend\gateway\ZoneManagerServer\ZoneManagerServer.csproj'
)

$unityProjects = @(
    'unity\Seamless.Shared.csproj',
    'unity\Seamless.Server.csproj',
    'unity\Seamless.Client.csproj'
)

if ($IncludeEditor) {
    $unityProjects += 'unity\Seamless.Editor.csproj'
}

if ($IncludeTests) {
    $unityProjects += 'unity\Seamless.Tests.EditMode.csproj'
}

$projects = @()
if (-not $SkipBackend) {
    $projects += $backendProjects
}

if (-not $SkipUnity) {
    $projects += $unityProjects
}

if ($projects.Count -eq 0) {
    Write-Host 'No projects selected.'
    exit 0
}

function Invoke-XmlDocGeneration {
    foreach ($project in $projects) {
        $projectPath = Join-Path $repoRoot $project
        if (-not (Test-Path $projectPath)) {
            Write-Warning "Skipping missing project: $project"
            continue
        }

        $assemblyName = [IO.Path]::GetFileNameWithoutExtension($projectPath)
        $documentationFile = Join-Path $outputRoot "$assemblyName.xml"

        Write-Host "Generating XML docs: $project -> $documentationFile"
        dotnet build $projectPath `
            -nologo `
            -v:minimal `
            -p:GenerateDocumentationFile=true `
            -p:DocumentationFile="$documentationFile" `
            -p:NoWarn=1591

        if ($LASTEXITCODE -ne 0) {
            throw "XML documentation generation failed for $project"
        }
    }

    Write-Host "XML documentation files generated in $outputRoot"

    Push-Location $PSScriptRoot
    try {
        Write-Host 'Generating the unified HTML documentation site...'
        dotnet tool restore
        if ($LASTEXITCODE -ne 0) {
            throw 'DocFX tool restore failed.'
        }

        dotnet tool run docfx metadata docfx.json
        if ($LASTEXITCODE -ne 0) {
            throw 'DocFX metadata generation failed.'
        }

        $apiTocPath = Join-Path $PSScriptRoot 'api\toc.yml'
        $apiToc = [IO.File]::ReadAllText($apiTocPath)
        $apiToc = [Text.RegularExpressions.Regex]::Replace(
            $apiToc,
            '(?m)(^- uid: Global\r?\n  name:) [''"]{2}\r?$',
            '$1 Unity / Global'
        )
        [IO.File]::WriteAllText(
            $apiTocPath,
            $apiToc,
            (New-Object Text.UTF8Encoding($false))
        )

        dotnet tool run docfx build docfx.json
        if ($LASTEXITCODE -ne 0) {
            throw 'HTML documentation build failed.'
        }
    }
    finally {
        Pop-Location
    }

    Write-Host "HTML documentation site generated in $(Join-Path $PSScriptRoot 'site')"
}

function Test-IsWatchedPath {
    param([string]$Path)

    $extension = [IO.Path]::GetExtension($Path)
    return $extension -in @('.cs', '.csproj', '.asmdef')
}

if (-not $Watch) {
    Invoke-XmlDocGeneration
    exit 0
}

Invoke-XmlDocGeneration

$watchTargets = @()
if (-not $SkipBackend) {
    $watchTargets += [pscustomobject]@{ Path = Join-Path $repoRoot 'backend'; Recursive = $true }
}

if (-not $SkipUnity) {
    $watchTargets += [pscustomobject]@{ Path = Join-Path $repoRoot 'unity\Assets'; Recursive = $true }
    $watchTargets += [pscustomobject]@{ Path = Join-Path $repoRoot 'unity'; Recursive = $false }
}

$watchers = @()
$subscriptions = @()
$sourceIndex = 0

try {
    foreach ($target in $watchTargets) {
        if (-not (Test-Path $target.Path)) {
            continue
        }

        $watcher = New-Object IO.FileSystemWatcher
        $watcher.Path = (Resolve-Path $target.Path).Path
        $watcher.Filter = '*.*'
        $watcher.IncludeSubdirectories = $target.Recursive
        $watcher.NotifyFilter = [IO.NotifyFilters]'FileName, LastWrite, Size'
        $watcher.EnableRaisingEvents = $true
        $watchers += $watcher

        foreach ($eventName in @('Changed', 'Created', 'Deleted', 'Renamed')) {
            $sourceIndex++
            $subscriptions += Register-ObjectEvent `
                -InputObject $watcher `
                -EventName $eventName `
                -SourceIdentifier "XmlDocs.$sourceIndex"
        }

        Write-Host "Watching $($watcher.Path)$(if ($target.Recursive) { ' recursively' } else { '' })"
    }

    Write-Host 'Press Ctrl+C to stop watching.'

    $pending = $false
    $nextRunAt = Get-Date

    while ($true) {
        $event = Wait-Event -Timeout 1
        while ($event -ne $null) {
            $path = $event.SourceEventArgs.FullPath
            if (Test-IsWatchedPath $path) {
                $pending = $true
                $nextRunAt = (Get-Date).AddSeconds($DebounceSeconds)
                Write-Host "Change detected: $path"
            }

            Remove-Event -EventIdentifier $event.EventIdentifier
            $event = Get-Event | Select-Object -First 1
        }

        if ($pending -and (Get-Date) -ge $nextRunAt) {
            $pending = $false
            try {
                Invoke-XmlDocGeneration
            }
            catch {
                Write-Error $_
            }
        }
    }
}
finally {
    foreach ($subscription in $subscriptions) {
        Unregister-Event -SubscriptionId $subscription.Id -ErrorAction SilentlyContinue
    }

    foreach ($watcher in $watchers) {
        $watcher.EnableRaisingEvents = $false
        $watcher.Dispose()
    }
}
