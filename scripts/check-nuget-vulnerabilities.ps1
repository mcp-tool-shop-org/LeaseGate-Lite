param(
    [string[]]$Projects = @(
        "src/LeaseGateLite.Contracts/LeaseGateLite.Contracts.csproj",
        "src/LeaseGateLite.Daemon/LeaseGateLite.Daemon.csproj",
        "src/LeaseGateLite.Tray/LeaseGateLite.Tray.csproj",
        "tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj"
    )
)

$ErrorActionPreference = "Stop"

$findings = New-Object System.Collections.Generic.List[object]

foreach ($project in $Projects) {
    Write-Host "Scanning NuGet packages for vulnerabilities: $project"
    $rawLines = & dotnet list $project package --vulnerable --include-transitive --format json
    if ($LASTEXITCODE -ne 0) {
        Write-Error "dotnet list package failed for $project with exit code $LASTEXITCODE"
        exit 1
    }

    $rawText = ($rawLines | Out-String)
    $jsonStart = $rawText.IndexOf('{')
    if ($jsonStart -lt 0) {
        Write-Error "Unexpected non-JSON output from dotnet list package for ${project}: $rawText"
        exit 1
    }

    $report = $rawText.Substring($jsonStart) | ConvertFrom-Json
    foreach ($projEntry in @($report.projects)) {
        foreach ($fw in @($projEntry.frameworks)) {
            $allPackages = @()
            if ($null -ne $fw.topLevelPackages) { $allPackages += @($fw.topLevelPackages) }
            if ($null -ne $fw.transitivePackages) { $allPackages += @($fw.transitivePackages) }

            foreach ($pkg in $allPackages) {
                foreach ($vuln in @($pkg.vulnerabilities)) {
                    $findings.Add([pscustomobject]@{
                        Project = $project
                        Framework = $fw.framework
                        Package = $pkg.id
                        Version = $pkg.resolvedVersion
                        Severity = $vuln.severity
                        AdvisoryUrl = $vuln.advisoryurl
                    })
                }
            }
        }
    }
}

if ($findings.Count -gt 0) {
    Write-Host ""
    Write-Host "Vulnerable NuGet packages detected ($($findings.Count)):" -ForegroundColor Red
    foreach ($f in $findings) {
        Write-Host "  - [$($f.Severity)] $($f.Package) $($f.Version) in $($f.Project) ($($f.Framework)): $($f.AdvisoryUrl)" -ForegroundColor Red
    }
    exit 1
}

Write-Host "NuGet vulnerability scan passed with 0 advisories across $($Projects.Count) project(s)."
exit 0
