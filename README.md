# Monitor Remote

**Control your Windows PC, listen to PC audio and use your iPhone as a microphone from Safari.**

Pair your phone by scanning a QR code in the Windows launcher. View a display, use your phone as a touchpad or keyboard, stream PC sound, and adjust individual app volumes. You can also dim or wake monitors, schedule sleep or shutdown, and set up Wake-on-LAN for a compatible PC. The controller runs in your browser without a native phone app or cloud service.

**Platform:** Windows · **Backend:** C# / .NET 10 / ASP.NET Core · **Desktop:** WinUI 3 · **Phone interface:** HTML, CSS, JavaScript and WebSockets

This project targets a reachable, trusted home LAN. By default HTTP/WebSocket traffic is unencrypted; turn on HTTPS (see Encryption and remote access) before using it away from home. Windows unlocking from the phone is not included; waking a sleeping PC uses Wake-on-LAN via a phone Shortcut/WoL app (see Wake from sleep).

## Release notes for the next Windows build

These changes are available in the source build. The published v1.1.0 installer predates them.

- **iPhone microphone.** Use Safari to temporarily replace your desk mic on Voicemeeter Banana B1. Check the live level, adjust gain, mute or switch back without changing your calling app's input. [Set up your microphone](#use-an-iphone-as-your-b1-microphone).
- **Local HTTPS setup.** Generate a certificate for your PC's LAN address in the launcher. Install only the public certificate on your iPhone. Reserving the PC's address in your router avoids repeating setup after an address change.
- **Connection recovery.** The launcher retries a lost status connection while the server remains running. The phone retries temporary failures during page load. A failed display scan no longer takes other controls offline when the server still responds. [Recover a lost connection](#recover-a-lost-connection).

## What it does

| Area | Implemented behavior |
| --- | --- |
| Screen viewing | Live JPEG frames from one selected display, viewing quality choices, zoom and fit |
| Mouse and keyboard | Touchpad or direct-touch input, drag/scroll/click controls, on-screen keys and committed Unicode text |
| Audio | Live PC sound on one phone, optional speaker muting, per-app volume, playback and microphone controls, and bulk actions for playback devices |
| Phone microphone | One paired sender over HTTPS, a level meter, gain, mute and temporary B1 routing through Voicemeeter Banana on Windows x64 |
| Displays | DDC/CI brightness where supported, off/wake/re-detect, and Blank screen (keep monitor awake) mode with crash-safe dim/restore |
| PC power | Shutdown, restart and sleep now, after a timer, or at a specific PC date/time; cancellation, local permission and Wake-on-LAN readiness profile |
| Local control | Six-digit QR-assisted pairing, automatic reconnection, optional session time limits, separate permissions and per-phone revocation |

<details>
<summary>Phone interface preview — synthetic demo</summary>

![Monitor Remote phone interface showing a synthetic desktop and touch controls](docs/remote-desktop-demo.png)

Existing browser demo capture from the 3 October 2026 validation. The displayed desktop and input are synthetic; this image does not establish real screen capture or iPhone Safari acceptance.

</details>

## Architecture and engineering choices

```mermaid
flowchart LR
    Phone["iPhone Safari"] <-->|"LAN HTTP(S) + WebSockets"| Server["ASP.NET Core server"]
    Launcher["Windows Forms launcher + tray"] <-->|"Authenticated local named pipe"| Server
    Server --> Sessions["Pairing + remote session ownership"]
    Server <-->|"Local pipe"| Capture["Persistent capture worker"]
    Server --> Hardware["Brightness / power workers"]
    Server --> Audio["Bounded Windows Core Audio service"]
    Sessions --> Input["Validated native input"]
    Capture --> Windows["Windows APIs"]
    Hardware --> Windows
    Audio --> Windows
    Input --> Windows
```

- **Process ownership:** a Windows job ties the launcher to its server and child processes. Brightness/power requests use short-lived workers; screen capture uses a separate persistent worker with bounded waits.
- **Explicit permission and session boundaries:** viewing, input and audio permissions start disabled on server launch. Input requires viewing permission and phone-side control selection. Pairing revocation and heartbeat expiry end the remote session and release held input.
- **Stale-state protection:** mouse/keyboard commands include frame sequence and display revision checks. Audio writes target endpoint IDs and a catalog revision; default-device guards prevent redirecting a queued PC-volume change.
- **Honest operation results:** requested settings and readback are separate. Failed or uncertain commands are not automatically replayed after reconnection, and bulk audio operations report per-device results.

The source includes origin/request validation, pairing rate limits, bounded input and same-site session cookies. These controls complement the trusted-LAN scope; the network guidance below explains the current transport limits.

## Get started from source

Use Windows with the .NET 10 SDK. Node.js with built-in `fetch` support is needed for the JavaScript checks. From the repository root:

```powershell
dotnet build MonitorRemote.csproj
dotnet build desktop/MonitorRemote.Desktop.csproj -r win-x64
```

Run `dotnet run` for the console server, or build a portable Windows package with the packaging command below. The server prints a phone URL and pairing code. Viewing, input and audio permissions require explicit opt-in; see Network and packaging for the console flags.

Download the Windows x64 installer and SHA-256 checksum from [release v1.1.0](https://github.com/Azrinfreeman/Monitor-Remote/releases/tag/v1.1.0). Generated `artifacts` and the older local `App` folder are ignored and are not included in a source clone.

## Run the Windows app

To build the v1.1.0 Windows x64 installer, install Inno Setup 6 and run `./build-installer.ps1 -Version 1.1.0` in PowerShell. It builds a fresh self-contained package, runs the demo launcher checks, and produces `artifacts/MonitorRemote-1.1.0-win-x64-Setup.exe`. Set `-Version` for subsequent releases. The installer supports Windows 10 build 19041 or later, installs for the current user without administrator access, and adds a Start menu shortcut and an optional desktop shortcut. Remove it through Windows Settings > Apps. Uninstall preserves preferences and removes the sign-in startup entry if it points to the installed executable. Exit the app from its tray menu before upgrading or uninstalling. The installer is unsigned.

After packaging, open the new folder under `artifacts` and double-click `MonitorRemote.Desktop.exe`. If this README is inside a package, use the executable beside it. Keep the whole folder together, including its DLLs and `server` folder. The self-contained Windows x64 package requires no SDK or terminal. An existing local `App` folder, if present, contains the earlier brightness/power release.

The server starts automatically. Scan the PC app's QR with iPhone Camera and enter the six-digit pairing code in Safari within ten minutes. Keep the PC awake and the app running; Ethernet on the PC and Wi-Fi on the phone work on the same reachable network.

Enable the features you want in the PC app:

- **Allow screen viewing:** the phone's Desktop tab can list and view a selected display.
- **Allow mouse and keyboard control:** permits touch and typing after screen viewing is enabled. The phone separately selects Enable control.
- **Allow audio volume control:** enables Audio, independently of screen sharing.
- **Allow PC sound streaming** sends Windows playback to the phone.
- **Phone microphone** lets a paired phone replace the desk mic on B1. This requires HTTPS and separate microphone consent in Safari.
- **PC shutdown, restart and sleep:** enables the phone's PC power tab. It starts off after each server restart.

These permissions start disabled after each server start/restart. The PC app shows sharing/control status. Stop remote session in the window or tray ends sharing and releases its held inputs. Removing a permission takes effect during existing connections.

Start, Stop and Restart manage the server. New pairing code preserves connected phones and local permissions; Disconnect all phones revokes their sessions. Closing the window hides it to the tray; Exit stops the app and its server/worker. Windows sign-in startup is opt-in. Disable it before moving/removing the folder; if the folder is gone, disable Monitor Remote under Windows Settings > Apps > Startup.

## Desktop and typing

**Using touch, mouse and keyboard.** Control needs two things: **Screen viewing** and **Mouse and keyboard control** switched on in the PC app, then **Enable control** on the phone. After that: tap the screen to click (long press for right click, two fingers to zoom); with a mouse, move, click, drag, right-click and use the wheel; click the screen and type on a physical or Bluetooth keyboard (letters, Enter, Backspace, arrows, Tab, Esc, Delete, F1 to F12, Ctrl and Alt shortcuts); or tap **Type on PC** to type with the phone keyboard straight into whatever is focused on the PC. **Touchpad** mode is still available. Windows may refuse input to apps running as administrator.

Choose Desktop, refresh displays if needed, select a screen and quality, then Start viewing. Laptop displays can be viewed even when brightness is unsupported. Select Enable control to use touch and keyboard input. Stop viewing before switching displays or turning them off.

Touchpad mode: slide to move, tap to click, long press for right click, and use two fingers or the scroll strip to scroll. Hold Drag while moving on the touchpad. Left click, Double click and Right click buttons are available. Direct touch mode maps the viewed screen to the PC pointer; enable Drag, then touch and move. Pinch the screen to zoom, or use zoom/Fit screen controls.

Open Keyboard for letters, special keys and shortcuts. Click the intended PC text field first. The phone text field opens the native phone keyboard; Send text sends committed text once, including multiline/Unicode text, up to 1024 UTF-16 characters. Ctrl, Shift and Alt apply to the next applicable on-screen key. Check the target application for the result.

Input is disabled when the displayed frame is stale. Leaving Desktop, backgrounding/locking the phone, stopping, losing the connection or revoking pairing ends sharing. Start viewing/control again explicitly. Clicks and text are never replayed. If an acknowledgement is lost, input may already have reached Windows; inspect the target field before typing it again.

Windows must be unlocked on its normal desktop. Lock screens, UAC secure desktops and disconnected Windows sessions end sharing. Higher-privilege apps may reject input from this normally launched app. Protected video and some accelerated/HDR content may not capture correctly. This release targets ordinary desktop interaction; it does not stream PC sound, unlock Windows or wake a sleeping PC.

## PC and device volume

Audio shows **PC volume** for the default playback endpoint, plus individual cards for every Windows playback/input endpoint. Volume and mute are independent: adjusting volume preserves mute. Disabled, unplugged or unsupported devices are listed with unavailable controls.

**Apply to all**, **Mute all** and **Unmute all** target the currently listed active playback endpoints. Different output levels show Mixed; each operation reports individual success/failure. Microphones retain their settings. Change microphone/input level and mute on their own cards where Windows supports them. This controls endpoint master volume, including application sound sent to that endpoint; it does not provide a per-application mixer or channel-by-channel controls.

Windows/hardware volume changes refresh while Audio is visible. Refresh after device/default changes or an uncertain operation. Writes are tied to endpoint IDs and the current catalog; a default change cannot silently redirect a PC-volume write. Queued changes are discarded on failure/disconnection and never replayed on reconnect.

### Use an iPhone as your B1 microphone

Keep **Voicemeeter Out B1** selected in the calling app. Mute the call during setup. Start Voicemeeter Banana on Windows x64 at 48 kHz with VBAN enabled. Input 1 must have your unmuted desk mic on B1. Leave Input 2 empty, unmuted and disconnected from every bus. Incoming VBAN row 8 must be unused with its default settings. Use a normal B1 bus with no outgoing B1 VBAN stream.

1. If you already have trusted HTTPS, skip to step 3. Otherwise stop the server, select the PC's Wi-Fi or Ethernet address, then open **Advanced** and choose **Set up iPhone HTTPS for this LAN address**. This disables HTTP. Keep the PC's address stable.
2. Transfer only the public `.cer` from the folder that opens. Keep `server.pfx` and its password on the PC. Open the certificate on the iPhone and verify its SHA-256 fingerprint against the launcher before trusting it. Install the matching profile in Settings. Under **General > About > Certificate Trust Settings**, enable full trust only for that Monitor Remote LAN certificate. Remove the profile when no longer needed. Generate a new certificate if the address changes or after a year.
3. Start the server, scan the new HTTPS QR code in Safari and pair again. Stop if Safari shows a certificate warning. Turn on **Phone microphone** in the PC launcher. Any paired phone can use this permission, one at a time. It starts off at each server launch.
4. Open **Audio > Use phone as mic**, grant microphone access and speak within 15 seconds. The desk mic stays on B1 until Banana detects the phone on Input 2. Wait for the live message and check the call's input meter. Keep Safari visible. Use headphones if also listening to PC sound.
5. **Mute phone** keeps the desk mic off B1. **Stop and restore desk mic** switches back when the route is safe. Confirm the desk mic works, then disable **Phone microphone** on the PC.

**Recovery after interruption.** Locking the phone, losing Wi-Fi, revoking permission or closing Safari can leave the desk mic off B1. The app avoids reopening it without a Stop request. Mute the call, check Input 2 B1 is off and disable the temporary `MR` stream in row 8 if still present. Reset only that temporary row to disabled, `Stream8`, blank IP, In #1 and port 6980. Restore Input 1 B1 when ready. The launcher warning clears after a successful switch and restore.

### Applications and PC sound streaming

The Audio tab also lists **Applications**: each program with a Windows audio session gets its own volume and mute per playback device. It uses the same **Allow audio volume control** permission. Some protected programs may refuse a change; the card then reports it.

**Listen to PC sound** streams everything the PC plays (including notifications) to the phone as Opus audio over a WebSocket. It needs **Allow PC sound streaming** in the PC app, which is off at every launch, plays on one phone at a time, and ends when the permission is turned off, the phone is revoked, or Stop remote session is chosen. Before opening the stream, the phone checks `/api/audio/stream/status` so permission-off, missing Windows playback endpoint, unsupported format, busy listener, or expired pairing states are reported with specific guidance instead of a generic error.

Loopback capture converts standard Windows playback formats (32-bit float, extensible float/PCM, 16-bit/24-bit/32-bit PCM, mono, stereo, and multichannel downmix) to 48 kHz stereo and recovers from default playback device changes when authorized. A temporary transport drop retries with bounded exponential backoff (2–30 s with jitter, plus a **Stop reconnecting** button); explicit stop, logout, revoke, permission-off, or non-retryable readiness errors end retries immediately.

The PC speakers keep playing unless you turn on **Mute PC speakers while listening**, which requires the separate **Allow audio volume control** permission, mutes the Windows default output only after capture starts, and restores it when you stop (or when the server next starts, if it was killed mid-stream). With a virtual mixer such as Voicemeeter as the default device, muting that device may not silence your physical speakers. Nothing is recorded or stored. Playback uses Opus when the browser supports WebCodecs, with a single automatic fallback to uncompressed stereo PCM16 (about 1.54 Mbps) if Opus is unavailable or fails to decode. Expect roughly 100 to 200 ms of delay; it is not suited to lip-sync-critical video, and Windows protected/DRM audio streams may not be captured.

## PC power and schedules

Enable **PC shutdown, restart and sleep** in the Windows app, then open **PC power** on your phone. Choose Shut down, Restart or Sleep, and select Now, After a timer, or Date and time. Confirm the request to save one PC-wide task. Now starts a cancellable ten-second countdown; timers accept one minute to 365 days. Date/time uses the PC time zone displayed on the form.

The task continues when your phone locks, disconnects or its pairing cookie expires. Cancel it from the phone, PC window or tray before dispatch. Explicit PC-side revocation of its phone, disconnect-all or disabling PC power permission cancels a pending task. Shutdown/restart does not force applications closed; unsaved work and Windows policy can prevent completion. A sent request is not proof of the resulting power state.

Keep the PC awake and server running. Closing the window to its tray keeps scheduling active. Stopping/exiting the server pauses future saved tasks on the next launch; enable permission and choose **Resume power task** locally to re-arm one. Overdue startup tasks are missed. No wake timer or OS scheduled task is installed. If the PC independently sleeps, deadlines up to 60 seconds late can run on resume; later ones are missed. Timers follow the PC clock, so clock changes affect them.

Power tasks live in `%LocalAppData%\MonitorRemote\pc-power.json`. They never automatically replay after an uncertain dispatch. [The PC power tutorial](docs/tutorial/pc-power.md) explains source files, customization, simulation checks and storage recovery. Its [HTML companion](docs/tutorial/pc-power.html) is generated from the Markdown.

### Wake from sleep (Wake-on-LAN)

While the PC is in Sleep (S3 or S0ix), Monitor Remote's server is suspended and cannot answer HTTP requests. Because iPhone Safari cannot send raw UDP Wake-on-LAN Magic Packets directly, Monitor Remote uses a zero-extra-hardware **Tier 1** workflow on home Wi-Fi:

- Open **PC power** on your phone (or **Advanced > Wake PC from sleep** in the Windows app) to read the PC's wired Ethernet MAC address, subnet broadcast IP, UDP port `9`, and read-only Windows readiness checks (sleep state, adapter wake-armed status, Fast Startup, and BIOS/UEFI checklist).
- If the network adapter is not yet armed to wake Windows, copy the generated PowerShell command from the Windows app and run it in an Administrator PowerShell window. Enable **Wake on LAN / Power On By PCI-E** and disable **ErP / EuP Ready** in BIOS/UEFI.
- Install a free Wake-on-LAN Shortcuts helper on iPhone (such as **Actions** or **Wake Me Up**), create a Shortcut that sends a Magic Packet to the MAC and broadcast IP on port `9`, and save the Shortcut name in the phone's **PC power** tab. Optionally add that Shortcut to your iPhone Home Screen so it works even when Safari is closed.
- When the PC sleeps and Safari goes offline, the cached non-secret Wake Profile (`monitor-wol-profile` in `localStorage`) shows **Wake PC (Shortcut)** and **Copy MAC**. Returning to Safari polls for up to 45 seconds and sends a one-shot keep-awake pulse (`/api/pc-power/awake`) once connected to clear Windows' 2-minute unattended-sleep timer.
- Waking from sleep normally lands on the Windows Lock Screen. Displays, Audio and PC power work immediately, while Desktop viewing and input remain blocked until you unlock at the PC.

## Existing display controls

Enable DDC/CI in the monitor menu for brightness. Laptop internal screens and some docks/adapters may not support it. Brightness cards distinguish requested settings from readback; failures restore the last confirmed reading and offer explicit retry. Rapid edits settle on the latest selection. Monitor IDs follow the current physical enumeration; refresh after cabling changes.

Off/wake affects all displays, not PC power. Turning displays off and blanking are disabled while remote viewing is active. **Wake displays** unblanks any active overlay, resets Windows display/system idle timers (`ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED`), broadcasts `SC_MONITORPOWER = -1`, sends a zero-net mouse nudge when unlocked, and issues best-effort DDC/CI power-on (`VCP 0xD6 = 0x01`). **Re-detect displays** additionally calls `SetDisplayConfig` to re-probe DisplayPort monitors that dropped Hot-Plug Detect in deep sleep.

**Blank screen (keep awake)** prevents monitors from hitting firmware Auto Power Off when left dark for long periods. An owned overlay worker covers all monitors with pure black, holds `ES_CONTINUOUS | ES_DISPLAY_REQUIRED` so the GPU never cuts signal, and dims supported DDC/CI monitors to `0%` (saving previous brightness in `%LocalAppData%\MonitorRemote\blank-brightness.json` for automatic restoration on wake, local escape, PC power transition, or next server start). Any local key press, mouse button, mouse movement (`> 12 px`), or screen lock dismisses the overlay immediately. If a monitor has already entered firmware hard power-off (LED completely off), software cannot wake it over standard HDMI/DisplayPort; use Blank screen or disable **Auto Power Off / Deep Sleep** in the monitor's OSD menu.

Requests time out after 12 seconds and may already have reached the PC; reconnect and inspect before retrying. Power state remains unconfirmed.

## Network and packaging

If Windows asks for firewall access, allow Private networks only. An administrator can add a narrowly scoped rule if needed; the app does not change the firewall:

```powershell
New-NetFirewallRule -DisplayName 'Monitor Remote Home LAN' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 8765 -Profile Private -RemoteAddress LocalSubnet
```

Use trusted home Wi-Fi. HTTP/WebSocket traffic, including screen images, typed text and pairing, is unencrypted. Do not forward the port on your router. Access from mobile data or another location requires a separate encrypted/private-network extension and is not included. Guest Wi-Fi isolation, VPNs and sleeping PCs can prevent connection. A router DHCP reservation keeps the PC URL stable. Set `MONITOR_PORT` before launch to change the port and adjust the rule accordingly.

Build a fresh portable package with:

```powershell
powershell -ExecutionPolicy Bypass -File .\package.ps1
```

Output is a new folder under `artifacts`; existing packages are preserved. Executables are unsigned. `-Runtime win-arm64` supports ARM64 packaging but has not been validated. `-FrameworkDependent` requires matching .NET 10 ASP.NET Core and Windows Desktop runtimes.

For development, install the .NET 10 SDK and run `dotnet run`. Feature permissions are disabled by default; to opt in for a console session:

```powershell
dotnet run -- --allow-viewing --allow-input --allow-audio
```

`desktop`, `Remote`, `Audio`, `wwwroot`, root C# files and `tests` are source. `docs` holds the implementation plan, guide and validation history. Build folders can be regenerated.

## Local network only

By default the server answers only the PC itself and devices on its private network (192.168.x.x, 10.x.x.x, 172.16-31.x.x). Any other address, including the internet and Tailscale, gets a 403 before anything else happens. Away-from-home access is switched off. The sections below describe it for completeness; it works only if you start the server with `MONITOR_ALLOW_REMOTE=1`, and the launcher has no setting for it.

## Encryption and remote access (optional, off by default)

HTTPS is optional and configured through environment variables (or `desktop.json` for the launcher): `MONITOR_TLS_CERT` (PFX path), `MONITOR_TLS_PASSWORD`, `MONITOR_TLS_PORT` (default 8766), `MONITOR_ALLOWED_HOSTS` (comma-separated hostnames the server may be reached by) and `MONITOR_ALLOW_HTTP=0` to turn the plain port off. A renewed certificate file is picked up without a restart.

The supported way to reach the PC away from home is **Tailscale**: install it on the PC and phone, run `tailscale cert <pc-name>.<tailnet>.ts.net`, convert the result to a PFX, list that hostname in `MONITOR_ALLOWED_HOSTS`, and open `https://<pc-name>.<tailnet>.ts.net:8766` on the phone. Do not forward a router port; the pairing code is not meant to protect an internet-facing service.

Phones outside the home network (any address that is not loopback or private IPv4, including Tailscale `100.x` addresses) must connect over **HTTPS** (plain remote HTTP is refused with `403`) and, after entering the pairing code, must be **approved on the PC**; the launcher shows a prompt. On a slow connection the screen quality steps down by itself (and back up when the link recovers, never above the quality you chose). Paired sessions are **persistent in memory by default** (no idle or 12h/2h expiry until you log out, revoke a device, renew with revocation, or restart the server), and the phone automatically reconnects with bounded backoff (2-30 s) without replaying mutations. To force finite lifetimes (12 hours home / 2 hours remote), toggle **Keep paired phones signed in (no timeout)** off under **Advanced** in the launcher (or set `MONITOR_PERSISTENT_SESSIONS=0`). Raw session tokens are never stored on disk or exposed in API/pipe responses. Remote pairing allows 5 attempts per 10 minutes, and every pairing, approval, revocation, session-policy change and permission change is appended to `%LocalAppData%\MonitorRemote\audit.log` (no secrets or typed text). `MONITOR_AUDIT_FILE` overrides the path.

When the PC is locked, the Desktop tab says so. Wake the display from the Displays tab and unlock at the PC; entering a password from the phone is not supported (see `docs/UNLOCK_SPIKE.md`).

## Recover a lost connection

If the Windows launcher says **Reconnecting**, leave the server running. The launcher checks again automatically, waiting up to 30 seconds between checks. **Retry connection** asks for status immediately. Phone access may still be active while the launcher cannot confirm it. Use **Stop** to disconnect all phones. **Restart** discards existing pairings and resets permissions.

Under **Advanced**, check server uptime and diagnostics. The local audit log records server runs, exits and management recovery. On the phone, a temporary network failure retries while the page is visible. If only display readings fail, use **Refresh readings**. A rejected session still requires pairing again.

## Checks and real-device acceptance

```powershell
dotnet build tests/MonitorRemote.Checks.csproj
node tests/smoke.mjs
node tests/frontend.mjs
node tests/features.mjs
node tests/phone-mic.mjs
node tests/power.mjs
node tests/design-checks.mjs
dotnet tests/bin/Debug/net10.0/MonitorRemote.Checks.dll
```

Automated remote/audio checks use synthetic frames, input and devices. They do not capture the real desktop, inject real mouse/keyboard input or change real audio. `--read-audio` on the checks executable separately enumerates actual Windows audio devices read only. The packaged launcher `--check` uses demo mode; set `MONITOR_CHECK_REPORT` to a report path before running it.

The [PC power validation record](docs/VALIDATION.md#pc-power-implementation--2026-11-03) reports 94 power checks, 79 remote/audio checks and 29 packaged launcher checks passing on 3 November 2026, alongside JavaScript checks and simulated Edge browser acceptance. See the [January validation record](docs/VALIDATION.md) for the latest checks.

Test actual iPhone Safari gestures, portrait/landscape, native keyboard resizing, Wi-Fi loss, lock/UAC, display/DPI changes, real typing and speaker/microphone readback on your setup. The user confirmed microphone operation in iPhone Safari. ARM64, measured latency and overnight connection stability remain unverified.

## Source map and further reading

| Path | Responsibility |
| --- | --- |
| [Program.cs](Program.cs), [PairingState.cs](PairingState.cs) | Hosting, API protection, pairing and session tokens |
| [LocalManagement.cs](LocalManagement.cs), [ManagementProtocol.cs](ManagementProtocol.cs) | Launcher-to-server management |
| [Hardware.cs](Hardware.cs) | Native brightness/power and demo workers |
| [Remote](Remote) | Display discovery, capture, input and session lifecycle |
| [Audio](Audio) | Core Audio interop, device catalog, readback and routes |
| [desktop](desktop) | Windows launcher, tray, QR, preferences and process ownership |
| [wwwroot](wwwroot) | Phone interface and request/connection state |
| [tests](tests) | Synthetic API, frontend, remote/audio and launcher checks |
| [package.ps1](package.ps1) | Portable Windows packaging |

Read the [developer guide](docs/DEVELOPER_GUIDE.md) for implementation details and the [remote desktop design](docs/REMOTE_DESKTOP_IMPLEMENTATION.md) for capture, input and audio behavior. The Markdown developer guide is current; the checked-in PDF predates the remote/audio extension. [Project state](docs/PROJECT_STATE.md) records delivery context and remaining acceptance work. Developer links and the demo image refer to the source repository; the portable package retains these operating instructions without the `docs` folder.

## Licensing

Third-party dependency licenses are recorded in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). The repository currently has no project-level license file; those dependency notices do not grant a license to this project's own code.
