using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Concentus;
using Concentus.Enums;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

// 48 kHz stereo is Opus's native rate; 20 ms frames keep latency low.
static class SoundFormat {
    public const int Rate = 48000;
    public const int Channels = 2;
    public const int FrameSamples = 960;
    public const int MaxPacket = 1275;
    public const int HeaderBytes = 9;
}

enum SoundSampleKind {
    Float32,
    Pcm16,
    Pcm24,
    Pcm32
}

sealed record SoundCaptureFormat(
    SoundSampleKind SampleKind,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    int BlockAlign) {
    public string Describe() {
        var kind = SampleKind switch {
            SoundSampleKind.Float32 => "32-bit float",
            SoundSampleKind.Pcm16 => "16-bit PCM",
            SoundSampleKind.Pcm24 => "24-bit PCM",
            SoundSampleKind.Pcm32 => "32-bit PCM",
            _ => "unknown"
        };
        return $"{SampleRate} Hz {Channels}ch {kind}";
    }
}

sealed class SoundCaptureException : InvalidOperationException {
    public string Code { get; }
    public bool Retryable { get; }

    public SoundCaptureException(string code, string message, bool retryable = false, Exception? inner = null)
        : base(message, inner) {
        Code = code;
        Retryable = retryable;
    }
}

sealed record SoundStreamReadiness(
    bool Ready,
    string Code,
    string Message,
    bool Retryable,
    bool AllowSound,
    bool AllowAudio,
    bool ListenerActive,
    bool WindowsSupported,
    bool Simulated,
    string? DeviceFormat = null);

static class SoundPcmConverter {
    static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    const float CenterMix = 0.70710678f;
    const float SurroundMix = 0.5f;

    public static SoundCaptureFormat ParseFormat(WaveFormat format) {
        if (format == null) {
            throw new SoundCaptureException("unsupported_format", "Windows reported no playback audio format.");
        }
        if (format.SampleRate < 8000 || format.SampleRate > 384000) {
            throw new SoundCaptureException("unsupported_format", $"The default playback device sample rate ({format.SampleRate} Hz) is not supported.");
        }
        if (format.Channels < 1 || format.Channels > 16) {
            throw new SoundCaptureException("unsupported_format", $"The default playback device channel count ({format.Channels}) is not supported.");
        }

        SoundSampleKind kind;
        if (format.Encoding == WaveFormatEncoding.IeeeFloat) {
            if (format.BitsPerSample != 32) {
                throw new SoundCaptureException("unsupported_format", $"The default playback device uses {format.BitsPerSample}-bit float audio, which cannot be streamed.");
            }
            kind = SoundSampleKind.Float32;
        } else if (format.Encoding == WaveFormatEncoding.Pcm) {
            kind = PcmKindFromBits(format.BitsPerSample);
        } else if (format.Encoding == WaveFormatEncoding.Extensible) {
            if (format is WaveFormatExtensible extensible) {
                if (extensible.SubFormat == SubtypeIeeeFloat) {
                    if (format.BitsPerSample != 32) {
                        throw new SoundCaptureException("unsupported_format", $"The default playback device uses {format.BitsPerSample}-bit extensible float audio, which cannot be streamed.");
                    }
                    kind = SoundSampleKind.Float32;
                } else if (extensible.SubFormat == SubtypePcm) {
                    kind = PcmKindFromBits(format.BitsPerSample);
                } else {
                    throw new SoundCaptureException("unsupported_format", "The default playback device uses a non-PCM extensible audio format that cannot be streamed.");
                }
            } else if (format.BitsPerSample == 32) {
                kind = SoundSampleKind.Float32;
            } else {
                kind = PcmKindFromBits(format.BitsPerSample);
            }
        } else {
            throw new SoundCaptureException("unsupported_format", $"The default playback device uses {format.Encoding} audio, which cannot be streamed.");
        }

        var bytesPerSample = format.BitsPerSample / 8;
        var minBlockAlign = format.Channels * bytesPerSample;
        var blockAlign = format.BlockAlign >= minBlockAlign ? format.BlockAlign : minBlockAlign;
        if (blockAlign <= 0) {
            throw new SoundCaptureException("unsupported_format", "The default playback device reported an invalid audio frame size.");
        }
        return new SoundCaptureFormat(kind, format.SampleRate, format.Channels, format.BitsPerSample, blockAlign);
    }

