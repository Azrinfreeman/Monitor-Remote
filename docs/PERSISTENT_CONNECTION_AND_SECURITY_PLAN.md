# Persistent Phone Connection and Security Implementation Plan

Status: **Recovery implemented on 2027-01-02.** The launcher retries status checks while the server process lives. The phone retries transient first-load failures. The original incident trigger, native window behavior and overnight Safari operation remain unverified. See [validation results](VALIDATION.md).
Authoritative plan path: `docs/PERSISTENT_CONNECTION_AND_SECURITY_PLAN.md`.
Baseline inspected: current checkout on 2026-12-23.

## January follow-up for connections lost after several hours

**Goal.** Keep the existing pairing when the server is still running. Recover from a delayed launcher check or an interrupted Safari reload without pressing Restart. Explain when a new pairing is actually required.

### Evidence from the January 2 review

- The user's screenshot shows the Windows launcher reporting a lost connection with Start disabled and Stop enabled. Those buttons indicate the launcher still sees a live process. During review the current server served the controller on loopback (HTTP 200) and rejected an unauthenticated status request (HTTP 401 as expected). This verifies the web listener at check time only. The launcher's private management pipe and the phone session are separate.
- The blank QR, empty session list and disabled Off switches come from clearing the launcher UI. They do not prove that permissions were revoked or that remote access ended. Treat this as the primary issue. Safari reload recovery is a separate follow-up.
- The Windows launcher started at 01:54:58 and its current server started at 13:10:00 local time. The audit log records persistent mode at 01:55:20, pairing at 01:55:43, permissions enabled again at 13:10:04–07 and pairing at 13:10:14. No matching application crash appeared in the Windows logs reviewed. The available records do not identify who or what started the later server.
- [Launcher polling](../desktop/MainWindow.xaml.cs) runs every second while ready. [ServerController.Send](../desktop/ServerController.cs) times out after two seconds. A single failed poll calls `Clear()`, which sets `ready` to false. Polling stops even if the child process is alive. The launcher suggests restarting. This path does not itself restart the process.
- [PairingState](../PairingState.cs) applies no time limit in persistent mode. A real server restart loses the in-memory session. The [pairing response](../Program.cs) also issues a browser session cookie without a persistent expiry in this mode. Losing that cookie is a separate possible cause of a new pairing prompt.
- In the [frontend test harness](../tests/frontend.mjs), a simulated first status timeout left zero retry timers. The same happened when status succeeded and the first monitor request timed out. After a successful page load the same timeout scheduled one retry. A 401 correctly stopped retries. This reproduces a recovery gap in [app.js](../wwwroot/app.js). The original multi-hour incident remains unconfirmed.

### Implementation and remaining checks

Treat steps 1 and 2 as one launcher fix. Reproduce the screenshot in demo mode first. Separate failures in the pipe connection, reply read, decoding and UI update. The current catch block covers both retrieval and rendering. Check that the management listener in [LocalManagement](../LocalManagement.cs) is still accepting connections after a failed request. If the listener task exits unexpectedly, surface that failure and recover the listener without resetting the web host or pairing state.

In [the launcher layout](../desktop/MainWindow.xaml), make the status readable at the screenshot's window width and scaling. Show “Reconnecting” with a separate explanation that phone access may still be active. Mark permissions and remote session state as unconfirmed. Hide stale pairing codes. Keep Stop server available during recovery, including backoff. Never show an unverified Off or Idle state.

1. **Identify each disconnect.** Extend the existing audit log with server start, stop request and origin, exit code, uptime and a per-run identifier unrelated to credentials. Record the first failed management check, recovery and unexpected exit even while the launcher is busy. Distinguish a missing cookie, an invalid session and a network failure internally. Keep client authentication errors generic. Never log cookies, pairing codes, pipe secrets, raw requests or audio. Limit repeated errors.
2. **Recover the launcher without restarting.** In `MainWindow` and `ServerController`, distinguish process exit from failed communication. While the owned process lives, show “Checking server connection”, disable commands that need current status and retry only the read-only status request. Keep one request in flight, back off to a maximum of 30 seconds and offer Retry now. On success, refresh state from the server. Cancel retries on explicit Stop, Restart or Exit. Ignore late replies from an older process. If repeated probes fail, show diagnostics and keep manual recovery available. Do not automatically kill or replace a live server.
3. **Recover Safari after a reload.** Use the existing reconnect supervisor for unknown initial authorization as well as previously connected sessions. Retry transient failures with bounded backoff while visible. Stop on a confirmed 401, logout, explicit cancellation or a policy denial. Check authorization with `/api/status` independently of monitor enumeration. A monitor failure should offer a display retry while keeping other available controls usable. Coalesce foreground, online and page restoration events. Keep existing Wake-on-LAN behavior. Never replay input, audio changes or power requests, or restart microphone capture automatically.
4. **Review actual exits separately.** If diagnostics show an unexpected exit, reproduce that failure and fix its cause before considering a bounded restart policy. Preserve explicit stops and revocations. Keep the existing in-memory authorization boundary for this change. Remembering a phone across a true restart or browser session loss would require a separate opt-in design, trusted HTTPS, protected credentials and durable revocation. Never restore microphone, input or power permissions automatically.

