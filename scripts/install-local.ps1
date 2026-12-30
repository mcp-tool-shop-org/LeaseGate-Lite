param(
    [string]$Version = "",
    [string]$Runtime = "win-x64",
    [string]$ZipPath = "",
    [switch]$EnableAutostart
)

$ErrorActionPreference = "Stop"

$installDir = Join-Path $env:LOCALAPPDATA "LeaseGateLite"
$tempExtract = $null
$sourceDir = $null

# Mode 1: Running directly from an extracted release archive folder containing sibling app/, daemon/, tray/
$siblingApp = Join-Path $PSScriptRoot "app"
$siblingDaemon = Join-Path $PSScriptRoot "daemon"
$siblingTray = Join-Path $PSScriptRoot "tray"

if ([string]::IsNullOrWhiteSpace($ZipPath) -and (Test-Path $siblingApp) -and (Test-Path $siblingDaemon) -and (Test-Path $siblingTray)) {
    $sourceDir = $PSScriptRoot
}
else {
    # Mode 2: Running from a repository checkout (<repo>/scripts/) or with an explicit -ZipPath
    $root = Split-Path -Parent $PSScriptRoot
    $distRoot = Join-Path $root "dist"
    $resolvedZip = $ZipPath

    if ([string]::IsNullOrWhiteSpace($resolvedZip)) {
        if ([string]::IsNullOrWhiteSpace($Version)) {
            $propsPath = Join-Path $root "Directory.Build.props"
            if (Test-Path $propsPath) {
                [xml]$propsXml = Get-Content -Path $propsPath -Raw
                $Version = ($propsXml.Project.PropertyGroup.Version | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1)
                if (-not [string]::IsNullOrWhiteSpace($Version)) {
                    $Version = $Version.Trim()
                }
            }
        }

        if (-not [string]::IsNullOrWhiteSpace($Version)) {
            $candidateZip = Join-Path $distRoot "LeaseGateLite-v$Version-$Runtime.zip"
            if (Test-Path $candidateZip) {
                $resolvedZip = $candidateZip
            }
        }

        if ([string]::IsNullOrWhiteSpace($resolvedZip) -and (Test-Path $distRoot)) {
            $latestZip = Get-ChildItem -Path $distRoot -Filter "LeaseGateLite-*-$Runtime.zip" -File |
                Sort-Object LastWriteTimeUtc -Descending |
                Select-Object -First 1
            if ($null -ne $latestZip) {
                $resolvedZip = $latestZip.FullName
            }
        }
    }

    if ([string]::IsNullOrWhiteSpace($resolvedZip) -or -not (Test-Path $resolvedZip)) {
        throw "Package not found. Run scripts/package.ps1 first, pass -ZipPath, or run install-local.ps1 from an extracted release folder."
    }

    $tempExtract = Join-Path $env:TEMP ("LeaseGateLite-install-" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tempExtract -Force | Out-Null
    Expand-Archive -Path $resolvedZip -DestinationPath $tempExtract -Force
    $sourceDir = $tempExtract
}

try {
    # Preserve runtime state (daemon.token, config, logs, diagnostics) across reinstalls
    if (-not (Test-Path $installDir)) {
        New-Item -ItemType Directory -Path $installDir -Force | Out-Null
    }

    foreach ($subDir in @("app", "daemon", "tray")) {
        $srcSubDir = Join-Path $sourceDir $subDir
        if (-not (Test-Path $srcSubDir)) {
            throw "Expected release folder '$subDir' not found in $sourceDir."
        }

        $targetSubDir = Join-Path $installDir $subDir
        if (Test-Path $targetSubDir) {
            Remove-Item $targetSubDir -Recurse -Force
        }

        Copy-Item $srcSubDir $targetSubDir -Recurse -Force
    }

    foreach ($docFile in @("WHAT_HAPPENS_NEXT.txt", "INSTALL.txt")) {
        $srcDoc = Join-Path $sourceDir $docFile
        if (Test-Path $srcDoc) {
            Copy-Item $srcDoc (Join-Path $installDir $docFile) -Force
        }
    }

    $daemonExe = Join-Path $installDir "daemon\LeaseGateLite.Daemon.exe"
    $appExe = Join-Path $installDir "app\LeaseGateLite.App.exe"
    $trayExe = Join-Path $installDir "tray\LeaseGateLite.Tray.exe"

    if (Test-Path $daemonExe) {
        Start-Process -FilePath $daemonExe -ArgumentList "--run --require-auth" -WindowStyle Hidden | Out-Null
    }

    if ($EnableAutostart -and (Test-Path $daemonExe)) {
        Start-Process -FilePath $daemonExe -ArgumentList "--install-autostart" -WindowStyle Hidden -Wait | Out-Null
    }

    if (Test-Path $trayExe) {
        Start-Process -FilePath $trayExe | Out-Null
    }

    if (Test-Path $appExe) {
        Start-Process -FilePath $appExe | Out-Null
    }

    Write-Host "Install complete. LeaseGate-Lite is now running with Balanced defaults and default-on loopback token auth."
    Write-Host "Open the Control Panel to adjust anything, or leave it as-is for smooth day-to-day use."
}
finally {
    if ($null -ne $tempExtract -and (Test-Path $tempExtract)) {
        Remove-Item $tempExtract -Recurse -Force -ErrorAction SilentlyContinue
    }
}