    static SoundSampleKind PcmKindFromBits(int bitsPerSample) {
        return bitsPerSample switch {
            16 => SoundSampleKind.Pcm16,
            24 => SoundSampleKind.Pcm24,
            32 => SoundSampleKind.Pcm32,
            _ => throw new SoundCaptureException("unsupported_format", $"The default playback device uses {bitsPerSample}-bit PCM audio, which cannot be streamed.")
        };
    }

    public static float ReadSample(ReadOnlySpan<byte> frame, int offset, SoundSampleKind kind) {
        switch (kind) {
            case SoundSampleKind.Float32: {
                var value = BinaryPrimitives.ReadSingleLittleEndian(frame.Slice(offset, 4));
                if (!float.IsFinite(value)) {
                    return 0f;
                }
                return value;
            }
            case SoundSampleKind.Pcm16:
                return BinaryPrimitives.ReadInt16LittleEndian(frame.Slice(offset, 2)) / 32768f;
            case SoundSampleKind.Pcm24: {
                var b0 = frame[offset];
                var b1 = frame[offset + 1];
                var b2 = (sbyte)frame[offset + 2];
                var raw = b0 | (b1 << 8) | (b2 << 16);
                return raw / 8388608f;
            }
            case SoundSampleKind.Pcm32:
                return BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(offset, 4)) / 2147483648f;
            default:
                return 0f;
        }
    }

    public static void ReadStereoFrame(ReadOnlySpan<byte> frame, SoundCaptureFormat format, out float left, out float right) {
        var bytesPerSample = format.BitsPerSample / 8;
        var channels = format.Channels;
        if (channels == 1) {
            var mono = ReadSample(frame, 0, format.SampleKind);
            left = mono;
            right = mono;
            return;
        }
        if (channels == 2) {
            left = ReadSample(frame, 0, format.SampleKind);
            right = ReadSample(frame, bytesPerSample, format.SampleKind);
            return;
        }

        var c0 = ReadSample(frame, 0, format.SampleKind);
        var c1 = ReadSample(frame, bytesPerSample, format.SampleKind);
        if (channels == 3) {
            var center = ReadSample(frame, bytesPerSample * 2, format.SampleKind) * CenterMix;
            left = c0 + center;
            right = c1 + center;
            return;
        }
        if (channels == 4) {
            var rearLeft = ReadSample(frame, bytesPerSample * 2, format.SampleKind) * SurroundMix;
            var rearRight = ReadSample(frame, bytesPerSample * 3, format.SampleKind) * SurroundMix;
            left = c0 + rearLeft;
            right = c1 + rearRight;
            return;
        }
        if (channels >= 6) {
            var center = ReadSample(frame, bytesPerSample * 2, format.SampleKind) * CenterMix;
            var backLeft = ReadSample(frame, bytesPerSample * 4, format.SampleKind) * SurroundMix;
            var backRight = ReadSample(frame, bytesPerSample * 5, format.SampleKind) * SurroundMix;
            var sideLeft = channels >= 8 ? ReadSample(frame, bytesPerSample * 6, format.SampleKind) * SurroundMix : 0f;
            var sideRight = channels >= 8 ? ReadSample(frame, bytesPerSample * 7, format.SampleKind) * SurroundMix : 0f;
            left = c0 + center + backLeft + sideLeft;
            right = c1 + center + backRight + sideRight;
            return;
        }

        // Fallback for uncommon channel layouts (such as 5 channels): mix even into left and odd into right.
        var sumLeft = 0f;
        var sumRight = 0f;
        var countLeft = 0;
        var countRight = 0;
        for (var ch = 0; ch < channels; ch++) {
            var sample = ReadSample(frame, ch * bytesPerSample, format.SampleKind);
            if (ch % 2 == 0) {
                sumLeft += sample;
                countLeft++;
            } else {
                sumRight += sample;
                countRight++;
            }
        }
        left = countLeft > 0 ? sumLeft / countLeft : 0f;
        right = countRight > 0 ? sumRight / countRight : left;
    }

    public static short FloatToInt16(float value) {
        if (!float.IsFinite(value)) {
            return 0;
        }
        var clamped = Math.Clamp(value, -1f, 1f);
        var scaled = MathF.Round(clamped * short.MaxValue);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }
}

