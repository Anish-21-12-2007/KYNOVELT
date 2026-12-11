using System.Buffers.Binary;
using System.Runtime.InteropServices;
using KYNOVELT.Core;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;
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

/// <summary>Captures the default Windows microphone in shared mode and emits canonical PCM frames.</summary>
public sealed class WindowsAudioInputCapture : IAudioInputCapture
{
    private const int FrameDurationMs = 25;
    private readonly object gate = new();
    private CancellationTokenSource? captureCts;
    private Task? workerTask;
    private volatile bool isCapturing;
    private bool disposed;

    public bool IsCapturing => isCapturing;
    public int SampleRate => PcmAudioUtilities.TargetSampleRate;
    public VoiceAudioFormat? SourceFormat { get; private set; }

    public event EventHandler<AudioFrameEventArgs>? FrameCaptured;
    public event EventHandler<float>? AudioLevelChanged;
    public event EventHandler<Exception>? CaptureFaulted;

    public static IReadOnlyList<string> GetInputDevices()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var names = new List<string>();
            if (enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
            {
                using var primary = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                names.Add(primary.FriendlyName);
                foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    using (device)
                        if (device.ID != primary.ID) names.Add(device.FriendlyName);
                }
            }
            return names.AsReadOnly();
        }
        catch
        {
            return [];
        }
    }

    public Task StartAsync(CancellationToken cancellation = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellation.ThrowIfCancellationRequested();
            if (workerTask is not null)
                throw new InvalidOperationException("Microphone capture is already active.");

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            captureCts = cts;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            workerTask = Task.Run(() => CaptureAsync(ready, cts.Token));
            return ready.Task;
        }
    }

    public async Task StopAsync(CancellationToken cancellation = default)
    {
        Task? pending;
        lock (gate)
        {
            captureCts?.Cancel();
            pending = workerTask;
        }

        if (pending is not null)
            await pending.WaitAsync(cancellation).ConfigureAwait(false);
    }

    private async Task CaptureAsync(TaskCompletionSource ready, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            using var capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: FrameDurationMs);
            WaveFormat mix = capture.WaveFormat;
            SourceFormat = new(mix.SampleRate, mix.Channels, mix.BitsPerSample);
            var converter = new MicrophonePcmConverter(mix);
            var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int frameBytes = SampleRate * FrameDurationMs / 1000 * sizeof(short);
            byte[] frame = new byte[frameBytes];
            int filled = 0;
            capture.RecordingStopped += (_, args) => stopped.TrySetResult(args.Exception);
            capture.DataAvailable += (_, args) =>
            {
                if (token.IsCancellationRequested) return;
                ReadOnlySpan<byte> pcm = converter.Convert(args.Buffer.AsSpan(0, args.BytesRecorded));
                while (!pcm.IsEmpty && !token.IsCancellationRequested)
                {
                    int count = Math.Min(pcm.Length, frame.Length - filled);
                    pcm[..count].CopyTo(frame.AsSpan(filled));
                    filled += count;
                    pcm = pcm[count..];
                    if (filled != frame.Length) continue;

                    float rms = PcmAudioUtilities.CalculateRms(frame);
                    AudioLevelChanged?.Invoke(this, rms);
                    FrameCaptured?.Invoke(this, new AudioFrameEventArgs(frame, rms, SampleRate, DateTimeOffset.UtcNow));
                    frame = new byte[frameBytes];
                    filled = 0;
                }
            };

            capture.StartRecording();
            using var registration = token.Register(capture.StopRecording);
            isCapturing = true;
            ready.TrySetResult();
            Exception? error = await stopped.Task.ConfigureAwait(false);
            if (error is not null && !token.IsCancellationRequested)
                CaptureFaulted?.Invoke(this, error);
        }
        catch (Exception ex)
        {
            if (!ready.TrySetException(ex) && !token.IsCancellationRequested)
                CaptureFaulted?.Invoke(this, ex);
        }
        finally
        {
            AudioLevelChanged?.Invoke(this, 0f);
            lock (gate)
            {
                isCapturing = false;
                captureCts?.Dispose();
                captureCts = null;
                workerTask = null;
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            captureCts?.Cancel();
        }
    }
}

/// <summary>Downmixes and resamples successive WASAPI packets with continuous filter state.</summary>
internal sealed class MicrophonePcmConverter
{
    private readonly WaveFormat format;
    private readonly WdlResampler? resampler;
    private readonly int bytesPerSample;
    private readonly int blockAlign;

