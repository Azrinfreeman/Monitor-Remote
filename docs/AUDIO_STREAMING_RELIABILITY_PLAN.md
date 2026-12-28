# PC Audio Streaming Reliability Plan

## Follow-up plan for HTTP 500 on iPhone Safari (2026-12-29)

**Fixed and tested on Windows.** The previous server could fail before Safari opened the audio stream. The original phone request had no saved stack trace. The Windows regression test reproduced the failure and passed after the fix. Audible iPhone playback still needs a device trial.

### Temporary workaround for the previous build

1. Stop and start the Monitor Remote server from the tray. This disconnects all clients and clears their pairings. Leave Windows running.
2. Under **Phone access**, enable **PC sound streaming** and leave **Audio volume control** off from startup. Turning volume control off after opening the Audio tab can leave the device catalog alive.
3. Pair again in Safari. Under **Listen on this phone**, turn off **Mute PC speakers while listening** and tap **Listen to PC sound**. The volume controls may ask for permission. Leave them disabled during this test.

PC speakers will continue playing. The stream includes notifications. Stop listening when finished.

### What failed

Opening the Audio tab triggers `GET /api/audio/devices`. With volume control allowed, [AudioDeviceCatalog](../Audio/AudioDeviceCatalog.cs) creates the Windows device enumerator through `Activator.CreateInstance`. [Listen](../wwwroot/listen.js) then calls `GET /api/audio/stream/status` before choosing Opus or PCM and opening the WebSocket.

In [WindowsPlaybackProbe.InspectDefaultPlayback](../Audio/SoundStream.cs), NAudio tries to construct a typed wrapper for the same Windows COM class. After the device list loads, this throws `InvalidCastException` from `System.__ComObject` to `NAudio.CoreAudioApi.Interfaces.MMDeviceEnumeratorComObject`. The exception escapes the readiness handler. Constructing the loopback source fails the same way, so skipping readiness or changing codecs cannot fix this failure.

I ran the packaged handlers in an isolated process with a test pairing and this PC's real 48 kHz stereo float output. The tests bypassed the live HTTP listener and cleared the five-second probe cache between calls.

| Request order or configuration | Observed result |
| --- | --- |
| Readiness, device list, then fresh readiness | First check passed. After the list loaded, both mute settings triggered the cast failure. |
| Streaming only, no volume permission | All 10 unmuted checks returned ready. All 5 mute requests correctly reported `audio_permission_off`. Loopback construction succeeded 5 times. |
| Keep an NAudio enumerator alive before loading the volume catalog | All 10 device reads and 15 readiness checks passed with both permissions enabled. Loopback construction succeeded 5 times. |

The checks stopped before capture started. They did not change volume or mute, send audio, or verify iPhone playback.

### Implementation and acceptance

1. **Reproduce the failure in a Windows integration test.** Extend [RemoteChecks](../tests/RemoteChecks.cs) with an opt-in, non-demo test using a fresh process and an active playback device. Exercise both request orders, both mute settings, cache expiry and concurrent volume refresh. Include the Applications tab, which shares the catalog. Verify the failure on the current build first.
2. **Fix enumerator ownership.** First test the narrow change in [AudioControlService](../Audio/AudioControlService.cs). On its Windows audio thread, create and retain the typed NAudio enumerator before creating the volume catalog. Dispose it after the catalog, before COM shutdown, including on partial startup failure. Verify that repeated capture and catalog disposal leave each other usable. If this still depends on request order or breaks after Windows Audio restarts, replace the catalog's separate activation path with NAudio's public enumeration APIs. Preserve device IDs, notifications, per-app controls and mute recovery.
3. **Handle failures at both entry points.** Map an enumerator cast failure during readiness or stream creation to a stable, non-retrying error with recovery instructions. Log only the stage, exception type and HRESULT locally. Keep raw exceptions, cookies, pairing codes, device names and audio out of diagnostics. Preserve the existing authorization, single-listener and cleanup checks.
4. **Verify the packaged build on Windows and Safari.** Run the existing demo and browser tests, then repeat the hardware test with both permissions enabled. On the paired iPhone, open Audio, let the device list refresh, then listen to known PC playback. Confirm audible output, mute restoration, output switching, stop and revoke. Repeat after restarting the server and pairing again. If readiness succeeds but Safari reports an interrupted audio context, handle that separately with a tap to resume. Test PCM fallback only if decoding fails.

## Original reliability work (2026-12-24)

The original changes passed automated and demo checks. The following sections describe the original issue and implementation scope.

This plan is authoritative for the reported phone behavior: tapping **Listen to PC sound** shows `Could not connect to PC sound. Check the PC connection and sound permission.`

## Outcome

