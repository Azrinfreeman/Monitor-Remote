# Display Auto-Shutoff Recovery and Wake-from-Sleep Implementation Plan

Status: **Implemented (Slices 1A, 1B, and 2 — Tier 1, Wired Ethernet) on 2026-12-23. Automated simulated checks pass; physical hardware acceptance pending.**
Authoritative plan path: `docs/DISPLAY_RECOVERY_AND_PC_WAKE_IMPLEMENTATION.md`.
Baseline inspected: current checkout of `Monitor-Remote-main` (2026-12-23).

- Slice 1A (`Hardware.cs`, `Program.cs`, `wwwroot/index.html`, `wwwroot/app.js`): implemented.
- Slice 1B (`Displays/DisplayBlankService.cs`, `Remote/RemoteSessionManager.cs`, `ManagementProtocol.cs`, `LocalManagement.cs`, `desktop/MainWindow.xaml`, `desktop/MainWindow.xaml.cs`): implemented.
- Slice 2 (`Power/WakeOnLan.cs`, `desktop/MonitorRemote.Desktop.csproj`, `Program.cs`, `wwwroot/power.js`, `wwwroot/app.js`, `desktop/MainWindow.xaml`, `desktop/MainWindow.xaml.cs`): implemented.
- Slice 3 (`--wake-relay`): deferred per user choice (Tier 1).

This plan covers two user-requested features:

1. **Display auto-shutoff recovery and prevention:** recover monitors that enter deep standby after `Turn displays off`, and prevent monitors from hitting firmware auto power-off when left dark for long periods.
2. **Wake a sleeping PC from the phone:** wake a Windows PC after sleeping it with Monitor Remote's `Sleep` feature, while respecting real hardware, Windows, and iOS Safari limits.

Writing this plan does not edit any application code or tests.

## Contents

