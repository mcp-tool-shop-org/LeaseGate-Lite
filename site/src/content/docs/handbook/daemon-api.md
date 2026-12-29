---
title: Daemon API
description: All REST endpoints on localhost:5177.
sidebar:
  order: 2
---

The LeaseGate-Lite daemon exposes a local REST API on `localhost:5177`. No external network access — all communication stays on the machine.

## Endpoints

| Method | Path | Description |
|--------|------|-------------|
| `GET` | `/status` | Live `StatusSnapshot` — CPU%, RAM%, queue depth, heat state |
| `GET` | `/config` | Current configuration |
| `GET` | `/config/defaults` | Default config values |
| `POST` | `/config` | Apply new configuration |
| `POST` | `/config/reset` | Reset to defaults |
| `POST` | `/service/start` | Start the daemon |
| `POST` | `/service/stop` | Stop the daemon |
| `POST` | `/service/restart` | Restart the daemon |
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
| `GET` | `/events/tail?n=200` | Event tail (last N events) |
| `GET` | `/events/stream` | Async long-poll for new events since a given ID (`timeoutMs` clamped to 3500 ms) |
| `POST` | `/simulate/pressure` | Set pressure mode (requires `--enable-simulation`) |
| `POST` | `/simulate/flood` | Flood simulation (requires `--enable-simulation`) |

## Status snapshot

The `GET /status` endpoint returns a `StatusSnapshot` object with:

- **CPU%** — current processor utilization
- **RAM%** — available memory percentage
- **Queue depth** — number of pending AI calls (interactive + background)
- **Heat state** — one of `Calm`, `Warm`, or `Spicy`
- **Effective concurrency** — current throttled concurrency limit
- **Throttle reason** — why throttling is active (CPU pressure, memory pressure, cooldown, rate limit, manual clamp)

The daemon reads real Windows system metrics using `PerformanceCounter` (CPU) and `GlobalMemoryStatusEx` (RAM), then simulates queue pressure dynamics for the throttling engine.

## Configuration lifecycle

1. `GET /config` — read current settings
2. Modify values (concurrency, thresholds, rate limits, etc.)
3. `POST /config` — apply changes (takes effect immediately)
4. `POST /config/reset` — restore factory defaults at any time

## Client registration headers

Every request can include optional headers for client tracking:

| Header | Purpose |
|--------|---------|
| `X-Client-AppId` | Application identifier (used for per-app profiles) |
| `X-Process-Name` | Process name of the calling application |
| `X-Client-Signature` | Client signature for identification |

The daemon tracks recently seen clients and uses the `ClientAppId` to apply per-app profile overrides. See [Configuration](/LeaseGate-Lite/handbook/configuration/) for per-app profile details.

## CLI flags

The daemon accepts several flags:

| Flag | Description |
|------|-------------|
| `--require-auth` | Backwards-compatible no-op (token authentication via `X-Auth-Token` is enabled by default) |
| `--enable-simulation` | Enable `/simulate/*` endpoints |
| `--install-autostart` | Register the daemon to start on login |
| `--uninstall-autostart` | Remove the autostart registration |
| `--status` | Print daemon status and exit |
| `--run` | Standard run mode |

## Security

The daemon listens on `localhost:5177` with **token authentication enabled by default**. On first run, a random 256-bit token is generated and saved to `%LOCALAPPDATA%\LeaseGateLite\daemon.token` with owner-only Windows NTFS ACLs (inheritance disabled). Every API request must pass the token via the `X-Auth-Token` header, validated in constant time (`CryptographicOperations.FixedTimeEquals`). The `--require-auth` CLI flag is still accepted as a backwards-compatible no-op.

Additional local boundary protections:
- **Loopback `Host` filtering:** `AllowedHosts` is restricted to `localhost;127.0.0.1;[::1]` and non-loopback `Host` headers are rejected with HTTP `400`.
- **Browser cross-origin rejection:** Any request carrying a non-empty `Origin`, `Referer`, or `Sec-Fetch-Site` header is rejected with HTTP `403`.
- **Client auto-auth:** Both the MAUI control panel and Windows tray companion automatically attach `X-Auth-Token` from `%LOCALAPPDATA%\LeaseGateLite\daemon.token` and reload once on HTTP `401`.

Example PowerShell call:

```powershell
$token = (Get-Content "$env:LOCALAPPDATA\LeaseGateLite\daemon.token" -Raw).Trim()
Invoke-RestMethod -Uri "http://localhost:5177/status" -Headers @{ "X-Auth-Token" = $token }
```

Simulation endpoints (`/simulate/pressure` and `/simulate/flood`) are disabled by default. Enable them with `--enable-simulation` or by running in Development mode. Only one daemon instance can run at a time -- the daemon uses a named mutex (`Local\LeaseGateLite.Daemon.Singleton`) to enforce single-instance.

## Diagnostics

`POST /diagnostics/export` generates a JSON diagnostic bundle containing the current configuration, recent events, system metrics history, and throttling state. Useful for troubleshooting thermal issues or tuning thresholds.

The export respects two toggles:
- **includePaths** — when false (default), local/UNC file paths are redacted to `[PATH]` across events and status fields (`status.ConfigFilePath` is reduced to filename only and `status.DegradedReason` is sanitized)
- **includeVerbose** — when true, exports up to 1000 events and status samples instead of the default 250/120

Event logs are written asynchronously off the state lock and rotated at 5 MB on disk with one generation kept.
