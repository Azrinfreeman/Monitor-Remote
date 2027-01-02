# Project state

Saved: 2027-01-02 (Asia/Kuala_Lumpur)
Project: Monitor Remote
Repository: https://github.com/Azrinfreeman/Monitor-Remote
Visibility: current GitHub repository settings are authoritative
Default branch: main

## Phone microphone and launcher recovery (2027-01-02)

The source build supports [iPhone audio on B1](PHONE_MICROPHONE_PLAN.md) and [management connection recovery](PERSISTENT_CONNECTION_AND_SECURITY_PLAN.md). The user confirmed basic microphone operation on iPhone Safari. See [validation](VALIDATION.md) for the simulated timeout checks and remaining hardware tests.

## Persistent phone sessions and security hardening — 2026-12-24

Implemented [PERSISTENT_CONNECTION_AND_SECURITY_PLAN.md](PERSISTENT_CONNECTION_AND_SECURITY_PLAN.md):

- **Persistent authorization (in memory by default):** `PairingState.cs` keeps sessions valid without 12h/2h expiry until logout, per-device revoke, revoke-all/renew, or server restart. No raw bearer tokens are written to disk. Toggle **Keep paired phones signed in (no timeout)** off under **Advanced** (or set `MONITOR_PERSISTENT_SESSIONS=0`) to force finite lifetimes immediately.
- **Security & transport:** `Program.cs` omits `Max-Age`/`Expires` for persistent cookies while keeping `HttpOnly`, `SameSite=Strict`, `Path=/`, and `Secure` under HTTPS, and refuses non-LAN plain HTTP via `PairingState.RequestAllowed`. `ManagementReply`/`SessionView` expose `PersistentSessions`, `LastSeen`, and `Persistent` without leaking tokens.
- **Reconnect supervisor:** `wwwroot/app.js` retries offline paired sessions with bounded exponential backoff (`2–30 s` + jitter), resets on reconnect, honors **Stop reconnecting**, cancels on logout/401, and never replays mutations.

Validation (2026-12-24): Debug/Release builds passed with 0 warnings/errors; 120 PC power checks, 86 remote/audio checks, 38 packaged launcher checks (`tests/persistent-session-launcher-results.txt`), `smoke.mjs`, `frontend.mjs`, `power.mjs`, `features.mjs`, and 58 `design-checks.mjs` assertions passed. Portable package: `artifacts/MonitorRemote-win-x64-20261224-020759-f8fffcfc/MonitorRemote.Desktop.exe`. Real HTTPS `Secure`-cookie verification, two-device overnight trial, and visual inspection remain pending.

## Display recovery, blank screen, and Wake-on-LAN (Tier 1) — 2026-12-23

Implemented Slices 1A, 1B, and 2 from [DISPLAY_RECOVERY_AND_PC_WAKE_IMPLEMENTATION.md](DISPLAY_RECOVERY_AND_PC_WAKE_IMPLEMENTATION.md) (user chose Both, Tier 1, Wired Ethernet). Slice 3 (`--wake-relay`) is deferred.

- **Multi-stage display wake and re-detect:** `Hardware.cs` upgrades `power wake` (`ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED`, `SC_MONITORPOWER -1`, zero-net `SendInput` nudge when unlocked, best-effort DDC/CI `VCP 0xD6 = 0x01`) and adds `power redetect` (`SetDisplayConfig`).
- **Blank screen (keep monitor awake):** `Displays/DisplayBlankService.cs` runs an `OwnedJob`-managed `--blank-worker` pure-black virtual-desktop overlay with local key/mouse/lock escape and atomic DDC/CI brightness recovery marker (`MONITOR_BLANK_MARKER`). Enforces mutual exclusion with remote viewing, unblanks before PC power transitions, and exposes `displayBlanked` / `display:unblank` in the WinUI launcher and tray.
- **Wake-on-LAN (Tier 1):** `Power/WakeOnLan.cs` (linked into `desktop/MonitorRemote.Desktop.csproj`) provides Magic Packet helpers, read-only Windows readiness checks (`GetPwrCapabilities`, `RegGetValueW` for `HiberbootEnabled`, `powercfg /devicequery`), `GET /api/pc-power/wol`, and `POST /api/pc-power/awake`. Phone UI caches only non-secret Wake Profile metadata, launches validated iPhone Shortcuts (`shortcuts://run-shortcut?name=...`), and runs bounded 45-second reconnect polling when returning to Safari.

