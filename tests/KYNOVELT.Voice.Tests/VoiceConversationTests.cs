using System.Collections.Concurrent;
using System.Diagnostics;
using KYNOVELT.Core;
using KYNOVELT.Voice;

namespace KYNOVELT.Voice.Tests;

public sealed class VoiceConversationTests
{
    [Fact]
    public async Task ContinuousListeningSegmentsMultipleUtterancesEndToEnd()
    {
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer { PlaybackDelay = TimeSpan.FromMilliseconds(15) };
        var recognizer = new QueueSpeechRecognizer(
            "<|en|><|HAPPY|><|Speech|>First question",
            "<|en|><|NEUTRAL|><|Speech|>Second question");
        var synthesizer = new RecordingSpeechSynthesizer();
        var vad = new EnergyVoiceActivityDetector(rmsThreshold: 0.03f, silenceTimeoutMs: 100, minSpeechMs: 50);
        var config = new VoiceSessionConfig(EnableVad: true, EnableWakeWord: false, SpectrumBandCount: 28);

        using var coordinator = new VoiceSessionCoordinator(
            input, output, recognizer, synthesizer, vad, config: config, ownsDependencies: true);

        var transcripts = new ConcurrentQueue<SenseVoiceTranscript>();
        var speechSignals = new ConcurrentQueue<bool>();
        using var twoTurnsDone = new CountdownEvent(2);

        coordinator.TranscriptReady += (_, t) => transcripts.Enqueue(t);
        coordinator.SpeechActivityChanged += (_, active) => speechSignals.Enqueue(active);
        coordinator.StateChanged += (_, s) =>
        {
            if (s == VoiceSessionState.Listening && transcripts.Count >= twoTurnsDone.CurrentCount && twoTurnsDone.CurrentCount > 0)
            {
                // Signal progress once turns cycle back to Listening.
            }
        };

        await coordinator.StartListeningAsync((transcript, _) =>
        {
            twoTurnsDone.Signal();
            return Task.FromResult<string?>($"Reply to {transcript.Text}.");
        });

        Assert.Equal(VoiceSessionState.Listening, coordinator.State);

        byte[] silence = new byte[1600]; // 50ms @ 16kHz
        byte[] speech = PcmAudioUtilities.Float32ToPcm16(CreateSineSamples(800, 0.35f, 440f));

        // Turn 1: pre-roll silence -> speech -> hang-over silence
        input.EmitFrame(silence);
        input.EmitFrame(speech);
        input.EmitFrame(speech);
        input.EmitFrame(silence);
        input.EmitFrame(silence);

        // Wait briefly for turn 1 to finish before emitting turn 2
        await WaitUntilAsync(() => synthesizer.SynthesizedTexts.Count >= 1 && coordinator.State == VoiceSessionState.Listening, TimeSpan.FromSeconds(3));

        // Turn 2: speech -> hang-over silence
        input.EmitFrame(speech);
        input.EmitFrame(speech);
        input.EmitFrame(silence);
        input.EmitFrame(silence);

        Assert.True(twoTurnsDone.Wait(TimeSpan.FromSeconds(3)));
        await WaitUntilAsync(() => synthesizer.SynthesizedTexts.Count >= 2 && coordinator.State == VoiceSessionState.Listening, TimeSpan.FromSeconds(3));

        Assert.Equal(2, coordinator.AiTurnsInvoked);
        Assert.Contains(true, speechSignals);
        Assert.Contains(false, speechSignals);
        Assert.Equal(["First question", "Second question"], transcripts.Select(t => t.Text).ToArray());
        Assert.Equal(["Reply to First question.", "Reply to Second question."], synthesizer.SynthesizedTexts.ToArray());

        await coordinator.StopListeningAsync();
        Assert.Equal(VoiceSessionState.Idle, coordinator.State);
    }