### Verification and release

- Reproduce the reported window state at the supplied 1444 x 1236 image size and at the minimum supported window width. Check for clipped status text, a false Off or Idle indication, a blank QR placeholder and an inaccessible Stop action. Verify the phone can still make a paired read-only request while only the management channel is delayed.
- [Launcher checks](../desktop/LauncherChecks.cs) should exercise the same recovery logic used by the UI. Delay a status reply beyond two seconds, then drop several replies in demo mode. Verify one child PID, one paired session, unchanged permissions and automatic recovery. Test exit during polling, Stop during retry, a stale reply after Restart and a permanent pipe failure. Confirm each event has a distinct, sanitized diagnosis.
- Extend `node tests/frontend.mjs` for the two reproduced first-load failures, 401, policy denial, duplicate resume events and cancellation. Verify one retry at a time and no repeated writes. Run `node tests/smoke.mjs`, `node tests/listen.mjs`, `node tests/phone-mic.mjs`, the .NET checks and packaged launcher `--check` before release.
- Run a 24-hour trial with the real Windows launcher and iPhone Safari. Cross the 2-hour and 12-hour marks, then test screen lock, Wi-Fi interruption, Safari reload and PC sleep/wake. Compare the server run identifier and pairing before and after each event. With the same server and valid cookie, the phone should recover without a new code once reachable. Check that interrupted microphone capture stays off. Separately confirm an intentional server restart and explicit revocation require fresh pairing.
- Record actual results in [validation](VALIDATION.md) and update the [operating instructions](../README.md) after implementation. Keep the December plan below as the original design record.

## December 2026 baseline

### Outcome

The paired phone should remain authorized indefinitely until the user explicitly logs out, revokes that phone, renews the pairing code with revocation enabled, or the server's local authorization state is reset. The browser should automatically reconnect after temporary network loss, tab suspension, Wi-Fi changes, or PC wake without asking the user to pair again.

“No timeout” applies to **authorization and idle state**. It cannot make a TCP/WebSocket connection survive a sleeping PC, a closed browser, a lost Wi-Fi link, or a device being offline; those transports must reconnect when available.

Acceptance criteria:

1. A valid paired device is not rejected merely because a fixed 12-hour/2-hour session lifetime elapsed or because it was idle.
2. A temporary disconnect automatically reconnects using the existing authorization, with bounded backoff and no mutation replay.
3. Logout, per-device revoke, revoke-all/new pairing code, server restart policy, and security-state reset immediately invalidate the affected authorization.
4. The server remains protected by HTTPS, HttpOnly/Secure/SameSite cookies, LAN/remote policy, CSRF/origin checks, pairing throttles, request limits, and audit logging.
5. A stolen phone/browser profile can be removed from the launcher without affecting other paired devices.
6. The remote desktop and audio WebSockets close and clean up when their authorization is revoked, even though the underlying paired device authorization is persistent.

## Approach

### Slice 1 — Persistent authorization contract

Extend `PairingState` so a session has no automatic expiry. Keep `Started` and a nullable/explicitly non-expiring state for management display, but remove `Expiry > now` from `Valid` and `SessionId` for persistent sessions. Preserve the short approval window for remote pairing requests and the ten-minute pairing-code lifetime; those are one-time authorization flows, not phone-session lifetimes.

Affected files:

