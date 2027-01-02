using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;

sealed class PhoneMicrophone : IDisposable {
    readonly PairingState pairing;
    readonly RemoteSessionManager remote;
    readonly object sync = new();
    readonly string marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MonitorRemote", "phone-mic-active");
    CancellationTokenSource? active;
    TaskCompletionSource? finished;
    string? owner;
    string? sender;
    bool allowed;
    bool recovery;

    public PhoneMicrophone(PairingState pairing, RemoteSessionManager remote) {
        this.pairing = pairing;
        this.remote = remote;
        recovery = !DesktopDisplayCatalog.Demo && File.Exists(marker);
        pairing.Revoked += Revoke;
    }

    public ManagementReply Status(ManagementReply reply) {
        lock (sync) {
            return reply with { AllowMic = allowed, MicSender = sender, MicRecovery = recovery };
        }
    }

    public void SetAllowed(bool value) {
        lock (sync) {
            allowed = value;
            if (!value) {
                active?.Cancel();
            }
        }
    }

    void Revoke(string? token) {
        lock (sync) {
            if (token == null || token == owner) {
                active?.Cancel();
            }
        }
    }

    public async Task StopForPower(CancellationToken token) {
        SetAllowed(false);
        Task? pending;
        lock (sync) {
            pending = finished?.Task;
        }
        if (pending != null) {
            await pending.WaitAsync(token);
        }
    }

    string? Check(HttpContext context) {
        if (!context.Request.IsHttps) {
            return "Open the HTTPS link from the PC before using the microphone.";
        }
        if (remote.PcPowerTransition || !DesktopDisplayCatalog.Interactive()) {
            return "Unlock the PC and wait for power actions to finish.";
        }
        lock (sync) {
            if (!allowed) {
                return "Enable Phone microphone in the PC launcher.";
            }
            if (active != null) {
                return "A phone microphone is already connected.";
            }
        }
        return null;
    }

    public void Map(WebApplication app) {
        app.MapGet("/api/audio/mic/status", (HttpContext context) => Results.Ok(new { error = Check(context) }));
        app.Map("/api/audio/mic", Handle);
    }

    async Task Handle(HttpContext context) {
        if (!context.WebSockets.IsWebSocketRequest || Check(context) != null) {
            context.Response.StatusCode = 403;
            return;
        }
        var token = FeatureApi.Owner(context);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        lock (sync) {
            if (!allowed || active != null || !pairing.Valid(token)) {
                context.Response.StatusCode = 409;
                return;
            }
            active = session;
            finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            owner = token;
            sender = context.Connection.RemoteIpAddress?.ToString() ?? "Phone";
        }
        try {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await Run(socket, session.Token);
        } finally {
            lock (sync) {
                owner = null;
                sender = null;
                active = null;
                finished?.TrySetResult();
            }
        }
    }

    async Task Run(WebSocket socket, CancellationToken token) {
        PhoneMicRoute? route = null;
        var message = "Microphone stopped. Check the B1 buttons on the PC.";
        bool marked = false;
        try {
            if (!DesktopDisplayCatalog.Demo) {
                route = new PhoneMicRoute();
                await route.Prepare(token);
            }
            await Notify(socket, "ready", token);
            AuditLog.Write("phone-mic ready");
            var buffer = new byte[965];
            var clock = Stopwatch.StartNew();
            long nextCheck = 0;
            long window = 0;
            int count = 0;
            uint sequence = 0;
            bool live = false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            while (true) {
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
                token.ThrowIfCancellationRequested();
                var elapsed = clock.ElapsedMilliseconds;
                if (!pairing.Valid(owner!) || remote.PcPowerTransition) {
                    break;
                }
                if (elapsed >= nextCheck) {
                    if (!DesktopDisplayCatalog.Interactive()) {
                        break;
                    }
                    route?.Verify(live);
                    nextCheck = elapsed + 100;
                }
                if (frame.MessageType == WebSocketMessageType.Text && frame.EndOfMessage &&
                    buffer.AsSpan(0, frame.Count).SequenceEqual("restore"u8)) {
                    if (route != null) {
                        route.RestoreDesk = true;
                    }
                    message = live ? "Desk microphone restored on B1." : "Phone microphone stopped.";
                    break;
                }
                if (elapsed - window >= 1000) {
                    window = elapsed;
                    count = 0;
                }
                count++;
                if (count > 125 || frame.MessageType != WebSocketMessageType.Binary || !frame.EndOfMessage ||
                    frame.Count != 964 || BinaryPrimitives.ReadUInt32LittleEndian(buffer) != sequence) {
                    message = "Invalid microphone stream. Check B1 and reconnect.";
                    break;
                }
                sequence++;
                route?.Send(buffer.AsSpan(4, 960));
                if (!live && sequence >= 10 && (route == null || route.Level > 0.001f)) {
                    if (route != null) {
                        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                        File.WriteAllText(marker, "Check B1 on Input 1 and Input 2 and VBAN row 8.");
                        marked = true;
                        await route.Switch(token);
                    }
                    live = true;
                    await Notify(socket, "live", token);
                }
                if (!live && elapsed > 15000) {
                    message = "No signal on Input 2. Check VBAN and speak when starting.";
                    break;
                }
            }
        } catch (Exception error) {
            AuditLog.Write($"phone-mic ended {error.GetType().Name}");
            if (error is MicRouteException) {
                message = error.Message;
            }
        } finally {
            if (route != null) {
                await route.DisposeAsync();
                if (route.NeedsRecovery) {
                    message = "Check Banana. Disable Input 2 B1 and re-enable Input 1 B1 when ready.";
                }
                if (marked && !route.NeedsRecovery) {
                    try {
                        File.Delete(marker);
                    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                        AuditLog.Write("phone-mic marker cleanup failed");
                    }
                }
                lock (sync) {
                    recovery = route.NeedsRecovery || File.Exists(marker);
                }
            }
            AuditLog.Write("phone-mic stopped");
        }
        if (socket.State == WebSocketState.Open) {
            using var close = new CancellationTokenSource(1000);
            try {
                await Notify(socket, message, close.Token);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ended", close.Token);
            } catch (Exception error) when (error is WebSocketException or OperationCanceledException) {
                // The phone has already disconnected.
            }
        }
    }

    static Task Notify(WebSocket socket, string text, CancellationToken token) {
        return socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, token);
    }

    public void Dispose() {
        pairing.Revoked -= Revoke;
        SetAllowed(false);
    }
}
