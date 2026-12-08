using System.Runtime.InteropServices;
using KYNOVELT.Core;

namespace KYNOVELT.Voice;

public sealed record AudioDeviceReadiness(
    int InputDeviceCount,
    int OutputDeviceCount,
    string? DefaultInputDeviceName,
    string? DefaultOutputDeviceName,
    IReadOnlyList<string> InputDevices,
    IReadOnlyList<string> OutputDevices,
    bool IsReady,
    string DiagnosticSummary);

public static class WindowsAudioDevices
{
    /// <summary>
    /// Inspects Windows audio input/output devices and default device names without throwing.
    /// </summary>
    public static AudioDeviceReadiness CheckAudioDeviceReadiness()
    {
        IReadOnlyList<string> inputs = WindowsAudioInputCapture.GetInputDevices();
        IReadOnlyList<string> outputs = WindowsAudioOutputPlayer.GetOutputDevices();

        string? defaultInput = inputs.Count > 0 ? inputs[0] : null;
        string? defaultOutput = outputs.Count > 0 ? outputs[0] : null;

        bool ready = inputs.Count > 0 && outputs.Count > 0;
        string summary = (inputs.Count, outputs.Count) switch
        {
            ( > 0, > 0) => $"Audio ready: {inputs.Count} input ({defaultInput}), {outputs.Count} output ({defaultOutput}).",
            (0, > 0) => $"No microphone/audio input device detected ({outputs.Count} output device(s) available).",
            ( > 0, 0) => $"No speaker/audio output device detected ({inputs.Count} input device(s) available).",
            _ => "No Windows audio input or output devices were detected."
        };

        return new AudioDeviceReadiness(
            InputDeviceCount: inputs.Count,
            OutputDeviceCount: outputs.Count,
            DefaultInputDeviceName: defaultInput,
            DefaultOutputDeviceName: defaultOutput,
            InputDevices: inputs,
            OutputDevices: outputs,
            IsReady: ready,
            DiagnosticSummary: summary);
    }
}

/// <summary>
/// Zero-setup Win32 <c>winmm.dll</c> microphone capture (16kHz, 16-bit mono PCM) with real-time RMS metering.
/// Uses <c>CALLBACK_EVENT</c> on a dedicated worker thread to avoid native callback reentrancy issues.
/// </summary>
public sealed class WindowsAudioInputCapture : IAudioInputCapture
{
    private const int BufferCount = 4;
    private const int FrameDurationMs = 50;
    private const uint CallbackEvent = 0x00050000;
    private const uint WaveFormatPcm = 1;
    private const uint WhdrDone = 0x00000001;
    private const uint WaveMapper = 0xFFFFFFFF;

    private readonly uint deviceId;
    private readonly int sampleRate;
    private readonly object gate = new();
    private CancellationTokenSource? captureCts;
    private Task? workerTask;
    private volatile bool isCapturing;
    private bool disposed;

