using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

sealed record BlankMarkerDocument(int Version, SavedMonitorBrightness[] Monitors);
sealed record BlankStatusResult(bool Requested, bool Confirmed, bool Blanked, bool Simulated, bool Dimmed = false, string? Warning = null);

// Keeps monitors receiving a pure-black signal so firmware auto power-off timers do not trigger.
// The overlay runs in an owned child process (--blank-worker) with local input/lock escape and
// crash-safe DDC/CI brightness restoration via a marker file.
sealed class DisplayBlankService : IDisposable {
    readonly object sync = new();
    readonly SemaphoreSlim gate = new(1, 1);
    readonly RemoteSessionManager remote;
    Process? worker;
    OwnedJob? job;
    bool blanked;
    bool demoBlanked;
    int generation;
    string? lastError;

    public DisplayBlankService(RemoteSessionManager remote) {
        this.remote = remote;
    }

    public static string MarkerPath {
        get {
            var overridePath = Environment.GetEnvironmentVariable("MONITOR_BLANK_MARKER");
            if (!string.IsNullOrWhiteSpace(overridePath)) {
                return overridePath;
            }
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(appData, "MonitorRemote", "blank-brightness.json");
        }
    }

    static bool IsDemo => Environment.GetEnvironmentVariable("MONITOR_DEMO") == "1";

    public bool IsBlanked {
        get {
            lock (sync) {
                return blanked;
            }
        }
    }

    public string? LastError {
        get {
            lock (sync) {
                return lastError;
            }
        }
    }

    public async Task<BlankStatusResult> StartBlank(bool dimBrightness, CancellationToken cancellation = default) {
        await gate.WaitAsync(cancellation);
        try {
            lock (sync) {
                if (blanked) {
                    return new BlankStatusResult(true, false, true, IsDemo, dimBrightness);
                }
            }
            remote.BeginBlanking();
            if (IsDemo) {
                lock (sync) {
                    blanked = true;
                    demoBlanked = true;
                    lastError = null;
                }
                return new BlankStatusResult(true, false, true, true, dimBrightness);
            }
            if (!OperatingSystem.IsWindows()) {
                remote.EndBlanking();
                throw new FeatureException(503, "Blank screen mode requires Windows.");
            }
            if (!DesktopDisplayCatalog.Interactive()) {
                remote.EndBlanking();
                throw new FeatureException(409, "Unlock Windows and return to the normal desktop before blanking displays.");
            }

            var marker = Path.GetFullPath(MarkerPath);
            var releaseFile = Path.Combine(Path.GetTempPath(), "MonitorRemote-blank-" + Guid.NewGuid().ToString("N") + ".ready");
            var newJob = new OwnedJob();
            var info = WorkerStartInfo(releaseFile, dimBrightness, marker);
            var process = new Process { StartInfo = info };
            int myGeneration;
            try {
                process.Start();
                newJob.Add(process);
                File.WriteAllText(releaseFile, "");
                var readyLine = await process.StandardOutput.ReadLineAsync(cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                if (readyLine == null || !readyLine.StartsWith("ready", StringComparison.Ordinal)) {
                    var stderr = await process.StandardError.ReadToEndAsync(CancellationToken.None);
                    throw new IOException(string.IsNullOrWhiteSpace(stderr) ? "Blank screen worker did not start." : stderr.Trim());
                }
                var dimmed = readyLine == "ready:dimmed";
                string? warning = null;
                if (dimBrightness && !dimmed) {
                    warning = "Screen is blanked, but monitor brightness could not be dimmed via DDC/CI.";
                }
                lock (sync) {
                    worker = process;
                    job = newJob;
                    blanked = true;
                    demoBlanked = false;
                    lastError = null;
                    generation++;
                    myGeneration = generation;
                }
                _ = WatchExit(process, newJob, myGeneration);
                return new BlankStatusResult(true, false, true, false, dimmed, warning);
            } catch (Exception error) when (error is IOException or Win32Exception or OperationCanceledException or TimeoutException) {
                newJob.Dispose();
                process.Dispose();
                remote.EndBlanking();
                await RecoverBrightnessInternal(CancellationToken.None);
                throw new FeatureException(500, "Could not blank displays: " + error.Message);
            } finally {
                TryDeleteFile(releaseFile);
            }
        } finally {
            gate.Release();
        }
    }

    async Task WatchExit(Process process, OwnedJob ownedJob, int myGeneration) {
        try {
            await process.WaitForExitAsync(CancellationToken.None);
        } catch (Exception error) when (error is InvalidOperationException or Win32Exception) {
            // Process already gone.
        }
        var shouldCleanup = false;
        lock (sync) {
            if (generation == myGeneration) {
                worker = null;
                job = null;
                blanked = false;
                demoBlanked = false;
                shouldCleanup = true;
            }
        }
        if (shouldCleanup) {
            ownedJob.Dispose();
            process.Dispose();
            try {
                await RecoverBrightnessInternal(CancellationToken.None);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
                lock (sync) {
                    lastError = "Could not restore saved monitor brightness: " + error.Message;
                }
            }
            remote.EndBlanking();
        }
    }

    public async Task<BlankStatusResult> StopBlank(CancellationToken cancellation = default) {
        await gate.WaitAsync(cancellation);
        try {
            return await StopBlankUnlocked(cancellation);
        } finally {
            gate.Release();
        }
    }

    async Task<BlankStatusResult> StopBlankUnlocked(CancellationToken cancellation) {
        Process? currentWorker;
        OwnedJob? currentJob;
        bool wasDemo;
        bool wasBlanked;
        lock (sync) {
            currentWorker = worker;
            currentJob = job;
            wasDemo = demoBlanked;
            wasBlanked = blanked;
            if (currentWorker != null || wasDemo || wasBlanked) {
                generation++;
            }
            worker = null;
            job = null;
            blanked = false;
            demoBlanked = false;
        }

        if (currentWorker != null) {
            try {
                if (!currentWorker.HasExited) {
                    await currentWorker.StandardInput.WriteLineAsync("unblank");
                    await currentWorker.StandardInput.FlushAsync(cancellation);
                }
            } catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) {
                // Fall back to job termination below.
            }
            try {
                using var waitTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                waitTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                await currentWorker.WaitForExitAsync(waitTimeout.Token);
            } catch (Exception error) when (error is OperationCanceledException or InvalidOperationException) {
                // Job disposal below terminates the worker.
            } finally {
                currentJob?.Dispose();
                currentWorker.Dispose();
            }
        }

        string? recoveryError = null;
        try {
            await RecoverBrightnessInternal(cancellation);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
            recoveryError = error.Message;
            lock (sync) {
                lastError = "Could not restore saved monitor brightness: " + error.Message;
            }
        }
        if (wasBlanked || wasDemo || currentWorker != null) {
            remote.EndBlanking();
        }
        return new BlankStatusResult(true, false, false, IsDemo || wasDemo, Warning: recoveryError);
    }

