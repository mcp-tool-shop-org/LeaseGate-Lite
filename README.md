<p align="center">
  <a href="README.ja.md">日本語</a> | <a href="README.zh.md">中文</a> | <a href="README.es.md">Español</a> | <a href="README.fr.md">Français</a> | <a href="README.hi.md">हिन्दी</a> | <a href="README.it.md">Italiano</a> | <a href="README.pt-BR.md">Português (BR)</a>
</p>

<p align="center">
  <img src="https://raw.githubusercontent.com/mcp-tool-shop-org/brand/main/logos/LeaseGate-Lite/readme.jpg" width="500">
</p>

<p align="center">
  <a href="https://github.com/mcp-tool-shop-org/LeaseGate-Lite/actions/workflows/ci.yml"><img src="https://github.com/mcp-tool-shop-org/LeaseGate-Lite/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10.0-512BD4" alt=".NET 10"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/mcp-tool-shop-org/LeaseGate-Lite" alt="License: MIT"></a>
  <a href="https://mcp-tool-shop-org.github.io/LeaseGate-Lite/"><img src="https://img.shields.io/badge/Landing_Page-live-blue" alt="Landing Page"></a>
  <a href="https://scorecard.dev/viewer/?uri=github.com/mcp-tool-shop-org/LeaseGate-Lite"><img src="https://api.scorecard.dev/projects/github.com/mcp-tool-shop-org/LeaseGate-Lite/badge" alt="OpenSSF Scorecard"></a>
  <a href="https://www.bestpractices.dev/projects/17808"><img src="https://www.bestpractices.dev/projects/17808/badge" alt="OpenSSF Best Practices"></a>
</p>

A one-tab MAUI control surface and local daemon for throttling AI workloads on Windows — smoother calls, less stutter, fewer thermal spikes.

Keeps LeaseGate's operational feel (explicit control, bounded execution, deterministic reasons, observable status) but trims to home-PC scope.

## Projects

| Project | Description |
|---------|-------------|
| `src/LeaseGateLite.Contracts` | Shared DTOs and enums |
| `src/LeaseGateLite.Daemon` | Local API daemon on `localhost:5177` with real Windows system metrics |
| `src/LeaseGateLite.App` | One-tab MAUI control panel (Windows/Android/iOS/macCatalyst) |
| `src/LeaseGateLite.Tray` | Windows system tray companion |
| `tests/LeaseGateLite.Tests` | 195 xUnit tests (config validation, simulation, diagnostics, redaction) |

## Run

1) Start daemon:

```powershell
dotnet run --project src/LeaseGateLite.Daemon
```

2) Start MAUI app (Windows):

```powershell
dotnet build src/LeaseGateLite.App -f net10.0-windows10.0.19041.0
dotnet run --project src/LeaseGateLite.App -f net10.0-windows10.0.19041.0
```

## One-click packaging and install (Windows)