// Bounded 200 ms stereo 48 kHz resampler and ring buffer. Allocates no per-sample memory.
sealed class SoundFrameBuffer {
    readonly object sync = new();
    readonly short[] ring = new short[SoundFormat.Rate / 5 * SoundFormat.Channels];
    int count;
    double position;
    float lastLeft;
    float lastRight;
    bool haveLast;

    public void ResetResampler() {
        lock (sync) {
            position = 0;
            lastLeft = 0;
            lastRight = 0;
            haveLast = false;
        }
    }

    public void Append(ReadOnlySpan<byte> buffer, int bytesRecorded, SoundCaptureFormat format) {
        if (bytesRecorded <= 0 || buffer.IsEmpty) {
            return;
        }
        var usableBytes = Math.Min(bytesRecorded, buffer.Length);
        var frames = usableBytes / format.BlockAlign;
        if (frames <= 0) {
            return;
        }

        var step = (double)format.SampleRate / SoundFormat.Rate;
        lock (sync) {
            for (var i = 0; i < frames; i++) {
                var slice = buffer.Slice(i * format.BlockAlign, format.BlockAlign);
                SoundPcmConverter.ReadStereoFrame(slice, format, out var left, out var right);
                if (!haveLast) {
                    lastLeft = left;
                    lastRight = right;
                    haveLast = true;
                }
                while (position < 1.0) {
                    var t = (float)position;
                    Push(lastLeft + (left - lastLeft) * t, lastRight + (right - lastRight) * t);
                    position += step;
                }
                position -= 1.0;
                lastLeft = left;
                lastRight = right;
            }
        }
    }

    void Push(float left, float right) {
        if (count + 2 > ring.Length) {
            Array.Copy(ring, 2, ring, 0, count - 2);
            count -= 2;
        }
        ring[count++] = SoundPcmConverter.FloatToInt16(left);
        ring[count++] = SoundPcmConverter.FloatToInt16(right);
    }

    // Returns true if real captured samples were copied; false when silence-filled.
    public bool ReadFrame(short[] frame) {
        var wanted = SoundFormat.FrameSamples * SoundFormat.Channels;
        lock (sync) {
            var take = Math.Min(wanted, count);
            if (take > 0) {
                Array.Copy(ring, 0, frame, 0, take);
                Array.Copy(ring, take, ring, 0, count - take);
                count -= take;
            }
            if (take < wanted) {
                Array.Clear(frame, take, wanted - take);
            }
            return take > 0;
        }
    }
}

interface ISoundSource : IDisposable {
    void Start();
    // Fills one 20 ms interleaved stereo frame. Returns true when real audio samples were read; false when silence-filled.
    bool ReadFrame(short[] frame);
}

sealed class DemoSoundSource : ISoundSource {
    long position;
    public void Start() { }
    public bool ReadFrame(short[] frame) {
        for (var i = 0; i < SoundFormat.FrameSamples; i++, position++) {
            var sample = (short)(Math.Sin(2 * Math.PI * 440 * position / SoundFormat.Rate) * 8000);
            frame[i * 2] = sample;
            frame[i * 2 + 1] = sample;
        }
        return true;
    }
    public void Dispose() { }
}

static class WindowsPlaybackProbe {
    const int ENotFound = unchecked((int)0x80070490);
    const int AudclntDeviceInvalidated = unchecked((int)0x88890004);
    const int AudclntServiceNotRunning = unchecked((int)0x88890010);

    public static SoundCaptureFormat InspectDefaultPlayback() {
        try {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (device == null || device.State != DeviceState.Active) {
                throw new SoundCaptureException("no_playback_endpoint", "Windows has no active default playback device. Connect speakers or headphones and try again.", retryable: false);
            }
            var mixFormat = device.AudioClient.MixFormat;
            return SoundPcmConverter.ParseFormat(mixFormat);
        } catch (SoundCaptureException) {
            throw;
        } catch (COMException error) {
            throw ClassifyComError(error);
        } catch (InvalidOperationException error) {
            throw new SoundCaptureException("audio_service_unavailable", error.Message, retryable: true, error);
        }
    }