    public async Task StopForPower(CancellationToken cancellation) {
        await StopBlank(cancellation);
        if (File.Exists(MarkerPath)) {
            throw new InvalidOperationException("Saved monitor brightness could not be restored before PC power transition.");
        }
    }

    public async Task RecoverBrightness(CancellationToken cancellation = default) {
        await gate.WaitAsync(cancellation);
        try {
            await RecoverBrightnessInternal(cancellation);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
            lock (sync) {
                lastError = "Could not restore saved monitor brightness: " + error.Message;
            }
        } finally {
            gate.Release();
        }
    }

    static Task RecoverBrightnessInternal(CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        var marker = Path.GetFullPath(MarkerPath);
        if (!File.Exists(marker)) {
            return Task.CompletedTask;
        }
        var json = File.ReadAllText(marker);
        var document = JsonSerializer.Deserialize<BlankMarkerDocument>(json);
        if (document == null || document.Version != 1 || document.Monitors == null) {
            throw new JsonException("Invalid brightness recovery marker.");
        }
        if (!IsDemo && OperatingSystem.IsWindows()) {
            var restored = Hardware.RestoreSavedBrightness(document.Monitors);
            if (!restored) {
                throw new IOException("One or more monitors could not restore brightness.");
            }
        }
        File.Delete(marker);
        return Task.CompletedTask;
    }