Validation (2026-12-23): server, checks, and WinUI x64 Debug/Release builds passed with 0 warnings/errors; 120 PC power checks, 79 remote/audio checks, 29 packaged launcher checks (`tests/display-wol-launcher-results.txt`), `smoke.mjs`, `frontend.mjs`, `power.mjs`, `features.mjs`, and 58 `design-checks.mjs` assertions passed. Portable package: `artifacts/MonitorRemote-win-x64-20261223-213028-405d2429/MonitorRemote.Desktop.exe`. Physical monitor/WoL hardware trials and browser/WinUI visual checks remain pending.

## Windows installer v1.1.0 — 2026-11-03

Build the self-contained Windows x64 installer with `./build-installer.ps1 -Version 1.1.0` using .NET 10 and Inno Setup 6. The output is `artifacts/MonitorRemote-1.1.0-win-x64-Setup.exe`; generated payloads remain ignored. Distribution uses [GitHub Releases](https://github.com/Azrinfreeman/Monitor-Remote/releases/tag/v1.1.0) with the installer and `SHA256SUMS.txt` attached.

Release validation: the source/checks build and self-contained Release build passed with zero compiler warnings/errors; 94 power, 79 remote/audio and 29 packaged launcher checks passed. Frontend, power UI, 58 design assertions and demo API smoke checks passed. All 19 packaged web assets and the packaged README match source. Inno Setup 6.7.3 compiled the installer successfully. Installer SHA-256: `B94F1CDB7713C92C7DCCBAB55DC9273D302CB917BCD294FE1FD86C445E5BE3C1`.

The installer is unsigned. Install/upgrade/uninstall and clean-PC runtime acceptance were not exercised; physical PC power transitions and iPhone/native-window acceptance remain pending. No application installation, certificate trust change or real power action was performed to build this release.

## PC power implementation — 2026-11-03

PC shutdown, restart and sleep now have immediate, duration and date/time modes. The server owns one persistent task, default-off local permission, cancellation, explicit-revocation handling and paused restoration. The phone adds a fourth tab using existing styles; WinUI and tray controls expose local management. Native calls run only through owned workers; automated checks use fake execution and isolated storage.

See [the tutorial](tutorial/pc-power.md), [implementation notes](PC_POWER_IMPLEMENTATION.notes.md) and [dated validation](VALIDATION.md#pc-power-implementation--2026-11-03). Source builds and simulation checks pass. Physical shutdown/restart/sleep, iPhone Safari/VoiceOver and native-window visual acceptance remain manual; no real PC power action was issued during implementation. The older milestones below retain their historical dates and limitations.

## Portfolio documentation follow-up — 2026-10-05

The user selected another repository for conservative portfolio work while AgentDesk development continues. Monitor Remote is inspected in an isolated checkout; base commit `8c62208af59c0bf017751ac40ef2e730c555561b`, branch `docs/monitor-remote-portfolio-2026-10-05`.

README additions explain the product, implemented features, architecture, engineering choices, source setup and source map. The existing synthetic demo image is labeled as such. Package/run, touch/typing, audio, display and network instructions remain in the README because `package.ps1` copies it into the portable package without `docs`. Generated local artifacts are distinguished from source-clone contents. Historical test results retain their date and acceptance limits; no project license or download release is invented.

Documentation checks pass: 17 local links resolve, all four original command blocks and four detailed operating sections are preserved, packaged pairing/permission instructions and synthetic-check boundaries are retained, and the diff has no whitespace errors. Architecture claims were checked against the hosting, pairing, session, capture, audio and launcher source; the existing demo image was visually inspected. Historical application results are not rerun or relabeled as fresh results for this Markdown-only change.

Only README and this state note change. Application source, tests, dependency and packaging files and repository name are preserved. No real screen capture/input/audio change, firewall/startup change or release build is part of this pass. Required documentation work: none after final branch checks. Licensing and real-device acceptance remain separate decisions.

The user subsequently approved merging the documentation PR and making this repository public. The publication review inspected both reachable commits, 59 Git blobs and the extracted text of the 19-page developer-guide PDF; targeted credential patterns and personal-path/email checks found no candidates. The existing screenshot is synthetic and third-party notices remain intact. This review is not a full application security audit. Next delivery steps: merge the verified documentation PR, apply the authorized public visibility setting and confirm the result on GitHub. GitHub records the final merge/publication status; no AgentDesk work is included.

## Current milestone

The remote desktop and PC audio feature is implemented and packaged. Source, documentation, test fixtures and validation records are ready for version control. This workspace began without a Git repository; it now uses a local `main` branch. Git itself holds the current commit, remote and publication status.

## Implemented behavior

- Existing external-monitor brightness and all-display off/wake controls.
- Live JPEG viewing of one selected Windows display, including displays without brightness support.
- Touchpad/direct touch mouse movement, clicks, dragging, scrolling, zoom and fit controls.
- On-screen keys, shortcuts and committed native-phone-keyboard text entry with Unicode support.
- Default PC output volume/mute, explicit all-playback-device actions, and individual output/microphone endpoint controls where Windows supports them.
- Independent local viewing, input and audio permissions, disabled on each server launch/restart. Input requires viewing permission; audio does not require screen sharing.
- Authenticated frame/control WebSockets, single session ownership, frame freshness/revision validation, bounded input, heartbeat lease, revocation and held-input cleanup.
- Windows launcher/tray sharing status and Stop remote session controls.
- Failure/readback feedback and no automatic replay of mouse, text, volume, brightness or power commands after uncertain outcomes/reconnection.

This release uses reachable trusted-LAN HTTP/WebSockets. Access while away from home, encrypted gateways, PC sound streaming, login/unlock and per-application audio mixing are outside this milestone.

## Source and dependencies

- `Program.cs`, `PairingState.cs`, `LocalManagement.cs`, `ManagementProtocol.cs`: hosting, pairing, permissions and local management.
- `Hardware.cs`: existing isolated brightness/power workers.
- `Remote/`: display catalog/DPI, isolated persistent capture worker, input validation and session/stream lifecycle.
- `Audio/`: Windows Core Audio enumeration/interop, bounded MTA service, endpoint readback and protected audio routes.
- `desktop/`: Windows Forms launcher, tray, server/job ownership, QR and preferences.
- `wwwroot/`: plain HTML/CSS/JavaScript mobile controller with Displays, Desktop and Audio tabs.
- `tests/`: demo API, frontend behavior, remote/audio integration and packaged launcher checks.

Build: .NET 10 SDK, Windows x64. Last validated SDK: 10.0.400; runtimes: 10.0.11. JavaScript checks used Node.js 24.19.0. Packages: System.Drawing.Common 10.0.0, Microsoft.Win32.SystemEvents 10.0.0 and launcher QRCoder 1.8.0; notices are in THIRD_PARTY_NOTICES.md.

## Last validation

- Source/checks build and Windows x64 self-contained publish: passed, zero compiler warnings/errors.
- 42 remote/audio checks: passed against source and packaged server.
- 21 packaged launcher checks: passed; report in `tests/remote-launcher-check-results.txt`.
- `tests/smoke.mjs`, `tests/frontend.mjs` and `tests/features.mjs`: passed.
- Synthetic browser QA: portrait 390 × 844 and landscape 844 × 390; viewing, simulated click/key/text, navigation/Stop, audio readback and partial bulk results verified. No horizontal overflow or captured JavaScript errors.
- Read-only actual Windows audio discovery: 51 endpoints, 25 outputs, 26 inputs; 19 supported volume readback. No real volume/mute setting changed.
- All eight packaged web assets matched source hashes.

Automated tests used synthetic capture/input/audio. They did not capture the real desktop or inject real mouse/keyboard input. Temporary demo servers/tabs were closed and their ports released. No firewall/router or sign-in startup changes were made.

## Local package and preserved files

Latest feature package: `artifacts/MonitorRemote-win-x64-20261003-021911-a87ae824/MonitorRemote.Desktop.exe`.

The original `App` folder remains the older brightness/power package. Use the new artifact for these features. `.gitignore` excludes `App`, `artifacts`, `bin`, `obj` and `publish`; Git stores the source and records, while these generated packages remain available locally. Recreate a self-contained package with:

```powershell
powershell -ExecutionPolicy Bypass -File .\package.ps1
```

## Resume and verification

Read `docs/REMOTE_DESKTOP_IMPLEMENTATION.md` for the implemented design, `docs/VALIDATION.md` for detailed results/remaining acceptance, and README.md for usage. `docs/DEVELOPER_GUIDE.md` is updated for the new features. The previously generated developer-guide PDF predates this extension; use the Markdown guide as the current reference.

```powershell
dotnet build tests/MonitorRemote.Checks.csproj
node tests/smoke.mjs
node tests/frontend.mjs
node tests/features.mjs
dotnet tests/bin/Debug/net10.0/MonitorRemote.Checks.dll
```

For packaged checks, pass the absolute `server/MonitorRemote.exe` path as the remote/audio suite's argument. Set `MONITOR_CHECK_REPORT` before launching `MonitorRemote.Desktop.exe --check` for the launcher report.

Remaining manual acceptance: actual screen capture, iPhone Safari touch/native keyboard/accessibility, real mouse/typing behavior, mixed-DPI/hotplug, lock/UAC, Wi-Fi latency/recovery, real speaker/microphone level/mute changes, Windows external-volume/default changes, long-session resource use, GUI/tray rendering and forced launcher termination during capture. ARM64 and a PC without .NET installed are unvalidated. Executables are unsigned.