    public static SoundCaptureException ClassifyComError(COMException error) {
        if (error.HResult == ENotFound || error.HResult == AudclntDeviceInvalidated) {
            return new SoundCaptureException("no_playback_endpoint", "Windows has no active default playback device. Connect speakers or headphones and try again.", retryable: false, error);
        }
        if (error.HResult == AudclntServiceNotRunning) {
            return new SoundCaptureException("audio_service_unavailable", "Windows Audio service is unavailable. Check Windows sound settings and try again.", retryable: true, error);
        }
        return new SoundCaptureException("audio_service_unavailable", "Windows playback capture could not be started. Check the default playback device and try again.", retryable: true, error);
    }
}

// Captures whatever Windows plays on the default output (WASAPI loopback). Nothing is stored; samples live in a 200 ms ring.
sealed class LoopbackSoundSource : ISoundSource {
    readonly object lifecycle = new();
    readonly SoundFrameBuffer buffer = new();
    readonly Action? onCaptureChanged;
    MMDeviceEnumerator? enumerator;
    EndpointWatcher? watcher;
    WasapiLoopbackCapture? capture;
    SoundCaptureFormat? format;
    bool disposed;
    bool started;
    volatile bool restartRequested;
    SoundCaptureException? pendingError;
    int consecutiveRestarts;

    public LoopbackSoundSource(Action? onCaptureChanged = null) {
        this.onCaptureChanged = onCaptureChanged;
        OpenCaptureLocked();
        try {
            enumerator = new MMDeviceEnumerator();
            watcher = new EndpointWatcher(this);
            enumerator.RegisterEndpointNotificationCallback(watcher);
        } catch (Exception e) when (e is COMException or InvalidOperationException) {
            enumerator?.Dispose();
            enumerator = null;
            watcher = null;
        }
    }

    void OpenCaptureLocked() {
        WasapiLoopbackCapture? next = null;
        try {
            next = new WasapiLoopbackCapture();
            var parsed = SoundPcmConverter.ParseFormat(next.WaveFormat);
            next.DataAvailable += OnDataAvailable;
            next.RecordingStopped += OnRecordingStopped;
            capture = next;
            format = parsed;
            buffer.ResetResampler();
        } catch (SoundCaptureException) {
            next?.Dispose();
            throw;
        } catch (COMException error) {
            next?.Dispose();
            throw WindowsPlaybackProbe.ClassifyComError(error);
        } catch (InvalidOperationException error) {
            next?.Dispose();
            throw new SoundCaptureException("audio_service_unavailable", error.Message, retryable: true, error);
        }
    }

    void OnDataAvailable(object? sender, WaveInEventArgs e) {
        SoundCaptureFormat? currentFormat;
        lock (lifecycle) {
            if (disposed || !ReferenceEquals(sender, capture)) {
                return;
            }
            currentFormat = format;
        }
        if (currentFormat != null) {
            buffer.Append(e.Buffer, e.BytesRecorded, currentFormat);
        }
    }

    void OnRecordingStopped(object? sender, StoppedEventArgs e) {
        lock (lifecycle) {
            if (disposed || !ReferenceEquals(sender, capture)) {
                return;
            }
            restartRequested = true;
            if (e.Exception is COMException comError) {
                pendingError = WindowsPlaybackProbe.ClassifyComError(comError);
            }
        }
        onCaptureChanged?.Invoke();
    }

    void OnDefaultDeviceChanged() {
        lock (lifecycle) {
            if (disposed || !started) {
                return;
            }
            restartRequested = true;
        }
        onCaptureChanged?.Invoke();
    }

    public void Start() {
        lock (lifecycle) {
            if (disposed || capture == null) {
                throw new SoundCaptureException("audio_service_unavailable", "Sound capture is not initialized.", retryable: true);
            }
            try {
                capture.StartRecording();
                started = true;
            } catch (COMException error) {
                throw WindowsPlaybackProbe.ClassifyComError(error);
            } catch (InvalidOperationException error) {
                throw new SoundCaptureException("audio_service_unavailable", error.Message, retryable: true, error);
            }
        }
    }