Make listening to Windows playback audio from the paired phone reliable and diagnosable.

The intended behavior is:

1. The phone distinguishes permission/session failures, unsupported or unavailable Windows playback devices, browser playback failures, and ordinary transport loss.
2. A valid phone with **Allow PC sound streaming** enabled can start a stream when Windows has an active default playback endpoint.
3. Loopback capture accepts the normal Windows playback formats instead of assuming only 32-bit float audio.
4. A temporary Wi-Fi/PC transport loss retries the audio stream with bounded backoff while the user is still listening; logout, revoke, permission-off, a permanent readiness error, or **Stop listening** ends the retry loop.
5. The stream remains one-listener-only, captures no audio to disk, does not replay mutations, and releases capture, mute, and WebSocket resources on every exit path.
6. Optional **Mute PC speakers while listening** continues to require audio-volume permission and always attempts to restore the previous state.

Acceptance criteria:

- With the demo provider, the phone receives ordered playable frames and the current regression suite remains green.
- With Windows playback formats of 32-bit float, 32-bit extensible, 16-bit PCM, 24-bit PCM, and 32-bit PCM, the capture pipeline produces valid 48 kHz stereo frames or a clear readiness error.
- When `allowSound` is off, the phone says to enable **Allow PC sound streaming**; it does not say the PC is unreachable.
- When pairing is invalid, the phone says to pair again; when remote HTTP is disallowed or HTTPS/origin checks fail, it reports the transport/security reason.
- When no active default playback device exists, the phone reports that Windows has no available playback endpoint and does not enter an endless reconnect loop.
- When the default playback device changes during listening, the stream either resumes from the new endpoint or reports a bounded, actionable device-change error and cleans up the old capture.
- A temporary socket close retries without re-pairing, with a visible `Reconnecting…` state and a maximum delay; explicit stop/revoke/logout prevents further attempts.
- Revoking the phone or turning off PC sound closes the stream, restores a muted speaker when applicable, and leaves the next listen attempt usable.
- No bearer token, audio data, or typed content is written to logs, local storage, or disk.

## Evidence and current failure boundary

The current flow was traced through `wwwroot/listen.js`, `Program.cs`, `Remote/RemoteSessionManager.cs`, `Audio/SoundStream.cs`, and `tests/listen.mjs` / `tests/RemoteChecks.cs`.

### Ranked causes

1. **Permission or handshake rejection is hidden by the browser API.** `listen.js` preflights `/api/status`, but `/api/audio/stream` is still a WebSocket upgrade. A 403/401/409 handshake failure reaches only `onerror`, and the UI emits the same generic connection message. Sound streaming is intentionally off at every server launch unless the launcher enables it.
2. **Loopback startup errors occur after WebSocket acceptance.** `SoundStreamService` constructs `WasapiLoopbackCapture` and calls `StartRecording` after accepting the socket. The server catches startup exceptions and sends a text `ended` message, but a client/network error can still race that message and show the generic error.
3. **Windows format handling is narrower than the design requires.** `LoopbackSoundSource` accepts only IEEE float or 32-bit extensible formats, then assumes every sample is a four-byte float. A normal endpoint using 16-bit or 24-bit PCM can fail even though Windows is playing sound.
4. **The implementation is bound to the default endpoint at construction and has no device-change recovery.** A default-output switch, unplugged headset, RDP endpoint change, or endpoint becoming inactive can terminate or invalidate capture without a fresh source.
5. **Browser playback failures are not classified consistently.** Opus decoding and Web Audio scheduling errors are separate from connection errors, but the current UI has limited recovery and no stream readiness/status contract.

The exact cause for the reported device cannot be proven from the generic browser message alone. The plan therefore adds deterministic diagnostics and tests before relying on a single guessed fix.

## Approach

### Slice 1 — Add an explicit audio-stream readiness contract

Extend `SoundStreamService` with a read-only readiness/status operation and map it from `Program.cs`, for example `GET /api/audio/stream/status`.

The endpoint must:

- require the normal paired-session middleware;
- report whether sound permission is enabled, whether the current session is valid, whether another listener is active, whether Windows is supported, and whether a default active playback endpoint can be opened;
- return a stable machine-readable reason code plus a user-safe message for non-ready states;
- never start a long-running stream, mute a device, or expose a token;
- avoid probing Windows on every status poll; cache only short-lived device capability information and invalidate it on capture/device errors.

Use the endpoint from `wwwroot/listen.js` before creating the WebSocket. Map known HTTP/status reason codes to specific phone guidance. Keep WebSocket errors as a fallback, but do not make them the primary diagnostic channel.

Suggested reason codes: `sound_permission_off`, `session_invalid`, `listener_busy`, `windows_required`, `no_playback_endpoint`, `unsupported_format`, `audio_service_unavailable`, `remote_https_required`, and `ready`.