Download the latest portable zip (`LeaseGateLite-v<Version>-win-x64.zip`) and `.sha256` checksum from [GitHub Releases](https://github.com/mcp-tool-shop-org/LeaseGate-Lite/releases), extract the archive, and run the bundled `install-local.ps1`:

```powershell
powershell -ExecutionPolicy Bypass -File .\install-local.ps1 -EnableAutostart
```

Or build and install locally from source (defaults to `<Version>` in `Directory.Build.props`):

```powershell
powershell -ExecutionPolicy Bypass -File scripts/package.ps1
powershell -ExecutionPolicy Bypass -File scripts/install-local.ps1 -EnableAutostart
```

Post-install behavior:
- Daemon runs immediately and can be configured to start on login.
- Control panel launches and connects automatically.
- Balanced is the default preset; laptop-like hardware gets a Quiet recommendation in first-run setup (never forced).

## Daemon endpoints

| Method | Path | Description |
|--------|------|-------------|
| `GET` | `/status` | Live `StatusSnapshot` (CPU%, RAM%, queue depth, heat state) |
| `GET` | `/config` | Current config |
| `GET` | `/config/defaults` | Default config values |
| `POST` | `/config` | Apply config |
| `POST` | `/config/reset` | Reset defaults |
| `POST` | `/service/start` | Start daemon |
| `POST` | `/service/stop` | Stop daemon |
| `POST` | `/service/restart` | Restart daemon |
| `POST` | `/service/pause-background` | Pause/resume background work |
| `POST` | `/service/exit` | Graceful daemon shutdown |
| `GET` | `/autostart/status` | Autostart toggle status |
| `POST` | `/autostart` | Enable/disable autostart |
| `GET` | `/notifications` | Notification settings |
| `POST` | `/notifications` | Enable/disable notifications |
| `GET` | `/presets` | List all presets |
| `POST` | `/preset/preview` | Preview preset diff against current config |
| `POST` | `/preset/apply` | Apply a preset (Quiet/Balanced/Performance) |
| `GET` | `/profiles` | Per-app profile overrides |
| `POST` | `/profiles/apply` | Set per-app profile override |
| `POST` | `/diagnostics/export` | Export JSON diagnostic bundle |
| `GET` | `/diagnostics/preview` | Preview diagnostic export contents |
| `GET` | `/events/tail?n=200` | Event tail |
| `GET` | `/events/stream` | Async long-poll for new events since a given ID (`timeoutMs` clamped to 3500 ms) |
| `POST` | `/simulate/pressure` | Set pressure mode (requires `--enable-simulation`) |
| `POST` | `/simulate/flood` | Flood simulation (requires `--enable-simulation`) |

## One-tab layout

Single tab/page: **Control**

- **Header strip**: status dot, mode picker, endpoint, quick actions (Start, Stop, Apply, Export Diag)
- **Left column**: auditable checklist (jump to card)
- **Right column**: ordered control cards matching checklist sections

Each card includes: current value, short meaning, controls, effect preview, and a coverage footer.

## Audit checklist

| Section | Controls |
|---------|----------|
| **A) Service** | Connect, Start/Stop/Restart, version + uptime, config location, reset |
| **B) Live status** | Heat state (Calm/Warm/Spicy), active calls, queue depth, CPU%, RAM% |
| **C) Core throttling** | Max concurrency, interactive reserve, background cap, cooldown |
| **D) Adaptive tuning** | Soft/hard thresholds, recovery rate, smoothing |
| **E) Request shaping** | Max output/prompt clamp, overflow behavior, retry policy |
| **F) Rate limiting** | Requests/min, tokens/min, burst allowance |
| **G) Presets** | Quiet (laptop), Balanced, Performance (desktop) |
| **H) Diagnostics** | Export diagnostics, event tail, copy status summary |

## Notes

- Lite intentionally excludes heavy governance features (approvals, signing, receipts).
- The daemon reads real Windows system metrics (CPU via PerformanceCounter, RAM via GlobalMemoryStatusEx) and simulates queue pressure dynamics.
- Tests use a `FakeSystemMetrics` provider via dependency injection for deterministic, hardware-independent verification.

---

## Security & Data Scope

LeaseGate Lite is a **local-first** MAUI desktop app and daemon for throttling AI workloads.

- **Data accessed:** Local daemon config, system metrics (CPU%, RAM%), throttling state, event logs
- **Data NOT accessed:** No cloud sync. No telemetry. No analytics. No user data collection
- **Network:** Daemon listens on `localhost:5177` only, enforces loopback `Host` headers (`localhost`, `127.0.0.1`, `[::1]`), and rejects browser cross-origin headers (`Origin`, `Referer`, `Sec-Fetch-Site`)
- **Auth:** Token authentication is enabled by default — a random token is stored in `%LOCALAPPDATA%\LeaseGateLite\daemon.token` (owner-only Windows ACLs) and validated via `X-Auth-Token` in constant time (`--require-auth` is kept as a backwards-compatible no-op)
- **Simulation:** `/simulate/*` endpoints disabled by default; enable with `--enable-simulation`
- **No telemetry** is collected or sent

Full policy: [SECURITY.md](SECURITY.md)

---

## Scorecard

| Category | Score |
|----------|-------|
| A. Security | 10/10 |
| B. Error Handling | 10/10 |
| C. Operator Docs | 10/10 |
| D. Shipping Hygiene | 10/10 |
| E. Identity (soft) | 10/10 |
| **Overall** | **50/50** |

---

<p align="center">
  Built by <a href="https://mcp-tool-shop.github.io/">MCP Tool Shop</a>
</p>