    [Fact]
    public void ComputeSpectrumBandsDistinguishesSilenceLowAndHighFrequencies()
    {
        byte[] silence = new byte[1600];
        float[] silentBands = PcmAudioUtilities.ComputeSpectrumBands(silence, 16000, bandCount: 32);
        Assert.Equal(32, silentBands.Length);
        Assert.All(silentBands, b => Assert.Equal(0f, b));

        float[] lowSamples = CreateSineSamples(800, 0.5f, 240f);
        float[] highSamples = CreateSineSamples(800, 0.5f, 3600f);

        float[] lowBands = PcmAudioUtilities.ComputeSpectrumBands(lowSamples, 16000, bandCount: 32);
        float[] highBands = PcmAudioUtilities.ComputeSpectrumBands(highSamples, 16000, bandCount: 32);

        Assert.All(lowBands, b => Assert.InRange(b, 0f, 1f));
        Assert.All(highBands, b => Assert.InRange(b, 0f, 1f));

        int lowPeakIndex = Array.IndexOf(lowBands, lowBands.Max());
        int highPeakIndex = Array.IndexOf(highBands, highBands.Max());

        Assert.True(lowBands[lowPeakIndex] > 0.5f);
        Assert.True(highBands[highPeakIndex] > 0.5f);
        Assert.True(lowPeakIndex < highPeakIndex, $"Expected low peak ({lowPeakIndex}) < high peak ({highPeakIndex}).");
    }

    [Fact]
    public async Task AudioSpectrumChangedFiresDuringCaptureAndPlaybackAndZerosOnMute()
    {
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer { PlaybackDelay = TimeSpan.FromMilliseconds(20), EmitPlaybackFrame = true };
        var recognizer = new QueueSpeechRecognizer("<|en|><|NEUTRAL|>Check spectrum");
        var synthesizer = new RecordingSpeechSynthesizer();
        var vad = new EnergyVoiceActivityDetector(rmsThreshold: 0.5f); // Won't trigger VAD during mic spectrum test
        var config = new VoiceSessionConfig(EnableVad: true, SpectrumBandCount: 24);

        using var coordinator = new VoiceSessionCoordinator(
            input, output, recognizer, synthesizer, vad, config: config, ownsDependencies: true);

        var spectra = new List<float[]>();
        coordinator.AudioSpectrumChanged += (_, bands) =>
        {
            lock (spectra) spectra.Add((float[])bands.Clone());
        };

        await coordinator.StartListeningAsync((_, _) => Task.FromResult<string?>(null));

        byte[] toneFrame = PcmAudioUtilities.Float32ToPcm16(CreateSineSamples(800, 0.4f, 600f));
        input.EmitFrame(toneFrame);

        lock (spectra)
        {
            Assert.NotEmpty(spectra);
            float[] captured = spectra[^1];
            Assert.Equal(24, captured.Length);
            Assert.Contains(captured, v => v > 0.3f);
            spectra.Clear();
        }

        coordinator.SetMuted(true);
        Assert.All(coordinator.CurrentSpectrum, v => Assert.Equal(0f, v));

        coordinator.SetMuted(false);
        await coordinator.StopListeningAsync();

        // Now verify playback spectrum from output FramePlayed
        lock (spectra) spectra.Clear();
        await coordinator.SpeakAsync("Playback spectrum check.");

        lock (spectra)
        {
            Assert.NotEmpty(spectra);
            Assert.Contains(spectra, s => s.Length == 24 && s.Any(v => v > 0.3f));
            Assert.All(spectra[^1], v => Assert.Equal(0f, v));
        }
    }

    [Fact]
    public void SplitIntoSpeechChunksSplitsSentencesAndPreservesAbbreviations()
    {
        const string input = "Dr. Smith checked v1.0.0 at 3.14 p.m. Everything looks healthy! Ready for launch? Let us begin.";
        IReadOnlyList<string> chunks = VoiceSessionCoordinator.SplitIntoSpeechChunks(input);

        Assert.Equal(4, chunks.Count);
        Assert.Equal("Dr. Smith checked v1.0.0 at 3.14 p.m.", chunks[0]);
        Assert.Equal("Everything looks healthy!", chunks[1]);
        Assert.Equal("Ready for launch?", chunks[2]);
        Assert.Equal("Let us begin.", chunks[3]);
    }

