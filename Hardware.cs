using System.Runtime.InteropServices;
using System.Text.Json;

sealed record SavedMonitorBrightness(int Index, string Name, uint Value);

static class Hardware {
    const uint EsSystemRequired = 0x00000001u;
    const uint EsDisplayRequired = 0x00000002u;
    const uint EsContinuous = 0x80000000u;
    const uint WmSysCommand = 0x0112u;
    const int ScMonitorPower = 0xF170;
    const uint SmtoAbortIfHung = 0x0002u;
    const uint SdcApply = 0x00000080u;
    const uint SdcUseDatabaseCurrent = 0x0000000Fu;
    const uint MouseEventFMove = 0x0001u;
    const byte VcpPowerMode = 0xD6;
    const uint VcpPowerOn = 0x01u;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Physical {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Input {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KeyInput {
        public ushort Code;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public UIntPtr Extra;
    }

    delegate bool Callback(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, Callback callback, IntPtr data);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
    [DllImport("dxva2.dll", CharSet = CharSet.Unicode)] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] Physical[] physical);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitor(IntPtr monitor);
    [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr monitor, out uint min, out uint current, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr monitor, uint value);
    [DllImport("dxva2.dll", SetLastError = true)] static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern int SetDisplayConfig(uint pathCount, IntPtr pathArray, uint modeCount, IntPtr modeArray, uint flags);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint SetThreadExecutionState(uint flags);