- `PairingState.cs`: persistent session records, explicit revocation, status representation, migration-safe handling of existing sessions.
- `Program.cs`: cookie lifetime must not impose a browser-side expiry; continue using `HttpOnly`, `SameSite=Strict`, and `Secure` when HTTPS is active.
- `ManagementProtocol.cs`, `LocalManagement.cs`, and `desktop/MainWindow.xaml.cs`: show `Persistent`/`Until revoked` rather than a misleading countdown.
- `wwwroot/app.js`, `wwwroot/ui.js`, and `wwwroot/remote.js`: treat authorization as durable and transport connectivity as separate state.

Migration decision: existing sessions created by the current build should either be upgraded to persistent sessions in memory on startup or be revoked on upgrade. The recommended choice is **revoke existing sessions once on the first persistent-session migration**, because old cookies were issued with finite client-side Max-Age and cannot be reliably distinguished from stale or copied credentials. The phone then pairs once again and remains persistent afterward.

### Slice 2 — Reconnect without re-pairing

Add a connection supervisor in the phone client. It should:

- retry after offline, network-change, visibility return, and PC wake;
- use bounded exponential backoff with jitter while disconnected;
- reset the backoff after a successful authenticated response;
- keep the current page state and queued UI intent separate;
- never replay power, display, audio, or input mutations automatically;
- stop retrying after explicit logout, revoke, or a user-selected “Stop reconnecting” action;
- resume remote/audio streams only after a fresh authorized session start, with a new revision/session handshake.

The server remains stateless between HTTP requests except for its persistent authorization registry. A sleeping PC still cannot answer requests; the existing Wake-on-LAN recovery path remains the mechanism for waking it.

### Slice 3 — Security hardening for persistent access

1. **Transport:** require HTTPS for non-loopback/LAN deployment. Keep HTTP available only for explicit local development/demo mode and make the launcher surface the weaker mode clearly. Validate certificate configuration before enabling remote access.
2. **Cookie security:** use an opaque, high-entropy token in an HttpOnly, Secure, SameSite=Strict cookie. Do not place tokens, pairing codes, or secrets in `localStorage`, URLs, Shortcut parameters, logs, audit records, or error text. Set an explicit `Path=/` and avoid broad `Domain` cookies.
3. **CSRF and origin protection:** enforce same-origin `Origin`/`Host` checks for state-changing API requests and WebSocket upgrades, plus the existing request marker where used. Reject cross-site requests before parsing or dispatching mutations.
4. **Device-level revocation:** retain a stable non-secret session/device ID for the launcher. Add revoke-one-device and revoke-all actions, and make revocation close active remote/audio sessions immediately.
5. **Pairing protection:** retain short-lived six-digit pairing codes, approval for remote pairing, per-address throttling, pending-request caps, and code rotation on revoke. Add a visible list of paired devices with first-seen, last-seen, address, label, and revoke controls; never show the cookie token.
6. **Request and WebSocket limits:** keep payload limits, per-operation validation, one-owner rules for remote/audio streams, heartbeat/liveness cleanup for abandoned WebSockets, and bounded send/receive cancellation. A WebSocket liveness timeout is a transport cleanup measure, not an authorization expiry.
7. **Audit and privacy:** log pairing, approval, logout, revoke, failed/throttled attempts, and security-setting changes without secrets, typed content, frame data, or full IPs unless the existing audit policy explicitly permits them.
8. **At-rest protection:** persist only the minimum session metadata needed for restart persistence. Prefer a platform-protected store (Windows DPAPI/user-scoped protection) for any persisted token material; otherwise keep persistent authorization in memory and require re-pairing after server restart. Do not write raw bearer tokens to JSON.
9. **Operational escape hatch:** retain a local launcher action to revoke all devices and renew the pairing code. Add a security setting to disable persistent sessions and force finite lifetimes for users who prefer that policy.

### Slice 4 — Tests and rollout

Implement tests before changing the default behavior:

- `tests/PowerChecks.cs` / `tests/RemoteChecks.cs`: persistent sessions survive simulated time advancement and remain invalid after explicit logout, per-device revoke, revoke-all, and migration reset.
- `tests/frontend.mjs`: reconnect remains visible and retries after transport loss without re-pairing; logout cancels retries; mutations are not replayed; successful reconnect resets backoff.
- `tests/smoke.mjs`: persistent cookie has no finite Max-Age, remains HttpOnly/SameSite, and is Secure under HTTPS.
- `desktop/LauncherChecks.cs`: paired-device listing and revoke-one/revoke-all behavior work through local management; no session token is exposed in pipe replies or launcher logs.
- Add negative tests for cross-origin mutation, missing/incorrect request marker, insecure remote HTTP, oversized payloads, throttled pairing, and revoked WebSocket authorization.