    void TryRecoverCapture() {
        lock (lifecycle) {
            if (disposed || !restartRequested) {
                return;
            }
            restartRequested = false;
            var priorError = pendingError;
            pendingError = null;
            if (consecutiveRestarts >= 3) {
                throw priorError ?? new SoundCaptureException("device_changed", "Windows playback device changed repeatedly. Tap Listen again once audio output settles.", retryable: false);
            }
            consecutiveRestarts++;
            DisposeCaptureLocked();
            try {
                OpenCaptureLocked();
                capture!.StartRecording();
                consecutiveRestarts = 0;
            } catch (SoundCaptureException) {
                throw;
            } catch (COMException error) {
                throw WindowsPlaybackProbe.ClassifyComError(error);
            } catch (InvalidOperationException error) {
                throw new SoundCaptureException("audio_service_unavailable", error.Message, retryable: true, error);
            }
        }
    }

    public bool ReadFrame(short[] frame) {
        if (restartRequested) {
            TryRecoverCapture();
        }
        return buffer.ReadFrame(frame);
    }

    void DisposeCaptureLocked() {
        var old = capture;
        capture = null;
        format = null;
        if (old == null) {
            return;
        }
        old.DataAvailable -= OnDataAvailable;
        old.RecordingStopped -= OnRecordingStopped;
        try {
            old.StopRecording();
        } catch (Exception e) when (e is InvalidOperationException or COMException) {
        }
        old.Dispose();
    }

    public void Dispose() {
        lock (lifecycle) {
            if (disposed) {
                return;
            }
            disposed = true;
            started = false;
            DisposeCaptureLocked();
            if (enumerator != null && watcher != null) {
                try {
                    enumerator.UnregisterEndpointNotificationCallback(watcher);
                } catch (Exception e) when (e is COMException or InvalidOperationException) {
                }
            }
            enumerator?.Dispose();
            enumerator = null;
            watcher = null;
        }
    }

    sealed class EndpointWatcher(LoopbackSoundSource owner) : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) {
            if (newState != DeviceState.Active) {
                owner.OnDefaultDeviceChanged();
            }
        }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) => owner.OnDefaultDeviceChanged();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) {
            if (flow == DataFlow.Render && role == Role.Multimedia) {
                owner.OnDefaultDeviceChanged();
            }
        }
        public void OnPropertyValueChanged(string pwstrDeviceId, NAudio.CoreAudioApi.PropertyKey key) { }
    }
}

// One listener at a time. Ends on permission off, session revoke, Stop remote session, or socket close.
sealed class SoundStreamService : IDisposable {
    readonly object sync = new();
    CancellationTokenSource? current;
    string? currentOwner;
    TaskCompletionSource? cleanup;
    bool cleanupFailed;
    readonly RemoteSessionManager manager;
    readonly PairingState pairing;
    readonly AudioControlService audio;
    readonly Func<ISoundSource>? sourceFactory;
    readonly Func<SoundCaptureFormat>? probeFactory;
    DateTimeOffset probeExpires = DateTimeOffset.MinValue;
    SoundCaptureFormat? cachedFormat;
    SoundCaptureException? cachedProbeError;

    public SoundStreamService(
        RemoteSessionManager manager,
        PairingState pairing,
        AudioControlService audio,
        Func<ISoundSource>? sourceFactory = null,
        Func<SoundCaptureFormat>? probeFactory = null) {
        this.manager = manager;
        this.pairing = pairing;
        this.audio = audio;
        this.sourceFactory = sourceFactory;
        this.probeFactory = probeFactory;
        manager.SoundStopRequested += Stop;
        pairing.Revoked += OnPairingRevoked;
    }

    void OnPairingRevoked(string? owner) {
        lock (sync) {
            if (current != null && (owner == null || currentOwner == owner)) {
                current.Cancel();
            }
        }
    }

    public void InvalidateProbeCache() {
        lock (sync) {
            probeExpires = DateTimeOffset.MinValue;
            cachedFormat = null;
            cachedProbeError = null;
        }
    }

    public void Stop() {
        lock (sync) {
            current?.Cancel();
        }
    }

    public async Task StopForPower(CancellationToken token) {
        Task? completion;
        lock (sync) {
            current?.Cancel();
            completion = cleanup?.Task;
        }
        if (completion != null) {
            await completion.WaitAsync(token);
        }
        await RecoverMute(token);
        if (File.Exists(MarkerPath)) {
            throw new InvalidOperationException("PC speaker mute could not be restored. Restore it before retrying PC power.");
        }
        lock (sync) {
            if (cleanupFailed) {
                throw new InvalidOperationException("Sound stream cleanup failed. Stop listening before retrying PC power.");
            }
        }
    }