### Slice 2 — Harden WASAPI loopback capture

Refactor `Audio/SoundStream.cs` into a capture component with explicit start, stop, format conversion, and device-change cleanup. Keep it on the dedicated capture path rather than the short-lived `AudioControlService` queue.

- Inspect the actual `WaveFormat` fields before reading samples.
- Convert IEEE float, extensible float, 16-bit PCM, 24-bit PCM, and 32-bit PCM to normalized stereo samples.
- Downmix multi-channel output deterministically to left/right and duplicate mono to both channels.
- Resample to the stream’s fixed 48 kHz stereo frame format without allocating per sample or allowing ring-buffer latency to grow.
- Treat malformed buffers and unsupported formats as a typed readiness/capture error, not an unhandled exception.
- Detect capture `RecordingStopped`, endpoint removal, and default-device changes. Stop the old source and create a new source only when the stream is still authorized and the client has not stopped listening.
- Preserve the 200 ms bounded ring and silence-fill behavior, but expose whether frames are real audio or startup silence for diagnostics only; do not send debug metadata in production audio frames.
- Ensure source disposal, mute restoration, `current` reset, and `SoundListening` reset happen exactly once on normal close, cancellation, capture failure, revoke, permission-off, and server shutdown.

Add small internal seams/interfaces around format conversion and capture events so the conversion and lifecycle behavior can be tested without a physical Windows device.

### Slice 3 — Improve phone UX and controlled recovery

Update `wwwroot/listen.js`, `wwwroot/index.html`, and `wwwroot/shell.css`:

- Show a preflight state such as `Checking PC audio…`, followed by the specific readiness message.
- Keep the current permission guidance, but distinguish **PC sound streaming permission** from **audio volume permission** required only for muting speakers.
- On a WebSocket close/error caused by a temporary transport failure, show `Reconnecting…` and retry the stream with bounded exponential backoff and jitter, capped at the existing connection policy maximum.
- Re-run readiness and authorization before every retry. Do not retry `sound_permission_off`, `session_invalid`, `listener_busy`, unsupported Windows, or no playback endpoint until a relevant foreground/online/device event occurs or the user taps Listen again.
- Stop retrying on explicit stop, logout, unpaired/revoked state, permission-off response, or a user-visible **Stop reconnecting** action.
- If Opus setup or decoding fails, close the Opus attempt cleanly and make one PCM fallback attempt where the server policy allows it; report a browser compatibility message if both paths fail.
- Keep audio buffers bounded and reset the jitter scheduler after reconnect so stale frames are discarded rather than played late.
- Add a visible level/packet state so the user can tell the difference between a connected silent PC and a failed stream.

Do not persist audio frames, queue state-changing operations, or automatically toggle PC mute during reconnect.

### Slice 4 — Server-side error and lifecycle semantics

Update `Audio/SoundStream.cs`, `Remote/RemoteSessionManager.cs`, and `Program.cs` so errors have consistent status and cleanup semantics:

- Check permission, pairing, PC power transition, one-listener ownership, and readiness before upgrading where possible.
- Use a typed stream-start failure that maps to the readiness endpoint and a safe WebSocket close code/message after upgrade.
- Keep the existing origin/host/HTTPS middleware and one-owner rule.
- Ensure `sound:off`, `remote:stop`, per-device revoke, revoke-all, logout, and power transition cancel the capture and cause the phone to stop or classify the resulting close correctly.
- Preserve optional mute behavior: acquire mute only after capture is ready, record the prior state, and restore it on every cleanup path. If restoration fails, retain the existing recovery marker and surface that condition to the launcher/checks.
- Avoid logging raw session IDs/tokens, audio samples, user text, or full network details.

## Decisions

| Question | Choice | Evidence | What would change it |
| --- | --- | --- | --- |
| Should the phone retry a failed audio stream? | Yes, only for classified temporary transport/device recovery; never for permission, pairing, unsupported format, or explicit stop. | Audio streaming is read-only, while the persistent-session plan already separates transport loss from authorization and requires fresh stream handshakes. | If repeated retries cause unacceptable battery/data use in manual trials, make retry opt-in with a longer cap. |
| Should the stream use PCM everywhere to maximize compatibility? | No. Keep Opus for supported browsers and use PCM as a bounded compatibility/diagnostic fallback. | Current design already uses Opus when WebCodecs is available and PCM for browsers without it; PCM is about 1.54 Mbps. | If iOS Safari testing shows WebCodecs/Opus is broadly unreliable, add a tested WASM decoder or make PCM the explicit remote-only fallback. |
| Should capture probe status open a permanent WASAPI stream? | No. Readiness must be short-lived and side-effect free; the actual stream owns capture. | Status is called before every connection/retry and must not leak capture handles or contend with the one-listener stream. | If Windows cannot expose endpoint format without opening capture, use a short probe with guaranteed disposal and cache its result briefly. |
| Should a silent PC be treated as failure? | No. Silence is valid; readiness is based on endpoint/capture availability, not signal amplitude. | The existing source deliberately silence-fills to keep a steady clock. | Only a user-facing “no sound detected” hint may be added after a timed connected state; it must not terminate the stream. |
| Should default-device changes be handled by transparent restart? | Yes, where the new endpoint is supported and authorization remains valid; otherwise stop with a specific device error. | The current implementation is tied to the default endpoint and has no recovery path. | If Windows endpoint notifications prove unreliable on tested systems, use bounded periodic re-probing while streaming. |