    [Fact]
    public async Task FirstStreamedSentencePlaysBeforeProviderCompletionAndInterruptRestoresListening()
    {
        const string sentence = "Your first answer is ready.";
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer { PlaybackDelay = TimeSpan.FromSeconds(5) };
        var synthesizer = new RecordingSpeechSynthesizer();
        using var coordinator = new VoiceSessionCoordinator(input, output,
            new QueueSpeechRecognizer("<|en|><|NEUTRAL|><|Speech|><|woitn|>Start the conversation"),
            synthesizer, new EnergyVoiceActivityDetector(silenceTimeoutMs: 50, minSpeechMs: 50), ownsDependencies: true);
        var playback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStarted += (_, _) => playback.TrySetResult();

        await coordinator.StartListeningAsync(async (transcript, ct) =>
        {
            Assert.Equal("Start the conversation", transcript.Text);
            int end = VoiceSessionCoordinator.FindCompletedSentenceEnd(sentence, 0);
            _ = coordinator.EnqueueSentenceAsync(sentence[..end], ct);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { providerCancelled.TrySetResult(); }
            return "A stale second sentence.";
        });
        input.EmitFrame(PcmAudioUtilities.Float32ToPcm16(CreateSineSamples(800, 0.5f, 440)));
        input.EmitFrame(new byte[1600]);
        await playback.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(providerCancelled.Task.IsCompleted);
        Assert.Equal(VoiceSessionState.Speaking, coordinator.State);
        input.EmitFrame(PcmAudioUtilities.Float32ToPcm16(CreateSineSamples(400, 0.07f, 440)));
        input.EmitFrame(PcmAudioUtilities.Float32ToPcm16(CreateSineSamples(400, 0.07f, 440)));
        Assert.False(output.WasStopped);

        long start = Stopwatch.GetTimestamp();
        coordinator.Interrupt();
        Assert.Equal(VoiceSessionState.Listening, coordinator.State);
        Assert.True(output.WasStopped);
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(150));
        await providerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal([sentence], synthesizer.SynthesizedTexts.ToArray());
        await coordinator.StopListeningAsync();
        Assert.Equal(VoiceSessionState.Idle, coordinator.State);
    }

    [Fact]
    public async Task SpeakQueuedAndInterruptCancelRemainingChunksImmediately()
    {
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer { PlaybackDelay = TimeSpan.FromSeconds(5), EmitPlaybackFrame = true };
        var recognizer = new QueueSpeechRecognizer("<|en|><|NEUTRAL|>hello");
        var synthesizer = new RecordingSpeechSynthesizer();
        var vad = new EnergyVoiceActivityDetector();

        using var coordinator = new VoiceSessionCoordinator(
            input, output, recognizer, synthesizer, vad, ownsDependencies: true);

        using var firstPlaying = new ManualResetEventSlim(false);
        output.PlaybackStarted += (_, _) => firstPlaying.Set();

        Task speakTask = coordinator.SpeakQueuedAsync("Sentence one plays now. Sentence two preloads. Sentence three must never synthesize. Sentence four never either.");

        Assert.True(firstPlaying.Wait(TimeSpan.FromSeconds(2)));
        // Give pipeline a brief moment to start preloading sentence two at most
        await Task.Delay(30);

        coordinator.Interrupt();
        await speakTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(output.WasStopped);
        Assert.Equal(0, coordinator.QueuedSpeechCount);
        Assert.DoesNotContain("Sentence three must never synthesize.", synthesizer.SynthesizedTexts);
        Assert.DoesNotContain("Sentence four never either.", synthesizer.SynthesizedTexts);
        Assert.Equal(VoiceSessionState.Idle, coordinator.State);
    }

    [Fact]
    public async Task StreamingEnqueueSentenceInsideUtteranceCallbackDoesNotDeadlockAndPlaysInOrder()
    {
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer { PlaybackDelay = TimeSpan.FromMilliseconds(10) };
        var recognizer = new QueueSpeechRecognizer("<|en|><|NEUTRAL|>Stream a reply");
        var synthesizer = new RecordingSpeechSynthesizer();
        var vad = new EnergyVoiceActivityDetector();

        using var coordinator = new VoiceSessionCoordinator(
            input, output, recognizer, synthesizer, vad, ownsDependencies: true);

        EncodedAudio wav = new("audio/wav", PcmAudioUtilities.Float32ToWav(CreateSineSamples(800, 0.3f, 440f), 16000));

        VoiceTurnResult result = await coordinator.ProcessAudioTurnAsync(wav, async (_, ct) =>
        {
            await coordinator.EnqueueSentenceAsync("Streaming chunk one.", ct);
            await coordinator.EnqueueSentenceAsync("Streaming chunk two.", ct);
            return null;
        });

        Assert.False(result.WasInterrupted);
        Assert.Equal(["Streaming chunk one.", "Streaming chunk two."], synthesizer.SynthesizedTexts.ToArray());
        Assert.Equal(VoiceSessionState.Idle, coordinator.State);
    }

    [Theory]
    [InlineData("Click click", false)]
    [InlineData("stop", true)]
    public async Task OnlyAnExplicitStopCancelsTheActiveVoiceTask(string secondUtterance, bool shouldStop)
    {
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer();
        var recognizer = new QueueSpeechRecognizer("Start slow query", secondUtterance);
        var synthesizer = new RecordingSpeechSynthesizer();
        var vad = new EnergyVoiceActivityDetector(rmsThreshold: 0.03f, silenceTimeoutMs: 100, minSpeechMs: 50);
        var config = new VoiceSessionConfig(AllowBargeIn: true, BargeInRmsThreshold: 0.05f);

        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        object execution = new();
        using var coordinator = new VoiceSessionCoordinator(input, output, recognizer, synthesizer, vad, config: config)
        {
            ActiveExecution = () => handlerEntered.Task.IsCompleted && !releaseHandler.Task.IsCompleted ? execution : null
        };
        coordinator.DuringExecution = (active, _, isStop, _) =>
        {
            Assert.Same(execution, active);
            Assert.True(isStop);
            coordinator.Interrupt();
            return Task.CompletedTask;
        };

        await coordinator.StartListeningAsync(async (_, ct) =>
        {
            handlerEntered.TrySetResult();
            try
            {
                await releaseHandler.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                handlerCancelled.TrySetResult();
                throw;
            }
            return null;
        });

        byte[] speech = PcmAudioUtilities.Float32ToPcm16(CreateSineSamples(800, 0.35f, 440f));
        byte[] silence = new byte[1600];

        input.EmitFrame(speech);
        input.EmitFrame(speech);
        input.EmitFrame(silence);
        input.EmitFrame(silence);

        await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        input.EmitFrame(speech);
        input.EmitFrame(speech);
        input.EmitFrame(silence);
        input.EmitFrame(silence);

        await WaitUntilAsync(() => recognizer.Count == 2, TimeSpan.FromSeconds(2));
        if (shouldStop)
            await handlerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        else
        {
            Assert.Equal(VoiceSessionState.Thinking, coordinator.State);
            Assert.False(handlerCancelled.Task.IsCompleted);
        }
        releaseHandler.SetResult();
        await WaitUntilAsync(() => coordinator.State == VoiceSessionState.Listening, TimeSpan.FromSeconds(2));
        Assert.Empty(synthesizer.SynthesizedTexts);

        await coordinator.StopListeningAsync();
    }

    [Fact]
    public void VoiceEngineFactoryExposesBackendVoicesAndWiresVoiceIdAndClampedSpeed()
    {
        IReadOnlyList<VoiceOption> kokoroVoices = VoiceEngineFactory.GetAvailableVoices(VoiceBackendKind.SherpaOnnx);
        Assert.Equal(SherpaOnnxSpeechSynthesizer.KokoroVoices.Count, kokoroVoices.Count);
        Assert.Contains(kokoroVoices, v => v.Id == "bf_emma" && v.SpeakerId == 7);

        IReadOnlyList<VoiceOption> windowsVoices = VoiceEngineFactory.GetAvailableVoices(VoiceBackendKind.WindowsNative);
        Assert.Equal(WindowsSpeechSynthesizer.GetInstalledVoices().Count, windowsVoices.Count);

        var manager = new VoiceModelManager(Path.Combine(Path.GetTempPath(), $"kynovelt-voice-test-{Guid.NewGuid():N}"));

        // Speed clamping [0.75f .. 1.5f]
        var slowConfig = new VoiceSessionConfig(
            SynthesisBackend: VoiceBackendKind.SherpaOnnx,
            VoiceId: "bf_emma",
            Speed: 0.4f);
        Assert.Equal(0.75f, slowConfig.EffectiveSpeed);

        using var kokoroSlow = Assert.IsType<SherpaOnnxSpeechSynthesizer>(
            VoiceEngineFactory.CreateSpeechSynthesizer(slowConfig, manager));
        Assert.Equal("bf_emma", kokoroSlow.VoiceId);
        Assert.Equal(7, kokoroSlow.SpeakerId);
        Assert.Equal(0.75f, kokoroSlow.Speed);

        var fastConfig = new VoiceSessionConfig(
            SynthesisBackend: VoiceBackendKind.WindowsNative,
            VoiceId: "Microsoft Zira Desktop",
            Speed: 2.2f);
        Assert.Equal(1.5f, fastConfig.EffectiveSpeed);

        using var winFast = Assert.IsType<WindowsSpeechSynthesizer>(
            VoiceEngineFactory.CreateSpeechSynthesizer(fastConfig, manager));
        Assert.Equal("Microsoft Zira Desktop", winFast.VoiceName);
        Assert.Equal(1.5f, winFast.Speed);
    }

    private static float[] CreateSineSamples(int count, float amplitude, float frequencyHz)
    {
        var samples = new float[count];
        for (int i = 0; i < count; i++)
            samples[i] = amplitude * MathF.Sin(2f * MathF.PI * frequencyHz * i / 16000f);
        return samples;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Condition was not met within the allotted timeout.");
            await Task.Delay(10);
        }
    }

    private sealed class FakeAudioInputCapture : IAudioInputCapture
    {
        public bool IsCapturing { get; private set; }
        public int SampleRate => 16000;
        public event EventHandler<AudioFrameEventArgs>? FrameCaptured;
        public event EventHandler<float>? AudioLevelChanged;

        public Task StartAsync(CancellationToken cancellation = default)
        {
            IsCapturing = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellation = default)
        {
            IsCapturing = false;
            return Task.CompletedTask;
        }

        public void EmitFrame(byte[] pcm16)
        {
            float rms = PcmAudioUtilities.CalculateRms(pcm16);
            AudioLevelChanged?.Invoke(this, rms);
            FrameCaptured?.Invoke(this, new AudioFrameEventArgs(pcm16, rms, SampleRate, DateTimeOffset.UtcNow));
        }

        public void Dispose() => IsCapturing = false;
    }

    private sealed class FakeAudioOutputPlayer : IAudioOutputPlayer
    {
        public bool IsPlaying { get; private set; }
        public float Volume { get; set; } = 1.0f;
        public bool WasStopped { get; private set; }
        public bool EmitPlaybackFrame { get; set; }
        public TimeSpan PlaybackDelay { get; set; } = TimeSpan.FromMilliseconds(5);

        public event EventHandler<float>? PlaybackLevelChanged;
        public event EventHandler<AudioFrameEventArgs>? FramePlayed;
        public event EventHandler? PlaybackStarted;

        public async Task PlayAsync(EncodedAudio audio, CancellationToken cancellation = default)
        {
            IsPlaying = true;
            WasStopped = false;
            PlaybackStarted?.Invoke(this, EventArgs.Empty);

            try
            {
                if (EmitPlaybackFrame && PcmAudioUtilities.TryParseWav(audio.Data.Span, out int rate, out short ch, out _, out ReadOnlySpan<byte> pcm))
                {
                    byte[] pcmCopy = pcm.ToArray();
                    float rms = PcmAudioUtilities.CalculateRms(pcmCopy) * Volume;
                    PlaybackLevelChanged?.Invoke(this, rms);
                    FramePlayed?.Invoke(this, new AudioFrameEventArgs(pcmCopy, rms, rate, DateTimeOffset.UtcNow, ch));
                }
                else
                {
                    PlaybackLevelChanged?.Invoke(this, 0.35f * Volume);
                }

                await Task.Delay(PlaybackDelay, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                WasStopped = true;
                throw;
            }
            finally
            {
                IsPlaying = false;
                PlaybackLevelChanged?.Invoke(this, 0f);
            }
        }

        public void Stop() => WasStopped = true;
        public void Dispose() => Stop();
    }

    private sealed class QueueSpeechRecognizer(params string[] rawResponses) : IEmotionAwareSpeechRecognizer
    {
        private readonly Queue<string> queue = new(rawResponses);
        private int count;
        public int Count => Volatile.Read(ref count);

        public string BackendName => "FakeSenseVoice";
        public bool IsAvailable => true;

        public async Task<string> TranscribeAsync(EncodedAudio speech, CancellationToken cancellation) =>
            (await TranscribeDetailedAsync(speech, cancellation).ConfigureAwait(false)).Text;

        public Task<SenseVoiceTranscript> TranscribeDetailedAsync(EncodedAudio speech, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            string raw = queue.Count > 0 ? queue.Dequeue() : "<|en|><|NEUTRAL|>fallback";
            Interlocked.Increment(ref count);
            return Task.FromResult(SenseVoiceTagParser.Parse(raw));
        }
    }

    private sealed class RecordingSpeechSynthesizer : ISpeechSynthesisProvider
    {
        public ConcurrentQueue<string> SynthesizedTexts { get; } = new();

        public Task<EncodedAudio> SynthesizeAsync(string text, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            SynthesizedTexts.Enqueue(text);
            float[] samples = CreateSineSamples(800, 0.35f, 880f);
            return Task.FromResult(new EncodedAudio("audio/wav", PcmAudioUtilities.Float32ToWav(samples, 16000)));
        }
    }
}
