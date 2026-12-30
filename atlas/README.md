# LeaseGate-Lite: how it works

Mapped at 2026-12-30 from commit 150a6ba by Atlas 1.28.0.

## What this is

9 parts, mostly C# (38 files), PowerShell (8), CSS (2), TypeScript (2), Astro (1) and JavaScript (1). Work enters through 3 doors; the busiest is CI, which reaches 4 parts. It deploys a site to GitHub Pages.

## What changed since 2026-12-08 (c6229f8)

- CI's push trigger now also names `.editorconfig`, `Directory.Build.props`, `scripts/**` and `site/**` and no longer names `site/astro.config.mjs`, `site/package-lock.json` and `site/package.json`.
- CI now also runs site/astro.config.mjs and site/src/.
- CI now also builds src/LeaseGateLite.App/LeaseGateLite.App.csproj and src/LeaseGateLite.Tray/LeaseGateLite.Tray.csproj.
- 9 files added and 38 changed content, across 9 parts.

## What comes in

1. **CI.** On a pull request to main; on a push to main touching 9 paths; or by hand. Runs site/astro.config.mjs, site/src/ and tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj; builds src/LeaseGateLite.App/LeaseGateLite.App.csproj and src/LeaseGateLite.Tray/LeaseGateLite.Tray.csproj.
2. **Deploy site to GitHub Pages.** On a push to main touching 2 paths; or by hand. Runs site/astro.config.mjs and site/src/.
3. **OpenSSF Scorecard.** On a `branch_protection_rule` event; on a schedule (`19 14 * * 5`), Friday at 14:19 UTC; or by hand. Runs no file this map can see.

## What happens through CI

1. The workflow runs site/astro.config.mjs and site/src/ in the site and tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj in tests; it builds src/LeaseGateLite.App/LeaseGateLite.App.csproj in LeaseGateLite.App and src/LeaseGateLite.Tray/LeaseGateLite.Tray.csproj in LeaseGateLite.Tray.

## Who reads the results

CI writes nothing this map can see.

## The other doors

**Deploy site to GitHub Pages** runs site/astro.config.mjs and site/src/, and deploys the site.

**OpenSSF Scorecard** runs no file this map can see and uploads a SARIF report to code scanning.

## What breaks what

- **the site** is imported by no other part and sits on the path of 2 doors.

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
