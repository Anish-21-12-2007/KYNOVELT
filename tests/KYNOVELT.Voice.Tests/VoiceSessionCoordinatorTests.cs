using System.Collections.Concurrent;
using KYNOVELT.Core;
using KYNOVELT.Voice;

namespace KYNOVELT.Voice.Tests;

public sealed class VoiceSessionCoordinatorTests
{
    private static readonly TimeSpan FixtureTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task MicrophoneDiagnosticSkipsSilentAudioAndPreservesAnAudibleTranscript()
    {
        var recognizer = new FakeSpeechRecognizer("Open Microsoft Edge.");
        Assert.Empty(await MicrophoneDiagnostics.TranscribeIfAudibleAsync(recognizer, new byte[3200], 0, CancellationToken.None));
        var signal = PcmAudioUtilities.Float32ToPcm16(Enumerable.Repeat(0.06f, 1600).ToArray());
        Assert.Equal("Open Microsoft Edge.", await MicrophoneDiagnostics.TranscribeIfAudibleAsync(
            recognizer, signal, 0.06f, CancellationToken.None));
    }

    [Theory]
    [InlineData("22.", false)]
    [InlineData("In.", false)]
    [InlineData("a", false)]
    [InlineData("Hi!", true)]
    [InlineData("No.", true)]
    [InlineData("hello", true)]
    [InlineData("Search codex.", true)]
    public async Task GhostTextNeverPublishesAnUtterance(string recognizedText, bool accepted)
    {
        using var coordinator = new VoiceSessionCoordinator(new FakeAudioInputCapture(), new FakeAudioOutputPlayer(),
            new FakeSpeechRecognizer(recognizedText), new FakeSpeechSynthesizer(), new EnergyVoiceActivityDetector());
        var result = await coordinator.ProcessAudioTurnAsync(CreateToneWav(16000, 0.4, 0.3f),
            (_, _) => Task.FromResult<string?>(null));
        Assert.Equal(accepted ? 1 : 0, coordinator.AiTurnsInvoked);
        Assert.Equal(accepted ? recognizedText.Replace("codex", "Codex", StringComparison.Ordinal) : "", result.Transcript.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokedCaptureDiscardsLateRecognitionButAcceptsFreshCapture(bool stopAndRestart)
    {
        var input = new FakeAudioInputCapture();
        var recognizer = new DeferredSpeechRecognizer();
        using var coordinator = new VoiceSessionCoordinator(input, new FakeAudioOutputPlayer(), recognizer,
            new FakeSpeechSynthesizer(), new EnergyVoiceActivityDetector(silenceTimeoutMs: 50, minSpeechMs: 50),
            config: new VoiceSessionConfig(AllowBargeIn: false));
        var published = new ConcurrentQueue<string>();
        var handled = new ConcurrentQueue<string>();
        var laterStates = new ConcurrentQueue<VoiceSessionState>();
        var freshTurnFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.TranscriptReady += (_, transcript) => published.Enqueue(transcript.Text);
        Task<string?> Handle(SenseVoiceTranscript transcript, CancellationToken token)
        {
            handled.Enqueue(transcript.Text);
            return Task.FromResult<string?>(null);
        }
        void EmitSegment(float amplitude)
        {
            input.EmitFrame(PcmAudioUtilities.Float32ToPcm16(CreateSineSamples(800, amplitude)));
            input.EmitFrame(new byte[1600]);
        }

        await coordinator.StartListeningAsync(Handle);
        EmitSegment(0.2f);
        CancellationToken retiredToken = await recognizer.Started.Task.WaitAsync(FixtureTimeout);
        try
        {
            EmitSegment(0.3f);
            if (stopAndRestart)
            {
                await coordinator.StopListeningAsync().WaitAsync(FixtureTimeout);
                Assert.False(input.IsCapturing);
                await coordinator.StartListeningAsync(Handle);
            }
            else
            {
                coordinator.Interrupt();
                Assert.True(input.IsCapturing);
            }
            Assert.True(retiredToken.IsCancellationRequested);
            coordinator.StateChanged += (_, state) =>
            {
                laterStates.Enqueue(state);
                if (state == VoiceSessionState.Listening && handled.Contains("Fresh fixture"))
                    freshTurnFinished.TrySetResult();
            };
            EmitSegment(0.7f);
        }
        finally
        {
            recognizer.Final.TrySetResult(SenseVoiceTagParser.Parse("Retired fixture"));
        }

        await freshTurnFinished.Task.WaitAsync(FixtureTimeout);
        Assert.Equal(["Fresh fixture"], published.ToArray());
        Assert.Equal(["Fresh fixture"], handled.ToArray());
        Assert.Equal(2, recognizer.Calls);
        Assert.Equal(1, coordinator.AiTurnsInvoked);
        Assert.Equal("Fresh fixture", coordinator.LastTranscript?.Text);
        Assert.DoesNotContain(VoiceSessionState.Interrupted, laterStates);
        await coordinator.StopListeningAsync();
    }

    [Fact]
    public async Task StoppedDecodeCanUnwindAfterDisposalWithoutReturningOrCachingItsFinal()
    {
        var recognizer = new DeferredSpeechRecognizer();
        using var coordinator = new VoiceSessionCoordinator(new FakeAudioInputCapture(), new FakeAudioOutputPlayer(),
            recognizer, new FakeSpeechSynthesizer(), new EnergyVoiceActivityDetector());
        var retired = coordinator.ProcessAudioTurnAsync(CreateToneWav(16000, 0.05, 0.3f),
            (_, _) => Task.FromResult<string?>(null));
        await recognizer.Started.Task.WaitAsync(FixtureTimeout);
        try
        {
            await coordinator.StopListeningAsync().WaitAsync(FixtureTimeout);
            coordinator.Dispose();
        }
        finally { recognizer.Final.TrySetResult(SenseVoiceTagParser.Parse("Retired fixture")); }

        var result = await retired.WaitAsync(FixtureTimeout);
        Assert.True(result.WasInterrupted);
        Assert.Empty(result.Transcript.RawText);
        Assert.Null(coordinator.LastTranscript);
        Assert.Equal(0, coordinator.AiTurnsInvoked);
    }

    [Fact]
    public async Task StoppedSynthesisCannotPlayOldAudioOrDrainNewlyQueuedSpeech()
    {
        var recognizer = new FakeSpeechRecognizer("Unused fixture");
        var synth = new DeferredSpeechSynthesizer();
        var output = new FakeAudioOutputPlayer { PlaybackDelay = TimeSpan.Zero };
        using var coordinator = new VoiceSessionCoordinator(new FakeAudioInputCapture(), output, recognizer, synth,
            new EnergyVoiceActivityDetector());
        var retired = coordinator.EnqueueSentenceAsync("Retired sentence.");
        var token = await synth.Started.Task.WaitAsync(FixtureTimeout);
        var staleTail = coordinator.EnqueueSentenceAsync("Retired tail.");
        Task fresh;
        try
        {
            await coordinator.StopListeningAsync().WaitAsync(FixtureTimeout);
            Assert.True(token.IsCancellationRequested);
            fresh = coordinator.EnqueueSentenceAsync("Fresh sentence.");
        }
        finally { synth.Final.TrySetResult(CreateToneWav(16000, 0.05, 0.2f)); }

        await Task.WhenAll(retired, staleTail, fresh).WaitAsync(FixtureTimeout);
        Assert.Equal(["Retired sentence.", "Fresh sentence."], synth.Requests.ToArray());
        Assert.Same(synth.FreshAudio, Assert.Single(output.Played));
        Assert.Equal("Fresh sentence.", coordinator.LastAssistantResponse);
    }

    [Fact]
    public async Task InterruptFromTranscriptNotificationStopsHandoffToUtteranceHandler()
    {
        using var coordinator = new VoiceSessionCoordinator(new FakeAudioInputCapture(), new FakeAudioOutputPlayer(),
            new FakeSpeechRecognizer("Accepted locally"), new FakeSpeechSynthesizer(), new EnergyVoiceActivityDetector());
        var published = new List<string>();
        coordinator.TranscriptReady += (_, transcript) =>
        {
            published.Add(transcript.Text);
            coordinator.Interrupt();
        };
        int handoffs = 0;
        var result = await coordinator.ProcessAudioTurnAsync(CreateToneWav(16000, 0.05, 0.3f), (_, _) =>
        {
            handoffs++;
            return Task.FromResult<string?>(null);
        });

        Assert.Equal(["Accepted locally"], published);
        Assert.Equal(0, handoffs);
        Assert.Equal(0, coordinator.AiTurnsInvoked);
        Assert.True(result.WasInterrupted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevokedTurnDoesNotReturnRetainOrSpeakLateHandlerReply(bool stopListening)
    {
        using var coordinator = new VoiceSessionCoordinator(new FakeAudioInputCapture(), new FakeAudioOutputPlayer(),
            new FakeSpeechRecognizer("Accepted fixture"), new FakeSpeechSynthesizer(), new EnergyVoiceActivityDetector());
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var final = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spoken = new ConcurrentQueue<string>();
        coordinator.SpokenResponseStarted += (_, text) => spoken.Enqueue(text);
        var turn = coordinator.ProcessAudioTurnAsync(CreateToneWav(16000, 0.05, 0.3f), (_, token) =>
        {
            started.SetResult(token);
            return final.Task;
        });

        var token = await started.Task.WaitAsync(FixtureTimeout);
        try
        {
            if (stopListening) await coordinator.StopListeningAsync().WaitAsync(FixtureTimeout);
            else coordinator.Interrupt();
            Assert.True(token.IsCancellationRequested);
        }
        finally { final.TrySetResult("Late fixture reply"); }

        var result = await turn.WaitAsync(FixtureTimeout);
        Assert.True(result.WasInterrupted);
        Assert.Equal("Accepted fixture", result.Transcript.Text);
        Assert.Null(result.AssistantReply);
        Assert.Null(coordinator.LastAssistantResponse);
        Assert.Empty(spoken);
        Assert.Equal(1, coordinator.AiTurnsInvoked);
        Assert.Equal(VoiceSessionState.Idle, coordinator.State);
    }

    [Fact]
    public async Task ProcessAudioTurnTransitionsStatesEmitsLevelsAndInvokesContracts()
    {
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer { PlaybackDelay = TimeSpan.FromMilliseconds(20) };
        var recognizer = new FakeSpeechRecognizer("<|en|><|HAPPY|><|Speech|>Check system load");
        var synthesizer = new FakeSpeechSynthesizer();
        var vad = new EnergyVoiceActivityDetector();

        using var coordinator = new VoiceSessionCoordinator(
            input, output, recognizer, synthesizer, vad, ownsDependencies: true);

        var states = new List<VoiceSessionState>();
        var outputLevels = new List<float>();
        SenseVoiceTranscript? readyTranscript = null;
        string? spoken = null;

        coordinator.StateChanged += (_, s) => { lock (states) states.Add(s); };
        coordinator.OutputLevelChanged += (_, lvl) => { lock (outputLevels) outputLevels.Add(lvl); };
        coordinator.TranscriptReady += (_, t) => readyTranscript = t;
        coordinator.SpokenResponseStarted += (_, text) => spoken = text;

        EncodedAudio fakeInputAudio = CreateToneWav(16000, 0.2, 0.4f);
        VoiceTurnResult turn = await coordinator.ProcessAudioTurnAsync(
            fakeInputAudio,
            (transcript, _) => Task.FromResult<string?>($"System load is nominal, feeling {transcript.Emotion}."));

        Assert.False(turn.WasInterrupted);
        Assert.Equal("Check system load", turn.Transcript.Text);
        Assert.Equal(VoiceEmotion.Happy, turn.Transcript.Emotion);
        Assert.Equal("en", turn.Transcript.Language);
        Assert.NotNull(readyTranscript);
        Assert.Equal("System load is nominal, feeling Happy.", spoken);
        Assert.Equal(1, coordinator.AiTurnsInvoked);
        Assert.Equal(VoiceSessionState.Idle, coordinator.State);
        Assert.Contains(VoiceSessionState.Thinking, states);
        Assert.Contains(VoiceSessionState.Speaking, states);
        Assert.NotEmpty(outputLevels);
    }

    [Fact]
    public async Task InterruptCancelsActiveSpeakingTurnAndTriggersInterruptedState()
    {
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer { PlaybackDelay = TimeSpan.FromSeconds(5) };
        var recognizer = new FakeSpeechRecognizer("<|en|><|NEUTRAL|>Read me a long report");
        var synthesizer = new FakeSpeechSynthesizer();
        var vad = new EnergyVoiceActivityDetector();

        using var coordinator = new VoiceSessionCoordinator(
            input, output, recognizer, synthesizer, vad, ownsDependencies: true);

        var states = new List<VoiceSessionState>();
        using var speakingStarted = new ManualResetEventSlim(false);
        coordinator.StateChanged += (_, s) =>
        {
            lock (states) states.Add(s);
            if (s == VoiceSessionState.Speaking)
                speakingStarted.Set();
        };

        EncodedAudio fakeInputAudio = CreateToneWav(16000, 0.1, 0.3f);
        Task<VoiceTurnResult> turnTask = coordinator.ProcessAudioTurnAsync(
            fakeInputAudio,
            (_, _) => Task.FromResult<string?>("This is a very long spoken response that will be interrupted."));

        Assert.True(speakingStarted.Wait(TimeSpan.FromSeconds(2)));
        coordinator.Interrupt();

        VoiceTurnResult result = await turnTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.WasInterrupted);
        Assert.True(output.WasStopped);
        Assert.Contains(VoiceSessionState.Interrupted, states);
        Assert.Equal(VoiceSessionState.Idle, coordinator.State);
    }

    [Fact]
    public async Task LiveMicBargeInStopsPlaybackAutomatically()
    {
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer { PlaybackDelay = TimeSpan.FromSeconds(5) };
        var recognizer = new FakeSpeechRecognizer("<|en|><|NEUTRAL|>Speak");
        var synthesizer = new FakeSpeechSynthesizer();
        var vad = new EnergyVoiceActivityDetector();
        var config = new VoiceSessionConfig(AllowBargeIn: true, BargeInRmsThreshold: 0.05f);

        using var coordinator = new VoiceSessionCoordinator(
            input, output, recognizer, synthesizer, vad, config: config, ownsDependencies: true);

        using var speakingStarted = new ManualResetEventSlim(false);
        coordinator.StateChanged += (_, s) =>
        {
            if (s == VoiceSessionState.Speaking)
                speakingStarted.Set();
        };

        Task speakTask = coordinator.SpeakAsync("Long response being interrupted by user microphone speech.");
        Assert.True(speakingStarted.Wait(TimeSpan.FromSeconds(2)));

        // Emit two loud mic frames above barge-in threshold
        byte[] loudFrame = PcmAudioUtilities.Float32ToPcm16(CreateSineSamples(800, 0.5f));
        input.EmitFrame(loudFrame);
        input.EmitFrame(loudFrame);

        await speakTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(output.WasStopped);
    }

    [Fact]
    public async Task IdleSilenceAndWakeWordGatingConsumeZeroAiTokens()
    {
        var input = new FakeAudioInputCapture();
        var output = new FakeAudioOutputPlayer();
        var recognizer = new FakeSpeechRecognizer("<|en|><|NEUTRAL|>hello world without wake word");
        var synthesizer = new FakeSpeechSynthesizer();
        var vad = new EnergyVoiceActivityDetector(rmsThreshold: 0.03f, silenceTimeoutMs: 100, minSpeechMs: 50);
        var config = new VoiceSessionConfig(EnableVad: true, EnableWakeWord: true, WakeWord: "Kynovelt");

        using var coordinator = new VoiceSessionCoordinator(
            input, output, recognizer, synthesizer, vad, config: config, ownsDependencies: true);

        int aiCalls = 0;
        var inputLevels = new List<float>();
        coordinator.InputLevelChanged += (_, lvl) => { lock (inputLevels) inputLevels.Add(lvl); };

        await coordinator.StartListeningAsync((_, _) =>
        {
            Interlocked.Increment(ref aiCalls);
            return Task.FromResult<string?>("Should not be reached");
        });

        // Feed 15 pure silence frames -> zero AI calls, local VAD processes them
        byte[] silence = new byte[1600]; // 50ms @ 16kHz
        for (int i = 0; i < 15; i++)
            input.EmitFrame(silence);

        // Feed speech burst without wake word, followed by silence to trigger VAD segment
        byte[] speech = PcmAudioUtilities.Float32ToPcm16(CreateSineSamples(1600, 0.4f));
        input.EmitFrame(speech);
        for (int i = 0; i < 4; i++)
            input.EmitFrame(silence);

        await Task.Delay(150);

        Assert.Equal(15 + 1 + 4, coordinator.LocalVadFramesProcessed);
        Assert.Equal(0, aiCalls);
        Assert.Equal(0, coordinator.AiTurnsInvoked);
        Assert.Equal(20, inputLevels.Count);

        await coordinator.StopListeningAsync();
    }

    [Fact]
    public void EnergyVadExtractsSpeechSegmentAfterSilenceTimeout()
    {
        using var vad = new EnergyVoiceActivityDetector(rmsThreshold: 0.03f, silenceTimeoutMs: 100, minSpeechMs: 100);

        float[] silence = new float[800];
        float[] tone = CreateSineSamples(800, 0.35f);

        Assert.False(vad.AcceptFrame(silence));
        Assert.True(vad.AcceptFrame(tone));
        Assert.True(vad.AcceptFrame(tone));
        Assert.True(vad.AcceptFrame(tone));
        Assert.True(vad.AcceptFrame(silence));
        Assert.False(vad.AcceptFrame(silence)); // 2 * 50ms = 100ms timeout commits segment

        Assert.True(vad.TryPopSpeechSegment(out float[] segment));
        Assert.True(segment.Length >= 2400);
        Assert.False(vad.TryPopSpeechSegment(out _));
    }

    [Fact]
    public async Task WindowsSpeechSynthesizerProducesValidWavWhenVoicesInstalled()
    {
        if (WindowsSpeechSynthesizer.GetInstalledVoices().Count == 0)
            return;

        using var synth = new WindowsSpeechSynthesizer(speed: 1.0f, volume: 0.8f);
        EncodedAudio audio = await synth.SynthesizeAsync("Kynovelt voice check.", CancellationToken.None);

        Assert.Equal("audio/wav", audio.MediaType);
        Assert.True(PcmAudioUtilities.TryParseWav(audio.Data.Span, out int rate, out short channels, out short bits, out ReadOnlySpan<byte> pcm));
        Assert.True(rate >= 8000);
        Assert.True(channels >= 1);
        Assert.Equal((short)16, bits);
        Assert.True(pcm.Length > 100);
    }

    private static float[] CreateSineSamples(int count, float amplitude)
    {
        var samples = new float[count];
        for (int i = 0; i < count; i++)
            samples[i] = amplitude * MathF.Sin(2f * MathF.PI * 440f * i / 16000f);
        return samples;
    }

    private static EncodedAudio CreateToneWav(int sampleRate, double seconds, float amplitude)
    {
        float[] samples = CreateSineSamples((int)(sampleRate * seconds), amplitude);
        return new EncodedAudio("audio/wav", PcmAudioUtilities.Float32ToWav(samples, sampleRate));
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
        public TimeSpan PlaybackDelay { get; set; } = TimeSpan.FromMilliseconds(5);
        public ConcurrentQueue<EncodedAudio> Played { get; } = new();
        public event EventHandler<float>? PlaybackLevelChanged;

        public async Task PlayAsync(EncodedAudio audio, CancellationToken cancellation = default)
        {
            Played.Enqueue(audio);
            IsPlaying = true;
            WasStopped = false;
            try
            {
                PlaybackLevelChanged?.Invoke(this, 0.35f * Volume);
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

    private sealed class FakeSpeechRecognizer(string rawResult) : IEmotionAwareSpeechRecognizer
    {
        public string BackendName => "FakeSenseVoice";
        public bool IsAvailable => true;

        public async Task<string> TranscribeAsync(EncodedAudio speech, CancellationToken cancellation) =>
            (await TranscribeDetailedAsync(speech, cancellation).ConfigureAwait(false)).Text;

        public Task<SenseVoiceTranscript> TranscribeDetailedAsync(EncodedAudio speech, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(SenseVoiceTagParser.Parse(rawResult));
        }
    }

    private sealed class DeferredSpeechRecognizer : IEmotionAwareSpeechRecognizer
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<SenseVoiceTranscript> Final { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string BackendName => "Deferred fixture";
        public bool IsAvailable => true;

        public async Task<string> TranscribeAsync(EncodedAudio speech, CancellationToken cancellation) =>
            (await TranscribeDetailedAsync(speech, cancellation)).Text;

        public Task<SenseVoiceTranscript> TranscribeDetailedAsync(EncodedAudio speech, CancellationToken cancellation = default)
        {
            if (Interlocked.Increment(ref calls) != 1)
            {
                float peak = PcmAudioUtilities.DecodeToMono16kFloat(speech).Max();
                return Task.FromResult(SenseVoiceTagParser.Parse(peak > 0.5f ? "Fresh fixture" : "Retired queued fixture"));
            }
            Started.SetResult(cancellation);
            return Final.Task;
        }
    }

    private sealed class DeferredSpeechSynthesizer : ISpeechSynthesisProvider
    {
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<EncodedAudio> Final { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Requests { get; } = new();
        public EncodedAudio FreshAudio { get; } = CreateToneWav(16000, 0.05, 0.7f);

        public Task<EncodedAudio> SynthesizeAsync(string text, CancellationToken cancellation)
        {
            Requests.Enqueue(text);
            return Started.TrySetResult(cancellation) ? Final.Task : Task.FromResult(FreshAudio);
        }
    }

    private sealed class FakeSpeechSynthesizer : ISpeechSynthesisProvider
    {
        public Task<EncodedAudio> SynthesizeAsync(string text, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(CreateToneWav(16000, 0.05, 0.25f));
        }
    }
}