    public WindowsAudioInputCapture(int sampleRate = 16000, uint deviceId = WaveMapper)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        this.sampleRate = sampleRate;
        this.deviceId = deviceId;
    }

    public bool IsCapturing => isCapturing;
    public int SampleRate => sampleRate;

    public event EventHandler<AudioFrameEventArgs>? FrameCaptured;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<Exception>? CaptureFaulted;

    public static IReadOnlyList<string> GetInputDevices()
    {
        try
        {
            uint count = WinMm.waveInGetNumDevs();
            var devices = new List<string>((int)count);
            for (uint i = 0; i < count; i++)
            {
                if (WinMm.waveInGetDevCapsW(i, out WinMm.WAVEINCAPSW caps, (uint)Marshal.SizeOf<WinMm.WAVEINCAPSW>()) == 0)
                    devices.Add(string.IsNullOrWhiteSpace(caps.szPname) ? $"Microphone {i + 1}" : caps.szPname);
            }
            return devices.AsReadOnly();
        }
        catch
        {
            return [];
        }
    }

    public Task StartAsync(CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellation.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (isCapturing)
                return Task.CompletedTask;

            if (WinMm.waveInGetNumDevs() == 0)
                throw new InvalidOperationException("No Windows audio input (microphone) device was detected.");

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            captureCts = cts;
            isCapturing = true;

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            workerTask = Task.Run(() => CaptureLoop(ready, cts.Token), CancellationToken.None);
            return ready.Task;
        }
    }

    public async Task StopAsync(CancellationToken cancellation = default)
    {
        Task? pending;
        lock (gate)
        {
            if (!isCapturing && workerTask is null)
                return;

            captureCts?.Cancel();
            pending = workerTask;
        }

        if (pending is not null)
        {
            try
            {
                await pending.WaitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Caller cancelled waiting; worker still cleans up via captureCts.
            }
        }
    }

    private void CaptureLoop(TaskCompletionSource ready, CancellationToken token)
    {
        IntPtr hWaveIn = IntPtr.Zero;
        using var waveEvent = new AutoResetEvent(false);
        using var stopEvent = new ManualResetEvent(false);
        using CancellationTokenRegistration cancelReg = token.Register(() =>
        {
            try { stopEvent.Set(); } catch (ObjectDisposedException) { }
        });

        int bufferBytes = (sampleRate * FrameDurationMs / 1000) * 2;
        var buffers = new byte[BufferCount][];
        var bufferHandles = new GCHandle[BufferCount];
        var headerHandles = new GCHandle[BufferCount];
        var headerPtrs = new IntPtr[BufferCount];
        var prepared = new bool[BufferCount];

        try
        {
            var format = WinMm.WAVEFORMATEX.CreatePcm16Mono(sampleRate);
            uint openResult = WinMm.waveInOpen(
                out hWaveIn,
                deviceId,
                ref format,
                waveEvent.SafeWaitHandle.DangerousGetHandle(),
                IntPtr.Zero,
                CallbackEvent);

            if (openResult != 0 || hWaveIn == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to open Windows audio input device (MMRESULT {openResult}).");

            int hdrSize = Marshal.SizeOf<WinMm.WAVEHDR>();
            for (int i = 0; i < BufferCount; i++)
            {
                buffers[i] = new byte[bufferBytes];
                bufferHandles[i] = GCHandle.Alloc(buffers[i], GCHandleType.Pinned);

                var hdr = new WinMm.WAVEHDR
                {
                    lpData = bufferHandles[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)bufferBytes
                };
                headerHandles[i] = GCHandle.Alloc(hdr, GCHandleType.Pinned);
                headerPtrs[i] = headerHandles[i].AddrOfPinnedObject();

                uint prep = WinMm.waveInPrepareHeader(hWaveIn, headerPtrs[i], (uint)hdrSize);
                if (prep != 0)
                    throw new InvalidOperationException($"waveInPrepareHeader failed (MMRESULT {prep}).");
                prepared[i] = true;

                uint add = WinMm.waveInAddBuffer(hWaveIn, headerPtrs[i], (uint)hdrSize);
                if (add != 0)
                    throw new InvalidOperationException($"waveInAddBuffer failed (MMRESULT {add}).");
            }

            uint startRes = WinMm.waveInStart(hWaveIn);
            if (startRes != 0)
                throw new InvalidOperationException($"waveInStart failed (MMRESULT {startRes}).");

            ready.TrySetResult();

            WaitHandle[] waits = [stopEvent, waveEvent];
            while (!token.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(waits, 200);
                if (signaled == 0 || token.IsCancellationRequested)
                    break;

                for (int i = 0; i < BufferCount; i++)
                {
                    var hdr = Marshal.PtrToStructure<WinMm.WAVEHDR>(headerPtrs[i]);
                    if ((hdr.dwFlags & WhdrDone) == 0)
                        continue;

                    int recorded = (int)Math.Min(hdr.dwBytesRecorded, (uint)bufferBytes);
                    if (recorded > 0)
                    {
                        var frameCopy = new byte[recorded];
                        Buffer.BlockCopy(buffers[i], 0, frameCopy, 0, recorded);
                        float rms = PcmAudioUtilities.CalculateRms(frameCopy);

                        AudioLevelChanged?.Invoke(this, rms);
                        FrameCaptured?.Invoke(this, new AudioFrameEventArgs(frameCopy, rms, sampleRate, DateTimeOffset.UtcNow));
                    }

                    if (!token.IsCancellationRequested)
                    {
                        hdr.dwFlags &= ~WhdrDone;
                        hdr.dwBytesRecorded = 0;
                        Marshal.StructureToPtr(hdr, headerPtrs[i], fDeleteOld: false);
                        uint addRes = WinMm.waveInAddBuffer(hWaveIn, headerPtrs[i], (uint)hdrSize);
                        if (addRes != 0)
                            throw new InvalidOperationException($"Windows audio input device disconnected or became unavailable (MMRESULT {addRes}).");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!ready.TrySetException(ex))
                CaptureFaulted?.Invoke(this, ex);
        }
        finally
        {
            if (hWaveIn != IntPtr.Zero)
            {
                WinMm.waveInStop(hWaveIn);
                WinMm.waveInReset(hWaveIn);

                int hdrSize = Marshal.SizeOf<WinMm.WAVEHDR>();
                for (int i = 0; i < BufferCount; i++)
                {
                    if (prepared[i] && headerPtrs[i] != IntPtr.Zero)
                        WinMm.waveInUnprepareHeader(hWaveIn, headerPtrs[i], (uint)hdrSize);
                }

                WinMm.waveInClose(hWaveIn);
            }

            for (int i = 0; i < BufferCount; i++)
            {
                if (headerHandles[i].IsAllocated)
                    headerHandles[i].Free();
                if (bufferHandles[i].IsAllocated)
                    bufferHandles[i].Free();
            }

            lock (gate)
            {
                isCapturing = false;
                captureCts?.Dispose();
                captureCts = null;
                workerTask = null;
            }

            AudioLevelChanged?.Invoke(this, 0f);
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        captureCts?.Cancel();
        try
        {
            workerTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ensure Dispose never throws on cancellation/shutdown.
        }
    }
}

/// <summary>
/// Zero-setup Win32 <c>winmm.dll</c> audio output player supporting instant barge-in cancellation
/// and live chunk RMS metering for HUD visualization.
/// </summary>
public sealed class WindowsAudioOutputPlayer : IAudioOutputPlayer
{
    private const int ChunkDurationMs = 50;
    private const uint CallbackEvent = 0x00050000;
    private const uint WhdrDone = 0x00000001;
    private const uint WaveMapper = 0xFFFFFFFF;

    private readonly object gate = new();
    private CancellationTokenSource? playbackCts;
    private float volume = 1.0f;
    private volatile bool isPlaying;
    private IntPtr activeWaveOut = IntPtr.Zero;
    private bool disposed;

    public bool IsPlaying => isPlaying;

    public float Volume
    {
        get => volume;
        set
        {
            volume = Math.Clamp(value, 0.0f, 1.0f);
            IntPtr h = activeWaveOut;
            if (h != IntPtr.Zero)
                ApplyWaveOutVolume(h, volume);
        }
    }

    public event EventHandler<float>? PlaybackLevelChanged;
    public event EventHandler<AudioFrameEventArgs>? FramePlayed;

    public static IReadOnlyList<string> GetOutputDevices()
    {
        try
        {
            uint count = WinMm.waveOutGetNumDevs();
            var devices = new List<string>((int)count);
            for (uint i = 0; i < count; i++)
            {
                if (WinMm.waveOutGetDevCapsW(i, out WinMm.WAVEOUTCAPSW caps, (uint)Marshal.SizeOf<WinMm.WAVEOUTCAPSW>()) == 0)
                    devices.Add(string.IsNullOrWhiteSpace(caps.szPname) ? $"Speakers {i + 1}" : caps.szPname);
            }
            return devices.AsReadOnly();
        }
        catch
        {
            return [];
        }
    }

    public Task PlayAsync(EncodedAudio audio, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(audio);
        cancellation.ThrowIfCancellationRequested();

        if (audio.Data.IsEmpty)
            return Task.CompletedTask;

        Stop();

        CancellationTokenSource cts;
        lock (gate)
        {
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            playbackCts = cts;
        }

        return Task.Run(() => PlayInternal(audio, cts), CancellationToken.None);
    }

    public void Stop()
    {
        lock (gate)
        {
            playbackCts?.Cancel();
            IntPtr h = activeWaveOut;
            if (h != IntPtr.Zero)
                WinMm.waveOutReset(h);
        }
    }

    private void PlayInternal(EncodedAudio audio, CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        IntPtr hWaveOut = IntPtr.Zero;
        using var waveEvent = new AutoResetEvent(false);
        using var stopEvent = new ManualResetEvent(false);
        using CancellationTokenRegistration cancelReg = token.Register(() =>
        {
            try { stopEvent.Set(); } catch (ObjectDisposedException) { }
            IntPtr h = activeWaveOut;
            if (h != IntPtr.Zero)
                WinMm.waveOutReset(h);
        });

        try
        {
            if (WinMm.waveOutGetNumDevs() == 0)
                throw new InvalidOperationException("No Windows audio output (speaker or headphone) device was detected.");

            (int sampleRate, short channels, short bitsPerSample, byte[] pcmBytes) = ExtractPcm(audio);
            if (pcmBytes.Length == 0)
                return;

            var format = new WinMm.WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = (ushort)channels,
                nSamplesPerSec = (uint)sampleRate,
                wBitsPerSample = (ushort)bitsPerSample,
                nBlockAlign = (ushort)(channels * (bitsPerSample / 8)),
                nAvgBytesPerSec = (uint)(sampleRate * channels * (bitsPerSample / 8)),
                cbSize = 0
            };

            uint openResult = WinMm.waveOutOpen(
                out hWaveOut,
                WaveMapper,
                ref format,
                waveEvent.SafeWaitHandle.DangerousGetHandle(),
                IntPtr.Zero,
                CallbackEvent);

            if (openResult != 0 || hWaveOut == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to open Windows audio output device (MMRESULT {openResult}).");

            lock (gate)
            {
                activeWaveOut = hWaveOut;
                isPlaying = true;
            }

            ApplyWaveOutVolume(hWaveOut, volume);

            int blockAlign = format.nBlockAlign;
            int rawChunkBytes = Math.Max(blockAlign, (sampleRate * ChunkDurationMs / 1000) * blockAlign);
            int chunkBytes = rawChunkBytes - (rawChunkBytes % blockAlign);
            if (chunkBytes <= 0)
                chunkBytes = pcmBytes.Length;

            int hdrSize = Marshal.SizeOf<WinMm.WAVEHDR>();
            WaitHandle[] waits = [stopEvent, waveEvent];

            for (int offset = 0; offset < pcmBytes.Length && !token.IsCancellationRequested; offset += chunkBytes)
            {
                int len = Math.Min(chunkBytes, pcmBytes.Length - offset);
                var chunk = new byte[len];
                Buffer.BlockCopy(pcmBytes, offset, chunk, 0, len);

                if (bitsPerSample == 16)
                {
                    float rms = PcmAudioUtilities.CalculateRms(chunk) * volume;
                    PlaybackLevelChanged?.Invoke(this, rms);
                    FramePlayed?.Invoke(this, new AudioFrameEventArgs(chunk, rms, sampleRate, DateTimeOffset.UtcNow, channels));
                }

                var bufHandle = GCHandle.Alloc(chunk, GCHandleType.Pinned);
                var hdr = new WinMm.WAVEHDR
                {
                    lpData = bufHandle.AddrOfPinnedObject(),
                    dwBufferLength = (uint)len
                };
                var hdrHandle = GCHandle.Alloc(hdr, GCHandleType.Pinned);
                IntPtr hdrPtr = hdrHandle.AddrOfPinnedObject();
                bool prepared = false;

                try
                {
                    uint prep = WinMm.waveOutPrepareHeader(hWaveOut, hdrPtr, (uint)hdrSize);
                    if (prep != 0)
                        throw new InvalidOperationException($"waveOutPrepareHeader failed (MMRESULT {prep}).");
                    prepared = true;

                    uint write = WinMm.waveOutWrite(hWaveOut, hdrPtr, (uint)hdrSize);
                    if (write != 0)
                        throw new InvalidOperationException($"waveOutWrite failed (MMRESULT {write}).");

                    while (!token.IsCancellationRequested)
                    {
                        var current = Marshal.PtrToStructure<WinMm.WAVEHDR>(hdrPtr);
                        if ((current.dwFlags & WhdrDone) != 0)
                            break;

                        int signaled = WaitHandle.WaitAny(waits, 100);
                        if (signaled == 0 || token.IsCancellationRequested)
                        {
                            WinMm.waveOutReset(hWaveOut);
                            break;
                        }
                    }
                }
                finally
                {
                    if (prepared)
                        WinMm.waveOutUnprepareHeader(hWaveOut, hdrPtr, (uint)hdrSize);
                    if (hdrHandle.IsAllocated)
                        hdrHandle.Free();
                    if (bufHandle.IsAllocated)
                        bufHandle.Free();
                }
            }
        }
        finally
        {
            lock (gate)
            {
                if (activeWaveOut == hWaveOut)
                    activeWaveOut = IntPtr.Zero;
                isPlaying = false;
                if (ReferenceEquals(playbackCts, cts))
                    playbackCts = null;
            }

            if (hWaveOut != IntPtr.Zero)
            {
                WinMm.waveOutReset(hWaveOut);
                WinMm.waveOutClose(hWaveOut);
            }

            cts.Dispose();
            PlaybackLevelChanged?.Invoke(this, 0f);
        }
    }

    private static (int SampleRate, short Channels, short BitsPerSample, byte[] PcmBytes) ExtractPcm(EncodedAudio audio)
    {
        ReadOnlySpan<byte> raw = audio.Data.Span;
        if (PcmAudioUtilities.TryParseWav(raw, out int sampleRate, out short channels, out short bitsPerSample, out ReadOnlySpan<byte> pcm))
            return (sampleRate, channels, bitsPerSample, pcm.ToArray());

        return (16000, 1, 16, raw.ToArray());
    }

    private static void ApplyWaveOutVolume(IntPtr hWaveOut, float normalizedVolume)
    {
        ushort channelVol = (ushort)Math.Clamp(Math.Round(normalizedVolume * 0xFFFF), 0, 0xFFFF);
        uint stereoVol = (uint)(channelVol | (channelVol << 16));
        WinMm.waveOutSetVolume(hWaveOut, stereoVol);
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        Stop();
    }
}

internal static class WinMm
{
    private const string Library = "winmm.dll";

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;

        public static WAVEFORMATEX CreatePcm16Mono(int sampleRate) => new()
        {
            wFormatTag = 1,
            nChannels = 1,
            nSamplesPerSec = (uint)sampleRate,
            wBitsPerSample = 16,
            nBlockAlign = 2,
            nAvgBytesPerSec = (uint)(sampleRate * 2),
            cbSize = 0
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WAVEINCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string? szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WAVEOUTCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string? szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
        public uint dwSupport;
    }

    [DllImport(Library)]
    internal static extern uint waveInGetNumDevs();

    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint waveInGetDevCapsW(uint uDeviceID, out WAVEINCAPSW pwic, uint cbwic);

    [DllImport(Library)]
    internal static extern uint waveOutGetNumDevs();

    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint waveOutGetDevCapsW(uint uDeviceID, out WAVEOUTCAPSW pwoc, uint cbwoc);

    [DllImport(Library)]
    internal static extern uint waveInOpen(out IntPtr phwi, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport(Library)]
    internal static extern uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport(Library)]
    internal static extern uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport(Library)]
    internal static extern uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport(Library)]
    internal static extern uint waveInStart(IntPtr hwi);

    [DllImport(Library)]
    internal static extern uint waveInStop(IntPtr hwi);

    [DllImport(Library)]
    internal static extern uint waveInReset(IntPtr hwi);

    [DllImport(Library)]
    internal static extern uint waveInClose(IntPtr hwi);

    [DllImport(Library)]
    internal static extern uint waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport(Library)]
    internal static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport(Library)]
    internal static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport(Library)]
    internal static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport(Library)]
    internal static extern uint waveOutReset(IntPtr hwo);

    [DllImport(Library)]
    internal static extern uint waveOutClose(IntPtr hwo);

    [DllImport(Library)]
    internal static extern uint waveOutSetVolume(IntPtr hwo, uint dwVolume);
}
