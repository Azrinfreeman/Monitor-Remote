using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

sealed class MicRouteException(string message) : Exception(message);

// Banana uses zero-based strip and bus indexes. Reserve only the factory-empty
// eighth receive row. No phone-supplied parameter names, routes or destinations.
sealed class BananaMixer : IDisposable {
    const string Library = @"C:\Program Files (x86)\VB\Voicemeeter\VoicemeeterRemote64.dll";
    [DllImport(Library)] static extern int VBVMR_Login();
    [DllImport(Library)] static extern int VBVMR_Logout();
    [DllImport(Library)] static extern int VBVMR_IsParametersDirty();
    [DllImport(Library)] static extern int VBVMR_GetVoicemeeterType(out int type);
    [DllImport(Library)] static extern int VBVMR_GetParameterFloat(string name, out float value);
    [DllImport(Library)] static extern int VBVMR_GetParameterStringA(string name, StringBuilder value);
    [DllImport(Library)] static extern int VBVMR_SetParameterFloat(string name, float value);
    [DllImport(Library)] static extern int VBVMR_SetParameterStringA(string name, string value);
    [DllImport(Library)] static extern int VBVMR_GetLevel(int mode, int channel, out float value);

    public BananaMixer() {
        if (!Environment.Is64BitProcess || !File.Exists(Library)) {
            throw new MicRouteException("Install Voicemeeter Banana in its default Windows folder.");
        }
        var result = VBVMR_Login();
        if (result != 0) {
            if (result == 1) {
                VBVMR_Logout();
            }
            throw new MicRouteException("Start Voicemeeter Banana first.");
        }
    }

    public void Refresh() {
        if (VBVMR_IsParametersDirty() < 0 || VBVMR_GetVoicemeeterType(out var type) != 0 || type != 2) {
            throw new MicRouteException("Voicemeeter Banana is unavailable.");
        }
    }

    public float Read(string key) {
        if (VBVMR_GetParameterFloat(key, out var value) != 0) {
            throw new MicRouteException("Cannot read the Banana route.");
        }
        return value;
    }

    public string ReadText(string key) {
        var buffer = new StringBuilder(512);
        if (VBVMR_GetParameterStringA(key, buffer) != 0) {
            throw new MicRouteException("Cannot read the Banana device.");
        }
        return buffer.ToString();
    }

    public float InputLevel() {
        if (VBVMR_GetLevel(0, 2, out var level) != 0) {
            throw new MicRouteException("Cannot verify Input 2.");
        }
        return level;
    }

    public async Task Set(string key, object value) {
        int result;
        if (value is string text) {
            result = VBVMR_SetParameterStringA(key, text);
        } else {
            result = VBVMR_SetParameterFloat(key, (int)value);
        }
        if (result == 0) {
            for (var attempt = 0; attempt < 25; attempt++) {
                await Task.Delay(20);
                Refresh();
                if (value is string expected ? ReadText(key) == expected : Read(key) == (int)value) {
                    return;
                }
            }
        }
        throw new MicRouteException("Banana did not confirm the route. Check Input 2 and VBAN row 8.");
    }

    public void Dispose() => VBVMR_Logout();
}

