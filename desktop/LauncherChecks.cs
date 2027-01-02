using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

static class LauncherChecks {
    public static async Task<int> Run() {
        var results = new List<string>();
        void Check(bool condition, string message) {
            if (!condition) throw new Exception(message);
            results.Add("PASS: " + message);
        }
        var previous = Environment.GetEnvironmentVariable("MONITOR_DEMO");
        var previousPower = Environment.GetEnvironmentVariable("MONITOR_PC_POWER_FILE");
        var previousMuteMarker = Environment.GetEnvironmentVariable("MONITOR_MUTE_MARKER");
        var previousBlankMarker = Environment.GetEnvironmentVariable("MONITOR_BLANK_MARKER");
        var powerRoot = Path.Combine(Path.GetTempPath(), "MonitorRemote-LauncherChecks-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("MONITOR_PC_POWER_FILE", Path.Combine(powerRoot, "pc-power.json"));
        Environment.SetEnvironmentVariable("MONITOR_MUTE_MARKER", Path.Combine(powerRoot, "mute-marker.txt"));
        Environment.SetEnvironmentVariable("MONITOR_BLANK_MARKER", Path.Combine(powerRoot, "blank-marker.json"));
        Environment.SetEnvironmentVariable("MONITOR_DEMO", "1");
        using var server = new ServerController();
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new TcpListener(IPAddress.Any, port);
        listener.ExclusiveAddressUse = true;
        using var handler = new HttpClientHandler { CookieContainer = new CookieContainer() };
        using var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(3) };
        async Task<HttpResponseMessage> Pair(string code) {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/pair") {
                Content = new StringContent(JsonSerializer.Serialize(new { code }), Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Origin", http.BaseAddress!.ToString().TrimEnd('/'));
            request.Headers.Add("X-Monitor-Request", "1");
            return await http.SendAsync(request);
        }
        try {
            var status = await server.Start(port);
            Check(status.Running && status.Code?.Length == 6, "readiness reports authoritative pairing state");
            Check(!status.AllowViewing && !status.AllowInput && !status.AllowAudio, "remote permissions disabled on launch");
            Check(!status.AllowPcPower && status.PowerTask == null && status.PowerError == null, "PC power disabled with isolated empty storage");
            Check((await server.Send("pc-power:on")).AllowPcPower && !(await server.Send("pc-power:off")).AllowPcPower, "independent PC power permission switch");
            bool commandConflict = false;
            try { await server.Send("pc-power:cancel:missing:1"); } catch (ManagementCommandException) { commandConflict = true; }
            Check(commandConflict && (await server.Send("status")).Running, "expected power conflict preserves management connection");
            Check((await http.GetAsync("/")).IsSuccessStatusCode, "packaged static assets served");
            using (var pipe = new NamedPipeClientStream(".", server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous)) {
                using var timeout = new CancellationTokenSource(3000);
                await pipe.ConnectAsync(timeout.Token);
                await ManagementProtocol.Write(pipe, new ManagementRequest(1, "wrong", "revoke"), timeout.Token);
                var denied = await ManagementProtocol.Read<ManagementReply>(pipe, timeout.Token);
                Check(denied.Error == "Unauthorized" && denied.Code == null, "unauthorized management cannot access pairing code");
            }
            Check((await server.Send("status")).Code == status.Code, "unauthorized command did not rotate code");
            Check((await Pair(status.Code!)).IsSuccessStatusCode, "pairing through packaged server");
            Check(status.PersistentSessions, "persistent sessions enabled by default on launch");
            var pairedStatus = await server.Send("status");
            var cookieToken = handler.CookieContainer.GetCookies(http.BaseAddress!)["session"]?.Value ?? "";
            var run = server.RunId;
            var recovery = new ManagementRecovery();
            using (var blocked = new NamedPipeClientStream(".", server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous)) {
                await blocked.ConnectAsync(3000);
                var probeTask = server.Send("status");
                Check((await http.GetAsync("/api/status")).IsSuccessStatusCode, "paired HTTP works while management is blocked");
                try {
                    await probeTask;
                    throw new Exception("Expected a status timeout.");
                } catch (OperationCanceledException) {
                    recovery.Failed();
                }
            }
            Check(recovery.Active && !recovery.Due, "lost status schedules recovery");
            for (var attempt = 0; attempt < 8; attempt++) {
                recovery.Failed();
            }
            Check(recovery.DelaySeconds == 30, "probe backoff capped at 30 seconds");
            var recoveredStatus = await server.Send("status");
            recovery.Reset();
            Check(!recovery.Active && server.RunId == run && recoveredStatus.Sessions?.Single().Id == pairedStatus.Sessions?.Single().Id,
                "management resumes without replacing the server or pairing");
            using var large = new MemoryStream();
            await ManagementProtocol.Write(large, recoveredStatus with { DisplayName = new string('x', 8192) }, CancellationToken.None);
            large.Position = 0;
            var decoded = await ManagementProtocol.Read<ManagementReply>(large, CancellationToken.None);
            Check(decoded.DisplayName?.Length == 8192, "large status reply reads across chunks");
            var serializedReply = JsonSerializer.Serialize(pairedStatus);
            Check(pairedStatus.Sessions?.Length == 1 && pairedStatus.Sessions[0].Persistent && pairedStatus.Sessions[0].Expires == null, "paired device reports persistent non-expiring session");
            Check(cookieToken.Length > 0 && !serializedReply.Contains(cookieToken), "management reply never exposes raw session token");
            using (var secondHandler = new HttpClientHandler { CookieContainer = new CookieContainer() })
            using (var secondHttp = new HttpClient(secondHandler) { BaseAddress = http.BaseAddress, Timeout = TimeSpan.FromSeconds(3) }) {
                using var pairTwo = new HttpRequestMessage(HttpMethod.Post, "/api/pair") {
                    Content = new StringContent(JsonSerializer.Serialize(new { code = status.Code }), Encoding.UTF8, "application/json")
                };
                pairTwo.Headers.Add("Origin", http.BaseAddress!.ToString().TrimEnd('/'));
                pairTwo.Headers.Add("X-Monitor-Request", "1");
                Check((await secondHttp.SendAsync(pairTwo)).IsSuccessStatusCode, "second phone pairs");
                var twoSessions = (await server.Send("status")).Sessions!;
                Check(twoSessions.Length == 2, "launcher lists both paired devices");
                var firstId = twoSessions.First().Id;
                var afterRevokeOne = await server.Send("session:revoke:" + firstId);
                Check(afterRevokeOne.Sessions?.Length == 1, "per-device revoke removes only targeted device");
                var statusOne = (await http.GetAsync("/api/status")).IsSuccessStatusCode;
                var statusTwo = (await secondHttp.GetAsync("/api/status")).IsSuccessStatusCode;
                Check(statusOne != statusTwo, "revoked phone fails while other phone stays authorized");
            }
            Check(!(await server.Send("sessions:persistent:off")).PersistentSessions, "local switch forces finite session policy");
            Check((await server.Send("sessions:persistent:on")).PersistentSessions, "local switch restores persistent session policy");
            await Pair(status.Code!);
            Check((await server.Send("view:on")).AllowViewing && (await server.Send("input:on")).AllowInput && (await server.Send("audio:on")).AllowAudio, "local switches enable independent feature permissions");
            var audioResponse = await http.GetAsync("/api/audio/devices");
            Check(audioResponse.IsSuccessStatusCode && (await audioResponse.Content.ReadAsStringAsync()).Contains("demo-microphone"), "packaged synthetic audio endpoints available");
            var identity = MonitorRemoteDesktop.LanCertificate.Create("127.0.0.1", powerRoot);
            using var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(identity.Path, identity.Password);
            Check(cert.HasPrivateKey && cert.MatchesHostname("127.0.0.1"), "generated LAN identity matches the selected IP");
            Check(!(await server.Send("status")).AllowMic, "phone mic starts disabled");
            Check((await server.Send("mic:on")).AllowMic, "local mic permission is independent");
            var micStatus = await http.GetStringAsync("/api/audio/mic/status");
            Check(micStatus.Contains("HTTPS"), "insecure phone mic setup rejected");
            Check(!(await server.Send("remote:stop")).AllowMic, "stop disarms phone mic");
            var soundStatusOffText = await (await http.GetAsync("/api/audio/stream/status")).Content.ReadAsStringAsync();
            Check(soundStatusOffText.Contains("sound_permission_off") && !soundStatusOffText.Contains(cookieToken), "packaged audio readiness reports sound_permission_off without exposing token");
            Check((await server.Send("sound:on")).AllowSound, "local switch enables PC sound streaming");
            var soundStatusReadyText = await (await http.GetAsync("/api/audio/stream/status")).Content.ReadAsStringAsync();
            Check(soundStatusReadyText.Contains("\"ready\":true") && !soundStatusReadyText.Contains(cookieToken), "packaged audio readiness reports ready when sound streaming is enabled");
            Check(!(await server.Send("sound:off")).AllowSound, "local switch disables PC sound streaming");
            var renewed = await server.Send("renew");
            Check(renewed.AllowViewing && renewed.AllowInput && renewed.AllowAudio, "renewal preserves local permissions");
            Check(renewed.Code != status.Code && renewed.Expires > status.Expires, "renewal rotates code and resets expiry");
            Check((await http.GetAsync("/api/status")).IsSuccessStatusCode, "renewal preserves existing sessions");
            Check((await Pair(status.Code!)).StatusCode == HttpStatusCode.Unauthorized, "old code invalid after renewal");
            var revoked = await server.Send("revoke");
            Check(revoked.Code != renewed.Code, "revocation rotates code");
            Check((await http.GetAsync("/api/status")).StatusCode == HttpStatusCode.Unauthorized, "revocation invalidates sessions");
            Check((await Pair(revoked.Code!)).IsSuccessStatusCode, "new code pairs after revocation");
            using (var pipe = new NamedPipeClientStream(".", server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous)) {
                using var timeout = new CancellationTokenSource(3000);
                await pipe.ConnectAsync(timeout.Token);
                try { await pipe.WriteAsync(Encoding.UTF8.GetBytes(new string('x', 4097)), timeout.Token); }
                catch (IOException) { /* The server may close immediately at the size limit. */ }
            }
            Check((await server.Send("status")).Running, "oversized message leaves management available");
            await server.Send("pc-power:on");
            using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/pc-power/tasks") {
                Content = new StringContent(JsonSerializer.Serialize(new { requestId = Guid.NewGuid().ToString("D"), action = "shutdown", mode = "delay", delaySeconds = 600 }), Encoding.UTF8, "application/json")
            }) {
                request.Headers.Add("Origin", http.BaseAddress!.ToString().TrimEnd('/')); request.Headers.Add("X-Monitor-Request", "1");
                Check((await http.SendAsync(request)).StatusCode == HttpStatusCode.Accepted && (await server.Send("status")).PowerTask?.State == "pending", "packaged power task appears in local management");
            }
            await server.Stop();
            listener.Start();
            Check(!server.Running, "graceful stop frees port and releases process");
            bool conflict = false;
            try { await server.Start(port); } catch { conflict = true; }
            Check(conflict && !server.Running, "occupied port reports failure and cleans up owned process");
            listener.Stop();
            var restarted = await server.Start(port);
            Check(!restarted.AllowViewing && !restarted.AllowInput && !restarted.AllowAudio, "restart resets local permissions");
            Check(!restarted.AllowPcPower && restarted.PowerTask?.State == "paused", "restart restores saved power task paused with permission off");
            var enabled = await server.Send("pc-power:on");
            Check(enabled.PowerTask?.State == "paused", "enabling power does not resume saved task");
            var saved = enabled.PowerTask!;
            var resumed = await server.Send($"pc-power:resume:{saved.Id}:{saved.Revision}");
            Check(resumed.PowerTask?.State == "pending", "local management explicitly resumes saved task");
            Check((await server.Send($"pc-power:cancel:{saved.Id}:{resumed.PowerTask!.Revision}")).PowerTask == null, "local management cancels resumed task");
            Check((await http.GetAsync("/api/status")).StatusCode == HttpStatusCode.Unauthorized, "restart revokes old sessions");
            server.Dispose();
            await Task.Delay(500);
            listener.Start();
            Check(true, "closing job terminates owned server and frees port");
            listener.Stop();
            using var secure = new ServerController();
            var secureStatus = await secure.Start(port, new Preferences {
                TlsCertificatePath = identity.Path,
                TlsCertificatePassword = identity.Password,
                AllowPlainHttp = false,
                TlsPort = port
            });
            using var timeoutMic = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = timeoutMic.Token;
            var origin = $"https://127.0.0.1:{port}";
            var cookies = new CookieContainer();
            using var https = new HttpClient(new HttpClientHandler {
                CookieContainer = cookies,
                ServerCertificateCustomValidationCallback = (_, leaf, _, _) => cert.Equals(leaf)
            });
            using var pairMic = new HttpRequestMessage(HttpMethod.Post, origin + "/api/pair");
            pairMic.Headers.Add("Origin", origin);
            pairMic.Headers.Add("X-Monitor-Request", "1");
            pairMic.Content = System.Net.Http.Json.JsonContent.Create(new { code = secureStatus.Code });
            using var paired = await https.SendAsync(pairMic, token);
            Check(paired.IsSuccessStatusCode, "HTTPS pairing with the generated LAN server identity");
            var endpoint = new Uri($"wss://127.0.0.1:{port}/api/audio/mic");
            ClientWebSocket NewMic(string site) {
                var socket = new ClientWebSocket();
                socket.Options.Cookies = cookies;
                socket.Options.RemoteCertificateValidationCallback = (_, leaf, _, _) => cert.Equals(leaf);
                socket.Options.SetRequestHeader("Origin", site);
                return socket;
            }
            async Task ExpectDenied(string site, string label) {
                using var rejected = NewMic(site);
                try {
                    await rejected.ConnectAsync(endpoint, token);
                    throw new Exception(label);
                } catch (WebSocketException) {
                    Check(true, label);
                }
            }
            async Task<string> ReadMic(ClientWebSocket socket) {
                var bytes = new byte[512];
                var received = await socket.ReceiveAsync(bytes.AsMemory(), token);
                return Encoding.UTF8.GetString(bytes, 0, received.Count);
            }
            await ExpectDenied(origin, "WSS microphone denied by default");
            await secure.Send("mic:on");
            await ExpectDenied("https://example.invalid", "cross-origin microphone denied");
            using var mic = NewMic(origin);
            await mic.ConnectAsync(endpoint, token);
            Check(await ReadMic(mic) == "ready", "authorized demo microphone opens");
            await ExpectDenied(origin, "second sender denied");
            var frame = new byte[964];
            for (var index = 0; index < 10; index++) {
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(frame, index);
                await mic.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, token);
            }
            Check(await ReadMic(mic) == "live", "ten PCM frames activate simulated B1");
            await mic.SendAsync("restore"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
            Check((await ReadMic(mic)).Contains("restored"), "explicit stop restores simulated B1");
            await mic.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
            async Task WaitForRelease() {
                while ((await secure.Send("status")).MicSender != null) {
                    await Task.Delay(25, token);
                }
            }
            await WaitForRelease();
            using var malformed = NewMic(origin);
            await malformed.ConnectAsync(endpoint, token);
            Check(await ReadMic(malformed) == "ready", "malformed stream test connected");
            await malformed.SendAsync(frame.AsMemory(0, 963), WebSocketMessageType.Binary, true, token);
            Check((await ReadMic(malformed)).Contains("Invalid microphone stream"), "short PCM frame rejected");
            await malformed.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
            await WaitForRelease();
            using var stalled = NewMic(origin);
            await stalled.ConnectAsync(endpoint, token);
            Check(await ReadMic(stalled) == "ready", "idle stream test connected");
            await WaitForRelease();
            Check(!token.IsCancellationRequested, "idle sender disconnected");
            using var revokedMic = NewMic(origin);
            await revokedMic.ConnectAsync(endpoint, token);
            Check(await ReadMic(revokedMic) == "ready", "new microphone connection after stop");
            await secure.Send("revoke");
            try {
                await ReadMic(revokedMic);
            } catch (WebSocketException) {
                // Revocation may abort a pending read.
            }
            await WaitForRelease();
            Check((await secure.Send("status")).MicSender == null, "revocation releases the microphone");
            await secure.Stop();
            results.Add("No real capture, mouse/keyboard injection, audio changes or physical monitor commands were issued. GUI, iPhone, sign-in startup and forced launcher crash need manual trials.");
            return 0;
        } catch (Exception error) { results.Add("FAIL: " + error); return 1; }
        finally {
            await server.Stop();
            Environment.SetEnvironmentVariable("MONITOR_DEMO", previous);
            Environment.SetEnvironmentVariable("MONITOR_PC_POWER_FILE", previousPower);
            Environment.SetEnvironmentVariable("MONITOR_MUTE_MARKER", previousMuteMarker);
            Environment.SetEnvironmentVariable("MONITOR_BLANK_MARKER", previousBlankMarker);
            if (Path.GetDirectoryName(powerRoot) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(powerRoot).StartsWith("MonitorRemote-LauncherChecks-") && Directory.Exists(powerRoot)) Directory.Delete(powerRoot, true);
            var report = Environment.GetEnvironmentVariable("MONITOR_CHECK_REPORT") ?? Path.Combine(AppContext.BaseDirectory, "launcher-check-results.txt");
            File.WriteAllLines(report, results);
        }
    }
}