    public MicrophonePcmConverter(WaveFormat format)
    {
        blockAlign = format.BlockAlign;
        if (format is WaveFormatExtensible extensible)
            format = extensible.ToStandardWaveFormat();
        this.format = format;
        bytesPerSample = format.BitsPerSample / 8;
        if (!(format.Encoding == WaveFormatEncoding.Pcm && bytesPerSample is >= 1 and <= 4) &&
            !(format.Encoding == WaveFormatEncoding.IeeeFloat && bytesPerSample == 4))
            throw new NotSupportedException($"The Windows microphone format {format} is unsupported.");
        if (format.Channels <= 0 || blockAlign < format.Channels * bytesPerSample)
            throw new NotSupportedException("The Windows microphone sample stride is invalid.");

        if (format.SampleRate != PcmAudioUtilities.TargetSampleRate)
            resampler = PcmAudioUtilities.CreateSpeechResampler(format.SampleRate);
    }

    public byte[] Convert(ReadOnlySpan<byte> packet)
    {
        int frames = packet.Length / blockAlign;
        if (frames == 0) return [];

        float[] input;
        int offset = 0;
        if (resampler == null)
            input = new float[frames];
        else
            resampler.ResamplePrepare(frames, 1, out input, out offset);
        for (int frame = 0; frame < frames; frame++)
        {
            float sum = 0f;
            for (int channel = 0; channel < format.Channels; channel++)
            {
                int index = frame * blockAlign + channel * bytesPerSample;
                sum += ReadSample(packet.Slice(index, bytesPerSample));
            }
            input[offset + frame] = sum / format.Channels;
        }

        if (resampler == null) return PcmAudioUtilities.Float32ToPcm16(input);

        int capacity = (int)Math.Ceiling((double)frames * PcmAudioUtilities.TargetSampleRate / format.SampleRate) + 8;
        float[] output = new float[capacity];
        int count = resampler.ResampleOut(output, 0, frames, capacity, 1);
        return PcmAudioUtilities.Float32ToPcm16(output.AsSpan(0, count));
    }

    private float ReadSample(ReadOnlySpan<byte> sample)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            float value = BinaryPrimitives.ReadSingleLittleEndian(sample);
            return float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
        }

        return bytesPerSample switch
        {
            1 => (sample[0] - 128) / 128f,
            2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
            3 => ((sample[0] << 8) | (sample[1] << 16) | (sample[2] << 24)) / 2147483648f,
            _ => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f
        };
    }
}

/// <summary>
/// Zero-setup Win32 <c>winmm.dll</c> audio output player supporting instant barge-in cancellation
/// and live chunk RMS metering for HUD visualization.
/// </summary>
public sealed class WindowsAudioOutputPlayer : IAudioOutputPlayer
{
    private const int ChunkDurationMs = 45;
    private const int QueuedBuffers = 3;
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
            lock (gate)
            {
                volume = Math.Clamp(value, 0.0f, 1.0f);
                if (activeWaveOut != IntPtr.Zero)
                    ApplyWaveOutVolume(activeWaveOut, volume);
            }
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

    private Task playbackTask = Task.CompletedTask;

    public Task PlayAsync(EncodedAudio audio, CancellationToken cancellation = default) =>
        PlayBufferedAsync([audio], cancellation);

