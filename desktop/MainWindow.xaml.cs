using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Streams;

namespace MonitorRemoteDesktop;

public sealed record SessionRow(string Id, string Title, string Detail);

public sealed partial class MainWindow : Window {
    sealed record AddressChoice(string Address, string Name) { public override string ToString() => Name + " — " + Address; }
    static readonly Windows.UI.Color Green = Windows.UI.Color.FromArgb(255, 48, 209, 88), Orange = Windows.UI.Color.FromArgb(255, 255, 159, 10),
        Red = Windows.UI.Color.FromArgb(255, 255, 69, 58), Gray = Windows.UI.Color.FromArgb(255, 142, 142, 147);
    readonly Preferences prefs = Preferences.Load();
    readonly ServerController server = new();
    readonly DispatcherQueueTimer timer;
    readonly Tray tray;
    bool busy, exiting, ready, applyingPermissions, remoteActive, approving, soundActive, displayBlanked, shown;
    readonly ManagementRecovery recovery = new();
    CancellationTokenSource? poll;
    int activePort;
    DateTimeOffset? expires;
    string pairingCode = "", shownQr = "", shownSessions = "";
    PowerTaskView? powerTask;
    WolProfileResponse? wolProfile;
    string? warnedPowerTask;

    public MainWindow() {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        var scale = (double)GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96;
        AppWindow.Resize(new SizeInt32((int)(980 * scale), (int)(860 * scale)));
        if (AppWindow.Presenter is OverlappedPresenter presenter) { presenter.IsMaximizable = false; }

        tray = new Tray(WinRT.Interop.WindowNative.GetWindowHandle(this), Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"), "Monitor Remote");
        tray.Activate = RestoreWindow;
        tray.Items = () => [(1, "Show window", true), (0, "", true), (2, "Start server", !busy && !exiting && !server.Running), (3, "Stop server", !busy && !exiting && server.Running),
            (4, "Stop remote session", ready && remoteActive && !busy && !exiting),
            (8, "Unblank displays", ready && displayBlanked && !busy && !exiting),
            (7, "Cancel power task", ready && powerTask?.State is "pending" or "paused"), (0, "", true), (5, "Open controller", ready), (6, "Exit", true)];
        tray.Command = id => DispatcherQueue.TryEnqueue(async () => {
            switch (id) {
                case 1: RestoreWindow(); break;
                case 2: await Execute(Start); break;
                case 3: await Execute(Stop); break;
                case 4: await Execute(async () => Apply(await server.Send("remote:stop"))); break;
                case 5: OpenController(); break;
                case 6: await ExitApp(); break;
                case 7: await Execute(CancelPower); break;
                case 8: await Execute(async () => Apply(await server.Send("display:unblank"))); break;
            }
        });

        timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += async (_, _) => await Tick();
        RetryButton.Click += async (_, _) => await Tick(true);

        PortBox.Value = prefs.Port;
        AutoStartToggle.IsOn = prefs.AutoStart;
        PersistentSessionsToggle.IsOn = prefs.PersistentSessions;
        CertPathBox.Text = prefs.TlsCertificatePath ?? ""; CertPasswordBox.Password = prefs.TlsCertificatePassword ?? "";
        HostsBox.Text = prefs.AllowedHosts ?? ""; TlsPortBox.Value = prefs.TlsPort; PlainHttpToggle.IsOn = prefs.AllowPlainHttp;
        CreateLanCert.Click += async (_, _) => {
            if (server.Running || AddressBox.SelectedItem is not AddressChoice choice) {
                return;
            }
            if (!string.IsNullOrWhiteSpace(CertPathBox.Text) || !string.IsNullOrWhiteSpace(HostsBox.Text)) {
                LanCertInfo.Text = "Keep your existing HTTPS settings, or clear the certificate and host fields first.";
                return;
            }
            await Execute(async () => {
                var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MonitorRemote");
                var certificate = await Task.Run(() => LanCertificate.Create(choice.Address, root));
                CertPathBox.Text = prefs.TlsCertificatePath = certificate.Path;
                CertPasswordBox.Password = certificate.Password;
                prefs.TlsCertificatePassword = certificate.Password;
                HostsBox.Text = prefs.AllowedHosts = choice.Address;
                PlainHttpToggle.IsOn = prefs.AllowPlainHttp = false;
                prefs.Save();
                LanCertInfo.Text = $"HTTPS only for {choice.Address}. Transfer only the .cer to your iPhone. Verify SHA-256 {certificate.Fingerprint} before trusting it. Start the server and scan the new QR.";
                var folder = Path.Combine(Path.GetDirectoryName(certificate.Path)!, "iPhone");
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            });
        };
        CertPathBox.LostFocus += (_, _) => { prefs.TlsCertificatePath = CertPathBox.Text.Trim(); Save(); UpdateUrl(); };
        CertPasswordBox.LostFocus += (_, _) => { prefs.TlsCertificatePassword = CertPasswordBox.Password; Save(); };
        HostsBox.LostFocus += (_, _) => { prefs.AllowedHosts = HostsBox.Text.Trim(); Save(); UpdateUrl(); };
        TlsPortBox.ValueChanged += (_, args) => { if (!double.IsNaN(args.NewValue)) { prefs.TlsPort = (int)args.NewValue; Save(); UpdateUrl(); } };
        PlainHttpToggle.Toggled += (_, _) => { prefs.AllowPlainHttp = PlainHttpToggle.IsOn; Save(); };
        BrowseCertButton.Click += async (_, _) => {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".pfx"); picker.FileTypeFilter.Add(".p12");
            var file = await picker.PickSingleFileAsync();
            if (file != null) { CertPathBox.Text = file.Path; prefs.TlsCertificatePath = file.Path; Save(); UpdateUrl(); }
        };
        SignInToggle.IsOn = Preferences.StartsAtSignIn();

        StartButton.Click += async (_, _) => await Execute(Start);
        StopButton.Click += async (_, _) => await Execute(Stop);
        RestartButton.Click += async (_, _) => await Execute(async () => { await Stop(); await Start(); });
        RenewButton.Click += async (_, _) => await Execute(async () => { Apply(await server.Send("renew")); Log("Pairing code renewed; paired phones remain connected."); });
        RevokeButton.Click += async (_, _) => await Execute(async () => { Apply(await server.Send("revoke")); Log("All phone sessions revoked and pairing code renewed."); });
        foreach (var (toggle, command) in new[] { (ViewingToggle, "view"), (InputToggle, "input"), (AudioToggle, "audio"), (SoundToggle, "sound"), (MicToggle, "mic"), (PcPowerToggle, "pc-power") })
            toggle.Toggled += async (_, _) => {
                if (applyingPermissions) return;
                await Execute(async () => Apply(await server.Send(command + (toggle.IsOn ? ":on" : ":off"))));
            };
        RemoteStopButton.Click += async (_, _) => await Execute(async () => Apply(await server.Send("remote:stop")));
        UnblankButton.Click += async (_, _) => await Execute(async () => Apply(await server.Send("display:unblank")));
        RefreshWolButton.Click += (_, _) => RefreshWol();
        CopyWolProfileButton.Click += (_, _) => {
            if (wolProfile?.Primary is { } primary) {
                Copy($"PC: {wolProfile.PcName}\r\nAdapter: {primary.Name} ({primary.Type})\r\nMAC: {primary.Mac}\r\nBroadcast: {primary.Broadcast}\r\nPort: {primary.Port}");
            }
        };
        CopyWolCommandButton.Click += (_, _) => {
            if (!string.IsNullOrWhiteSpace(wolProfile?.SetupCommand)) {
                Copy(wolProfile.SetupCommand);
            }
        };
        CancelPowerButton.Click += async (_, _) => await Execute(CancelPower);
        ResumePowerButton.Click += async (_, _) => await Execute(async () => {
            if (powerTask is not { State: "paused" } task) return;
            var dialog = new ContentDialog { XamlRoot = ((FrameworkElement)Content).XamlRoot, Title = "Resume saved power task?", Content = $"{task.Action} at {task.DueAtUtc.ToLocalTime():g}. Keep the PC awake and server running.", PrimaryButtonText = "Resume task", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) Apply(await server.Send($"pc-power:resume:{task.Id}:{task.Revision}"));
        });
        CopyButton.Click += (_, _) => Copy(UrlBox.Text);
        CopyLogsButton.Click += (_, _) => Copy(DiagnosticsBox.Text);
        OpenButton.Click += (_, _) => OpenController();
        ExitButton.Click += async (_, _) => await ExitApp();
        RefreshAddressesButton.Click += (_, _) => RefreshAddresses();
        AddressBox.SelectionChanged += (_, _) => { prefs.Address = (AddressBox.SelectedItem as AddressChoice)?.Address; Save(); UpdateUrl(); };
        AutoStartToggle.Toggled += (_, _) => { prefs.AutoStart = AutoStartToggle.IsOn; Save(); };
        PersistentSessionsToggle.Toggled += async (_, _) => {
            if (applyingPermissions) return;
            prefs.PersistentSessions = PersistentSessionsToggle.IsOn;
            Save();
            if (ready) {
                var command = PersistentSessionsToggle.IsOn ? "sessions:persistent:on" : "sessions:persistent:off";
                await Execute(async () => {
                    Apply(await server.Send(command));
                    Log("Session policy set to " + (PersistentSessionsToggle.IsOn ? "persistent (no timeout)." : "finite (12h home / 2h remote)."));
                });
            } else {
                UpdateSessionPolicyText(prefs.PersistentSessions);
            }
        };
        PortBox.ValueChanged += (_, args) => { if (!double.IsNaN(args.NewValue)) { prefs.Port = (int)args.NewValue; Save(); } };
        var updatingSignIn = false;
        SignInToggle.Toggled += (_, _) => {
            if (updatingSignIn) return;
            try { Preferences.SetSignIn(SignInToggle.IsOn); }
            catch (Exception error) { updatingSignIn = true; SignInToggle.IsOn = !SignInToggle.IsOn; updatingSignIn = false; Log("Could not update sign-in setting: " + error.Message); }
        };
        server.Exited += () => DispatcherQueue.TryEnqueue(() => {
            if (!busy && !exiting && !server.Running) { Clear(); SetStatus("Server exited — press Start to retry", Red); Log("Owned server exited."); UpdateControls(); }
        });
        AppWindow.Closing += (_, e) => {
            if (exiting) return;
            e.Cancel = true;
            if (!prefs.CloseExplained) {
                tray.Balloon("Monitor Remote", "Still running in the system tray. Use Exit app to stop it.");
                prefs.CloseExplained = true; Save();
            }
            AppWindow.Hide();
        };
        Activated += async (_, _) => {
            if (shown) return;
            shown = true; RefreshAddresses(); RefreshWol(); timer.Start();
            if (prefs.AutoStart) await Execute(Start);
        };
        Clear(); SetStatus("Stopped", Gray);
        UpdateControls();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

    public void RestoreWindow() { AppWindow.Show(); if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized) p.Restore(); Activate(); }