    static List<Physical> EnumeratePhysicalMonitors() {
        var monitors = new List<Physical>();
        Callback callback = (monitor, _, _, _) => {
            if (GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out var count) && count > 0) {
                var items = new Physical[count];
                if (GetPhysicalMonitorsFromHMONITOR(monitor, count, items)) {
                    monitors.AddRange(items);
                }
            }
            return true;
        };
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero)) {
            DestroyAll(monitors);
            throw new Exception("Cannot enumerate displays.");
        }
        return monitors;
    }

    static void DestroyAll(List<Physical> monitors) {
        foreach (var monitor in monitors) {
            DestroyPhysicalMonitor(monitor.Handle);
        }
    }

    internal static void ClearExecutionState() {
        if (OperatingSystem.IsWindows()) {
            SetThreadExecutionState(EsContinuous);
        }
    }

    internal static void HoldDisplayAwake() {
        if (OperatingSystem.IsWindows()) {
            SetThreadExecutionState(EsContinuous | EsDisplayRequired);
        }
    }

    internal static SavedMonitorBrightness[] ReadSupportedMonitorBrightness() {
        if (!OperatingSystem.IsWindows()) {
            return [];
        }
        var monitors = EnumeratePhysicalMonitors();
        var saved = new List<SavedMonitorBrightness>();
        try {
            for (var i = 0; i < monitors.Count; i++) {
                var monitor = monitors[i];
                if (GetMonitorBrightness(monitor.Handle, out var min, out var current, out var max) && max > min) {
                    saved.Add(new SavedMonitorBrightness(i, monitor.Description, current));
                }
            }
            return saved.ToArray();
        } finally {
            DestroyAll(monitors);
        }
    }

    internal static bool ApplyDimValues(SavedMonitorBrightness[] saved) {
        if (!OperatingSystem.IsWindows() || saved.Length == 0) {
            return true;
        }
        var monitors = EnumeratePhysicalMonitors();
        try {
            var anyApplied = false;
            foreach (var entry in saved) {
                if (entry.Index < 0 || entry.Index >= monitors.Count) {
                    continue;
                }
                var monitor = monitors[entry.Index];
                if (GetMonitorBrightness(monitor.Handle, out var min, out _, out var max) && max > min) {
                    if (SetMonitorBrightness(monitor.Handle, min)) {
                        anyApplied = true;
                    }
                }
            }
            return anyApplied;
        } finally {
            DestroyAll(monitors);
        }
    }

    internal static bool RestoreSavedBrightness(SavedMonitorBrightness[] saved) {
        if (!OperatingSystem.IsWindows() || saved.Length == 0) {
            return true;
        }
        List<Physical> monitors;
        try {
            monitors = EnumeratePhysicalMonitors();
        } catch {
            return false;
        }
        try {
            var allSucceeded = true;
            foreach (var entry in saved) {
                var index = -1;
                if (entry.Index >= 0 && entry.Index < monitors.Count && monitors[entry.Index].Description == entry.Name) {
                    index = entry.Index;
                } else {
                    for (var i = 0; i < monitors.Count; i++) {
                        if (monitors[i].Description == entry.Name) {
                            index = i;
                            break;
                        }
                    }
                }
                if (index < 0) {
                    allSucceeded = false;
                    continue;
                }
                var monitor = monitors[index];
                if (!GetMonitorBrightness(monitor.Handle, out var min, out _, out var max) || max <= min) {
                    allSucceeded = false;
                    continue;
                }
                var clamped = Math.Clamp(entry.Value, min, max);
                if (!SetMonitorBrightness(monitor.Handle, clamped)) {
                    allSucceeded = false;
                }
            }
            return allSucceeded;
        } finally {
            DestroyAll(monitors);
        }
    }

    static void NudgePointerZeroNet() {
        if (!DesktopDisplayCatalog.Interactive()) {
            return;
        }
        var inputs = new Input[2];
        inputs[0] = new Input {
            Type = 0,
            Data = new InputUnion {
                Mouse = new MouseInput { X = 1, Flags = MouseEventFMove }
            }
        };
        inputs[1] = new Input {
            Type = 0,
            Data = new InputUnion {
                Mouse = new MouseInput { X = -1, Flags = MouseEventFMove }
            }
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    }

    static void SendDdcPowerOnBestEffort() {
        List<Physical> monitors;
        try {
            monitors = EnumeratePhysicalMonitors();
        } catch {
            return;
        }
        try {
            foreach (var monitor in monitors) {
                try {
                    SetVCPFeature(monitor.Handle, VcpPowerMode, VcpPowerOn);
                } catch {
                    // Best-effort: some displays/docks do not support VCP 0xD6 or are in hard off.
                }
            }
        } finally {
            DestroyAll(monitors);
        }
    }

    static void RunWakeSequence(bool redetect) {
        if (redetect) {
            SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SdcApply | SdcUseDatabaseCurrent);
        }
        // Reset both display and system idle timers without ES_CONTINUOUS so normal timeouts still apply.
        if (SetThreadExecutionState(EsDisplayRequired | EsSystemRequired) == 0) {
            throw new Exception("Windows display wake request failed.");
        }
        // Broadcast monitor-on as a second wake trigger for DPMS standby displays.
        SendMessageTimeout(new IntPtr(0xffff), WmSysCommand, new IntPtr(ScMonitorPower), new IntPtr(-1), SmtoAbortIfHung, 2000, out _);
        // Zero-net relative nudge nudges GPU link retraining when the desktop is unlocked.
        NudgePointerZeroNet();
        // Give DisplayPort/HDMI links a brief window to restore AUX/I2C before issuing VCP 0xD6.
        Thread.Sleep(300);
        SendDdcPowerOnBestEffort();
    }

    public static void Run(string[] args) {
        var monitors = new List<Physical>();
        try {
            if (Environment.GetEnvironmentVariable("MONITOR_DEMO") == "1") {
                if (args[0] == "list") {
                    Console.WriteLine("[{\"id\":\"0\",\"name\":\"Demo monitor\",\"supported\":true,\"brightness\":50}]");
                } else if (args[0] == "brightness") {
                    Console.WriteLine(JsonSerializer.Serialize(new { requested = int.Parse(args[2]), confirmed = false, brightness = (int?)null, simulated = true }));
                } else {
                    Console.WriteLine("{\"requested\":true,\"confirmed\":false,\"simulated\":true}");
                }
                return;
            }
            if (!OperatingSystem.IsWindows()) {
                throw new Exception("Monitor control requires Windows.");
            }
            if (args[0] == "power") {
                var command = args.Length > 1 ? args[1] : "";
                if (command == "wake") {
                    RunWakeSequence(false);
                } else if (command == "redetect") {
                    RunWakeSequence(true);
                } else if (command == "awake") {
                    if (SetThreadExecutionState(EsDisplayRequired | EsSystemRequired) == 0) {
                        throw new Exception("Windows keep-awake request failed.");
                    }
                } else if (command == "off") {
                    if (SendMessageTimeout(new IntPtr(0xffff), WmSysCommand, new IntPtr(ScMonitorPower), new IntPtr(2), SmtoAbortIfHung, 2000, out _) == IntPtr.Zero) {
                        throw new Exception("Windows display power request failed.");
                    }
                } else {
                    throw new Exception("Use off, wake, redetect, or awake.");
                }
                Console.WriteLine("{\"requested\":true,\"confirmed\":false}");
                return;
            }
            monitors = EnumeratePhysicalMonitors();
            if (args[0] == "list") {
                var result = new object[monitors.Count];
                for (var index = 0; index < monitors.Count; index++) {
                    var monitor = monitors[index];
                    var supported = GetMonitorBrightness(monitor.Handle, out var min, out var current, out var max) && max > min;
                    int? percent = supported ? (int)Math.Round(100d * (current - min) / (max - min)) : null;
                    result[index] = new { id = index.ToString(), name = monitor.Description, supported, brightness = percent };
                }
                Console.WriteLine(JsonSerializer.Serialize(result));
            } else {
                var index = int.Parse(args[1]);
                if (index < 0 || index >= monitors.Count) {
                    throw new Exception("Monitor disconnected. Refresh the monitor list.");
                }
                var monitor = monitors[index];
                if (!GetMonitorBrightness(monitor.Handle, out var min, out _, out var max) || max <= min) {
                    throw new Exception("Brightness unavailable. Enable DDC/CI in the monitor menu; some docks and laptop displays are unsupported.");
                }
                var requested = int.Parse(args[2]);
                var value = min + (uint)Math.Round((max - min) * requested / 100d);
                if (!SetMonitorBrightness(monitor.Handle, value)) {
                    throw new Exception("Monitor rejected brightness request.");
                }
                var readback = GetMonitorBrightness(monitor.Handle, out var actualMin, out var actual, out var actualMax) && actualMax > actualMin;
                var confirmed = readback && actual == value;
                int? brightness = readback ? (int)Math.Round(100d * (actual - actualMin) / (actualMax - actualMin)) : null;
                Console.WriteLine(JsonSerializer.Serialize(new { requested, confirmed, brightness }));
            }
        } catch (Exception e) {
            Console.Error.WriteLine(e.Message);
            Environment.ExitCode = 1;
        } finally {
            DestroyAll(monitors);
        }
    }
}
