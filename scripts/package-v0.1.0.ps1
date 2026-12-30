param(
    [string]$Version = "",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

# Backward-compatible forwarding stub to scripts/package.ps1
$target = Join-Path $PSScriptRoot "package.ps1"
$forwardArgs = @{ Runtime = $Runtime }
if (-not [string]::IsNullOrWhiteSpace($Version)) {
    $forwardArgs["Version"] = $Version
}

& $target @forwardArgs
exit $LASTEXITCODE