    void SetStatus(string text, Windows.UI.Color dot) { StatusText.Text = text; StatusDot.Background = new SolidColorBrush(dot); }
    void Copy(string text) {
        try { if (text.Length > 0) { var package = new DataPackage(); package.SetText(text); Clipboard.SetContent(package); } }
        catch { Log("Clipboard unavailable. Try again."); }
    }
    void Save() { try { prefs.Save(); } catch { Log("Could not save preferences."); } }
    void Log(string message) {
        var lines = DiagnosticsBox.Text.Split('\r', '\n').Where(l => l.Length > 0).Append(DateTime.Now.ToString("HH:mm:ss") + " " + message).TakeLast(80);
        DiagnosticsBox.Text = string.Join("\r\n", lines);
        DiagnosticsBox.SelectionStart = DiagnosticsBox.Text.Length;
    }
    async Task Tick(bool force = false) {
        if (expires != null) ExpiryText.Text = expires > DateTimeOffset.UtcNow ? $"Expires in {Math.Ceiling((expires.Value - DateTimeOffset.UtcNow).TotalSeconds)} seconds" : "Expired — choose New pairing code";
        if (busy || exiting || poll != null || !server.Running || (!ready && !recovery.Active)) {
            return;
        }
        UptimeText.Text = $"Server uptime {server.Uptime.Elapsed:d\\.hh\\:mm\\:ss}";
        if (!force && !recovery.Due) {
            return;
        }
        using var request = new CancellationTokenSource();
        poll = request;
        RetryButton.IsEnabled = false;
        var rendering = false;
        try {
            var reply = await server.Send("status", request.Token);
            if (request.IsCancellationRequested || !server.Running) {
                return;
            }
            rendering = true;
            Apply(reply);
            if (recovery.Active) {
                server.Record("management recovered");
                Log("Connection restored.");
                ResetRecovery();
            }
        } catch (Exception error) {
            if (!request.IsCancellationRequested) {
                ConnectionFailed(error, rendering ? "display" : server.Stage);
            }
        } finally {
            if (poll == request) {
                poll = null;
                UpdateControls();
            }
        }
    }