    public static void Map(WebApplication app, SoundStreamService service) {
        app.MapGet("/api/audio/stream/status", service.Status);
        app.Map("/api/audio/stream", service.Handle);
    }

    IResult Status(HttpContext ctx) {
        var owner = FeatureApi.Owner(ctx);
        var mutePc = ctx.Request.Query["mutePc"] == "1";
        return Results.Ok(EvaluateReadiness(owner, mutePc));
    }

    public SoundStreamReadiness EvaluateReadiness(string owner, bool mutePc = false) {
        var allowSound = manager.AllowSound;
        var allowAudio = manager.AllowAudio;
        var simulated = DesktopDisplayCatalog.Demo;
        var windowsSupported = simulated || OperatingSystem.IsWindows();
        bool listenerActive;
        lock (sync) {
            listenerActive = current != null;
        }

        if (!pairing.Valid(owner)) {
            return new SoundStreamReadiness(false, "session_invalid", "Pair with the PC again.", false, allowSound, allowAudio, listenerActive, windowsSupported, simulated);
        }
        if (manager.PcPowerTransition) {
            return new SoundStreamReadiness(false, "power_transition", "A PC power transition is in progress. Wait for the PC to finish, then try again.", true, allowSound, allowAudio, listenerActive, windowsSupported, simulated);
        }
        if (!allowSound) {
            return new SoundStreamReadiness(false, "sound_permission_off", "Enable \"Allow PC sound streaming\" in the PC app, then try again.", false, allowSound, allowAudio, listenerActive, windowsSupported, simulated);
        }
        if (mutePc && !allowAudio) {
            return new SoundStreamReadiness(false, "audio_permission_off", "To mute PC speakers, enable audio volume control in the PC app or turn off \"Mute PC speakers while listening\".", false, allowSound, allowAudio, listenerActive, windowsSupported, simulated);
        }
        if (listenerActive) {
            return new SoundStreamReadiness(false, "listener_busy", "Another phone is already listening to PC sound. Stop it there or in the PC app first.", false, allowSound, allowAudio, true, windowsSupported, simulated);
        }
        if (!windowsSupported) {
            return new SoundStreamReadiness(false, "windows_required", "PC sound streaming requires Windows.", false, allowSound, allowAudio, false, false, simulated);
        }
        if (simulated && probeFactory == null) {
            return new SoundStreamReadiness(true, "ready", "Ready to stream PC sound.", false, allowSound, allowAudio, false, true, true, "demo 48000 Hz 2ch 16-bit PCM");
        }

        var (format, error) = GetCachedProbe();
        if (error != null) {
            return new SoundStreamReadiness(false, error.Code, error.Message, error.Retryable, allowSound, allowAudio, false, windowsSupported, simulated);
        }
        return new SoundStreamReadiness(true, "ready", "Ready to stream PC sound.", false, allowSound, allowAudio, false, windowsSupported, simulated, format?.Describe());
    }

    static SoundCaptureException InteropFailure(string stage, InvalidCastException error) {
        AuditLog.Write($"sound-interop {stage} InvalidCastException 0x{error.HResult:X8}");
        return new SoundCaptureException("audio_interop_failed",
            "Windows could not open the playback device. Restart the Monitor Remote server, pair again and retry with only PC sound streaming enabled.",
            retryable: false, error);
    }

    (SoundCaptureFormat? Format, SoundCaptureException? Error) GetCachedProbe() {
        var now = DateTimeOffset.UtcNow;
        lock (sync) {
            if (now < probeExpires) {
                return (cachedFormat, cachedProbeError);
            }
        }
        SoundCaptureFormat? format = null;
        SoundCaptureException? error = null;
        try {
            format = probeFactory != null ? probeFactory() : WindowsPlaybackProbe.InspectDefaultPlayback();
        } catch (SoundCaptureException captureError) {
            error = captureError;
        } catch (InvalidCastException castError) {
            error = InteropFailure("probe", castError);
        } catch (Exception unexpected) when (unexpected is COMException or InvalidOperationException) {
            error = new SoundCaptureException("audio_service_unavailable", "Could not inspect the Windows playback device. Check Windows sound settings and try again.", retryable: true, unexpected);
        }
        lock (sync) {
            cachedFormat = format;
            cachedProbeError = error;
            probeExpires = DateTimeOffset.UtcNow.AddSeconds(5);
        }
        return (format, error);
    }

