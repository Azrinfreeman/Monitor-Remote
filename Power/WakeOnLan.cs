using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// Shared between the ASP.NET Core server and the WinUI 3 launcher.
// Pure Wake-on-LAN packet helpers plus read-only Windows readiness checks (no elevation, no registry writes).
sealed record WolAdapter(
    string Name,
    string Description,
    string Type,
    string Mac,
    string Ipv4,
    string SubnetMask,
    string Broadcast,
    int Port,
    bool Recommended,
    string WakeArmed,
    string? Note
);

sealed record WolCheckItem(string Id, string Label, string Status, string Detail);

sealed record WolProfileResponse(
    bool Available,
    bool Simulated,
    string PcName,
    WolAdapter? Primary,
    WolAdapter[] Adapters,
    WolCheckItem[] Checks,
    string? SetupCommand,
    string[] ManualSteps,
    DateTimeOffset GeneratedAtUtc
);

static class WakeOnLan {
    public const int DefaultPort = 9;
    public const int MagicPacketLength = 102;
    const string SyntheticDemoMac = "02:00:00:00:00:01";
    const string SyntheticDemoIp = "192.0.2.10";
    const string SyntheticDemoMask = "255.255.255.0";
    const string SyntheticDemoBroadcast = "192.0.2.255";

    static readonly string[] VirtualKeywords = [
        "virtual", "vmware", "virtualbox", "hyper-v", "vethernet", "wsl",
        "loopback", "bluetooth", "tap-", "tap ", "tun", "tailscale",
        "wireguard", "nordlynx", "zerotier", "npcap", "npf"
    ];

    static readonly IntPtr HkeyLocalMachine = new(unchecked((int)0x80000002));
    const uint RrfRtRegDword = 0x00000010u;

    [StructLayout(LayoutKind.Explicit, Size = 76)]
    struct PowerCapabilities {
        [FieldOffset(3)] public byte S1;
        [FieldOffset(4)] public byte S2;
        [FieldOffset(5)] public byte S3;
        [FieldOffset(20)] public byte ModernStandby;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool GetPwrCapabilities(out PowerCapabilities capabilities);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegGetValueW(IntPtr hKey, string lpSubKey, string lpValue, uint dwFlags, out uint pdwType, out uint pvData, ref uint pcbData);

    public static bool TryParseMac(string? input, out byte[] mac) {
        mac = [];
        if (string.IsNullOrWhiteSpace(input)) {
            return false;
        }
        var cleaned = input.Trim().Replace(":", "").Replace("-", "").Replace(".", "");
        if (cleaned.Length != 12) {
            return false;
        }
        var bytes = new byte[6];
        for (var i = 0; i < 6; i++) {
            var slice = cleaned.Substring(i * 2, 2);
            if (!byte.TryParse(slice, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var value)) {
                return false;
            }
            bytes[i] = value;
        }
        var allZero = true;
        var allBroadcast = true;
        foreach (var value in bytes) {
            if (value != 0x00) {
                allZero = false;
            }
            if (value != 0xFF) {
                allBroadcast = false;
            }
        }
        if (allZero || allBroadcast) {
            return false;
        }
        mac = bytes;
        return true;
    }

    public static string FormatMac(byte[] mac) {
        if (mac.Length != 6) {
            throw new ArgumentException("MAC address must be 6 bytes.", nameof(mac));
        }
        var parts = new string[6];
        for (var i = 0; i < 6; i++) {
            parts[i] = mac[i].ToString("X2");
        }
        return string.Join(":", parts);
    }

    public static byte[] BuildMagicPacket(byte[] mac) {
        if (mac.Length != 6) {
            throw new ArgumentException("MAC address must be 6 bytes.", nameof(mac));
        }
        var packet = new byte[MagicPacketLength];
        for (var i = 0; i < 6; i++) {
            packet[i] = 0xFF;
        }
        for (var repeat = 0; repeat < 16; repeat++) {
            var offset = 6 + (repeat * 6);
            Buffer.BlockCopy(mac, 0, packet, offset, 6);
        }
        return packet;
    }

    public static string ComputeSubnetBroadcast(IPAddress address, IPAddress mask) {
        if (address.AddressFamily != AddressFamily.InterNetwork || mask.AddressFamily != AddressFamily.InterNetwork) {
            throw new ArgumentException("Subnet broadcast calculation requires IPv4 addresses.");
        }
        var ipBytes = address.GetAddressBytes();
        var maskBytes = mask.GetAddressBytes();
        var result = new byte[4];
        for (var i = 0; i < 4; i++) {
            result[i] = (byte)(ipBytes[i] | (byte)~maskBytes[i]);
        }
        return new IPAddress(result).ToString();
    }

