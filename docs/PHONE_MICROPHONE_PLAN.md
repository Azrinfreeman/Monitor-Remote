# Use an iPhone as a Windows microphone

Option A implements temporary replacement on B1. Follow the [iPhone setup and recovery instructions](../README.md#use-an-iphone-as-your-b1-microphone). The separate B2 route below is for comparison only. Monitor Remote never sends the phone to B2.

## Which microphone should Windows apps hear?

Keep the existing Windows input, **Voicemeeter Out B1**, selected in the calling app. In Banana, B1 is a mix sent to Windows. The B1 button on each input strip determines whether that source joins the mix. See the [Banana routing diagram](https://vb-audio.com/Voicemeeter/VoicemeeterBanana_UserManual.pdf#page=10) and [Windows device names](https://vb-audio.com/Voicemeeter/VoicemeeterBanana_UserManual.pdf#page=18).

| Mode | Desk mic on Input 1 | Phone on Input 2 | Windows app input |
| --- | --- | --- | --- |
| Normal | B1 on | B1 off | Voicemeeter Out B1 |
| Temporary replacement | B1 off | B1 on | Voicemeeter Out B1 |
| Separate mic through an isolated B2 | B1 on | B1 off, B2 on | Voicemeeter Out B2 in the second app |

The table assumes the original mic was live on B1. Preserve any existing mute. Leave phone monitoring on A1, A2 and A3 off to avoid feedback.

**Routing check on the target PC.** Banana 2.1.3.0 runs at 48 kHz. Hardware Input 1 was the only strip feeding B1. Hardware Input 2 had no device or bus assignment. The first VBAN incoming row was already enabled for Input 3. Leave it alone. Although no strip fed B2, an enabled outgoing VBAN row selected bus index 4, which corresponds to B2 in Banana, with another host as its destination. Sending the phone to B2 could forward speech to that host. Verify the source and destination in Banana before use. Treat B2 as unavailable unless the user deliberately isolates it. Recheck all assignments at setup because they can change.

## Optional manual workaround

Use [VBAN Talkie for iPhone](https://apps.apple.com/my/app/vban-talkie/id1541587241) on trusted local Wi-Fi. It sends the phone mic directly to Banana and operates independently of Monitor Remote's pairing, encryption and Stop controls.

1. Mute the call while setting up. In Talkie, allow microphone and local network access. Set the destination to the PC's LAN address, UDP port 6980, and a distinct stream name such as `PhoneMic`. Choose mono, 48 kHz, 16-bit PCM.
2. In Banana's **VBAN → Incoming Streams**, use an unused audio row. Match the name, iPhone source address and port, select **In #2** and enable the row. Keep all bus buttons on Input 2 off. Leave existing streams, VBAN text commands and global settings alone. See [VBAN setup](https://vb-audio.com/Voicemeeter/VoicemeeterBanana_UserManual.pdf#page=44).
3. Speak near the phone and verify the incoming indicator and Input 2 meter. Turn off B1 on Input 1, then turn on B1 on Input 2. Verify the calling app's microphone meter follows the phone alone before unmuting the call.
4. To finish, mute the call, turn off B1 on Input 2, stop Talkie and disable only the new incoming row. Restore Input 1's original B1 state. Check the desk mic before unmuting. A dropped connection does not reverse this manual switch.

Use headphones for listening while speaking. Avoid public networks and router port forwarding. VBAN stream names and source addresses alone do not authenticate a paired phone.

## Built-in Safari feature

[LanCertificate](../desktop/LanCertificate.cs) creates an IP-specific server certificate and a public issuer certificate. The launcher keeps the server key on Windows and discards the issuer key. Verify the issuer fingerprint and follow [Apple's trust instructions](https://support.apple.com/en-us/102390). A trusted HTTPS origin is required for [Safari microphone access](https://webkit.org/blog/7763/a-closer-look-into-webrtc/).

[Phone controls](../wwwroot/phone-mic.js) check permission and stop capture when the page is hidden. The [audio worklet](../wwwroot/mic-worklet.js) resamples to mono 48 kHz PCM16. Each 10 ms frame carries a four-byte sequence number and 960 audio bytes. The client ends the session if its outgoing queue exceeds ten frames or a frame is over 250 ms old.

[PhoneMicrophone](../Audio/PhoneMicrophone.cs) accepts one paired sender at a time over same-origin WSS. It checks frame length and sequence, limits each one-second window to 125 frames and ends a stalled read after two seconds. Only a deliberate restore message requests the desk mic back. A recovery marker under %LocalAppData%/MonitorRemote warns about interrupted switches. Audio stays in memory.

[PhoneMicRoute](../Audio/PhoneMicRoute.cs) uses the [Voicemeeter Remote API](https://download.vb-audio.com/Download_CABLE/VoicemeeterRemoteAPI.pdf#page=13). It splits each frame into two 240-sample packets for localhost UDP port 6980. It checks the mixer before setup and periodically while streaming. After at least ten frames and a signal above 0.001 on Input 2, it disconnects Input 1 from B1 before enabling Input 2 on B1. Leave the mixer unchanged during use. Mixer writes are separate and manual edits can race them.

## Verification

Run the [standard checks](../README.md#checks-and-real-device-acceptance) and the packaged launcher with `--check` for synthetic tests. The optional `dotnet tests/bin/Debug/net10.0/MonitorRemote.Checks.dll --check-phone-route` test changes the real mixer temporarily. It sends a test tone through row 8 with Input 2 sends off and checks cleanup. Run it only with an unused Input 2 and row 8.

For real-device acceptance, mute the call and confirm the application input meter follows the phone alone. Verify mute, restore, lock, Wi-Fi loss, revocation and restart. Check for echo and delay with PC sound enabled and headphones connected. Confirm no phone signal reaches the existing B2 destination.