    void CancelPoll() {
        poll?.Cancel();
        poll = null;
    }

    void ResetRecovery() {
        recovery.Reset();
        RecoveryPanel.Visibility = Visibility.Collapsed;
        ServerDetails.Visibility = Visibility.Visible;
    }

    void ConnectionFailed(Exception error, string stage) {
        if (!server.Running) {
            Clear();
            SetStatus("Server stopped", Red);
            Log(error.Message);
            return;
        }
        if (!recovery.Active) {
            var detail = $"Management {stage} failed ({error.GetType().Name})";
            server.Record(detail);
            Log(detail);
        }
        recovery.Failed();
        ready = false;
        expires = null;
        pairingCode = "";
        CodeText.Text = "";
        UpdateUrl();
        ServerDetails.Visibility = Visibility.Collapsed;
        RecoveryPanel.Visibility = Visibility.Visible;
        SetStatus("Reconnecting", Orange);
        RemoteStatus.Text = $"Access unconfirmed. Retry interval {recovery.DelaySeconds} s.";
        tray.SetTip("Monitor Remote - reconnecting, access unconfirmed");
    }

    async Task Execute(Func<Task> action) {
        if (busy || exiting) {
            return;
        }
        CancelPoll();
        busy = true;
        UpdateControls();
        try {
            await action();
        } catch (Exception error) {
            if (error is ManagementCommandException) {
                Log(error.Message);
            }
            ConnectionFailed(error, "action");
        } finally {
            busy = false;
            UpdateControls();
        }
    }
    async Task Start() {
        if (!string.IsNullOrWhiteSpace(prefs.TlsCertificatePath) && !File.Exists(prefs.TlsCertificatePath)) throw new FileNotFoundException("The HTTPS certificate file was not found. Check Advanced settings.");
        SetStatus("Starting…", Orange);
        if (!server.Running) activePort = prefs.Port;
        Apply(await server.Start(activePort, prefs));
        Log("Server ready on port " + activePort + ".");
    }
    async Task Stop() {
        if (powerTask?.State is "pending" or "paused") Log("Server stopping. Power task will restore paused on next launch.");
        SetStatus("Stopping…", Orange); Clear();
        await server.Stop();
        SetStatus("Stopped", Gray); Log("Server stopped; phone sessions disconnected.");
    }
    async Task CancelPower() {
        if (powerTask is { } task) Apply(await server.Send($"pc-power:cancel:{task.Id}:{task.Revision}"));
    }
    async Task ExitApp() {
        if (busy || exiting) return;
        CancelPoll();
        exiting = true; timer.Stop(); UpdateControls();
        try { await server.Stop(); }
        finally { tray.Dispose(); Close(); Application.Current.Exit(); }
    }
    void Apply(ManagementReply reply) {
        ready = reply.Running;
        SetStatus(ready ? "Running" : "Stopped", ready ? Green : Gray);
        pairingCode = reply.Code is { Length: 6 } c ? c : "";
        CodeText.Text = pairingCode.Length == 6 ? pairingCode[..3] + " " + pairingCode[3..] : "—";
        expires = reply.Expires;
        applyingPermissions = true;
        ViewingToggle.IsOn = reply.AllowViewing; InputToggle.IsOn = reply.AllowInput; AudioToggle.IsOn = reply.AllowAudio; MicToggle.IsOn = reply.AllowMic; SoundToggle.IsOn = reply.AllowSound; PcPowerToggle.IsOn = reply.AllowPcPower;
        PersistentSessionsToggle.IsOn = reply.PersistentSessions;
        applyingPermissions = false;
        UpdateSessionPolicyText(reply.PersistentSessions);
        powerTask = reply.PowerTask;
        var powerText = reply.PowerError ?? (powerTask == null ? "No power task scheduled." : $"{powerTask.Action} · {powerTask.DueAtUtc.ToLocalTime():g} · {(powerTask.State == "paused" ? "Paused after server restart" : powerTask.State)}");
        if (PowerTaskText.Text != powerText) PowerTaskText.Text = powerText;
        ResumePowerButton.Visibility = powerTask?.State == "paused" ? Visibility.Visible : Visibility.Collapsed;
        if (powerTask is { State: "pending" } warning && warning.DueAtUtc - DateTimeOffset.UtcNow <= TimeSpan.FromSeconds(10) && warnedPowerTask != warning.Id) {
            warnedPowerTask = warning.Id; tray.Balloon("PC power task due", $"{warning.Action} is due shortly. Open Monitor Remote to cancel.");
        }
        MicHint.Text = "Requires HTTPS, Banana at 48 kHz, empty Input 2 and unused VBAN row 8. Any paired phone can replace the desk mic while allowed.";
        if (reply.MicRecovery) {
            MicHint.Text = "Check Banana after interruption. Turn off B1 on Input 2, disable the phone row 8 and restore Input 1 B1 when ready.";
        }
        if (reply.MicSender != null) {
            MicHint.Text = "Phone mic from " + reply.MicSender + " to Input 2 / B1. Turn off to disconnect.";
        }
        soundActive = reply.SoundActive;
        displayBlanked = reply.DisplayBlanked;
        remoteActive = reply.RemoteState is "Remote control active" or "Screen sharing active" || soundActive || reply.MicSender != null;
        var session = (reply.MicSender == null ? "" : "Phone mic → B1 · ") + (reply.RemoteState ?? "Idle") + (reply.DisplayName == null ? "" : " · " + reply.DisplayName) + (soundActive ? " · Streaming PC sound" : "") + (displayBlanked ? " · Displays blanked" : "");
        SessionText.Text = session; RemoteStatus.Text = session == "Idle" ? "Remote viewing idle" : session;
        UnblankButton.Visibility = displayBlanked ? Visibility.Visible : Visibility.Collapsed;
        var trayText = (reply.MicSender == null ? "Monitor Remote · " : "Phone mic → B1 · ") + (reply.RemoteState ?? "Idle") + (soundActive ? " · sound" : "") + (displayBlanked ? " · blanked" : "");
        tray.SetTip(trayText);
        UpdateUrl(); UpdateSessions(reply.Sessions ?? []);
        if (reply.Pending is { Length: > 0 } && !approving) { approving = true; _ = Approve(reply.Pending[0]); }
    }
    async Task Approve(PendingPairing request) {
        try {
            RestoreWindow();
            var dialog = new ContentDialog {
                XamlRoot = Content.XamlRoot, Title = "Approve connection?", PrimaryButtonText = "Approve", CloseButtonText = "Deny", DefaultButton = ContentDialogButton.Close,
                Content = new StackPanel { Spacing = 6, Children = {
                    new TextBlock { Text = "A device outside your home network wants to control this PC.", TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "Address: " + request.Address },
                    new TextBlock { Text = "Device: " + request.Label, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "Approve only if this is you.", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold } } }
            };
            var close = DispatcherQueue.GetForCurrentThread().CreateTimer();
            close.Interval = TimeSpan.FromSeconds(110); close.IsRepeating = false; close.Tick += (_, _) => dialog.Hide(); close.Start();
            var answer = await dialog.ShowAsync();
            close.Stop();
            try { Apply(await server.Send((answer == ContentDialogResult.Primary ? "approve:" : "deny:") + request.Id)); Log((answer == ContentDialogResult.Primary ? "Approved" : "Denied") + " remote device " + request.Address + "."); }
            catch (IOException) { Log("Approval request expired."); }
        } catch (Exception error) { Log("Approval prompt failed: " + error.Message); }
        finally { approving = false; }
    }
    void Clear() {
        CancelPoll();
        ResetRecovery();
        UptimeText.Text = "";
        ready = false; expires = null; pairingCode = ""; shownQr = ""; shownSessions = ""; SessionsList.ItemsSource = null; NoSessionsText.Visibility = Visibility.Visible; CodeText.Text = "—"; ExpiryText.Text = ""; UrlBox.Text = ""; QrImage.Opacity = 0; QrImage.Source = null;
        applyingPermissions = true; ViewingToggle.IsOn = InputToggle.IsOn = AudioToggle.IsOn = SoundToggle.IsOn = MicToggle.IsOn = PcPowerToggle.IsOn = false; PersistentSessionsToggle.IsOn = prefs.PersistentSessions; applyingPermissions = false;
        UpdateSessionPolicyText(prefs.PersistentSessions);
        powerTask = null; PowerTaskText.Text = "Power task status unavailable while server is stopped."; ResumePowerButton.Visibility = Visibility.Collapsed;
        remoteActive = false; soundActive = false; displayBlanked = false; UnblankButton.Visibility = Visibility.Collapsed; SessionText.Text = "Idle"; RemoteStatus.Text = "Remote viewing idle"; tray.SetTip("Monitor Remote");
    }
    static string Device(string agent) =>
        agent.Contains("iPhone") ? "iPhone" : agent.Contains("iPad") ? "iPad" : agent.Contains("Android") ? "Android phone" : agent.Contains("Windows") ? "Windows browser" : agent.Contains("Macintosh") ? "Mac browser" : "Browser";
    void UpdateSessionPolicyText(bool persistent) {
        SessionPolicyText.Text = persistent
            ? "Persistent sessions (until revoked or server restart)"
            : "Finite sessions (12h home / 2h remote)";
    }
    void UpdateSessions(SessionView[] sessions) {
        var key = string.Join(",", sessions.Select(s => $"{s.Id}:{(s.Persistent ? 1 : 0)}:{s.Expires?.ToUnixTimeSeconds() ?? 0}:{s.LastSeen?.ToLocalTime().ToString("HH:mm") ?? ""}"));
        NoSessionsText.Visibility = sessions.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (key == shownSessions) return;
        shownSessions = key;
        SessionsList.ItemsSource = sessions.OrderByDescending(s => s.Started).Select(s => {
            var expiryText = s.Persistent || s.Expires == null
                ? "until revoked"
                : "until " + s.Expires.Value.ToLocalTime().ToString("HH:mm");
            var seenText = s.LastSeen == null ? "" : " · active " + s.LastSeen.Value.ToLocalTime().ToString("HH:mm");
            return new SessionRow(
                s.Id,
                (s.Remote ? "Away from home · " : "Home network · ") + s.Address,
                Device(s.Label) + " · paired " + s.Started.ToLocalTime().ToString("HH:mm") + " · " + expiryText + seenText
            );
        }).ToList();
    }
    async void RevokeSession_Click(object sender, RoutedEventArgs e) {
        if (sender is not Button { Tag: string id }) return;
        await Execute(async () => { Apply(await server.Send("session:revoke:" + id)); Log("Revoked one phone session."); });
    }
    void UpdateControls() {
        var idle = !busy && !exiting;
        RetryButton.IsEnabled = idle && poll == null && recovery.Active;
        PersistentSessionsToggle.IsEnabled = idle && !recovery.Active;
        StartButton.IsEnabled = idle && !server.Running;
        StopButton.IsEnabled = idle && server.Running;
        RestartButton.IsEnabled = idle;
        RenewButton.IsEnabled = RevokeButton.IsEnabled = idle && ready;
        CopyButton.IsEnabled = ready && UrlBox.Text.Length > 0; OpenButton.IsEnabled = ready;
        MicToggle.IsEnabled = ready && idle && UrlBox.Text.StartsWith("https://");
        CreateLanCert.IsEnabled = idle && !server.Running && AddressBox.SelectedItem != null;
        ViewingToggle.IsEnabled = AudioToggle.IsEnabled = SoundToggle.IsEnabled = PcPowerToggle.IsEnabled = ready && idle;
        CancelPowerButton.IsEnabled = ready && idle && powerTask?.State is "pending" or "paused";
        ResumePowerButton.IsEnabled = ready && idle && PcPowerToggle.IsOn && powerTask?.State == "paused";
        InputToggle.IsEnabled = ready && ViewingToggle.IsOn && idle;
        RemoteStopButton.IsEnabled = ready && remoteActive && idle;
        UnblankButton.IsEnabled = ready && displayBlanked && idle;
        CopyWolProfileButton.IsEnabled = wolProfile?.Primary != null;
        CopyWolCommandButton.IsEnabled = !string.IsNullOrWhiteSpace(wolProfile?.SetupCommand);
    }
    void RefreshWol() {
        try {
            var profile = WakeOnLan.Inspect();
            wolProfile = profile;
            if (profile.Primary is { } primary) {
                WolSummaryText.Text = $"{profile.PcName} · {primary.Name} ({primary.Type})\r\nMAC {primary.Mac} · Broadcast {primary.Broadcast} · UDP port {primary.Port}";
            } else {
                WolSummaryText.Text = "No eligible LAN adapter with a MAC address was found.";
            }
            var lines = new List<string>();
            foreach (var item in profile.Checks) {
                var tag = item.Status switch {
                    "ready" => "[Ready]",
                    "warning" => "[Note]",
                    "action" => "[Action]",
                    _ => "[Unknown]"
                };
                lines.Add($"{tag} {item.Label}: {item.Detail}");
            }
            WolChecksText.Text = string.Join("\r\n", lines);
        } catch (Exception error) {
            WolSummaryText.Text = "Could not inspect Wake-on-LAN readiness: " + error.Message;
            WolChecksText.Text = "";
        }
        UpdateControls();
    }
    void RefreshAddresses() {
        var selected = prefs.Address;
        try {
            var choices = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Where(a => { var b = a.Address.GetAddressBytes(); return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31; })
                    .Select(a => new AddressChoice(a.Address.ToString(), n.Name))).ToArray();
            AddressBox.Items.Clear();
            foreach (var choice in choices) AddressBox.Items.Add(choice);
            AddressBox.SelectedIndex = Array.FindIndex(choices, a => a.Address == selected);
            if (AddressBox.SelectedIndex < 0 && choices.Length > 0) AddressBox.SelectedIndex = 0;
            if (choices.Length == 0) Log("No private LAN IPv4 address found. Connect the PC to home Wi-Fi or Ethernet, then refresh.");
        } catch { Log("Could not enumerate network adapters."); }
        UpdateUrl(); UpdateControls();
    }
    void UpdateUrl() {
        var secureHost = string.IsNullOrWhiteSpace(prefs.TlsCertificatePath) ? null : prefs.AllowedHosts?.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var text = !ready ? "" : secureHost != null ? $"https://{secureHost}:{prefs.TlsPort}" : AddressBox.SelectedItem is AddressChoice choice ? $"http://{choice.Address}:{activePort}" : "";
        if (UrlBox.Text != text) UrlBox.Text = text;
        // The QR carries the current pairing code in the URL fragment (never sent to the server), so scanning fills the code box.
        var payload = text.Length == 0 ? "" : pairingCode.Length == 6 ? text + "#code=" + pairingCode : text;
        if (payload == shownQr) return;
        shownQr = payload;
        if (payload.Length == 0) { QrImage.Opacity = 0; QrImage.Source = null; return; }
        _ = ShowQr(payload);
    }
    async Task ShowQr(string text) {
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.Q);
        var png = new PngByteQRCode(data).GetGraphic(8);
        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(png.AsBuffer());
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        if (shownQr != text) return;
        QrImage.Source = image; QrImage.Opacity = 1;
    }
    void OpenController() {
        if (!ready) return;
        try { Process.Start(new ProcessStartInfo($"http://127.0.0.1:{activePort}") { UseShellExecute = true }); }
        catch { Log("Could not open browser. Copy the phone URL instead."); }
    }
}
