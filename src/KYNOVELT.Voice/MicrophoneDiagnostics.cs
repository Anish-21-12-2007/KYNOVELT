using KYNOVELT.Core;

namespace KYNOVELT.Voice;

public sealed record MicrophoneDiagnosticResult(VoiceAudioFormat SourceFormat, double PeakRmsDb,
    string Engine, string Transcript)
{
    public bool HasAudibleInput => PeakRmsDb >= 20 * Math.Log10(SpeechPreRoll.MinimumSpeechRms);
}

public static class MicrophoneDiagnostics
{
    public static async Task<MicrophoneDiagnosticResult> RunAsync(VoiceSessionConfig config, VoiceModelManager manager,
        CancellationToken cancellation)
    {
        using var capture = new WindowsAudioInputCapture();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pcm = new byte[3 * PcmAudioUtilities.TargetSampleRate * sizeof(short)];
        int filled = 0;
        float peak = 0f;
        capture.FrameCaptured += (_, frame) =>
        {
            int count = Math.Min(frame.Pcm16Data.Length, pcm.Length - filled);
            if (count == 0) return;
            frame.Pcm16Data.Span[..count].CopyTo(pcm.AsSpan(filled));
            filled += count;
            peak = Math.Max(peak, frame.RmsLevel);
            if (filled == pcm.Length) completion.TrySetResult();
        };
        capture.CaptureFaulted += (_, error) => completion.TrySetException(error);
        try
        {
            using var captureDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            captureDeadline.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                await capture.StartAsync(captureDeadline.Token).WaitAsync(captureDeadline.Token).ConfigureAwait(false);
                await completion.Task.WaitAsync(captureDeadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException("Windows did not deliver three seconds of microphone audio.");
            }
            finally
            {
                await capture.StopAsync().ConfigureAwait(false);
            }

            var recognizer = VoiceEngineFactory.CreateSpeechRecognizer(config, manager);
            using var lifetime = recognizer as IDisposable;
            var format = capture.SourceFormat ?? throw new InvalidOperationException("Windows did not report the microphone format.");
            string transcript = await TranscribeIfAudibleAsync(recognizer, pcm, peak, cancellation).ConfigureAwait(false);
            return new(format, peak > 0 ? 20 * Math.Log10(peak) : double.NegativeInfinity, recognizer.BackendName, transcript);
        }
        finally { Array.Clear(pcm); }
    }

    internal static Task<string> TranscribeIfAudibleAsync(IEmotionAwareSpeechRecognizer recognizer,
        ReadOnlyMemory<byte> pcm, float peak, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return peak >= SpeechPreRoll.MinimumSpeechRms
            ? recognizer.TranscribeAsync(new EncodedAudio("audio/pcm;rate=16000", pcm), cancellation)
            : Task.FromResult(string.Empty);
    }
}
