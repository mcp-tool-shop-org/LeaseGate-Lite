# LeaseGate-Lite Usability Checklist (v0.1.0 Gate)

This checklist is a **pass/fail release gate** for `v0.1.0`.
Do not tag the release unless every item is marked PASS.

## 1) First-run under 30 seconds
- [ ] PASS / [ ] FAIL — Fresh install opens to first-run banner immediately.
- [ ] PASS / [ ] FAIL — User can pick Quiet/Balanced/Performance in one click.
- [ ] PASS / [ ] FAIL — Optional toggles (`Keep UI responsive`, `Start on login`) are visible and understandable.
- [ ] PASS / [ ] FAIL — `Complete setup` applies a safe configuration in <30 seconds.
- [ ] PASS / [ ] FAIL — Banner collapses into `Setup complete` chip and does not reappear on restart.

## 2) Controls are self-explanatory
- [ ] PASS / [ ] FAIL — Every control has a one-line explanation in UI.
- [ ] PASS / [ ] FAIL — Every major control has an impact hint/example.
- [ ] PASS / [ ] FAIL — Impact preview updates live before clicking Apply.
- [ ] PASS / [ ] FAIL — Recommended ranges are visually indicated where tuning is most critical.

## 3) Human-readable behavior
- [ ] PASS / [ ] FAIL — Clamp/queue reasons are shown in plain language (not enum-only text).
- [ ] PASS / [ ] FAIL — `What changed?` mini-feed shows last 3 decisions with timestamps.
- [ ] PASS / [ ] FAIL — Each mini-feed item has one-click navigation to related controls.

## 4) Safety and recovery UX
- [ ] PASS / [ ] FAIL — Every error message includes a recovery suggestion.
- [ ] PASS / [ ] FAIL — Destructive action (`Exit daemon`) requires confirmation.
- [ ] PASS / [ ] FAIL — Disabled states explain *why* (e.g., daemon not running).
- [ ] PASS / [ ] FAIL — If daemon restarts/unreachable, UI reconnects and stays responsive.

## 5) Notification quality
- [ ] PASS / [ ] FAIL — Tray notifications are opt-in by default.
- [ ] PASS / [ ] FAIL — Notifications are rate-limited (no spam under load).
- [ ] PASS / [ ] FAIL — Notification language is calm and actionable.

## 6) Demo scenarios
Run each script in `scripts/` and record outcome:
- [ ] PASS / [ ] FAIL — `demo-laptop-mode.ps1`
- [ ] PASS / [ ] FAIL — `demo-high-load-recovery.ps1`
- [ ] PASS / [ ] FAIL — `demo-app-profile-override.ps1`

## 7) Release capture assets
- [ ] PASS / [ ] FAIL — Screenshots captured per `RELEASE_CAPTURE_GUIDE.md`
- [ ] PASS / [ ] FAIL — Changelog includes usability highlights and known limitations.

## 8) WCAG 2.2 AA Accessibility
- [ ] PASS / [ ] FAIL — Screen-reader live announcements fire on daemon connection errors/recovery, heat/clamp transitions, pending draft changes, and apply confirmations (deduplicated, without moving focus).
- [ ] PASS / [ ] FAIL — Keyboard navigation covers all interactive controls with logical heading levels (`Level1`–`Level3`), visible `Focused` indicators in Light and Dark themes, and focus transfer on checklist/decision jumps and first-run completion.
- [ ] PASS / [ ] FAIL — Color contrast meets WCAG 2.2 AA in both Light and Dark themes (status heat state conveyed by both color and text label, compliant slider/switch/placeholder/range-bar tokens, and compliant Astro handbook emerald light/dark palettes).
- [ ] PASS / [ ] FAIL — Reduced motion (`leasegatelite.reduceMotion`) suppresses non-essential heat-badge, card fade, and jump highlight animations.
- [ ] PASS / [ ] FAIL — Interactive touch/click targets (including inline `"?"` help buttons, `Slider`, and `Switch` controls) meet at least 44×44 logical size without clipping.
- [ ] PASS / [ ] FAIL — Toast timing (WCAG 2.2 SC 2.2.1): `ApplyToast` confirmation persists in `ConfigStatusLabel`, provides a manual Dismiss button, and uses an adjustable non-blocking display duration.

---

## Sign-off
- Tester:
- Date:
- Build/commit:
- Decision: [ ] RELEASE BLOCKED  [ ] RELEASE READY

---

## Draft Results (2026-02-12)
- Tester: GitHub Copilot (scripted dry-run)
- Build/commit: `e24afb4` + local fixes for daemon startup/event signaling and pressure-mode demo compatibility
- Decision: RELEASE BLOCKED (full checklist still requires manual UX capture/sign-off)

### Script outcomes
- `scripts/demo-laptop-mode.ps1`: PASS
	- Observed: preset apply succeeded; effective concurrency reported; script completed.
- `scripts/demo-high-load-recovery.ps1`: PASS
	- Observed: pressure mode set to `Spiky` and `Normal` successfully; load/recovery status returned.
- `scripts/demo-app-profile-override.ps1`: PASS
	- Observed: app override created and flood simulation applied; status/queue metrics returned.

### Notes
- Script-level gate is now green; complete remaining manual checklist items (screenshots, UX pass/fail review, sign-off) before tagging `v0.1.0`.