    internal Task PlayBufferedAsync(IReadOnlyList<EncodedAudio> batch, CancellationToken cancellation)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellation.ThrowIfCancellationRequested();
            Stop();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            playbackCts = cts;
            Task previous = playbackTask;
            return playbackTask = Task.Run(async () =>
            {
                try
                {
                    try { await previous.ConfigureAwait(false); }
                    catch (Exception) { /* The caller of the previous playback owns its error. */ }
                    cts.Token.ThrowIfCancellationRequested();
                    PlayInternal(new SpeechPlaybackQueue(batch), cts.Token);
                }
                finally
                {
                    lock (gate)
                    {
                        if (ReferenceEquals(playbackCts, cts)) playbackCts = null;
                        cts.Dispose();
                    }
                }
            });
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            playbackCts?.Cancel();
            if (activeWaveOut != IntPtr.Zero)
                WinMm.waveOutReset(activeWaveOut);
            isPlaying = false;
        }
    }

    private void PlayInternal(SpeechPlaybackQueue audio, CancellationToken token)
    {
        if (audio.IsEmpty) return;
        IntPtr waveOut = IntPtr.Zero;
        using var waveEvent = new AutoResetEvent(false);
        WaitHandle[] waits = [token.WaitHandle, waveEvent];
        var queued = new Queue<WaveBuffer>(QueuedBuffers);
        try
        {
            var format = new WinMm.WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = (ushort)audio.Channels,
                nSamplesPerSec = (uint)audio.SampleRate,
                wBitsPerSample = 16,
                nBlockAlign = (ushort)(audio.Channels * sizeof(short)),
                nAvgBytesPerSec = (uint)(audio.SampleRate * audio.Channels * sizeof(short))
            };
            uint result = WinMm.waveOutOpen(out waveOut, WaveMapper, ref format,
                waveEvent.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
            Check(result, "open");

            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                activeWaveOut = waveOut;
                isPlaying = true;
                ApplyWaveOutVolume(waveOut, volume);
            }

            int bytesPerBuffer = audio.SampleRate * ChunkDurationMs / 1000 * format.nBlockAlign;
            while (!audio.IsEmpty || queued.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                while (queued.Count < QueuedBuffers && !audio.IsEmpty)
                {
                    var buffer = new WaveBuffer(waveOut, audio.Read(bytesPerBuffer));
                    queued.Enqueue(buffer);
                    lock (gate)
                    {
                        token.ThrowIfCancellationRequested();
                        Check(WinMm.waveOutWrite(waveOut, buffer.Header, WaveBuffer.HeaderSize), "write");
                    }
                }

                WaveBuffer current = queued.Peek();
                float rms = PcmAudioUtilities.CalculateRms(current.Data) * Volume;
                PlaybackLevelChanged?.Invoke(this, rms);
                FramePlayed?.Invoke(this, new AudioFrameEventArgs(current.Data, rms, audio.SampleRate, DateTimeOffset.UtcNow, audio.Channels));
                while (!current.IsDone)
                {
                    token.ThrowIfCancellationRequested();
                    WaitHandle.WaitAny(waits);
                }
                queued.Dequeue().Dispose();
            }
        }
        finally
        {
            lock (gate)
            {
                isPlaying = false;
                activeWaveOut = IntPtr.Zero;
                if (waveOut != IntPtr.Zero)
                {
                    WinMm.waveOutReset(waveOut);
                    while (queued.TryDequeue(out var buffer)) buffer.Dispose();
                    WinMm.waveOutClose(waveOut);
                }
            }
            PlaybackLevelChanged?.Invoke(this, 0f);
        }
    }

    private static void Check(uint result, string operation)
    {
        if (result != 0)
            throw new InvalidOperationException($"Windows audio output could not {operation} (MMRESULT {result}).");
    }

    private sealed class WaveBuffer : IDisposable
    {
        internal static readonly uint HeaderSize = (uint)Marshal.SizeOf<WinMm.WAVEHDR>();
        private readonly IntPtr device;
        private GCHandle dataPin;
        private GCHandle headerPin;
        internal byte[] Data { get; }
        internal IntPtr Header => headerPin.AddrOfPinnedObject();
        internal bool IsDone => (Marshal.PtrToStructure<WinMm.WAVEHDR>(Header).dwFlags & WhdrDone) != 0;

        internal WaveBuffer(IntPtr device, byte[] data)
        {
            this.device = device;
            Data = data;
            dataPin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                headerPin = GCHandle.Alloc(new WinMm.WAVEHDR
                {
                    lpData = dataPin.AddrOfPinnedObject(),
                    dwBufferLength = (uint)data.Length
                }, GCHandleType.Pinned);
                Check(WinMm.waveOutPrepareHeader(device, Header, HeaderSize), "prepare a buffer");
            }
            catch
            {
                if (headerPin.IsAllocated) headerPin.Free();
                dataPin.Free();
                throw;
            }
        }

        public void Dispose()
        {
            WinMm.waveOutUnprepareHeader(device, Header, HeaderSize);
            headerPin.Free();
            dataPin.Free();
        }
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
    internal static extern uint waveOutGetNumDevs();

    [DllImport(Library, CharSet = CharSet.Unicode)]
    internal static extern uint waveOutGetDevCapsW(uint uDeviceID, out WAVEOUTCAPSW pwoc, uint cbwoc);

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