    ISoundSource CreateSource() {
        if (sourceFactory != null) {
            return sourceFactory();
        }
        if (DesktopDisplayCatalog.Demo) {
            return new DemoSoundSource();
        }
        if (!OperatingSystem.IsWindows()) {
            throw new SoundCaptureException("windows_required", "PC sound streaming requires Windows.", retryable: false);
        }
        return new LoopbackSoundSource(InvalidateProbeCache);
    }

    async Task Handle(HttpContext ctx) {
        if (!ctx.WebSockets.IsWebSocketRequest) {
            ctx.Response.StatusCode = 400;
            return;
        }
        var owner = FeatureApi.Owner(ctx);
        if (!manager.SoundAllowed(owner)) {
            ctx.Response.StatusCode = 403;
            return;
        }
        var mutePc = ctx.Request.Query["mutePc"] == "1";
        var pcm = ctx.Request.Query["format"] == "pcm16";
        if (mutePc && !manager.AudioAllowed(owner)) {
            ctx.Response.StatusCode = 403;
            return;
        }
        CancellationTokenSource? admitted = null;
        var permitted = manager.AdmitSound(owner, () => {
            lock (sync) {
                if (current != null) {
                    return;
                }
                admitted = current = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                currentOwner = owner;
                cleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
                cleanupFailed = false;
            }
        });
        if (!permitted || admitted == null) {
            ctx.Response.StatusCode = permitted ? 409 : 403;
            return;
        }
        var lifetime = admitted;
        manager.SoundListening = true;
        ISoundSource? source = null;
        string? mutedDevice = null;
        try {
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            try {
                source = CreateSource();
                source.Start();
                if (mutePc) {
                    mutedDevice = await MutePc();
                }
                await Pump(socket, source, owner, pcm, lifetime.Token);
                if (socket.State == WebSocketState.CloseReceived) {
                    using var timeout = new CancellationTokenSource(500);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token);
                }
            } catch (Exception error) when (error is InvalidCastException or InvalidOperationException or COMException or OperationCanceledException or WebSocketException or IOException) {
                if (error is SoundCaptureException or COMException or InvalidCastException) {
                    InvalidateProbeCache();
                }
                if (socket.State == WebSocketState.Open) {
                    try {
                        using var timeout = new CancellationTokenSource(500);
                        var (code, text, retryable) = ClassifyEndReason(error, owner);
                        var payload = JsonSerializer.Serialize(new { type = "ended", code, error = text, retryable });
                        await socket.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, timeout.Token);
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ended", timeout.Token);
                    } catch (Exception e) when (e is OperationCanceledException or WebSocketException) {
                    }
                }
            }
        } finally {
            try {
                source?.Dispose();
                if (mutedDevice != null) {
                    await Unmute(mutedDevice);
                }
            } catch (Exception e) when (e is InvalidOperationException or COMException or IOException) {
                lock (sync) {
                    cleanupFailed = true;
                }
            } finally {
                lock (sync) {
                    current = null;
                    currentOwner = null;
                    cleanup?.TrySetResult();
                }
                lifetime.Dispose();
                manager.SoundListening = false;
            }
        }
    }

    (string Code, string Message, bool Retryable) ClassifyEndReason(Exception error, string owner) {
        if (error is InvalidCastException castError) {
            error = InteropFailure("stream", castError);
        }
        if (error is SoundCaptureException captureError) {
            return (captureError.Code, captureError.Message, captureError.Retryable);
        }
        if (!pairing.Valid(owner)) {
            return ("session_invalid", "This phone was disconnected. Pair with the PC again.", false);
        }
        if (manager.PcPowerTransition) {
            return ("power_transition", "Sound stream ended for a PC power transition.", false);
        }
        if (!manager.AllowSound) {
            return ("sound_permission_off", "Sound streaming was turned off in the PC app.", false);
        }
        if (error is OperationCanceledException or WebSocketException or IOException) {
            return ("stream_ended", "Sound stream ended.", true);
        }
        return ("audio_service_unavailable", error.Message, false);
    }

    // Optional: silence the PC speakers while listening. The previous state is restored when the stream ends, and a marker file
    // lets the next server start undo the mute if the process died mid-stream.
    static string MarkerPath => Environment.GetEnvironmentVariable("MONITOR_MUTE_MARKER") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MonitorRemote", "unmute-pending.txt");

    async Task<string?> MutePc() {
        try {
            return await audio.Run(devices => {
                var device = devices.Snapshot().Devices.FirstOrDefault(d => d.Default && d.Direction == "output" && d.State == "active" && d.Supported);
                if (device == null || device.Muted == true) {
                    return null;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
                File.WriteAllText(MarkerPath, device.Id);
                devices.Set(device.Id, null, true);
                return device.Id;
            }, CancellationToken.None);
        } catch (Exception e) when (e is FeatureException or InvalidOperationException or COMException or IOException) {
            return null;
        }
    }

    async Task Unmute(string id, CancellationToken cancellation = default) {
        try {
            await audio.Run(devices => { devices.Snapshot(); devices.Set(id, null, false); return 0; }, cancellation).WaitAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
            File.Delete(MarkerPath);
        } catch (Exception e) when (e is FeatureException or InvalidOperationException or COMException or IOException) {
        }
    }

    public async Task RecoverMute(CancellationToken cancellation = default) {
        cancellation.ThrowIfCancellationRequested();
        try {
            if (File.Exists(MarkerPath) && File.ReadAllText(MarkerPath).Trim() is { Length: > 0 } id) {
                await Unmute(id, cancellation);
            }
        } catch (IOException) {
        }
    }

    async Task Pump(WebSocket socket, ISoundSource source, string owner, bool rawPcm, CancellationToken token) {
        var encoder = rawPcm ? null : OpusCodecFactory.CreateEncoder(SoundFormat.Rate, SoundFormat.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        if (encoder != null) {
            encoder.Bitrate = 96000;
        }
        var pcm = new short[SoundFormat.FrameSamples * SoundFormat.Channels];
        var packet = new byte[SoundFormat.HeaderBytes + (rawPcm ? pcm.Length * 2 : SoundFormat.MaxPacket)];
        // The client closing its side must end the stream promptly; nothing else is expected from it.
        var closed = Task.Run(async () => {
            var buffer = new byte[256];
            try {
                while (socket.State == WebSocketState.Open && (await socket.ReceiveAsync(buffer, token)).MessageType != WebSocketMessageType.Close) {
                }
            } catch (Exception e) when (e is OperationCanceledException or WebSocketException) {
            }
        }, CancellationToken.None);
        using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        uint sequence = 0;
        uint timestamp = 0;
        while (await clock.WaitForNextTickAsync(token)) {
            if (closed.IsCompleted) {
                return;
            }
            if (!pairing.Valid(owner)) {
                throw new SoundCaptureException("session_invalid", "This phone was disconnected. Pair with the PC again.", retryable: false);
            }
            if (manager.PcPowerTransition) {
                throw new SoundCaptureException("power_transition", "Sound stream ended for a PC power transition.", retryable: false);
            }
            if (!manager.SoundAllowed(owner)) {
                throw new SoundCaptureException("sound_permission_off", "Sound streaming was turned off in the PC app.", retryable: false);
            }
            source.ReadFrame(pcm);
            var length = pcm.Length * 2;
            if (encoder != null) {
                length = encoder.Encode(pcm, SoundFormat.FrameSamples, packet.AsSpan(SoundFormat.HeaderBytes), SoundFormat.MaxPacket);
            } else {
                for (var i = 0; i < pcm.Length; i++) {
                    BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(SoundFormat.HeaderBytes + i * 2), pcm[i]);
                }
            }
            // Version 2 is uncompressed 48 kHz stereo PCM16 for browsers without WebCodecs (including LAN HTTP).
            packet[0] = rawPcm ? (byte)2 : (byte)1;
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(1), sequence++);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(5), timestamp);
            timestamp += SoundFormat.FrameSamples;
            using var send = CancellationTokenSource.CreateLinkedTokenSource(token);
            send.CancelAfter(1000);
            await socket.SendAsync(packet.AsMemory(0, SoundFormat.HeaderBytes + length), WebSocketMessageType.Binary, true, send.Token);
        }
    }

    public void Dispose() {
        manager.SoundStopRequested -= Stop;
        pairing.Revoked -= OnPairingRevoked;
        Stop();
    }
}