    internal static void SaveMarkerAtomic(string markerPath, SavedMonitorBrightness[] monitors) {
        var directory = Path.GetDirectoryName(markerPath)!;
        Directory.CreateDirectory(directory);
        var tempPath = markerPath + ".tmp";
        try {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None)) {
                JsonSerializer.Serialize(stream, new BlankMarkerDocument(1, monitors));
                stream.Flush(true);
            }
            if (File.Exists(markerPath)) {
                File.Replace(tempPath, markerPath, null);
            } else {
                File.Move(tempPath, markerPath);
            }
        } finally {
            TryDeleteFile(tempPath);
        }
    }

    static void TryDeleteFile(string path) {
        try {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            // Best-effort cleanup of temp gate files.
        }
    }

    static ProcessStartInfo WorkerStartInfo(string releaseFile, bool dimBrightness, string markerPath) {
        var executable = Environment.ProcessPath!;
        var info = new ProcessStartInfo(executable) {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) {
            info.ArgumentList.Add(typeof(DisplayBlankService).Assembly.Location);
        }
        info.ArgumentList.Add("--blank-worker");
        info.ArgumentList.Add(releaseFile);
        info.ArgumentList.Add(dimBrightness ? "1" : "0");
        info.ArgumentList.Add(markerPath);
        return info;
    }

    public void Dispose() {
        Process? currentWorker;
        OwnedJob? currentJob;
        bool wasActive;
        lock (sync) {
            generation++;
            currentWorker = worker;
            currentJob = job;
            wasActive = blanked || demoBlanked || currentWorker != null;
            worker = null;
            job = null;
            blanked = false;
            demoBlanked = false;
        }
        if (currentWorker != null) {
            try {
                if (!currentWorker.HasExited) {
                    currentWorker.StandardInput.WriteLine("unblank");
                    currentWorker.StandardInput.Flush();
                    currentWorker.WaitForExit(1500);
                }
            } catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) {
                // Job disposal will terminate the worker.
            } finally {
                currentJob?.Dispose();
                currentWorker.Dispose();
            }
        }
        if (wasActive) {
            try {
                RecoverBrightnessInternal(CancellationToken.None).GetAwaiter().GetResult();
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
                // Next launch retries recovery.
            }
            remote.EndBlanking();
        }
        gate.Dispose();
    }

    // Used by the checks executable to prove kill-on-close with a demo blank worker.
    internal static async Task ProbeWorkerOwnership(CancellationToken stopping, Action<int> started) {
        using var ownedJob = new OwnedJob();
        var releaseFile = Path.Combine(Path.GetTempPath(), "MonitorRemote-blank-probe-" + Guid.NewGuid().ToString("N") + ".ready");
        var markerPath = Path.Combine(Path.GetTempPath(), "MonitorRemote-blank-probe-" + Guid.NewGuid().ToString("N") + ".json");
        using var process = new Process { StartInfo = WorkerStartInfo(releaseFile, false, markerPath) };
        try {
            process.Start();
            ownedJob.Add(process);
            File.WriteAllText(releaseFile, "");
            var readyLine = await process.StandardOutput.ReadLineAsync(stopping).AsTask().WaitAsync(TimeSpan.FromSeconds(5), stopping);
            if (readyLine == null || !readyLine.StartsWith("ready", StringComparison.Ordinal)) {
                throw new IOException("Demo blank worker probe did not signal ready.");
            }
            started(process.Id);
            await Task.Delay(Timeout.Infinite, stopping);
        } catch (OperationCanceledException) {
            // Expected on clean stop.
        } finally {
            TryDeleteFile(releaseFile);
            TryDeleteFile(markerPath);
        }
    }

    // ---- Child worker process (--blank-worker <releaseFile> <dim:0|1> <markerPath>) ----
    public static async Task RunWorker(string[] args) {
        if (args.Length != 3 || (args[1] != "0" && args[1] != "1")) {
            Environment.ExitCode = 1;
            return;
        }
        var releaseFile = args[0];
        var shouldDim = args[1] == "1";
        var markerPath = Path.GetFullPath(args[2]);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(releaseFile) && DateTime.UtcNow < deadline) {
            await Task.Delay(25);
        }
        if (!File.Exists(releaseFile)) {
            Environment.ExitCode = 1;
            return;
        }
        if (IsDemo) {
            Console.WriteLine(shouldDim ? "ready:dimmed" : "ready:nodim");
            Console.Out.Flush();
            await Console.In.ReadLineAsync();
            return;
        }
        if (!OperatingSystem.IsWindows()) {
            Console.Error.WriteLine("Blank screen mode requires Windows.");
            Environment.ExitCode = 1;
            return;
        }
        DesktopDisplayCatalog.InitializeDpi();
        BlankOverlayHost.Run(shouldDim, markerPath);
    }
}