- [Hard hardware and browser limits](#hard-hardware-and-browser-limits)
- [Outcome and acceptance criteria](#outcome-and-acceptance-criteria)
- [Decisions and open user hinges](#decisions-and-open-user-hinges)
- [Approach and vertical slices](#approach-and-vertical-slices)
- [Affected files and contracts](#affected-files-and-contracts)
- [Boundaries](#boundaries)
- [Verification and acceptance](#verification-and-acceptance)
- [Documentation updates](#documentation-updates)
- [Recovery and safety](#recovery-and-safety)
- [Conditions, caveats, and risks](#conditions-caveats-and-risks)

---

## Hard hardware and browser limits

Both requests hit real physical or OS boundaries. This plan builds around those boundaries rather than hiding them.

### 1. Monitor auto-shutoff

When you tap **Turn displays off**, [`Hardware.cs`](../Hardware.cs) broadcasts `SC_MONITORPOWER = 2`, which stops the GPU video signal. Two different monitor behaviors happen if the signal stays off too long:

| Monitor state | Physical sign | Can Windows software wake it? | How this plan handles it |
| --- | --- | --- | --- |
| **DPMS standby / DisplayPort deep sleep** | Power LED stays amber/blinking, or DisplayPort drops Hot-Plug Detect (HPD) | **Often yes**, but `SetThreadExecutionState(ES_DISPLAY_REQUIRED)` alone frequently fails on Windows 10/11 | Upgrade **Wake displays** to a multi-stage wake (execution state + `SC_MONITORPOWER -1` + zero-net `SendInput` nudge + best-effort DDC/CI `VCP 0xD6 = 0x01`) plus an explicit **Force display re-detect** (`SetDisplayConfig`) |
| **Firmware Auto Power-Off / Eco Auto-Off** | Power LED turns completely off; main scaler and DDC/CI I2C/AUX receiver lose power (same as pressing the monitor power button) | **No** over standard HDMI or DisplayPort (PC GPUs do not support HDMI-CEC power-on) | Add **Blank screen (keep monitor awake)** mode (pure-black topmost overlay + optional DDC/CI dim to `0%` with automatic restore + `ES_DISPLAY_REQUIRED \| ES_CONTINUOUS`), so the GPU never cuts signal and the monitor never starts its auto-off countdown. Also document disabling "Auto Power Off / Deep Sleep" in the monitor OSD |

### 2. Waking a sleeping PC from a phone

| Constraint | Technical fact | Impact on design |
| --- | --- | --- |
| **PC server is suspended in Sleep** | In S3 sleep (and usually S0ix Modern Standby), CPU and ASP.NET Core are halted. The PC cannot serve web pages or receive HTTP requests. Only the NIC listens for a 102-byte Wake-on-LAN (WoL) UDP Magic Packet (`6 × 0xFF` + `16 × MAC`). | Monitor Remote on the sleeping PC cannot wake itself over HTTP. |
| **iPhone Safari cannot send UDP broadcasts** | WebKit blocks raw UDP sockets and LAN broadcast addresses (`255.255.255.255` or subnet broadcast). A plain webpage or PWA cannot send a WoL Magic Packet. | Waking from the phone requires either a local native sender (iOS Shortcut + free WoL utility app, or Android WoL app) on home Wi-Fi, **or** a second always-on LAN device running an authenticated HTTP-to-WoL relay. |
| **Unattended wake sleep timeout** | Windows treats a WoL wake as an unattended wake (`PBT_APMRESUMEAUTOMATIC`). Windows keeps the monitor off and returns the PC to sleep after **2 minutes** unless user activity or `ES_SYSTEM_REQUIRED \| ES_DISPLAY_REQUIRED` arrives. | Reconnecting from the phone and tapping **Wake displays** (or **Keep PC awake**) must clear the unattended sleep timer. |
| **Lock screen after wake** | Windows normally requires sign-in after waking from sleep. Per [`UNLOCK_SPIKE.md`](UNLOCK_SPIKE.md), Desktop viewing and mouse/keyboard control remain blocked while Windows is locked. | After waking the PC, Displays, Audio, and PC power work immediately; Desktop viewing still requires unlocking at the PC (unless the user disables sign-in-on-wake in Windows Settings, which reduces physical security). |
| **Ethernet vs Wi-Fi and BIOS** | Wired Ethernet WoL is reliable once enabled in BIOS/UEFI and Windows. Wi-Fi Wake-on-Wireless-LAN (WoWLAN) depends on chipset, driver, and router, and often fails. Windows user-mode apps cannot read or change BIOS settings. | Monitor Remote detects active NICs (ranking Ethernet first, warning on Wi-Fi), runs read-only Windows readiness checks, and shows exact manual BIOS/Windows steps. |

---

## Outcome and acceptance criteria

### Intended behavior

1. **Multi-stage display wake:** Tapping **Wake displays** unblanks any active blank overlay (restoring saved brightness), resets Windows' display and system idle timers (`ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED`), broadcasts `SC_MONITORPOWER = -1`, sends a zero-net-movement relative mouse nudge when the interactive desktop is active, and issues best-effort DDC/CI power-on (`VCP 0xD6 = 0x01`) to supported monitors.
2. **Explicit display re-detect:** An explicit **Re-detect displays** action runs multi-stage wake plus `SetDisplayConfig(..., SDC_APPLY | SDC_USE_DATABASE_CURRENT)` to re-probe DisplayPort monitors that dropped HPD in deep sleep, without disturbing multi-monitor window layouts during normal wakes.
3. **Blank screen (keep monitor awake):** A dedicated owned worker covers all monitors with a pure-black borderless topmost overlay, holds `ES_DISPLAY_REQUIRED | ES_CONTINUOUS` so Windows never cuts video signal, and optionally dims DDC/CI-capable monitors to `0%` while saving previous brightness in a crash-recovery marker. Any local key press, significant mouse movement (`> 12 px`), lock event, phone **Wake displays**, PC **Unblank displays**, or server stop/crash removes the overlay and restores brightness.
4. **PC Wake-on-LAN readiness and zero-hardware phone wake (Tier 1):** Monitor Remote discovers eligible NICs, builds a verified Wake Profile (MAC, directed subnet broadcast IP, UDP port `9`), runs read-only Windows WoL checks (sleep states, Fast Startup, `powercfg /devicequery wake_armed`), exposes the profile in the WinUI launcher and `GET /api/pc-power/wol`, caches the non-secret Wake Profile on the phone, supports launching a user-configured iPhone Shortcut (`shortcuts://run-shortcut?name=...`) or copying MAC/broadcast for a WoL app when offline/asleep, and polls bounded reconnect when returning to Safari.
5. **Optional always-on Wake Relay (Tier 2):** An optional `--wake-relay` mode in the same cross-platform .NET 10 executable runs on an always-on LAN/Tailscale host (Raspberry Pi, NAS, mini-PC, or second PC), serves an authenticated single-button **Wake PC** page for Safari, sends the 102-byte WoL Magic Packet only to a pre-configured target MAC/broadcast, checks target port reachability, and links directly into Monitor Remote once awake.

### Acceptance criteria

| Area | Criterion ("done" target) |
| --- | --- |
| Multi-stage wake | Simulated and unit checks pass; real wake executes all stages cleanly without failing when DDC/CI or interactive desktop is unavailable; backward-compatible `/api/displays/power` validation preserved. |
| Screen blanking | Owned `--blank-worker` starts behind a release gate under `OwnedJob`, blocks overlap with Remote Desktop viewing (`409`), restores brightness on unblank and crash recovery, unblanks before PC power transitions, and exits cleanly on local input or parent termination. |
| WoL profile and audit | Pure unit tests verify MAC parsing, 102-byte Magic Packet bytes, subnet broadcast math, and demo-mode isolation (no real host MAC leaked in `MONITOR_DEMO=1`). Read-only readiness check reports S3/S0ix, Fast Startup, and `wake_armed` without admin privileges. |
| Phone sleep recovery | Phone caches non-secret Wake Profile, renders offline "PC may be asleep" recovery controls, validates `shortcuts://` names and `http(s)://` relay URLs strictly, never weakens CSP `connect-src 'self'`, and runs bounded reconnect without replaying mutations. |
| Optional Wake Relay | `--wake-relay` rejects unauthenticated, cross-origin, rate-limited, or non-LAN requests; never accepts arbitrary MAC/IP targets from HTTP; sends verified 102-byte UDP payload in loopback tests; prevents SSRF by probing only its configured target host/port. |

---

## Decisions and open user hinges

### Decisions proposed as defaults

| Question | Proposed choice | Measured repo impact | Flips if |
| --- | --- | --- | --- |
| **Include Blank Screen mode alongside upgraded Wake?** | **Yes — implement both.** Multi-stage Wake fixes DPMS/DP deep sleep; Blank Screen prevents firmware Auto Power-Off. | +1 service (`Displays/DisplayBlankService.cs`), +1 worker branch in `Program.cs`, additive `displayBlanked` in status/pipe, 2 new display buttons in `index.html`/`app.js`. Zero new NuGet packages. | Your monitor's OSD lets you disable Auto Power-Off and you never want a black overlay keeping the backlight on — skip Slice 1B. |
| **Separate `redetect` from `wake`?** | **Yes.** Normal `wake` avoids `SetDisplayConfig` so everyday wakes do not flicker or shift multi-monitor windows; `redetect` is an explicit recovery button. | 1 additional allowed state value on `/api/displays/power`, 1 button in Displays pane. | You only use a single monitor and prefer every wake to force CCD re-probe. |
| **How does the phone send WoL without extra hardware?** | **Tier 1 (zero hardware):** Wake Profile + readiness check + iPhone Shortcut (`shortcuts://run-shortcut?name=...` with a free Shortcuts WoL helper such as *Actions* or *Wake Me Up*) / copyable MAC for any WoL app + bounded reconnect. | +1 shared file (`Power/WakeOnLan.cs`, linked into `desktop/MonitorRemote.Desktop.csproj`), +1 GET endpoint, compact WinUI WoL card, phone cache & offline recovery UI. Zero new NuGet packages; zero CSP changes. | You prefer a one-tap Safari button with no Shortcuts/WoL app and own an always-on LAN device (Pi/NAS/second PC) — prioritize Tier 2 (`--wake-relay`) right after Tier 1. |
| **How should the phone reach an optional Wake Relay?** | **Direct navigation to the relay's own URL** (bookmark/Home Screen icon or "Open Wake Relay" link from offline banner), not cross-origin `fetch()` from the PC page. | Preserves strict `connect-src 'self'` CSP in [`Program.cs:54`](../Program.cs#L54), avoids CORS/mixed-content failures, and works even when Safari was closed while the PC slept. | Never recommended to weaken CSP for cross-origin LAN fetch. |
| **Read Windows Fast Startup without adding NuGet packages?** | **Yes — P/Invoke `RegGetValueW` from `advapi32.dll`** (guarded by `OperatingSystem.IsWindows()`). | `MonitorRemote.csproj` targets `net10.0` (not `net10.0-windows`); P/Invoke avoids adding `Microsoft.Win32.Registry` and keeps Linux builds clean for `--wake-relay`. | Never needed unless more registry APIs are required later. |
| **Share WoL diagnostics with WinUI launcher over pipe or shared source?** | **Link `Power/WakeOnLan.cs` into `desktop/MonitorRemote.Desktop.csproj`** (matching `ManagementProtocol.cs` and `Infrastructure/OwnedJob.cs`). | Keeps `ManagementReply` well below the 4096-byte hard ceiling in [`ManagementProtocol.cs:20`](../ManagementProtocol.cs#L20) and avoids polling `powercfg` every 1 second in `MainWindow.Tick()`. | Only needed if launcher and server ever ran on different machines. |
| **Auto-run Windows admin setup for NIC WoL?** | **No — read-only audit plus copyable PowerShell command.** | Preserves the app's strict unprivileged, no-elevation security posture. | You explicitly request an elevated UAC helper button later. |

### Decisions recorded (2026-12-23)

1. **Monitor OSD vs Blank Screen:** User chose **Both** — implement multi-stage Wake + Re-detect (Slice 1A) AND **Blank screen (keep monitor awake)** (Slice 1B).
2. **Wake-from-sleep scope:** User chose **Tier 1** — zero extra hardware (Wake Profile + readiness audit + iPhone Shortcut / WoL app + bounded reconnect + `/api/pc-power/awake`). Slice 3 (`--wake-relay`) is deferred and not built in this pass.
3. **PC network link:** User confirmed **Wired Ethernet**.

---

## Approach and vertical slices

Build in four small, shippable vertical slices. Each slice compiles, passes automated checks, and delivers usable behavior on its own.

### Slice 1A — Multi-stage Display Wake and Explicit Re-detect

- Upgrade `Hardware.cs` (`--worker power wake`) to run:
  1. `SetThreadExecutionState(ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED)` (`0x00000003`, omitting `ES_CONTINUOUS`).
  2. `SendMessageTimeout(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, -1, SMTO_ABORTIFHUNG, 2000, ...)`.
  3. Zero-net-movement relative mouse nudge via `SendInput` (`dx=+1` then `dx=-1`, `MOUSEEVENTF_MOVE`) only when `DesktopDisplayCatalog.Interactive()` is true (failures non-fatal).
  4. Short `300 ms` settle delay, then best-effort DDC/CI `SetVCPFeature(handle, 0xD6, 0x01)` across enumerated physical monitors (failures per monitor are non-fatal).
- Add `state: "redetect"` on `POST /api/displays/power` (`--worker power redetect`): runs `SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_APPLY | SDC_USE_DATABASE_CURRENT)` followed by the multi-stage wake above.
- Preserve exact backward-compatible demo JSON shape for `off` and `wake` (note: [`tests/smoke.mjs:27`](../tests/smoke.mjs#L27) asserts exact `deepEqual` `{requested:true, confirmed:false, simulated:true}`), or return additive fields only on explicit opt-in/new actions so existing smoke tests stay green unless intentionally updated.
- Add a **Re-detect displays** row button in `wwwroot/index.html` and `wwwroot/app.js` under the Displays Power group, sharing the same `powerBusy` lock as `off` and `wake`.

### Slice 1B — Blank Screen (Keep Monitor Awake) Mode

- Create `Displays/DisplayBlankService.cs` (and owned worker entry `--blank-worker` in `Program.cs`):
  - Uses `Infrastructure/OwnedJob.cs` with a launch release gate (same ownership pattern as `WindowsPcPower.cs`).
  - Win32 borderless pure-black (`#000000`) topmost window spanning the full virtual desktop (`SM_XVIRTUALSCREEN..SM_CYVIRTUALSCREEN`), hidden cursor, refreshed on `WM_DISPLAYCHANGE`.
  - Holds `SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED)` while blanked and clears it with `ES_CONTINUOUS` on exit.
  - **Optional DDC/CI brightness dim (`dimBrightness`, default `true`):** reads supported monitor brightness, writes atomic recovery marker `%LocalAppData%\MonitorRemote\blank-brightness.json` (overridable via `MONITOR_BLANK_MARKER` for isolated tests), dims supported monitors to `0%`, and restores saved values on unblank, local dismiss, server stop, or next-launch `RecoverBrightness()` (mirroring `SoundStreamService.RecoverMute()`).
  - **Local safety escape:** any `WM_KEYDOWN`/`WM_SYSKEYDOWN`, mouse button press, mouse move `> 12 px` from anchor, session lock (`WTS_SESSION_LOCK`), or parent exit closes the overlay and triggers brightness restore.
  - In `MONITOR_DEMO=1` mode, simulates active blank state in-process without creating a real topmost overlay or touching monitors.
- Coordinate state across existing services:
  - `POST /api/displays/power` accepts `state: "blank"` (optional `dimBrightness: true|false`) and `state: "unblank"`; `state: "wake"` automatically unblanks first if blanked, then runs multi-stage wake.
  - `RemoteSessionManager`: block `blank` while remote viewing is active (`409`), and block starting remote viewing while blanked (`409`, message directs user to wake displays first).
  - `PcPowerService` prepare callback in `Program.cs`: unblank and restore brightness cleanly before dispatching `sleep`/`restart`/`shutdown`, so the PC never sleeps stuck at `0%` brightness.
  - Extend `/api/status` with `displayBlanked` and `ManagementReply` with `bool DisplayBlanked = false` + pipe command `display:unblank`.
  - Phone Displays pane: add **Blank screen (keep monitor awake)** button + short OSD tip; show clear active status `"Displays are blanked (monitor kept awake). Tap Wake displays to restore."`.
  - WinUI launcher and tray: show `"Displays blanked"` status and enable an **Unblank displays** action when blanked.

### Slice 2 — Windows WoL Diagnostics, Wake Profile, and Zero-Hardware Phone Wake (Tier 1)

- Create `Power/WakeOnLan.cs` (linked into both `MonitorRemote.csproj` and `desktop/MonitorRemote.Desktop.csproj`):
  - Pure utilities: `ParseMac`, `FormatMac`, `BuildMagicPacket` (102 bytes), `ComputeSubnetBroadcast`.
  - Network interface discovery: returns eligible up non-loopback IPv4 LAN adapters (`ethernet` first, `wifi` flagged with WoWLAN caveat), each with `name`, `description`, `type`, `mac`, `ipv4`, `subnetMask`, `broadcast`, `port: 9`.
  - Read-only Windows readiness audit (zero elevation):
    - Sleep capability flags via `GetPwrCapabilities` (`S3`, `ModernStandby` — reuses/shares struct layout from `WindowsPcPower.cs`).
    - Fast Startup state via P/Invoke `RegGetValueW` on `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power\HiberbootEnabled`.
    - NIC wake-armed status via read-only `powercfg /devicequery wake_armed` and `powercfg /devicequery wake_programmable` (2-second timeout, matched against `NetworkInterface.Description`, graceful `"unknown"` fallback).
    - Static manual checklist item for BIOS/UEFI ("Wake on LAN / Power On By PCI-E" enabled, ErP/EuP disabled).
  - Demo isolation: when `MONITOR_DEMO=1`, returns a deterministic synthetic Ethernet profile (`02:00:00:00:00:01`, `192.0.2.10`, broadcast `192.0.2.255`) and skips `powercfg` / host NIC enumeration so real MAC addresses never leak into tests.
  - Safe one-time setup helper string: generates a reviewable admin PowerShell snippet (`powercfg /deviceenablewake "<adapter>"` and `Enable-NetAdapterPowerManagement`) for the user to copy and run manually if their NIC is not yet wake-armed.
- Server API additions:
  - `GET /api/pc-power/wol`: authenticated endpoint returning the Wake Profile list, recommended adapter, readiness checks, and PC URL.
  - `POST /api/pc-power/awake`: authenticated endpoint that runs `SetThreadExecutionState(ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED)` (short-lived worker, demo-safe) so a phone reconnecting after an unattended WoL wake clears Windows' 2-minute unattended-sleep timeout.
  - Lock in `SetSuspendState(false, false, false)` (`disableWake: false`) in `Power/WindowsPcPower.cs` with an explicit comment and regression check.
- WinUI 3 launcher (`desktop/MainWindow.xaml`, `desktop/MainWindow.xaml.cs`):
  - Add a compact **Wake PC from sleep (Wake-on-LAN)** section inside the Advanced expander (or below PC power task) showing primary MAC, broadcast IP, readiness checklist badges, **Copy Wake Profile**, and **Copy Windows WoL command**.
- Phone UI (`wwwroot/index.html`, `wwwroot/app.js`, `wwwroot/power.js`, `wwwroot/shell.css`):
  - Fetch `/api/pc-power/wol` when PC power loads and cache the non-secret Wake Profile (`pcName`, `mac`, `broadcast`, `port`, `adapterType`, `updatedAt`) in `localStorage` under a dedicated key (`monitor-wol-profile`). Never store session tokens or pairing codes in `localStorage`.
  - Add a **Wake from sleep** card in the PC power pane showing:
    - Cached MAC, Subnet Broadcast IP, Port `9`, and adapter type/readiness note, with **Copy MAC** / **Copy broadcast** buttons.
    - **iPhone Shortcut name** input (saved in `localStorage`; validated against safe characters; builds `shortcuts://run-shortcut?name=<encoded>` only) + concise 3-step setup note (install a free Shortcuts WoL helper such as *Actions* or *Wake Me Up*, create a 1-step Wake Shortcut using the MAC/broadcast above, optionally add the Shortcut to the iPhone Home Screen so it works even when Safari is closed).
    - **Wake Relay URL** input (optional, for Tier 2; strictly validates `http://` or `https://` origin/path; saved in `localStorage`).
  - Add a **Sleep-aware Offline Recovery bar** in the header/offline state (shown when `connection === 'offline'` and a cached Wake Profile exists):
    - Shows **"PC unreachable — it may be asleep"** alongside `Reconnect`.
    - Offers **"Wake PC (Shortcut)"** (if Shortcut name set), **"Open Wake Relay"** (if Relay URL set), or **Copy MAC** for a WoL app.
    - When returning to the tab (`visibilitychange`) after tapping Wake Shortcut, runs a bounded auto-reconnect loop (every `2 s`, up to `45 s`, cancellable via **Stop waiting**) and calls `/api/pc-power/awake` once connected so Windows stays awake past the 2-minute unattended timeout.

### Slice 3 (Optional) — Built-in Always-On Wake Relay (`--wake-relay`, Tier 2)

Only implement if you want a one-tap Safari wake button (or away-from-home Tailscale wake) hosted on a second always-on device (Raspberry Pi, NAS, mini-PC, or always-on Windows/Linux host).

- Create `Power/WakeRelay.cs` invoked via `MonitorRemote --wake-relay` in `Program.cs`.
- Reads a local JSON config file (`%LocalAppData%\MonitorRemote\wake-relay.json` on Windows or `~/.config/monitor-remote/wake-relay.json` on Linux, overridable via `MONITOR_WAKE_RELAY_FILE`):
  - Pre-configured single target PC (`name`, `mac`, `broadcast`, `port`, `targetUrl`, `bindPort`).
  - Auth secret (generated on first run if absent, stored with restrictive file permissions; verified with `CryptographicOperations.FixedTimeEquals`; issues `HttpOnly`, `SameSite=Strict` session cookie with pairing/unlock rate limit of 5 attempts per 10 minutes).
- Routes:
  - `GET /`: Minimal CSP-protected mobile HTML/CSS page (no inline scripts/styles) showing target PC name, live reachability status, and one **Wake PC** button.
  - `POST /api/wake`: Requires authenticated session + same-origin + `X-Monitor-Request: 1`; rate-limited (max 5 wakes/minute); sends 3× 102-byte UDP Magic Packets (100 ms apart) to the **pre-configured** broadcast IP and port only (never reads MAC/IP from HTTP input); logs to audit log.
  - `GET /api/target/status`: Authenticated server-side bounded TCP connect check (`1 s` timeout) strictly against the pre-configured `targetUrl` host and port (no user-supplied URL, preventing SSRF).
- Reuse `PairingState.PeerAllowed` (private LAN by default; `MONITOR_ALLOW_REMOTE=1` + existing `TlsSettings` for Tailscale HTTPS).
- Add a **Copy Wake Relay config** button in the WinUI launcher that emits a pre-filled JSON template (without secrets) for the always-on host.

---

## Affected files and contracts

### Existing files to update

| File | Planned change |
| --- | --- |
| [`Program.cs`](../Program.cs) | Add `--blank-worker` and (Slice 3) `--wake-relay` entry branches; register `DisplayBlankService` and call `RecoverBrightness()` on startup; unblank in `PcPowerService` prepare hook; extend `/api/status` with `displayBlanked`; extend `/api/displays/power` with `blank`, `unblank`, `redetect`; map `/api/pc-power/wol` and `/api/pc-power/awake`. |
| [`Hardware.cs`](../Hardware.cs) | Upgrade `power wake` to multi-stage wake (`ES_DISPLAY_REQUIRED \| ES_SYSTEM_REQUIRED`, `SC_MONITORPOWER -1`, zero-net `SendInput`, best-effort DDC/CI `VCP 0xD6 = 0x01`); add `power redetect` (`SetDisplayConfig`); expose reusable DDC/CI brightness read/write helpers if shared with blanking. |
| [`Remote/RemoteSessionManager.cs`](../Remote/RemoteSessionManager.cs) | Enforce mutual exclusion between `DisplayBlankService` and active Remote Desktop viewing (`409` on conflict), matching `BeginPowerOff`. |
| [`ManagementProtocol.cs`](../ManagementProtocol.cs) | Add optional `bool DisplayBlanked = false` to `ManagementReply` (keeps protocol version 1 and stays well under the 4096-byte limit). |
| [`LocalManagement.cs`](../LocalManagement.cs) | Add `display:unblank` command and populate `DisplayBlanked` in replies. |
| [`desktop/MonitorRemote.Desktop.csproj`](../desktop/MonitorRemote.Desktop.csproj) | Link `../Power/WakeOnLan.cs` so the WinUI launcher shares WoL discovery/audit directly without bloating the management pipe. |
| [`desktop/MainWindow.xaml`](../desktop/MainWindow.xaml), [`desktop/MainWindow.xaml.cs`](../desktop/MainWindow.xaml.cs) | Add "Displays blanked" status + **Unblank displays** button/tray item; add compact **Wake PC from sleep (Wake-on-LAN)** readiness & copy section. |
| [`wwwroot/index.html`](../wwwroot/index.html), [`wwwroot/shell.css`](../wwwroot/shell.css) | Add **Blank screen (keep awake)** and **Re-detect displays** buttons in Displays pane; add **Wake from sleep** card in PC power pane; add sleep-aware offline recovery bar near `#retry-connection`. Keep zero inline styles/handlers and use `tokens.css` variables only so `tests/design-checks.mjs` stays green. |
| [`wwwroot/app.js`](../wwwroot/app.js) | Handle `blank`, `unblank`, `redetect`, `displayBlanked` state, and offline sleep-recovery/bounded auto-reconnect bar. Guard optional DOM IDs cleanly for existing tests. |
| [`wwwroot/power.js`](../wwwroot/power.js) | Load and cache non-secret Wake Profile from `/api/pc-power/wol`; manage Shortcut name / Relay URL settings in `localStorage` with strict scheme validation; surface sleep-wake controls and call `/api/pc-power/awake` after resume reconnect. |
| [`tests/smoke.mjs`](../tests/smoke.mjs), [`tests/frontend.mjs`](../tests/frontend.mjs), [`tests/power.mjs`](../tests/power.mjs), [`tests/PowerChecks.cs`](../tests/PowerChecks.cs), [`desktop/LauncherChecks.cs`](../desktop/LauncherChecks.cs) | Add isolated coverage for multi-stage wake/redetect, blank worker ownership/conflicts/marker recovery, WoL packet/broadcast/readiness, Shortcut/Relay URL validation, offline reconnect bounds, and (Slice 3) Wake Relay auth/rate-limit/UDP send. Ensure every fixture sets `MONITOR_BLANK_MARKER` (and `MONITOR_WAKE_RELAY_FILE`) to a temp path. |

### New files to add

| File | Slice | Responsibility |
| --- | --- | --- |
| `Displays/DisplayBlankService.cs` | 1B | Blank-screen lifecycle, `OwnedJob` worker orchestration, Win32 pure-black virtual-screen window, local input/lock escape, and crash-safe DDC/CI brightness marker recovery. |
| `Power/WakeOnLan.cs` | 2 | MAC parsing, 102-byte Magic Packet builder, subnet broadcast calculation, LAN NIC discovery, read-only Windows WoL audit (`GetPwrCapabilities`, `RegGetValueW`, `powercfg`), and demo profile. |
| `Power/WakeRelay.cs` | 3 (Optional) | Standalone authenticated HTTP-to-WoL relay mode (`--wake-relay`) for an always-on LAN/Tailscale host. |

No new NuGet packages or third-party dependencies are required. `THIRD_PARTY_NOTICES.md` remains unchanged.

---

## Boundaries

Explicitly out of scope for this plan:

- **Powering on a hard-powered-off monitor over HDMI/DisplayPort:** physically impossible without external hardware (USB HDMI-CEC adapter, networked smart monitor/TV API, or smart plug).
- **Building a native iOS/Android phone app:** Monitor Remote stays a plain browser controller with no native app store binary or $99/yr Apple Developer signing requirement.
- **Automatic BIOS/UEFI changes or UAC elevation:** the app stays unprivileged and never modifies BIOS settings, Windows Firewall rules, or NIC power registry keys automatically.
- **Unlocking the Windows Lock Screen after wake:** remains gated behind the separate security spike in [`docs/UNLOCK_SPIKE.md`](UNLOCK_SPIKE.md).
- **Waking from Hibernate/Shutdown with Fast Startup enabled:** Fast Startup (`HiberbootEnabled = 1`) commonly blocks WoL after full shutdown on Windows; this plan targets **Sleep (S3/S0ix)** and reports Fast Startup status as an explicit advisory.
- **Scheduled automatic PC wake timers:** not requested; can be added separately later via Windows waitable wake timers if desired.

---

## Verification and acceptance

### Automated checks (must pass before any manual hardware trial)

Every automated fixture runs with `MONITOR_DEMO=1` and isolated temporary paths for `MONITOR_PC_POWER_FILE`, `MONITOR_MUTE_MARKER`, `MONITOR_BLANK_MARKER`, and (Slice 3) `MONITOR_WAKE_RELAY_FILE`. No real monitor power-off, real brightness write, real PC sleep, or real LAN broadcast occurs in automated checks.

```powershell
dotnet build MonitorRemote.csproj
dotnet build desktop/MonitorRemote.Desktop.csproj -r win-x64
dotnet build tests/MonitorRemote.Checks.csproj
dotnet tests/bin/Debug/net10.0/MonitorRemote.Checks.dll
node --check wwwroot/app.js
node --check wwwroot/power.js
node tests/smoke.mjs
node tests/frontend.mjs
node tests/power.mjs
node tests/features.mjs
node tests/design-checks.mjs
```

### Required test scenarios

| Slice | Automated test scenario | Expected result |
| --- | --- | --- |
| 1A | `POST /api/displays/power` with `wake`, `off`, `redetect`, and invalid state (`bogus`) | Valid states return `200`; invalid returns `400`; unauthenticated returns `401`; wrong origin returns `403`. |
| 1B | Start blank while viewing is active; start viewing while blank is active | Both return `409` conflict without starting overlapping state. |
| 1B | Trigger simulated PC power task while blanked; simulate marker recovery on restart after forced stop | Prepare hook unblanks and removes marker before dispatch; startup recovery restores brightness marker cleanly; read-only marker fails safely without crashing server. |
| 1B | Forced server termination while harmless demo `--blank-worker` runs | `OwnedJob` kills child immediately; no orphan worker remains. |
| 2 | `WakeOnLan.ParseMac`, `BuildMagicPacket`, `ComputeSubnetBroadcast` unit checks | Valid `:` / `-` / hex MACs produce exact 102-byte packet (`6 × 0xFF` + `16 × MAC`); malformed MACs rejected; `/24`, `/16`, `/23` broadcast math exact. |
| 2 | `GET /api/pc-power/wol` in `MONITOR_DEMO=1` | Returns synthetic `02:00:00:00:00:01` profile; never exposes real host MACs; requires auth (`401` when unpaired). |
| 2 | `tests/power.mjs` and `tests/frontend.mjs` for Shortcut/Relay URL validation & offline recovery | Rejects `javascript:` / `data:` / non-`shortcuts://` schemes; strips control chars; caps reconnect loop at 45 s; never replays failed mutations. |
| 2 | `tests/design-checks.mjs` | Zero raw hex colors outside `tokens.css`, zero inline styles/handlers, all contrast pairs pass light and dark modes. |
| 3 | Loopback UDP listener test against `--wake-relay` | Rejects unauthenticated (`401`), wrong origin (`403`), and over-limit (`429`); authenticated `POST /api/wake` delivers exact 102-byte Magic Packet to configured loopback port; rejects request-supplied target overrides. |

### Manual real-hardware acceptance (performed separately after automated checks pass)

1. **Display auto-shutoff & deep sleep:**
   - Test **Turn displays off**, wait past the monitor's usual deep-sleep/auto-off duration, then tap **Wake displays** and (if needed) **Re-detect displays** from the phone; record whether the monitor recovers or had entered firmware hard power-off.
   - Test **Blank screen (keep monitor awake)** for longer than the monitor's auto-shutoff timer: verify screen goes black, DDC/CI dims to `0%` (if supported), monitor does NOT auto power-off, phone **Wake displays** restores desktop and original brightness, and physical mouse/keyboard movement at the PC dismisses the blank overlay immediately.
2. **Sleep and Wake-on-LAN:**
   - Verify BIOS/UEFI WoL enabled and NIC listed in `powercfg /devicequery wake_armed`.
   - Sleep the PC via Monitor Remote's **PC power -> Sleep**. Confirm phone detects offline state and displays cached Wake Profile / Shortcut button.
   - Trigger wake from the phone (via iPhone Shortcut / WoL app on home Wi-Fi, or via `--wake-relay`). Verify PC resumes from S3/S0ix, phone reconnects cleanly, `/api/pc-power/awake` prevents 2-minute unattended re-sleep, and Displays/Audio controls respond immediately (noting Lock Screen state for Desktop viewing).
3. **Browser & WinUI visual check:**
   - Preview phone UI in portrait (`390 × 844`) and landscape (`844 × 390`), light and dark themes, and verify WinUI launcher layout/tray controls.

---

## Documentation updates

Update these current repository docs in the same implementation change:

- [`README.md`](../README.md) — update Existing display controls (multi-stage wake, re-detect, Blank screen mode, OSD note), PC power and schedules (Wake-on-LAN profile/readiness, iPhone Shortcut / optional Wake Relay workflow, lock-screen caveat), and remove/qualify the "waking a sleeping PC is not included" note accurately.
- [`docs/DEVELOPER_GUIDE.md`](../docs/DEVELOPER_GUIDE.md) — document `DisplayBlankService`, `WakeOnLan`, and (if built) `WakeRelay`.
- [`docs/tutorial/pc-power.md`](../docs/tutorial/pc-power.md) and regenerated `docs/tutorial/pc-power.html` — add Wake-on-LAN setup and troubleshooting section.
- [`docs/VALIDATION.md`](../docs/VALIDATION.md) and [`docs/PROJECT_STATE.md`](../docs/PROJECT_STATE.md) — append dated verification evidence and clearly separate simulated vs physical hardware acceptance.

---

## Recovery and safety

- **Blank screen stuck / server crash:** `--blank-worker` runs inside `OwnedJob` (kill-on-close), exits immediately on local key press, mouse movement (`> 12 px`), or lock screen (`Ctrl+Alt+Del` / `Win+L`). Brightness restoration is persisted in `%LocalAppData%\MonitorRemote\blank-brightness.json` and replayed on next server startup if interrupted.
- **Reversible rollback:** No Windows service, BIOS setting, firewall rule, registry write, or scheduled task is installed. Rolling back to an earlier release requires only stopping Monitor Remote and replacing the folder; any leftover `blank-brightness.json` or `wake-relay.json` files are ignored by older builds.
- **No silent escalation:** All display-blanking and WoL-readiness checks run as the signed-in user. Enabling NIC WoL in Windows uses a copyable command that the user inspects and runs explicitly.

---

## Conditions, caveats, and risks

- **Firmware hard power-off cannot be reversed over HDMI/DP:** If a monitor powers off its main board and DDC/CI receiver completely, only **Blank screen (keep monitor awake)**, disabling Auto Power-Off in the monitor OSD, or external hardware (smart plug / HDMI-CEC adapter / networked TV API) avoids manual power-button presses.
- **Blank screen power trade-off:** Keeping the video signal active prevents monitor auto-shutoff, but LCD/IPS/VA backlights still consume power (reduced when DDC/CI dims to `0%`, typically ~10–25 W vs ~0.5 W in DPMS standby). OLED panels draw minimal power on pure black.
- **LCD burn-in / brightness flicker:** Some monitors ignore DDC/CI `0%` or step slowly; brightness dimming must be optional and never fail the blank overlay if DDC/CI is unsupported (e.g., laptop panels).
- **`SetDisplayConfig` side effects:** Re-applying display config can briefly flash screens or shift windows on multi-monitor setups; keep `redetect` as an explicit secondary action rather than running it on every normal wake.
- **iPhone Safari cannot send UDP WoL directly:** Pure web-only waking without either a local Shortcuts/WoL app (Tier 1) or an always-on LAN relay (Tier 2) is blocked by iOS WebKit.
- **Closed Safari tab while PC sleeps:** Because the PC server is offline during sleep, a newly opened Safari tab cannot fetch HTML from the PC IP. Tier 1 solves this by placing the Apple Shortcut on the iPhone Home Screen; Tier 2 solves this by opening the always-on Wake Relay URL.
- **Wi-Fi WoWLAN unreliability:** Wake-on-LAN works best over wired Ethernet. Wi-Fi wake fails on many consumer cards/routers and must be clearly warned in the UI.
- **BIOS/UEFI and Fast Startup prerequisites:** BIOS "Wake on LAN / Power On By PCI-E" and ErP/EuP settings cannot be read from Windows. Fast Startup (`HiberbootEnabled = 1`) does not usually block Sleep (S3) wake, but commonly blocks WoL after full Shutdown.
- **Lock screen after sleep:** Waking from sleep normally lands on the Windows Lock Screen, where Desktop viewing and mouse/keyboard control remain intentionally blocked for security.
- **Security of Wake Relay (if built):** Exposing an unauthenticated wake endpoint or allowing caller-supplied MAC/IP targets would enable LAN wake spam or SSRF. `--wake-relay` must require authentication, strict origin checks, rate limiting, and pre-configured target-only execution.
- **MAC address privacy:** Automated checks and documentation must never expose or commit real host MAC addresses (`MONITOR_DEMO=1` uses locally administered synthetic `02:00:00:00:00:01`).
