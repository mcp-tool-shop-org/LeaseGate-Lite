# Contributing to LeaseGate-Lite

Thank you for your interest in contributing to LeaseGate-Lite!

## Code of Conduct

- Be respectful, constructive, and assume good intent.
- Keep technical feedback focused on code quality, safety, and user impact.

## Reporting Bugs & Suggesting Features

1. Search existing issues to avoid duplicates.
2. Use the repository issue templates (`.github/ISSUE_TEMPLATE/bug_report.md` and `feature_request.md`).
3. Include reproduction steps, expected vs. actual behavior, `.NET` / Windows version, and redacted diagnostics when reporting a bug.

For security vulnerabilities, **do not** open a public issue. Follow [SECURITY.md](SECURITY.md).

## Development Setup

### Prerequisites

- [.NET 10.0 SDK](https://dotnet.microsoft.com/)
- Windows 10/11 (for daemon Windows metrics, tray app, and MAUI Windows target)
- Node.js 22+ (only if editing `site/`)

### Build & Test

```powershell
# Restore with locked dependencies
dotnet restore src/LeaseGateLite.Contracts/LeaseGateLite.Contracts.csproj --locked-mode
dotnet restore src/LeaseGateLite.Daemon/LeaseGateLite.Daemon.csproj --locked-mode
dotnet restore tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj --locked-mode

# Build in Release with strict warnings
dotnet build tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj --no-restore --configuration Release -warnaserror

# Run xUnit + FsCheck property-based fuzz tests
dotnet test tests/LeaseGateLite.Tests/LeaseGateLite.Tests.csproj --no-build --configuration Release
```

If you modify project structure or boundaries, verify the Atlas map:

```powershell
npx --yes @dogfood-lab/atlas@1.28.0 check
```

## Project Layout

```text
LeaseGate-Lite/
├── src/
│   ├── LeaseGateLite.Contracts/   # Shared DTOs and enums
│   ├── LeaseGateLite.Daemon/      # Local HTTP daemon (localhost:5177)
│   ├── LeaseGateLite.App/         # One-tab .NET MAUI control panel
│   └── LeaseGateLite.Tray/        # Windows system tray companion
├── tests/
│   └── LeaseGateLite.Tests/       # xUnit unit tests + FsCheck property fuzz tests
└── site/                          # Astro + Starlight landing page and handbook
```

## Pull Request Process

1. Fork the repository and create a topic branch from `main`.
2. Keep changes focused and add or update unit and property-based tests for any behavior or validation changes.
3. Ensure `dotnet build --configuration Release -warnaserror`, `dotnet test --configuration Release`, and `dotnet list package --vulnerable` pass cleanly with zero warnings or vulnerabilities.
4. Keep commits clear and concise (e.g., `fix(daemon): clamp metric bounds`, `test(fuzz): add concurrency invariants`).
5. Never commit secrets, tokens, local paths, or unredacted diagnostics.

## License

By contributing, you agree that your contributions will be licensed under the MIT License in [LICENSE](LICENSE).
