# Monitor Remote

**Control your Windows PC from your phone, anywhere in your home, over your own Wi-Fi.**

See your screen, move the mouse with touch, type, change volume, dim monitors and schedule shutdowns from your phone's browser. Nothing to install on the phone and no cloud account. A WinUI 3 app on the PC runs a local ASP.NET Core server, and the phone connects with a six-digit pairing code.

`C#` `.NET 10` `ASP.NET Core` `WebSockets` `WinUI 3` `JavaScript` `Windows APIs`

[**⬇️ Download for Windows (v1.1.0)**](https://github.com/Azrinfreeman/Monitor-Remote/releases/latest) · Windows 10 (19041+) or 11, x64

## Why I built it

I wanted to keep an eye on tasks running on my PC and control it from another room without walking back to the desk. Many remote desktop tools need a cloud account or an app on the phone. I wanted something that stays on my home network, opens in the phone's browser, and gives me exactly the controls I use.

## Features

| Area | What you can do from the phone |
| --- | --- |
| Screen | Watch any display live, zoom and fit; quality steps down on slow links |
| Mouse and keyboard | Direct touch or touchpad mode, drag, scroll, right click, shortcuts and typing in any language |
| Audio | PC volume, each speaker and microphone, per-app volume, and listening to PC sound on the phone |
| Displays | Monitor brightness (DDC/CI) and turning all displays off or on |
| PC power | Shut down, restart or sleep now, after a timer, or at a set date and time, with cancel |
| Safety | QR pairing, per-feature permissions on the PC, revoke any phone, local-network-only by default |

| Displays | Audio | PC power |
| --- | --- | --- |
| <img src="docs/screenshots/displays.png" alt="Displays tab with monitor brightness slider and display power controls" width="240" /> | <img src="docs/screenshots/audio.png" alt="Audio tab with PC sound streaming and PC volume" width="240" /> | <img src="docs/screenshots/pc-power.png" alt="PC power tab with shut down action and timing" width="240" /> |

*Screenshots from an iPhone connected to my PC at home.*

## Architecture

```mermaid
flowchart LR
    Phone["Phone browser"] <-->|"HTTP or HTTPS + WebSockets"| Server["ASP.NET Core server"]
    Launcher["WinUI 3 app + tray"] <-->|"Authenticated named pipe"| Server
    Server <-->|"Local pipe"| Capture["Screen capture worker"]
    Server --> Input["Mouse and keyboard input"]
    Server --> Audio["Core Audio and sound streaming"]
    Server --> Power["Brightness and PC power"]
    Capture --> Windows["Windows APIs"]
    Input --> Windows
    Audio --> Windows
    Power --> Windows
```

The phone interface is plain HTML, CSS and JavaScript served by the PC. Screen frames, input and audio travel over WebSockets. The launcher owns the server and its workers through a Windows job object, so exiting the app stops every process it started.

## Design decisions and tradeoffs

| Decision | Why | Cost |
| --- | --- | --- |
| Local network only by default | Nothing is exposed to the internet unless you opt in | Away-from-home use needs Tailscale and HTTPS setup |
| A browser page, not a phone app | Works on any phone with no install or app store | Limited to what the phone browser allows |
| Every permission starts off after each launch | A forgotten setting cannot leave the PC open | You switch on the features you need each time |
| Input carries the frame and display version it was aimed at | A tap never lands on a screen that has already changed | Input pauses briefly when the picture is stale |
| Commands are never replayed after a dropped connection | A click or shutdown never runs twice by accident | You check the result and retry yourself |
| Screen capture runs in a separate worker process | A capture failure cannot take down the server | More processes to coordinate |

Pairing is rate limited and off-network phones must be approved on the PC. Optional HTTPS stores its certificate password with Windows DPAPI, and pairing and permission changes are written to an audit log.

## Testing and current status

From the [validation record](docs/VALIDATION.md#pc-power-implementation--2026-11-03) (3 November 2026):

- 94 PC power checks, 79 remote and audio checks and 29 packaged launcher checks, plus JavaScript and design checks
- Release builds with zero compiler warnings

These checks use simulated screens, input, audio devices and power actions. **Not yet verified:** a full test pass of real shutdown and sleep and every iPhone gesture, ARM64, and measured latency.

## Get started

**Use it:** download the installer from [Releases](https://github.com/Azrinfreeman/Monitor-Remote/releases/latest), run it, then scan the QR code in the app with your phone. The installer is unsigned, so Windows may show a warning. The [user guide](docs/USER_GUIDE.md) covers pairing, every feature, firewall settings and optional HTTPS.

**Build from source:** install the .NET 10 SDK, then run:

```powershell
dotnet build MonitorRemote.csproj
dotnet build desktop/MonitorRemote.Desktop.csproj -r win-x64
dotnet run -- --allow-viewing --allow-input --allow-audio
```

To build the installer, install Inno Setup 6 and run `./build-installer.ps1 -Version 1.1.0`.

Run the checks:

```powershell
dotnet build tests/MonitorRemote.Checks.csproj
node tests/smoke.mjs
node tests/frontend.mjs
node tests/features.mjs
node tests/power.mjs
node tests/design-checks.mjs
dotnet tests/bin/Debug/net10.0/MonitorRemote.Checks.dll
```

## Source map and further reading

| Path | Responsibility |
| --- | --- |
| [Program.cs](Program.cs), [PairingState.cs](PairingState.cs) | Hosting, API protection, pairing and session tokens |
| [LocalManagement.cs](LocalManagement.cs), [ManagementProtocol.cs](ManagementProtocol.cs) | Launcher-to-server management |
| [Hardware.cs](Hardware.cs) | Native brightness/power and demo workers |
| [Remote](Remote) | Display discovery, capture, input and session lifecycle |
| [Audio](Audio) | Core Audio interop, device catalog, readback and routes |
| [desktop](desktop) | WinUI 3 launcher, tray, QR, preferences and process ownership |
| [wwwroot](wwwroot) | Phone interface and request/connection state |
| [tests](tests) | Synthetic API, frontend, remote/audio and launcher checks |
| [Power](Power) | PC power scheduling |
| [package.ps1](package.ps1), [build-installer.ps1](build-installer.ps1) | Portable package and installer |

Read the [developer guide](docs/DEVELOPER_GUIDE.md) for implementation details and the [remote desktop design](docs/REMOTE_DESKTOP_IMPLEMENTATION.md) for capture, input and audio behavior. The Markdown developer guide is current; the checked-in PDF predates the remote/audio extension. [Project state](docs/PROJECT_STATE.md) records delivery context and remaining acceptance work. Developer links and the demo image refer to the source repository; the portable package retains these operating instructions without the `docs` folder.

## License

Released under the [MIT License](LICENSE). Third-party dependency licenses are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
