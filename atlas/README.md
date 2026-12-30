# LeaseGate-Lite: how it works

Mapped at 2026-12-30 from commit 5b96f81 by Atlas 1.28.0.

## What this is

9 parts, mostly C# (43 files), PowerShell (10), CSS (2), TypeScript (2), Astro (1) and JavaScript (1). Work enters through 4 doors; CI and Release each reach 5 parts, and CI is followed because a pull request goes through it. It deploys a site to GitHub Pages.

## What changed since 2026-12-30 (150a6ba)

- CI now also runs scripts/check-nuget-vulnerabilities.ps1.
- Release (.github/workflows/release.yml) is a new door. It starts when a tag matching `v*` is pushed; or by hand. It runs scripts/check-nuget-vulnerabilities.ps1, scripts/package.ps1 and tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj. It builds src/LeaseGateLite.Tray/LeaseGateLite.Tray.csproj. It checks Directory.Build.props and src/LeaseGateLite.App/LeaseGateLite.App.csproj.
- scripts/install-local.ps1 is now read by scripts/package.ps1.
- src/LeaseGateLite.Contracts/LeaseGateLite.Contracts.csproj is now also read by .github/workflows/release.yml.
- src/LeaseGateLite.Daemon/LeaseGateLite.Daemon.csproj is now also read by .github/workflows/release.yml.
- 12 files added, across 8 parts.

## What comes in

1. **CI.** On a pull request to main; on a push to main touching 9 paths; or by hand. Runs scripts/check-nuget-vulnerabilities.ps1, site/astro.config.mjs, site/src/ and 1 more; builds src/LeaseGateLite.App/LeaseGateLite.App.csproj and src/LeaseGateLite.Tray/LeaseGateLite.Tray.csproj.
2. **Release.** When a tag matching `v*` is pushed; or by hand. Runs scripts/check-nuget-vulnerabilities.ps1, scripts/package.ps1 and tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj; builds src/LeaseGateLite.Tray/LeaseGateLite.Tray.csproj; checks Directory.Build.props and src/LeaseGateLite.App/LeaseGateLite.App.csproj.
3. **Deploy site to GitHub Pages.** On a push to main touching 2 paths; or by hand. Runs site/astro.config.mjs and site/src/.
4. **OpenSSF Scorecard.** On a `branch_protection_rule` event; on a schedule (`19 14 * * 5`), Friday at 14:19 UTC; or by hand. Runs no file this map can see.

## What happens through CI

1. The workflow runs scripts/check-nuget-vulnerabilities.ps1 in scripts, site/astro.config.mjs and site/src/ in the site, and tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj in tests; it builds src/LeaseGateLite.App/LeaseGateLite.App.csproj in LeaseGateLite.App and src/LeaseGateLite.Tray/LeaseGateLite.Tray.csproj in LeaseGateLite.Tray.

## Who reads the results

CI writes nothing this map can see.

## The other doors

**Release** runs scripts/check-nuget-vulnerabilities.ps1, scripts/package.ps1 and tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj, builds src/LeaseGateLite.Tray/LeaseGateLite.Tray.csproj, checks Directory.Build.props and src/LeaseGateLite.App/LeaseGateLite.App.csproj, creates a GitHub release, and uploads files to the release.

**Deploy site to GitHub Pages** runs site/astro.config.mjs and site/src/, and deploys the site.

**OpenSSF Scorecard** runs no file this map can see and uploads a SARIF report to code scanning.

## What breaks what

- **LeaseGateLite.App** is imported by no other part and sits on the path of 2 doors.
- **LeaseGateLite.Tray** is imported by no other part and sits on the path of 2 doors.
- **scripts** is imported by no other part and sits on the path of 2 doors.
- **the site** is imported by no other part and sits on the path of 2 doors.
- **tests** is imported by no other part and sits on the path of 2 doors.

LeaseGateLite.App, LeaseGateLite.Contracts, LeaseGateLite.Daemon, LeaseGateLite.Tray and scripts hold only C# and PowerShell files, which this map does not read, so what uses them cannot be seen.

## What tends to change together

No two source files changed together often enough to name.

Window: 180 days; a pair counts from 3 shared commits, since 0 source files reach 10 revisions; the floor rises to 10 when 25 do.

## What no test touches

LeaseGateLite.App, LeaseGateLite.Contracts, LeaseGateLite.Daemon, LeaseGateLite.Tray and scripts hold only C# and PowerShell files, which this map does not read, so whether a test touches them cannot be seen.

## Written but never read

No place this map can see is written, so none goes unread.

## Helpers that look duplicated

No two parts export a helper that looks alike.

## Generated, never hand-edited

Nothing in this repository writes to a tracked place this map can see.

## Hand-authored

People write .github/, the repository root and site/. Nothing in this repository writes to them.

## Where to start

CI runs no code this map can follow, so there is no path of files to read in order.

## What this map cannot see

- Statistics confidence is low: fewer than 25 source files reach 10 revisions in the window.

Regenerate with `npx --yes @dogfood-lab/atlas map`.