## Boundaries

- This work does not add microphones, two-way calls, recording, cloud relay, remote mixing, or public audio storage.
- It does not remove the explicit **Allow PC sound streaming** permission or the separate audio-volume permission for optional speaker muting.
- It does not bypass Windows protected-content limitations or guarantee DRM/application audio capture.
- It does not make audio lip-sync accurate; the existing latency target remains roughly under 300 ms where the network and browser permit it.
- It does not persist authorization or audio data; server restart still revokes in-memory sessions as documented.

## Verification

### Automated tests

1. Extend `tests/RemoteChecks.cs`:
   - readiness returns `sound_permission_off` before `sound:on`;
   - readiness returns `ready` for the demo provider;
   - one-listener conflict returns `listener_busy` without replacing the first stream;
   - permission-off, logout, per-device revoke, revoke-all, and power transition end the stream and leave cleanup complete;
   - stream startup failures produce a safe typed ended response and do not leave `SoundActive` set.
2. Add capture conversion tests (in `tests/RemoteChecks.cs` or a focused test file) for float, extensible float, 16/24/32-bit PCM, mono, stereo, and multi-channel input, including malformed/truncated buffers and clipping.
3. Extend `tests/listen.mjs`:
   - map readiness reason codes to actionable messages;
   - retry temporary socket failure with bounded backoff;
   - do not retry permission/session/device failures;
   - stop retries on logout/unpaired/explicit stop;
   - reset scheduling after a successful reconnect;
   - fall back once from Opus to PCM after decoder failure;
   - keep the current packet ordering and stereo playback assertions.
4. Extend `desktop/LauncherChecks.cs` / packaged `--check` to verify the permission and stream status contract without exposing tokens.
5. Keep all existing checks: JavaScript syntax, frontend/power/features/design checks, `smoke.mjs`, the full C# check assembly, and packaged launcher checks.

### Manual Windows/device matrix

- Default playback: built-in speakers, USB headset, Bluetooth headset, and HDMI/DisplayPort output.
- Endpoint formats: Windows settings configured to 48 kHz float, 44.1 kHz 16-bit PCM, 24-bit PCM, and 96 kHz where supported.
- Start with no sound, then start music/video; confirm silence is not reported as a connection failure and that audio appears when playback begins.
- Unplug/switch the default output during listening; confirm transparent recovery or a clear retryable device message.
- Disable **Allow PC sound streaming**, revoke the phone, log out, and stop the server while listening; confirm prompt closure and no stuck mute/active indicator.
- LAN HTTP on a supported browser and HTTPS/Tailscale on iPhone Safari; verify Secure-cookie/session behavior and the actual phone speaker output.
- Toggle **Mute PC speakers while listening**, force-close the client/server, restart, and confirm the marker restores the original mute state.
- Measure a clap/music latency sample and verify the stream remains bounded rather than accumulating delay.

## Documentation updates

Update `README.md`, `docs/DEVELOPER_GUIDE.md`, `docs/VALIDATION.md`, and the relevant audio section of `docs/BEYOND_LAN_IMPLEMENTATION.md` with:

- the separate PC-sound and audio-volume permissions;
- the readiness/error messages and the required Windows playback endpoint;
- supported capture formats and browser Opus/PCM behavior;
- automatic retry limits and the explicit stop/revoke behavior;
- endpoint/device-change limitations, latency expectations, and no-recording privacy guarantee;
- the manual Windows/iPhone test matrix and known protected-content limitations.

## Recovery

The change is reversible without data migration. If retry storms or capture regressions appear, disable **Allow PC sound streaming**, stop the server, and use the existing launcher recovery marker to restore PC mute. Revert the client retry path independently if needed; the readiness endpoint and server capture-format fixes can remain deployed. Existing permission-off, revoke-all, and session renewal controls remain the emergency way to terminate active listeners.