    public static string BuildSetupCommand(WolAdapter adapter) {
        var escapedDesc = EscapePowerShellSingleQuoted(adapter.Description);
        var escapedName = EscapePowerShellSingleQuoted(adapter.Name);
        return $"powercfg /deviceenablewake '{escapedDesc}'; Enable-NetAdapterPowerManagement -Name '{escapedName}' -WakeOnMagicPacket Enabled";
    }

    static string EscapePowerShellSingleQuoted(string value) {
        return value.Replace("'", "''");
    }

    static bool IsPrivateIpv4(IPAddress address) {
        if (address.AddressFamily != AddressFamily.InterNetwork) {
            return false;
        }
        var bytes = address.GetAddressBytes();
        if (bytes[0] == 10) {
            return true;
        }
        if (bytes[0] == 192 && bytes[1] == 168) {
            return true;
        }
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) {
            return true;
        }
        return false;
    }

    static bool LooksVirtual(NetworkInterface nic) {
        var combined = (nic.Name + " " + nic.Description).ToLowerInvariant();
        foreach (var keyword in VirtualKeywords) {
            if (combined.Contains(keyword, StringComparison.Ordinal)) {
                return true;
            }
        }
        return false;
    }

    static string ClassifyType(NetworkInterface nic) {
        if (LooksVirtual(nic)) {
            return "virtual";
        }
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) {
            return "wifi";
        }
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet || nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet || nic.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT) {
            return "ethernet";
        }
        return "other";
    }

    static string[]? QueryPowerCfgDeviceList(string listName) {
        try {
            var info = new ProcessStartInfo("powercfg") {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.ArgumentList.Add("/devicequery");
            info.ArgumentList.Add(listName);
            using var process = Process.Start(info);
            if (process == null) {
                return null;
            }
            var outputTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(2000)) {
                try {
                    process.Kill(true);
                } catch {
                    // Best-effort cleanup of timed-out query.
                }
                return null;
            }
            if (process.ExitCode != 0) {
                return null;
            }
            var text = outputTask.GetAwaiter().GetResult();
            var lines = new List<string>();
            foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)) {
                var trimmed = raw.Trim();
                if (trimmed.Length > 0 && !trimmed.Equals("NONE", StringComparison.OrdinalIgnoreCase)) {
                    lines.Add(trimmed);
                }
            }
            return lines.ToArray();
        } catch {
            return null;
        }
    }

    static string MatchWakeStatus(string description, string[]? armedList, string[]? programmableList) {
        if (armedList == null) {
            return "unknown";
        }
        foreach (var entry in armedList) {
            if (entry.Equals(description, StringComparison.OrdinalIgnoreCase) || entry.Contains(description, StringComparison.OrdinalIgnoreCase) || description.Contains(entry, StringComparison.OrdinalIgnoreCase)) {
                return "armed";
            }
        }
        if (programmableList != null) {
            foreach (var entry in programmableList) {
                if (entry.Equals(description, StringComparison.OrdinalIgnoreCase) || entry.Contains(description, StringComparison.OrdinalIgnoreCase) || description.Contains(entry, StringComparison.OrdinalIgnoreCase)) {
                    return "programmable";
                }
            }
        }
        return "not_armed";
    }

    static bool? ReadFastStartupEnabled() {
        if (!OperatingSystem.IsWindows()) {
            return null;
        }
        uint size = sizeof(uint);
        var status = RegGetValueW(
            HkeyLocalMachine,
            @"SYSTEM\CurrentControlSet\Control\Session Manager\Power",
            "HiberbootEnabled",
            RrfRtRegDword,
            out _,
            out var value,
            ref size
        );
        if (status != 0) {
            return null;
        }
        return value != 0;
    }

    static string[] BuildManualSteps() {
        return [
            "Open BIOS/UEFI on this PC and enable Wake on LAN (often named Power On By PCI-E or Resume By PCI-E Device).",
            "In BIOS/UEFI power settings, disable ErP / EuP Ready so the Ethernet port keeps standby power during Sleep.",
            "On iPhone, install a free Wake-on-LAN Shortcuts helper (such as Actions or Wake Me Up) and create a Shortcut that sends a Magic Packet to the MAC and broadcast IP above on port 9.",
            "Optionally add that Shortcut to your iPhone Home Screen so you can wake the PC even when Safari is closed."
        ];
    }

    public static WolProfileResponse Inspect() {
        var demo = Environment.GetEnvironmentVariable("MONITOR_DEMO") == "1";
        if (demo) {
            var synthetic = new WolAdapter(
                Name: "Ethernet (Demo)",
                Description: "Demo Gigabit Ethernet Adapter",
                Type: "ethernet",
                Mac: SyntheticDemoMac,
                Ipv4: SyntheticDemoIp,
                SubnetMask: SyntheticDemoMask,
                Broadcast: SyntheticDemoBroadcast,
                Port: DefaultPort,
                Recommended: true,
                WakeArmed: "armed",
                Note: "Synthetic demo profile. No real network adapter was read."
            );
            WolCheckItem[] demoChecks = [
                new("sleep_state", "Sleep mode", "ready", "Simulated Standby (S3) supported."),
                new("network_link", "Network link", "ready", "Wired Ethernet demo adapter."),
                new("wake_armed", "Adapter wake armed", "ready", "Simulated wake enabled."),
                new("fast_startup", "Fast Startup", "ready", "Simulated Fast Startup check."),
                new("bios_uefi", "BIOS/UEFI setting", "action", "Confirm Wake on LAN is enabled and ErP/EuP is disabled in BIOS.")
            ];
            return new WolProfileResponse(
                Available: true,
                Simulated: true,
                PcName: Environment.MachineName,
                Primary: synthetic,
                Adapters: [synthetic],
                Checks: demoChecks,
                SetupCommand: BuildSetupCommand(synthetic),
                ManualSteps: BuildManualSteps(),
                GeneratedAtUtc: DateTimeOffset.UtcNow
            );
        }

        if (!OperatingSystem.IsWindows()) {
            return new WolProfileResponse(
                Available: false,
                Simulated: false,
                PcName: Environment.MachineName,
                Primary: null,
                Adapters: [],
                Checks: [new("platform", "Platform", "warning", "Wake-on-LAN inspection requires Windows.")],
                SetupCommand: null,
                ManualSteps: BuildManualSteps(),
                GeneratedAtUtc: DateTimeOffset.UtcNow
            );
        }

        var armedList = QueryPowerCfgDeviceList("wake_armed");
        var programmableList = QueryPowerCfgDeviceList("wake_programmable");
        var adapters = new List<WolAdapter>();
        var discovered = NetworkInterface.GetAllNetworkInterfaces();

        foreach (var nic in discovered) {
            if (nic.OperationalStatus != OperationalStatus.Up) {
                continue;
            }
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) {
                continue;
            }
            var macBytes = nic.GetPhysicalAddress().GetAddressBytes();
            if (macBytes.Length != 6) {
                continue;
            }
            var formattedMac = FormatMac(macBytes);
            if (!TryParseMac(formattedMac, out _)) {
                continue;
            }

            IPAddress? ipv4 = null;
            IPAddress? mask = null;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses) {
                if (IsPrivateIpv4(unicast.Address) && unicast.IPv4Mask != null && unicast.IPv4Mask.AddressFamily == AddressFamily.InterNetwork) {
                    ipv4 = unicast.Address;
                    mask = unicast.IPv4Mask;
                    break;
                }
            }
            if (ipv4 == null || mask == null) {
                continue;
            }

            var type = ClassifyType(nic);
            var wakeStatus = MatchWakeStatus(nic.Description, armedList, programmableList);
            string? note = null;
            if (type == "wifi") {
                note = "Wi-Fi Wake-on-Wireless-LAN varies by driver and router; wired Ethernet is recommended.";
            } else if (type == "virtual") {
                note = "Virtual adapter; usually cannot wake the physical PC.";
            }
            adapters.Add(new WolAdapter(
                Name: nic.Name,
                Description: nic.Description,
                Type: type,
                Mac: formattedMac,
                Ipv4: ipv4.ToString(),
                SubnetMask: mask.ToString(),
                Broadcast: ComputeSubnetBroadcast(ipv4, mask),
                Port: DefaultPort,
                Recommended: false,
                WakeArmed: wakeStatus,
                Note: note
            ));
        }

        adapters.Sort((left, right) => {
            var typeOrder = RankAdapter(left).CompareTo(RankAdapter(right));
            if (typeOrder != 0) {
                return typeOrder;
            }
            return string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        });

        WolAdapter? primary = null;
        if (adapters.Count > 0) {
            primary = adapters[0] with { Recommended = true };
            adapters[0] = primary;
        }

        var checks = new List<WolCheckItem>();
        if (GetPwrCapabilities(out var capabilities)) {
            var hasS3 = capabilities.S3 != 0;
            var hasModernStandby = capabilities.ModernStandby != 0;
            if (hasS3) {
                checks.Add(new("sleep_state", "Sleep mode", "ready", "Standby (S3) is available. Best sleep state for wired Wake-on-LAN."));
            } else if (hasModernStandby) {
                checks.Add(new("sleep_state", "Sleep mode", "warning", "Only Modern Standby (S0ix) is reported. Wake-on-LAN reliability depends on firmware."));
            } else if (capabilities.S1 != 0 || capabilities.S2 != 0) {
                checks.Add(new("sleep_state", "Sleep mode", "warning", "Legacy S1/S2 sleep reported; test wake behavior carefully."));
            } else {
                checks.Add(new("sleep_state", "Sleep mode", "warning", "No supported Windows sleep state reported."));
            }
        } else {
            checks.Add(new("sleep_state", "Sleep mode", "unknown", "Could not read Windows sleep capabilities."));
        }

        if (primary == null) {
            checks.Add(new("network_link", "Network link", "action", "No active private IPv4 adapter with a MAC address was found."));
            checks.Add(new("wake_armed", "Adapter wake armed", "unknown", "Connect to Ethernet or Wi-Fi and refresh."));
        } else {
            if (primary.Type == "ethernet") {
                checks.Add(new("network_link", "Network link", "ready", $"Wired Ethernet active ({primary.Name})."));
            } else if (primary.Type == "wifi") {
                checks.Add(new("network_link", "Network link", "warning", $"Using Wi-Fi ({primary.Name}). Wired Ethernet is much more reliable for Wake-on-LAN."));
            } else {
                checks.Add(new("network_link", "Network link", "warning", $"Using {primary.Name} ({primary.Type}). Verify it is a physical LAN port."));
            }

            if (primary.WakeArmed == "armed") {
                checks.Add(new("wake_armed", "Adapter wake armed", "ready", $"{primary.Description} is armed to wake Windows."));
            } else if (primary.WakeArmed == "programmable") {
                checks.Add(new("wake_armed", "Adapter wake armed", "action", $"{primary.Description} supports wake but is not armed yet. Run the setup command as Administrator or enable it in Device Manager."));
            } else if (primary.WakeArmed == "not_armed") {
                checks.Add(new("wake_armed", "Adapter wake armed", "action", $"{primary.Description} is not listed as wake-armed. Check Device Manager > Power Management and Advanced > Wake on Magic Packet."));
            } else {
                checks.Add(new("wake_armed", "Adapter wake armed", "unknown", "Could not query wake-armed devices with powercfg."));
            }
        }

        var fastStartup = ReadFastStartupEnabled();
        if (fastStartup == true) {
            checks.Add(new("fast_startup", "Fast Startup", "warning", "Fast Startup is enabled. It usually still allows waking from Sleep (S3), but often blocks Wake-on-LAN after Shut down."));
        } else if (fastStartup == false) {
            checks.Add(new("fast_startup", "Fast Startup", "ready", "Fast Startup is disabled."));
        } else {
            checks.Add(new("fast_startup", "Fast Startup", "unknown", "Could not read HiberbootEnabled."));
        }

        checks.Add(new("bios_uefi", "BIOS/UEFI setting", "action", "Windows cannot read BIOS/UEFI. Confirm Wake on LAN / Power On By PCI-E is enabled and ErP/EuP is disabled."));

        return new WolProfileResponse(
            Available: primary != null,
            Simulated: false,
            PcName: Environment.MachineName,
            Primary: primary,
            Adapters: adapters.ToArray(),
            Checks: checks.ToArray(),
            SetupCommand: primary != null ? BuildSetupCommand(primary) : null,
            ManualSteps: BuildManualSteps(),
            GeneratedAtUtc: DateTimeOffset.UtcNow
        );
    }

    static int RankAdapter(WolAdapter adapter) {
        var typeScore = adapter.Type switch {
            "ethernet" => 0,
            "wifi" => 10,
            "other" => 20,
            _ => 30
        };
        var armedScore = adapter.WakeArmed switch {
            "armed" => 0,
            "programmable" => 1,
            "unknown" => 2,
            _ => 3
        };
        return typeScore + armedScore;
    }
}