sealed class PhoneMicRoute : IAsyncDisposable {
    const string Row = "VBAN.InStream[7].";
    const string Desk = "Strip[0].B1";
    const string Phone = "Strip[1].B1";
    readonly BananaMixer mixer = new();
    readonly UdpClient udp = new(AddressFamily.InterNetwork);
    readonly byte[] packet = new byte[28 + 480];
    readonly string stream = "MR" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6));
    string deskDevice = "";
    uint sequence;
    bool rowOwned, deskChanged, phoneChanged;
    public bool RestoreDesk { get; set; }
    public bool NeedsRecovery { get; private set; }

    public async Task Prepare(CancellationToken token) {
        await Task.Delay(300, token);
        mixer.Refresh();
        deskDevice = mixer.ReadText("Strip[0].device.name");
        if (deskDevice.Length == 0 || mixer.Read(Desk) != 1 || mixer.Read("Strip[0].Mute") != 0) {
            throw new MicRouteException("Input 1 needs a live desk mic on B1. Check Banana before switching.");
        }
        if (mixer.Read(Row + "On") != 0 || mixer.Read(Row + "Route") != 0 ||
            mixer.ReadText(Row + "ip") != "" || mixer.ReadText(Row + "name") != "Stream8" ||
            mixer.Read(Row + "port") != 6980) {
            throw new MicRouteException("VBAN incoming row 8 must be unused with its default Stream8 settings.");
        }
        CheckIsolation(false);
        udp.Connect(IPAddress.Loopback, 6980);
        Encoding.ASCII.GetBytes("VBAN").CopyTo(packet, 0);
        packet[4] = 3; // VBAN 48 kHz
        packet[5] = 239; // 240 mono samples
        packet[7] = 1; // signed PCM16
        Encoding.ASCII.GetBytes(stream).CopyTo(packet, 8);
        token.ThrowIfCancellationRequested();
        rowOwned = true;
        await mixer.Set(Row + "name", stream);
        await mixer.Set(Row + "ip", "127.0.0.1");
        await mixer.Set(Row + "Route", 1);
        await mixer.Set(Row + "On", 1);
        CheckIsolation(false);
    }

    void CheckIsolation(bool live) {
        mixer.Refresh();
        if (mixer.Read("VBAN.Enable") != 1 || mixer.Read("Option.SR") != 48000) {
            throw new MicRouteException("Enable VBAN and set Banana to 48 kHz.");
        }
        if (mixer.ReadText("Strip[1].device.name") != "" || mixer.Read("Strip[1].Mute") != 0 ||
            mixer.Read("Strip[1].B2") != 0 || mixer.Read("Strip[1].A1") != 0 ||
            mixer.Read("Strip[1].A2") != 0 || mixer.Read("Strip[1].A3") != 0 ||
            mixer.Read(Phone) != (live ? 1 : 0) || mixer.Read(Desk) != (live ? 0 : 1) ||
            mixer.ReadText("Strip[0].device.name") != deskDevice || mixer.Read("Strip[0].Mute") != 0 ||
            mixer.Read("Bus[3].mode.normal") != 1) {
            throw new MicRouteException("Check Banana. Use an empty, unmuted Input 2 with no other sends and a normal B1 bus.");
        }
        for (var i = 0; i < 8; i++) {
            var incoming = $"VBAN.InStream[{i}].";
            var outgoing = $"VBAN.OutStream[{i}].";
            var otherInput = i != 7 && mixer.Read(incoming + "On") == 1 && mixer.Read(incoming + "Route") == 1;
            var forwardsB1 = mixer.Read(outgoing + "On") == 1 && mixer.Read(outgoing + "Route") == 3;
            if (otherInput || forwardsB1) {
                throw new MicRouteException("Remove other VBAN feeds to Input 2 or outgoing streams from B1 first.");
            }
        }
        if (rowOwned && (!OwnsRow() || mixer.Read(Row + "On") != 1 ||
            mixer.Read(Row + "Route") != 1 || mixer.Read(Row + "port") != 6980)) {
            throw new MicRouteException("The phone VBAN route changed.");
        }
    }

    bool OwnsRow() => mixer.ReadText(Row + "name") == stream && mixer.ReadText(Row + "ip") == "127.0.0.1";

    public void Verify(bool live) => CheckIsolation(live);
    public float Level => mixer.InputLevel();

    public async Task Switch(CancellationToken token) {
        CheckIsolation(false);
        token.ThrowIfCancellationRequested();
        deskChanged = true;
        await mixer.Set(Desk, 0);
        token.ThrowIfCancellationRequested();
        phoneChanged = true;
        await mixer.Set(Phone, 1);
        CheckIsolation(true);
    }

    public void Send(ReadOnlySpan<byte> pcm) {
        for (var offset = 0; offset < 960; offset += 480) {
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(24), sequence);
            sequence++;
            pcm.Slice(offset, 480).CopyTo(packet.AsSpan(28));
            udp.Send(packet, packet.Length);
        }
    }

    public async ValueTask DisposeAsync() {
        udp.Dispose();
        try {
            if (!rowOwned) {
                return;
            }
            mixer.Refresh();
            if (mixer.ReadText(Row + "name") != stream) {
                NeedsRecovery = true;
                return;
            }
            if (phoneChanged && mixer.Read(Phone) == 1 && OwnsRow() && mixer.Read(Row + "Route") == 1) {
                await mixer.Set(Phone, 0);
            }
            if (OwnsRow() && mixer.Read(Row + "Route") == 1) {
                await mixer.Set(Row + "On", 0);
                await mixer.Set(Row + "Route", 0);
            }
            if (mixer.Read(Row + "On") == 0 && mixer.Read(Row + "Route") == 0) {
                if (mixer.ReadText(Row + "ip") == "127.0.0.1") {
                    await mixer.Set(Row + "ip", "");
                }
                if (mixer.ReadText(Row + "ip") == "") {
                    await mixer.Set(Row + "name", "Stream8");
                }
            } else {
                NeedsRecovery = true;
            }
            if (deskChanged && mixer.Read(Desk) == 0) {
                if (RestoreDesk && !NeedsRecovery && mixer.Read(Phone) == 0 &&
                    mixer.ReadText("Strip[0].device.name") == deskDevice && mixer.Read("Strip[0].Mute") == 0) {
                    await mixer.Set(Desk, 1);
                } else {
                    NeedsRecovery = true;
                }
            }
        } catch (Exception) {
            NeedsRecovery = true;
        } finally {
            mixer.Dispose();
        }
    }
}