static class BlankOverlayHost {
    const string ClassName = "MonitorRemoteBlankOverlay";
    const uint WsPopup = 0x80000000u;
    const uint WsVisible = 0x10000000u;
    const uint WsExTopMost = 0x00000008u;
    const uint WsExToolWindow = 0x00000080u;
    const int SmXVirtualScreen = 76;
    const int SmYVirtualScreen = 77;
    const int SmCxVirtualScreen = 78;
    const int SmCyVirtualScreen = 79;
    const int BlackBrush = 4;
    const uint WmDestroy = 0x0002u;
    const uint WmClose = 0x0010u;
    const uint WmSetCursor = 0x0020u;
    const uint WmDisplayChange = 0x007Eu;
    const uint WmKeyDown = 0x0100u;
    const uint WmSysKeyDown = 0x0104u;
    const uint WmTimer = 0x0113u;
    const uint WmMouseMove = 0x0200u;
    const uint WmLButtonDown = 0x0201u;
    const uint WmRButtonDown = 0x0204u;
    const uint WmMButtonDown = 0x0207u;
    const uint WmWtsSessionChange = 0x02B1u;
    const int WtsSessionLock = 0x7;
    const uint WmAppUnblank = 0x8002u;
    const uint NotifyForThisSession = 0u;
    const uint SwpShowWindow = 0x0040u;
    const int MouseMoveEscapePixels = 12;
    const uint InputPollIntervalMs = 150u;
    static readonly UIntPtr InputPollTimerId = (UIntPtr)1;
    static readonly IntPtr HwndTopMost = new(-1);

    delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WndClassEx {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Point {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Msg {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public Point pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct LastInputInfo {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string? moduleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassExW(ref WndClassEx lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern int GetMessageW(out Msg msg, IntPtr hwnd, uint minFilter, uint maxFilter);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref Msg msg);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("user32.dll")] static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr eventId, uint elapseMs, IntPtr timerFunc);
    [DllImport("user32.dll")] static extern bool KillTimer(IntPtr hwnd, UIntPtr eventId);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] static extern IntPtr GetStockObject(int index);
    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(IntPtr hwnd, uint flags);
    [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);

    static WndProcDelegate? activeProc;
    static Point anchorCursor;
    static Point lastObservedCursor;
    static bool hasAnchor;
    static bool hasLastInputTick;
    static uint lastInputTick;
    static bool wtsRegistered;
    static bool timerArmed;
    static bool windowAlive;

    static bool TryReadLastInputTick(out uint tick) {
        var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (GetLastInputInfo(ref info)) {
            tick = info.dwTime;
            return true;
        }
        tick = 0;
        return false;
    }

    static IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam) {
        if (message == WmSetCursor) {
            SetCursor(IntPtr.Zero);
            return new IntPtr(1);
        }
        if (message == WmDisplayChange) {
            ResizeToVirtualScreen(hwnd);
            return IntPtr.Zero;
        }
        if (message == WmKeyDown || message == WmSysKeyDown || message == WmLButtonDown || message == WmRButtonDown || message == WmMButtonDown) {
            DestroyWindow(hwnd);
            return IntPtr.Zero;
        }
        if (message == WmMouseMove) {
            if (GetCursorPos(out var current)) {
                if (!hasAnchor) {
                    anchorCursor = current;
                    lastObservedCursor = current;
                    hasAnchor = true;
                } else {
                    lastObservedCursor = current;
                    var dx = Math.Abs(current.X - anchorCursor.X);
                    var dy = Math.Abs(current.Y - anchorCursor.Y);
                    if (dx > MouseMoveEscapePixels || dy > MouseMoveEscapePixels) {
                        DestroyWindow(hwnd);
                        return IntPtr.Zero;
                    }
                }
            }
            return IntPtr.Zero;
        }
        if (message == WmTimer && wParam == (IntPtr)InputPollTimerId) {
            // Detect physical keyboard or wheel input even when Windows denied SetForegroundWindow.
            var hasPos = GetCursorPos(out var current);
            if (hasPos && hasAnchor) {
                var dx = Math.Abs(current.X - anchorCursor.X);
                var dy = Math.Abs(current.Y - anchorCursor.Y);
                if (dx > MouseMoveEscapePixels || dy > MouseMoveEscapePixels) {
                    DestroyWindow(hwnd);
                    return IntPtr.Zero;
                }
            }
            if (TryReadLastInputTick(out var currentTick)) {
                if (!hasLastInputTick) {
                    lastInputTick = currentTick;
                    hasLastInputTick = true;
                } else if (currentTick != lastInputTick) {
                    var cursorChanged = hasPos && (current.X != lastObservedCursor.X || current.Y != lastObservedCursor.Y);
                    if (!cursorChanged) {
                        DestroyWindow(hwnd);
                        return IntPtr.Zero;
                    }
                    lastObservedCursor = current;
                    lastInputTick = currentTick;
                }
            }
            return IntPtr.Zero;
        }
        if (message == WmWtsSessionChange) {
            if (wParam.ToInt32() == WtsSessionLock) {
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            }
            return IntPtr.Zero;
        }
        if (message == WmAppUnblank || message == WmClose) {
            DestroyWindow(hwnd);
            return IntPtr.Zero;
        }
        if (message == WmDestroy) {
            if (timerArmed) {
                KillTimer(hwnd, InputPollTimerId);
                timerArmed = false;
            }
            if (wtsRegistered) {
                WTSUnRegisterSessionNotification(hwnd);
                wtsRegistered = false;
            }
            windowAlive = false;
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    static void ResizeToVirtualScreen(IntPtr hwnd) {
        var x = GetSystemMetrics(SmXVirtualScreen);
        var y = GetSystemMetrics(SmYVirtualScreen);
        var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
        SetWindowPos(hwnd, HwndTopMost, x, y, width, height, SwpShowWindow);
    }

    public static void Run(bool shouldDim, string markerPath) {
        SavedMonitorBrightness[] saved = [];
        var dimmed = false;
        wtsRegistered = false;
        timerArmed = false;
        windowAlive = false;
        var hwnd = IntPtr.Zero;
        var instance = GetModuleHandleW(null);
        activeProc = WndProc;
        hasAnchor = GetCursorPos(out anchorCursor);
        lastObservedCursor = anchorCursor;
        hasLastInputTick = TryReadLastInputTick(out lastInputTick);

        try {
            if (shouldDim) {
                try {
                    saved = Hardware.ReadSupportedMonitorBrightness();
                    if (saved.Length > 0) {
                        DisplayBlankService.SaveMarkerAtomic(markerPath, saved);
                        dimmed = Hardware.ApplyDimValues(saved);
                        if (!dimmed && File.Exists(markerPath)) {
                            File.Delete(markerPath);
                            saved = [];
                        }
                    }
                } catch {
                    // Do not block the black overlay if DDC/CI dimming is unsupported or denied.
                    saved = [];
                    dimmed = false;
                }
            }

            Hardware.HoldDisplayAwake();

            var windowClass = new WndClassEx {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(activeProc),
                hInstance = instance,
                hbrBackground = GetStockObject(BlackBrush),
                lpszClassName = ClassName
            };
            if (RegisterClassExW(ref windowClass) == 0) {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not register blank overlay window.");
            }

            var x = GetSystemMetrics(SmXVirtualScreen);
            var y = GetSystemMetrics(SmYVirtualScreen);
            var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
            var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
            hwnd = CreateWindowExW(WsExTopMost | WsExToolWindow, ClassName, "Monitor Remote Blank", WsPopup | WsVisible, x, y, width, height, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create blank overlay window.");
            }
            windowAlive = true;

            wtsRegistered = WTSRegisterSessionNotification(hwnd, NotifyForThisSession);
            timerArmed = SetTimer(hwnd, InputPollTimerId, InputPollIntervalMs, IntPtr.Zero) != UIntPtr.Zero;
            SetForegroundWindow(hwnd);
            SetCursor(IntPtr.Zero);
            hasLastInputTick = TryReadLastInputTick(out lastInputTick);

            Console.WriteLine(dimmed ? "ready:dimmed" : "ready:nodim");
            Console.Out.Flush();

            var targetHwnd = hwnd;
            var readerThread = new Thread(() => {
                try {
                    Console.In.ReadLine();
                } catch {
                    // Stdin closed.
                }
                PostMessageW(targetHwnd, WmAppUnblank, IntPtr.Zero, IntPtr.Zero);
            }) { IsBackground = true };
            readerThread.Start();

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0) {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        } catch (Exception error) {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        } finally {
            if (windowAlive && hwnd != IntPtr.Zero) {
                if (timerArmed) {
                    KillTimer(hwnd, InputPollTimerId);
                    timerArmed = false;
                }
                if (wtsRegistered) {
                    WTSUnRegisterSessionNotification(hwnd);
                    wtsRegistered = false;
                }
                DestroyWindow(hwnd);
                windowAlive = false;
            }
            UnregisterClassW(ClassName, instance);
            Hardware.ClearExecutionState();
            if (saved.Length > 0 && Hardware.RestoreSavedBrightness(saved)) {
                try {
                    if (File.Exists(markerPath)) {
                        File.Delete(markerPath);
                    }
                } catch {
                    // Parent service will retry on exit or next startup.
                }
            }
            activeProc = null;
        }
    }
}
