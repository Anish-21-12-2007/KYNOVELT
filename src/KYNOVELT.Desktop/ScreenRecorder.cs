using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using KYNOVELT.Core;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;

namespace KYNOVELT.Desktop;

internal sealed class ScreenRecorder
{
    private readonly object gate = new();
    private CancellationTokenSource? stop;
    private Task<string>? running;
    private readonly Stopwatch clock = new();
    internal TimeSpan Elapsed => clock.Elapsed;
    internal bool Active { get { lock (gate) return running is { IsCompleted: false }; } }
    internal event Action? Changed;
    internal Guid Session { get; private set; }
    internal string? Failure { get; private set; }
    internal string DirectoryPath { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos", "KYNOVELT Recordings");

    internal async Task<string> StartAsync(DesktopPixelBounds area, Func<CancellationToken, byte[]> capture,
        CancellationToken cancellation)
    {
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (Active) throw new RejectedRequest("A recording is already running.");
            cancellation.ThrowIfCancellationRequested();
            stop?.Dispose();
            stop = new();
            Session = Guid.NewGuid();
            Failure = null;
            clock.Restart();
            var token = stop.Token;
            running = Task.Factory.StartNew(() =>
            {
                try
                {
                    var directory = Directory.CreateDirectory(DirectoryPath);
                    if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("Recording directory redirects elsewhere.");
                    string path = Path.Combine(directory.FullName, $"KYNOVELT-Rec-{DateTime.Now:yyyyMMdd-HHmmss}.mp4");
                    MFStartup(false).CheckError();
                    try
                    {
                        Encode(path, area, capture, ready, token);
                        Verify(path);
                        return path;
                    }
                    finally { MFShutdown(); }
                }
                catch (Exception ex)
                {
                    Failure = "Recording interrupted. Check the Videos folder for an incomplete MP4.";
                    ready.TrySetException(ex);
                    throw;
                }
                finally { clock.Stop(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _ = running.ContinueWith(task =>
            {
                _ = task.Exception;
                Changed?.Invoke();
            }, TaskScheduler.Default);
        }
        Changed?.Invoke();
        try { return await ready.Task.WaitAsync(TimeSpan.FromSeconds(12), cancellation); }
        catch { RequestStop(); throw; }
    }

    internal void RequestStop() { lock (gate) stop?.Cancel(); }

    internal Task<string> StopAsync(Guid? session = null)
    {
        lock (gate)
        {
            if (session != null && session != Session)
                throw new RejectedRequest("The reviewed recording has changed.");
            RequestStop();
            return running ?? throw new RejectedRequest("No recording is running.");
        }
    }

    private const int Fps = 30;

    private static void Encode(string path, DesktopPixelBounds area, Func<CancellationToken, byte[]> capture,
        TaskCompletionSource<string> ready, CancellationToken token)
    {
        using var file = MFCreateFile(FileAccessMode.MfAccessModeReadwrite,
            FileOpenMode.MfOpenModeFailIfExist, FileFlags.None, path);
        using var attributes = MFCreateAttributes(1);
        // MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS. Windows can still select the software encoder.
        attributes.Set(new Guid("a634a91c-822b-41b9-a494-4de4643612b0"), 1u).CheckError();
        using var writer = MFCreateSinkWriterFromURL(path, file, attributes);
        using var output = Format(VideoFormatGuids.H264, area);
        output.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)Math.Clamp(area.Width * area.Height * 4, 800000, 24000000)).CheckError();
        int stream = writer.AddStream(output);
        using var input = Format(VideoFormatGuids.Rgb32, area);
        input.Set(MediaTypeAttributeKeys.DefaultStride, (uint)area.Width * 4).CheckError();
        writer.SetInputMediaType(stream, input, null);
        writer.BeginWriting();
        long frame = 0;
        var time = Stopwatch.StartNew();
        try
        {
            while (!token.IsCancellationRequested)
            {
                byte[] pixels = capture(token);
                if (pixels.Length != area.Width * area.Height * 4) throw new InvalidDataException();
                using var buffer = MFCreateMemoryBuffer(pixels.Length);
                buffer.Lock(out var address, out _, out _);
                try { Marshal.Copy(pixels, 0, address, pixels.Length); }
                finally { buffer.Unlock(); }
                buffer.CurrentLength = pixels.Length;
                using var sample = MFCreateSample();
                sample.AddBuffer(buffer);
                sample.SampleTime = frame * TimeSpan.TicksPerSecond / Fps;
                sample.SampleDuration = TimeSpan.TicksPerSecond / Fps;
                writer.WriteSample(stream, sample);
                ready.TrySetResult(path);
                frame = Math.Max(frame + 1, time.Elapsed.Ticks * Fps / TimeSpan.TicksPerSecond);
                long delay = frame * TimeSpan.TicksPerSecond / Fps - time.Elapsed.Ticks;
                if (delay > 0) token.WaitHandle.WaitOne(TimeSpan.FromTicks(delay));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { writer.Finalize(); }
        if (frame == 0) throw new IOException("No frames captured.");
    }

    private static IMFMediaType Format(Guid subtype, DesktopPixelBounds area)
    {
        var type = MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        type.Set(MediaTypeAttributeKeys.Subtype, subtype).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)area.Width << 32) | (uint)area.Height).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)Fps << 32) | 1).CheckError();
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, (1UL << 32) | 1).CheckError();
        type.Set(MediaTypeAttributeKeys.InterlaceMode, 2u).CheckError();
        return type;
    }

    private static void Verify(string path)
    {
        using var reader = MFCreateSourceReaderFromURL(path, null);
        using var sample = reader.ReadSample(SourceReaderIndex.FirstVideoStream, 0, out _, out _, out _);
        if (sample is not { TotalLength: > 0 } || new FileInfo(path).Length == 0)
            throw new InvalidDataException("Windows could not read the recorded video.");
    }
}