Roll out behind a preference/feature flag for one release. Show the current policy in the launcher and phone UI. After migration telemetry-free local checks pass, make persistent sessions the default for newly paired devices.

## Decisions

| Question | Proposed choice | Evidence | What would change it |
| --- | --- | --- | --- |
| Does “no timeout” mean an immortal TCP/WebSocket? | No; it means no automatic authorization expiry. | `PairingState` currently expires sessions at 12 hours/2 hours, while `remote.js` already has heartbeat and socket cleanup. | If the user explicitly requires a single uninterrupted transport, the OS/browser/PC-sleep limits still make that impossible; only reconnect semantics can be changed. |
| Should sessions survive explicit revoke or logout? | No. Revocation and logout are authoritative security controls. | Current `Logout`, `RevokeSession`, and revoke-all events already terminate authorization and notify remote/audio services. | Only a separate recovery/re-pair action could restore access. |
| Should raw tokens be persisted to disk? | No by default. Keep authorization in memory or protect any persisted secret with Windows DPAPI. | Persistent bearer tokens in plaintext would make “no timeout” equivalent to indefinite local credential theft. | A platform-protected credential store is available and tested on every target OS. |
| Should remote desktop streams be immortal? | No; stream liveness cleanup remains. | A dead socket must release capture/input/audio resources; this is independent of session lifetime. | None; resource cleanup is required for safety and reliability. |

## Boundaries

- This plan does not unlock the Windows lock screen after Wake-on-LAN.
- It does not add a public cloud relay, account system, native iOS app, or remote identity provider.
- It does not bypass browser, TCP, Wi-Fi, router, PC sleep, or monitor power-state behavior.
- It does not disable explicit user revocation or security controls to simulate “never expires.”

## Verification

Every material behavior must be verified with both a deterministic test and a manual observation:

| Criterion | Verification | Expected result |
| --- | --- | --- |
| No automatic authorization expiry | Advance fake `TimeProvider` beyond former 2-hour/12-hour windows, call authenticated API | Request remains authorized |
| Explicit revocation | Revoke one session and revoke all from launcher; call API/WebSocket afterward | HTTP returns 401; active streams close; other devices remain connected for per-device revoke |
| Reconnect | Drop the server/network, restore it, leave the phone page open | Phone reconnects without pairing and does not replay mutations |
| Security cookies | Inspect `Set-Cookie` in HTTP tests under HTTPS | HttpOnly, Secure, SameSite=Strict, no finite Max-Age for persistent policy, no token in body/URL |
| CSRF/origin protection | Submit state-changing requests from an invalid Origin or without required marker | Rejected before dispatch |
| Pairing throttles | Exceed failed-attempt thresholds | 429 response, audit event, no session issued |
| Sleep/WoL boundary | Sleep PC, wake with existing phone Shortcut, wait for reconnect | Page shows offline while PC sleeps, reconnects after wake, and calls `/api/pc-power/awake` once |
| Resource cleanup | Close/revoke a remote and audio stream | Capture/input/audio resources are released and no retry loop remains |

Run the existing build and check commands after implementation, then perform a manual two-device trial: pair two phones, leave one idle overnight, revoke only one, and confirm the other remains authorized.

## Documentation updates

Update `README.md`, `docs/DEVELOPER_GUIDE.md`, `docs/VALIDATION.md`, `docs/PROJECT_STATE.md`, `docs/tutorial/pc-power.md` and generated `docs/tutorial/pc-power.html` with:

- the distinction between persistent authorization and reconnectable transports;
- the exact revoke/logout/re-pair recovery steps;
- HTTPS and LAN/remote deployment requirements;
- the persistent-session security tradeoff and how to opt into finite sessions;
- the fact that PC sleep still requires Wake-on-LAN and that the Windows lock screen remains in force.

## Recovery

The migration must be reversible by a launcher setting or environment flag that restores finite session lifetimes. A “Revoke all and renew pairing code” action is the emergency recovery path. If a release causes reconnect storms or unexpected authorization persistence, disable the feature flag, restart the server, revoke all sessions, and require fresh pairing.
