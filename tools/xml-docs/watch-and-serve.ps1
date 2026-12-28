param(
    [int]$Port = 8080
)

$ErrorActionPreference = 'Stop'
$generatorPath = Join-Path $PSScriptRoot 'generate-xml-docs.ps1'
$siteIndexPath = Join-Path $PSScriptRoot 'site\index.html'
$generator = $null

try {
    $generator = Start-Process `
        -FilePath 'powershell.exe' `
        -ArgumentList @(
            '-NoProfile',
            '-ExecutionPolicy', 'Bypass',
            '-File', "`"$generatorPath`"",
            '-Watch'
        ) `
        -WindowStyle Hidden `
        -PassThru

    Write-Host 'Generating documentation and starting code-change monitoring...'
    $deadline = (Get-Date).AddMinutes(5)
    while (-not (Test-Path $siteIndexPath)) {
        if ($generator.HasExited) {
            throw "Documentation generator exited with code $($generator.ExitCode)."
        }

        if ((Get-Date) -ge $deadline) {
            throw 'Timed out while waiting for the documentation site.'
        }

        Start-Sleep -Milliseconds 500
    }

    Push-Location $PSScriptRoot
    try {
        dotnet tool restore
        if ($LASTEXITCODE -ne 0) {
            throw 'DocFX tool restore failed.'
        }

        $url = "http://localhost:$Port"
        Start-Process $url
        Write-Host "Documentation: $url"
        Write-Host 'Code changes are monitored. Press Ctrl+C to stop.'
        dotnet tool run docfx serve site --port $Port
    }
    finally {
        Pop-Location
    }
}
finally {
    if ($null -ne $generator -and -not $generator.HasExited) {
        Stop-Process -Id $generator.Id -Force
    }
}
