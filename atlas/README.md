# LeaseGate-Lite: how it works

Mapped at 2026-12-08 from commit c6229f8 by Atlas 1.28.0.

## What this is

9 parts, mostly C# (29 files), PowerShell (8), CSS (2), TypeScript (2), Astro (1) and JavaScript (1). Work enters through 3 doors; CI and Deploy site to GitHub Pages each reach 1 part, and CI is followed because a pull request goes through it. It deploys a site to GitHub Pages.

## What changed since 2026-12-05 (29fbfdb)

- OpenSSF Scorecard (.github/workflows/scorecard.yml) is a new door. It starts on a `branch_protection_rule` event; on a schedule (`19 14 * * 5`), Friday at 14:19 UTC; or by hand. It runs no file this map can see.
- 6 files added, 1 removed and 10 changed content, across 5 parts.

## What comes in

1. **CI.** On a pull request to main; on a push to main touching 8 paths; or by hand. Runs tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj.
2. **Deploy site to GitHub Pages.** On a push to main touching 2 paths; or by hand. Runs site/astro.config.mjs and site/src/.
3. **OpenSSF Scorecard.** On a `branch_protection_rule` event; on a schedule (`19 14 * * 5`), Friday at 14:19 UTC; or by hand. Runs no file this map can see.

## What happens through CI

1. The workflow runs tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj in tests.

## Who reads the results

CI writes nothing this map can see.

## The other doors

**Deploy site to GitHub Pages** runs site/astro.config.mjs and site/src/, and deploys the site.

**OpenSSF Scorecard** runs no file this map can see and uploads a SARIF report to code scanning.

## What breaks what

No part is imported by another part, and no part sits on the path of two doors.

LeaseGateLite.App, LeaseGateLite.Contracts, LeaseGateLite.Daemon, LeaseGateLite.Tray and scripts hold only C# and PowerShell files, which this map does not read, so what uses them cannot be seen.

## What tends to change together

No two source files changed together often enough to name.

Window: 180 days; a pair counts from 3 shared commits, since the window holds fewer than 30 qualifying commits.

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

- Statistics confidence is low: fewer than 30 qualifying commits in the window, and fewer than 25 source files reach 10 revisions.

Regenerate with `npx --yes @dogfood-lab/atlas map`.
