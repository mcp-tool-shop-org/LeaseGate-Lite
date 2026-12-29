# Security Policy

## Supported Versions

| Version | Supported |
|---------|-----------|
| 1.0.x   | Yes       |

## Reporting a Vulnerability

Email: **64996768+mcp-tool-shop@users.noreply.github.com**

Alternatively, use [GitHub's private vulnerability reporting](https://github.com/mcp-tool-shop-org/LeaseGate-Lite/security/advisories/new).

Include:
- Description of the vulnerability
- Steps to reproduce
- Version affected
- Potential impact

### Response timeline

| Action | Target |
|--------|--------|
| Acknowledge report | 48 hours |
| Assess severity | 7 days |
| Release fix | 90 days |

## Scope

LeaseGate Lite is a **local-first** MAUI desktop app and daemon for throttling AI workloads.

- **Data touched:** Local daemon config, system metrics (CPU%, RAM%), throttling state, event logs
- **Data NOT touched:** No cloud sync. No telemetry. No analytics. No user data collection
- **Network:** Daemon listens on `localhost:5177` only — no external network access
- **No secrets handling** — does not read, store, or transmit credentials
- **No telemetry** is collected or sent

### Known Security Considerations

- The daemon listens on `localhost:5177` with **token authentication enabled by default**. On first run, a random 256-bit token is generated and written to `%LOCALAPPDATA%\LeaseGateLite\daemon.token` with owner-only Windows NTFS ACLs (inheritance disabled). All API clients (including the MAUI app, tray companion, and scripts) must pass `X-Auth-Token`, which the daemon verifies using constant-time byte comparison (`CryptographicOperations.FixedTimeEquals`). The `--require-auth` flag is retained as a backwards-compatible no-op.
- Host headers are restricted to loopback (`localhost`, `127.0.0.1`, `[::1]`) to mitigate DNS rebinding (non-loopback `Host` headers receive HTTP 400). Requests carrying browser cross-origin headers (`Origin`, `Referer`, or `Sec-Fetch-Site`) are rejected with HTTP 403.
- Simulation endpoints (`/simulate/pressure`, `/simulate/flood`) are **disabled by default**. Enable with `--enable-simulation` or by running in Development mode.
- Diagnostics exports redact prompt text (including multiline prompts) and, by default (`includePaths=false`), redact local/UNC file paths across events and status snapshots (`configFilePath` and `degradedReason`). Review exports before sharing.
- Crash logs are written to `%LOCALAPPDATA%\LeaseGateLite\logs` with owner-only Windows ACLs, sensitive-data redaction, size-capped single-file `.old` rotation, and first-chance exception logging disabled in Release builds unless `LEASEGATE_ENABLE_FIRST_CHANCE_LOG=1` is set.
- Event log files are rotated at 5 MB to prevent unbounded disk growth.
