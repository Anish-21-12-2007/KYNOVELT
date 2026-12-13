using System.Diagnostics;
using KYNOVELT.Core;

namespace KYNOVELT.Voice;

/// <summary>
/// Coordinates live microphone capture, local CPU VAD/wake-word gating (zero AI tokens while idle),
/// speech recognition, AI turn invocation, chunked streaming TTS playback, multi-band PCM spectrum
/// telemetry, RMS audio metering, and instant barge-in interruption.
/// </summary>
public sealed class VoiceSessionCoordinator : IDisposable
{
    private const int DefaultMaxSpeechChunkLength = 220;
    public const int DefaultBargeInFrameThreshold = 2;
    public const float DefaultBargeInEchoMarginMultiplier = 0.65f;
    private const int EchoTailWindowMs = 180;

    private static readonly HashSet<string> NonSplittingAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc", "e.g", "i.e", "no", "fig"
    };
    private static readonly HashSet<string> ShortCommands = new(StringComparer.OrdinalIgnoreCase)
        { "stop", "cancel", "yes", "no", "hi", "hello" };
    private static readonly HashSet<string> StopCommands = new(StringComparer.OrdinalIgnoreCase)
        { "stop", "cancel", "abort", "stop everything", "never mind" };

    private readonly IAudioInputCapture inputCapture;
    private readonly IAudioOutputPlayer outputPlayer;
    private readonly IEmotionAwareSpeechRecognizer recognizer;
    private readonly ISpeechSynthesisProvider synthesizer;
    private readonly IVoiceActivityDetector vad;
    private readonly IWakeWordDetector? wakeWordDetector;
    private readonly bool ownsDependencies;

    private readonly object stateGate = new();
    private readonly object speechGate = new();
    private readonly SemaphoreSlim turnGate = new(1, 1);
    private readonly SemaphoreSlim speechWorkerLock = new(1, 1);
    private readonly Queue<QueuedSpeechBatch> speechQueue = new();

    private VoiceSessionConfig config;
    private VoiceSessionState state = VoiceSessionState.Idle;
    private CancellationToken listeningLifetime;
    private CancellationTokenSource? sessionCts;
    private CancellationTokenSource? activeTurnCts;
    private CancellationTokenSource? speechCts;
    private Task? speechWorkerTask;
    private TaskCompletionSource? speechIdleTcs;
    private Func<SenseVoiceTranscript, CancellationToken, Task<string?>>? activeUtteranceHandler;
    private float[] currentSpectrum;
    private bool wakeWordArmed;
    private bool isListening;
    private bool isMuted;
    private bool lastSpeechDetected;
    private bool disposed;

    private long localVadFramesProcessed;
    private long aiTurnsInvoked;
    private int consecutiveBargeInFrames;
    private int capturingTaskCommand;
    private int playbackFramesObserved;
    private int bargeInFrameThreshold = DefaultBargeInFrameThreshold;
    private float bargeInEchoMarginMultiplier = DefaultBargeInEchoMarginMultiplier;
    private float recentOutputRms;
    private long lastOutputActivityTimestamp;

    public VoiceSessionCoordinator(
        IAudioInputCapture inputCapture,
        IAudioOutputPlayer outputPlayer,
        IEmotionAwareSpeechRecognizer recognizer,
        ISpeechSynthesisProvider synthesizer,
        IVoiceActivityDetector vad,
        IWakeWordDetector? wakeWordDetector = null,
        VoiceSessionConfig? config = null,
        bool ownsDependencies = true)
    {
        this.inputCapture = inputCapture ?? throw new ArgumentNullException(nameof(inputCapture));
        this.outputPlayer = outputPlayer ?? throw new ArgumentNullException(nameof(outputPlayer));
        this.recognizer = recognizer ?? throw new ArgumentNullException(nameof(recognizer));
        this.synthesizer = synthesizer ?? throw new ArgumentNullException(nameof(synthesizer));
        this.vad = vad ?? throw new ArgumentNullException(nameof(vad));
        this.wakeWordDetector = wakeWordDetector;
        this.config = config ?? new VoiceSessionConfig();
        this.ownsDependencies = ownsDependencies;
        currentSpectrum = new float[GetBandCount(this.config)];

        this.outputPlayer.Volume = Math.Clamp(this.config.Volume, 0f, 1f);
        this.inputCapture.FrameCaptured += OnInputFrameCaptured;
        this.inputCapture.AudioLevelChanged += OnInputLevelChanged;
        this.outputPlayer.PlaybackLevelChanged += OnOutputLevelChanged;
        this.outputPlayer.FramePlayed += OnOutputFramePlayed;
    }

    public VoiceSessionState State
    {
        get { lock (stateGate) return state; }
    }

    public bool IsActive => isListening || State is VoiceSessionState.Listening or VoiceSessionState.Thinking or VoiceSessionState.Speaking;
    public bool IsListening => isListening;
    public bool IsMuted => isMuted;
    public bool IsSpeechDetected { get { lock (stateGate) return lastSpeechDetected; } }
    public VoiceSessionConfig Config => config;
    public string ActiveRecognitionBackendName => recognizer.BackendName;
    public Func<object?>? ActiveExecution { get; set; }
    public Func<EncodedAudio, CancellationToken, Task<string?>>? CloudTranscription { get; set; }
    public Func<object, SenseVoiceTranscript, bool, CancellationToken, Task>? DuringExecution { get; set; }
    public string ActiveSynthesisBackendName => synthesizer is SherpaOnnxSpeechSynthesizer ? "Sherpa-ONNX Kokoro-82M" : "Windows SAPI";
    public SenseVoiceTranscript? LastTranscript { get; private set; }
    public string? LastAssistantResponse { get; private set; }
    public long LocalVadFramesProcessed => Interlocked.Read(ref localVadFramesProcessed);
    public long AiTurnsInvoked => Interlocked.Read(ref aiTurnsInvoked);
    public float RecentOutputRms => Volatile.Read(ref recentOutputRms);

    /// <summary>
    /// Number of consecutive qualifying microphone frames required to trigger acoustic barge-in.
    /// Defaults to <see cref="DefaultBargeInFrameThreshold"/> (2 frames) for fast interruption.
    /// </summary>
    public int BargeInFrameThreshold
    {
        get => Volatile.Read(ref bargeInFrameThreshold);
        set => Volatile.Write(ref bargeInFrameThreshold, Math.Clamp(value, 1, 20));
    }

    /// <summary>
    /// Adaptive multiplier applied to recent TTS output RMS while playback is active so speaker bleed
    /// does not falsely self-interrupt while real user speech interrupts quickly.
    /// </summary>
    public float BargeInEchoMarginMultiplier
    {
        get => Volatile.Read(ref bargeInEchoMarginMultiplier);
        set => Volatile.Write(ref bargeInEchoMarginMultiplier, Math.Clamp(value, 0f, 2.0f));
    }

    /// <summary>
    /// Effective RMS threshold currently required to trigger barge-in given playback activity.
    /// </summary>
    public float EffectiveBargeInThreshold =>
        ComputeEffectiveBargeInThreshold(State == VoiceSessionState.Speaking || outputPlayer.IsPlaying || IsWithinEchoTail());

    public float[] CurrentSpectrum
    {
        get { lock (stateGate) return (float[])currentSpectrum.Clone(); }
    }

    public int QueuedSpeechCount
    {
        get
        {
            lock (speechGate)
            {
                int count = 0;
                foreach (QueuedSpeechBatch batch in speechQueue)
                    count += batch.Chunks.Count;
                return count;
            }
        }
    }

    public event EventHandler<VoiceSessionState>? StateChanged;
    public event EventHandler<float>? InputLevelChanged;
    public event EventHandler<float>? OutputLevelChanged;
    public event EventHandler<float[]>? AudioSpectrumChanged;
    public event EventHandler<bool>? SpeechActivityChanged;
    public event EventHandler<SenseVoiceTranscript>? TranscriptReady;
    public event EventHandler<string>? SpokenResponseStarted;
    public event EventHandler<string>? WakeWordDetected;
    public event EventHandler<Exception>? Faulted;

    /// <summary>
    /// Starts continuous local microphone listening with zero AI token consumption until speech/wake-word triggers.
    /// </summary>
    public async Task StartListeningAsync(
        Func<SenseVoiceTranscript, CancellationToken, Task<string?>> onUserUtterance,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(onUserUtterance);

        await StopListeningAsync().ConfigureAwait(false);

        lock (stateGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellation.ThrowIfCancellationRequested();
            listeningLifetime = cancellation;
            sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            activeUtteranceHandler = onUserUtterance;
            wakeWordArmed = !config.EnableWakeWord;
            isListening = true;
            consecutiveBargeInFrames = 0;
            lastSpeechDetected = false;
        }

        vad.Reset();
        wakeWordDetector?.Reset();

        await inputCapture.StartAsync(cancellation).ConfigureAwait(false);
        TransitionTo(config.EnableWakeWord ? VoiceSessionState.Idle : VoiceSessionState.Listening);
    }

    /// <summary>
    /// Stops microphone capture and cancels any active voice turn or queued speech playback.
    /// </summary>
    public async Task StopListeningAsync()
    {
        CancellationTokenSource? oldSession;
        CancellationTokenSource? oldTurn;

        lock (stateGate)
        {
            (oldSession, oldTurn) = DetachListeningLocked();
        }

        outputPlayer.Stop();
        TransitionTo(VoiceSessionState.Idle);
        CancelActiveTurn(oldTurn);
        oldSession?.Cancel();
        CancelAndClearSpeechQueue();

        try
        {
            await inputCapture.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Faulted?.Invoke(this, ex);
        }

        oldSession?.Dispose();
        UpdateSpeechDetected(false);
        EmitZeroSpectrum();
    }

    private (CancellationTokenSource? Capture, CancellationTokenSource? Turn) DetachListeningLocked()
    {
        var retired = (sessionCts, activeTurnCts);
        isListening = false;
        activeUtteranceHandler = null;
        sessionCts = null;
        listeningLifetime = default;
        activeTurnCts = null;
        return retired;
    }

    /// <summary>
    /// Processes a single recorded or pushed-to-talk audio buffer end-to-end:
    /// ASR (SenseVoice/Windows) -&gt; AI handler -&gt; TTS (Kokoro/Windows SAPI) -&gt; Interruptible playback.
    /// </summary>
    public Task<VoiceTurnResult> ProcessAudioTurnAsync(
        EncodedAudio audio,
        Func<SenseVoiceTranscript, CancellationToken, Task<string?>> onUserUtterance,
        CancellationToken cancellation = default) =>
        ProcessAudioTurnInternalAsync(audio, onUserUtterance, enforceWakeWord: false, cancellation);

    private async Task<VoiceTurnResult> ProcessAudioTurnInternalAsync(
        EncodedAudio audio,
        Func<SenseVoiceTranscript, CancellationToken, Task<string?>> onUserUtterance,
        bool enforceWakeWord,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(onUserUtterance);

        await turnGate.WaitAsync(cancellation).ConfigureAwait(false);
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        CancellationToken token = turnCts.Token;

        SenseVoiceTranscript emptyTranscript = new(string.Empty, string.Empty, VoiceEmotion.Unknown, "unknown", []);
        SenseVoiceTranscript transcript = emptyTranscript;
        string? reply = null;
        bool wasInterrupted = false;

        try
        {
            lock (stateGate)
            {
                token.ThrowIfCancellationRequested();
                if (disposed || (enforceWakeWord && sessionCts?.Token != cancellation))
                    throw new OperationCanceledException(token);
                activeTurnCts = turnCts;
                consecutiveBargeInFrames = 0;
            }

            TransitionTo(VoiceSessionState.Thinking, turnCts);
            token.ThrowIfCancellationRequested();
            string? cloudText = (!enforceWakeWord || !config.EnableWakeWord || wakeWordArmed) && CloudTranscription is { } cloud
                ? await cloud(audio, token).ConfigureAwait(false) : null;
            token.ThrowIfCancellationRequested();
            var recognized = string.IsNullOrWhiteSpace(cloudText)
                ? await recognizer.TranscribeDetailedAsync(audio, token).ConfigureAwait(false)
                : new SenseVoiceTranscript(cloudText, cloudText, VoiceEmotion.Unknown, config.RecognitionLanguage, []);
            lock (stateGate)
            {
                CheckTurn();
                LastTranscript = transcript = recognized with { Text = NormalizeTranscript(recognized) };
            }

            if (string.IsNullOrWhiteSpace(transcript.Text))
                return new VoiceTurnResult(transcript, null, false);

            if (enforceWakeWord && config.EnableWakeWord && !wakeWordArmed)
            {
                if (!TryStripWakeWord(transcript.Text, config.WakeWord, out string stripped))
                    return new VoiceTurnResult(transcript, null, false);

                WakeWordDetected?.Invoke(this, config.WakeWord);
                lock (stateGate)
                {
                    CheckTurn();
                    LastTranscript = transcript = transcript with { Text = stripped };
                    if (string.IsNullOrWhiteSpace(transcript.Text))
                    {
                        wakeWordArmed = true;
                        return new VoiceTurnResult(transcript, null, false);
                    }
                }
            }

            if (!IsUsableTranscript(transcript.Text))
            {
                lock (stateGate)
                {
                    CheckTurn();
                    LastTranscript = transcript = emptyTranscript;
                }
                return new VoiceTurnResult(transcript, null, false);
            }

            token.ThrowIfCancellationRequested();
            TranscriptReady?.Invoke(this, transcript);
            lock (stateGate)
            {
                CheckTurn();
                Interlocked.Increment(ref aiTurnsInvoked);
            }

            var response = await onUserUtterance(transcript, token).ConfigureAwait(false);
            lock (stateGate)
            {
                CheckTurn();
                reply = response;
                if (!string.IsNullOrWhiteSpace(reply))
                    LastAssistantResponse = reply;
            }

            await WaitForSpeechQueueIdleAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(reply))
                await SpeakInternalAsync(reply, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException || token.IsCancellationRequested)
        {
            wasInterrupted = true;
            if (State != GetRestingState())
                TransitionTo(VoiceSessionState.Interrupted, turnCts);
        }
        finally
        {
            FinishTurn(turnCts);
        }

        return new VoiceTurnResult(transcript, reply, wasInterrupted);

        void CheckTurn()
        {
            token.ThrowIfCancellationRequested();
            if (disposed || !ReferenceEquals(activeTurnCts, turnCts) || (enforceWakeWord && sessionCts?.Token != cancellation))
                throw new OperationCanceledException(token);
        }
    }

    internal static bool IsUsableTranscript(string text)
    {
        string word = text.Trim().TrimEnd('.', ',', '!', '?', '…').TrimEnd();
        return ShortCommands.Contains(word) || word.Count(char.IsLetterOrDigit) > 2;
    }

    public static bool IsStopCommand(string text) =>
        StopCommands.Contains(string.Join(" ", text.Trim().TrimEnd('.', ',', '!', '?', '…')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

    /// <summary>
    /// Synthesizes and plays text aloud chunk-by-chunk across sentence boundaries with live
    /// playback level/spectrum metering and instant barge-in support.
    /// </summary>
    public async Task SpeakAsync(string text, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        await turnGate.WaitAsync(cancellation).ConfigureAwait(false);
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

        try
        {
            lock (stateGate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                activeTurnCts = turnCts;
                consecutiveBargeInFrames = 0;
            }
            await WaitForSpeechQueueIdleAsync(turnCts.Token).ConfigureAwait(false);
            await SpeakInternalAsync(text, turnCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TransitionTo(VoiceSessionState.Interrupted, turnCts);
        }
        finally
        {
            FinishTurn(turnCts);
        }
    }

    /// <summary>
    /// Splits <paramref name="text"/> on sentence boundaries and enqueues all chunks onto the FIFO
    /// speech playback pipeline without interrupting earlier queued items.
    /// </summary>
    public Task SpeakQueuedAsync(string text, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        IReadOnlyList<string> chunks = SplitIntoSpeechChunks(text);
        if (chunks.Count == 0)
            return Task.CompletedTask;

        return EnqueueSpeechBatchAsync(text.Trim(), chunks, raiseSpokenEvent: true, cancellation);
    }

    /// <summary>
    /// Enqueues a streaming sentence or phrase onto the FIFO speech playback pipeline.
    /// Safe to invoke from inside an active <c>onUserUtterance</c> streaming callback.
    /// </summary>
    public Task EnqueueSentenceAsync(string sentence, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sentence);

        IReadOnlyList<string> chunks = SplitIntoSpeechChunks(sentence);
        if (chunks.Count == 0)
            return Task.CompletedTask;

        return EnqueueSpeechBatchAsync(sentence.Trim(), chunks, raiseSpokenEvent: true, cancellation);
    }

    /// <summary>
    /// Drops any unstarted queued speech chunks without stopping active microphone listening.
    /// </summary>
    public void ClearSpeechQueue()
    {
        List<QueuedSpeechBatch> dropped;
        lock (speechGate)
        {
            dropped = DrainSpeechQueueLocked();
        }

        CompleteDroppedBatches(dropped);
    }

    /// <summary>
    /// Immediately interrupts active thinking or spoken TTS output (barge-in) and clears any queued chunks.
    /// </summary>
    public void Interrupt()
    {
        CancellationTokenSource? turn;
        CancellationTokenSource? retiredCapture;
        lock (stateGate)
        {
            if (disposed) return;
            turn = activeTurnCts;
            retiredCapture = sessionCts;
            if (retiredCapture is not null)
                sessionCts = CancellationTokenSource.CreateLinkedTokenSource(listeningLifetime);
        }

        outputPlayer.Stop();
        CancelActiveTurn(turn);
        retiredCapture?.Cancel();
        retiredCapture?.Dispose();
        consecutiveBargeInFrames = 0;
        CancelAndClearSpeechQueue();
        if (isListening)
        {
            try { vad.Reset(); } catch (ObjectDisposedException) { }
        }
        EmitZeroSpectrum();
        TransitionTo(VoiceSessionState.Interrupted, turn);
        TransitionTo(GetRestingState());
    }

    private static void CancelActiveTurn(CancellationTokenSource? turn)
    {
        try { turn?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void SetMuted(bool muted)
    {
        isMuted = muted;
        if (muted) Volatile.Read(ref approval)?.TrySetResult(null);
        if (muted)
        {
            UpdateSpeechDetected(false);
            InputLevelChanged?.Invoke(this, 0f);
            if (State != VoiceSessionState.Speaking)
                EmitZeroSpectrum();
        }
    }

    public void UpdateConfig(VoiceSessionConfig updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        if (recognizer is WhisperTurbo turbo) turbo.UpdateVocabulary(updated.Vocabulary);
        config = updated;
        int bands = GetBandCount(updated);
        lock (stateGate)
        {
            if (currentSpectrum.Length != bands)
                currentSpectrum = new float[bands];
        }

        outputPlayer.Volume = Math.Clamp(updated.Volume, 0f, 1f);
    }

    /// <summary>
    /// Splits a reply on natural sentence boundaries (and clause boundaries when very long) so
    /// TTS synthesis and playback start on the first sentence with minimal latency.
    /// </summary>
    public static IReadOnlyList<string> SplitIntoSpeechChunks(string text, int maxChunkLength = DefaultMaxSpeechChunkLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        text = TtsTextSanitizer.Sanitize(text);
        int maxLen = Math.Max(40, maxChunkLength);
        string trimmed = text.Trim();
        var rawSentences = new List<string>();
        int chunkStart = 0;

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c is '\r' or '\n')
            {
                AddTrimmedSegment(rawSentences, trimmed, chunkStart, i - chunkStart);
                while (i + 1 < trimmed.Length && trimmed[i + 1] is '\r' or '\n')
                    i++;
                chunkStart = i + 1;
                continue;
            }

            if (c is '.' or '!' or '?')
            {
                int endIndex = SentenceEnd(trimmed, ref i, completeText: true);
                if (endIndex < 0) continue;
                AddTrimmedSegment(rawSentences, trimmed, chunkStart, endIndex - chunkStart);
                i = endIndex - 1;
                chunkStart = endIndex;
            }
        }

        if (chunkStart < trimmed.Length)
            AddTrimmedSegment(rawSentences, trimmed, chunkStart, trimmed.Length - chunkStart);

        var finalChunks = new List<string>(rawSentences.Count);
        foreach (string sentence in rawSentences)
        {
            if (sentence.Length <= maxLen)
            {
                finalChunks.Add(sentence);
                continue;
            }

            SplitOversizedSentence(sentence, maxLen, finalChunks);
        }

        return finalChunks.AsReadOnly();
    }

    public static int FindCompletedSentenceEnd(string text, int start)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start, text.Length);
        int lastEnd = start;
        for (int i = start; i < text.Length; i++)
        {
            if (text[i] is not ('.' or '!' or '?')) continue;
            int end = SentenceEnd(text, ref i, completeText: false);
            if (end < 0) continue;
            lastEnd = end;
            i = end - 1;
        }
        return lastEnd;
    }

    private static int SentenceEnd(string text, ref int punctuation, bool completeText)
    {
        char mark = text[punctuation];
        while (punctuation + 1 < text.Length && text[punctuation + 1] == mark)
            punctuation++;

        int end = punctuation + 1;
        while (end < text.Length && text[end] is '"' or '\'' or ')' or ']')
            end++;

        if (end == text.Length)
        {
            if (completeText || mark != '.' ||
                (punctuation > 0 && !char.IsDigit(text[punctuation - 1]) && !IsAbbreviationBeforePeriod(text, punctuation)))
                return end;
            return -1;
        }
        if (!char.IsWhiteSpace(text[end]) || (mark == '.' && IsAbbreviationBeforePeriod(text, punctuation)))
            return -1;
        return end;
    }

    private Task<bool> EnqueueSpeechBatchAsync(
        string fullText,
        IReadOnlyList<string> chunks,
        bool raiseSpokenEvent,
        CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
            return Task.FromResult(false);

        var batch = new QueuedSpeechBatch(fullText, chunks, raiseSpokenEvent, cancellation);
        CancellationTokenRegistration cancelReg = default;

        lock (speechGate)
        {
            if (disposed)
                return Task.FromResult(false);

            speechQueue.Enqueue(batch);
            speechIdleTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            if (speechCts is null || speechCts.IsCancellationRequested)
            {
                speechCts?.Dispose();
                speechCts = new CancellationTokenSource();
            }

            speechWorkerTask ??= Task.Run(RunSpeechQueueWorkerAsync, CancellationToken.None);
        }

        if (cancellation.CanBeCanceled)
        {
            cancelReg = cancellation.Register(() => batch.Completion.TrySetResult(false));
            _ = batch.Completion.Task.ContinueWith(
                static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
                cancelReg,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return batch.Completion.Task;
    }

    private async Task RunSpeechQueueWorkerAsync()
    {
        await speechWorkerLock.WaitAsync().ConfigureAwait(false);
        try
        {
            while (true)
            {
                QueuedSpeechBatch batch;
                CancellationToken speechToken;

                lock (speechGate)
                {
                    if (disposed || speechQueue.Count == 0)
                    {
                        speechWorkerTask = null;
                        speechIdleTcs?.TrySetResult();
                        speechIdleTcs = null;
                        speechCts?.Dispose();
                        speechCts = null;
                        break;
                    }

                    batch = speechQueue.Dequeue();
                    speechToken = speechCts!.Token;
                    if (batch.CallerToken.IsCancellationRequested)
                    {
                        batch.Completion.TrySetResult(false);
                        continue;
                    }
                    LastAssistantResponse = batch.FullText;
                }

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(speechToken, batch.CallerToken);
                try
                {
                    linkedCts.Token.ThrowIfCancellationRequested();
                    TransitionTo(VoiceSessionState.Speaking);
                    linkedCts.Token.ThrowIfCancellationRequested();
                    if (batch.RaiseSpokenEvent)
                        SpokenResponseStarted?.Invoke(this, batch.FullText);

                    await SpeakChunksPipelinedAsync(batch.Chunks, linkedCts.Token).ConfigureAwait(false);
                    if (!linkedCts.IsCancellationRequested)
                    {
                        vad.Reset();
                        batch.Completion.TrySetResult(true);
                    }
                }
                catch (Exception ex)
                {
                    if (ex is not OperationCanceledException && !linkedCts.IsCancellationRequested)
                        Faulted?.Invoke(this, ex);
                }
                finally
                {
                    batch.Completion.TrySetResult(false);
                }

            }

            if (disposed) return;
            EmitZeroSpectrum();
            Interlocked.Exchange(ref playbackFramesObserved, 0);

            VoiceSessionState next;
            lock (stateGate)
                next = activeTurnCts is { IsCancellationRequested: false } ? VoiceSessionState.Thinking : GetRestingState();

            if (State == VoiceSessionState.Speaking)
                TransitionTo(next);
        }
        finally
        {
            speechWorkerLock.Release();
        }
    }

    private async Task WaitForSpeechQueueIdleAsync(CancellationToken cancellation)
    {
        TaskCompletionSource? idleTcs;
        lock (speechGate)
            idleTcs = speechIdleTcs;

        if (idleTcs is not null)
            await idleTcs.Task.WaitAsync(cancellation).ConfigureAwait(false);
    }

    private void CancelAndClearSpeechQueue()
    {
        CancellationTokenSource? oldSpeechCts;
        List<QueuedSpeechBatch> dropped;

        lock (speechGate)
        {
            oldSpeechCts = speechCts;
            speechCts = null;
            dropped = DrainSpeechQueueLocked();
        }

        oldSpeechCts?.Cancel();
        oldSpeechCts?.Dispose();
        CompleteDroppedBatches(dropped);
    }

    private List<QueuedSpeechBatch> DrainSpeechQueueLocked()
    {
        var dropped = new List<QueuedSpeechBatch>(speechQueue.Count);
        while (speechQueue.Count > 0)
            dropped.Add(speechQueue.Dequeue());
        return dropped;
    }

    private static void CompleteDroppedBatches(List<QueuedSpeechBatch> dropped)
    {
        foreach (QueuedSpeechBatch batch in dropped)
            batch.Completion.TrySetResult(false);
    }

    private async Task SpeakInternalAsync(string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        LastAssistantResponse = text;
        TransitionTo(VoiceSessionState.Speaking);
        token.ThrowIfCancellationRequested();
        SpokenResponseStarted?.Invoke(this, text);

        IReadOnlyList<string> chunks = SplitIntoSpeechChunks(text);
        if (chunks.Count == 0)
            return;

        await SpeakChunksPipelinedAsync(chunks, token).ConfigureAwait(false);
        if (!token.IsCancellationRequested) vad.Reset();
    }

    private async Task SpeakChunksPipelinedAsync(IReadOnlyList<string> chunks, CancellationToken token)
    {
        if (chunks.Count == 0)
            return;

        token.ThrowIfCancellationRequested();
        if (outputPlayer is WindowsAudioOutputPlayer buffered)
        {
            // Finish synthesis for the batch before opening the device so a slow sentence
            // cannot starve playback mid-reply.
            var audio = new List<EncodedAudio>(chunks.Count);
            foreach (string chunk in chunks)
            {
                token.ThrowIfCancellationRequested();
                audio.Add(await synthesizer.SynthesizeAsync(chunk, token).ConfigureAwait(false));
            }
            Interlocked.Exchange(ref playbackFramesObserved, 0);
            buffered.Volume = Math.Clamp(config.Volume, 0f, 1f);
            await buffered.PlayBufferedAsync(audio, token).ConfigureAwait(false);
            return;
        }

        EncodedAudio currentAudio = await synthesizer.SynthesizeAsync(chunks[0], token).ConfigureAwait(false);

        for (int i = 0; i < chunks.Count; i++)
        {
            token.ThrowIfCancellationRequested();

            Task<EncodedAudio>? nextSynthTask = i + 1 < chunks.Count
                ? synthesizer.SynthesizeAsync(chunks[i + 1], token)
                : null;

            try
            {
                Interlocked.Exchange(ref playbackFramesObserved, 0);
                outputPlayer.Volume = Math.Clamp(config.Volume, 0f, 1f);
                await outputPlayer.PlayAsync(currentAudio, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                if (nextSynthTask is not null)
                {
                    _ = nextSynthTask.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default);
                }

                throw;
            }

            if (nextSynthTask is not null)
                currentAudio = await nextSynthTask.ConfigureAwait(false);
        }

        EmitZeroSpectrum();
    }

    private void OnInputLevelChanged(object? sender, float rms)
    {
        if (!isMuted)
            InputLevelChanged?.Invoke(this, rms);
    }

    private void OnOutputLevelChanged(object? sender, float rms)
    {
        UpdateRecentOutputRms(rms);
        OutputLevelChanged?.Invoke(this, rms);

        if (rms <= 0f)
        {
            EmitZeroSpectrum();
            return;
        }

        if (Volatile.Read(ref playbackFramesObserved) == 0)
            EmitSpectrum(BuildEnvelopeSpectrum(rms, GetBandCount(config)));
    }

    private void OnOutputFramePlayed(object? sender, AudioFrameEventArgs e)
    {
        if (disposed)
            return;

        Interlocked.Exchange(ref playbackFramesObserved, 1);
        UpdateRecentOutputRms(e.RmsLevel);
        int bands = GetBandCount(config);
        float gain = Math.Clamp(config.Volume, 0f, 1f);
        float[] spectrum = PcmAudioUtilities.ComputeSpectrumBands(e.Pcm16Data.Span, e.SampleRate, bands, e.Channels, gain);
        EmitSpectrum(spectrum);
    }

    private void OnInputFrameCaptured(object? sender, AudioFrameEventArgs e)
    {
        if (disposed || isMuted)
            return;

        VoiceSessionState currentState;
        CancellationToken? captureToken;
        lock (stateGate)
        {
            currentState = state;
            captureToken = sessionCts?.Token;
        }
        bool isSpeakingOrPlaying = currentState == VoiceSessionState.Speaking || outputPlayer.IsPlaying;
        bool isEchoGated = isSpeakingOrPlaying || IsWithinEchoTail();

        bool suppressEchoInVad = false;
        if (isSpeakingOrPlaying || currentState == VoiceSessionState.Thinking)
        {
            if (currentState == VoiceSessionState.Thinking && !isSpeakingOrPlaying)
            {
                int bands = GetBandCount(config);
                EmitSpectrum(PcmAudioUtilities.ComputeSpectrumBands(e.Pcm16Data.Span, e.SampleRate, bands, e.Channels));
            }

            if (config.AllowBargeIn && isSpeakingOrPlaying && ActiveExecution?.Invoke() is null)
            {
                float threshold = ComputeEffectiveBargeInThreshold(isEchoGated);
                if (e.RmsLevel >= threshold && (!isEchoGated || HasSpeechBandEnergy(e)))
                {
                    if (Interlocked.Increment(ref consecutiveBargeInFrames) >= BargeInFrameThreshold)
                    {
                        consecutiveBargeInFrames = 0;
                        Interrupt();
                        lock (stateGate)
                            captureToken = sessionCts?.Token;
                        currentState = GetRestingState();
                        isSpeakingOrPlaying = false;
                    }
                    else return;
                }
            }

            consecutiveBargeInFrames = 0;
            if (isSpeakingOrPlaying)
                return;
        }
        if (isEchoGated)
        {
            // Suppress residual speaker echo tail right after TTS stops without dropping silence hang-over frames.
            float echoThreshold = ComputeEffectiveBargeInThreshold(isEchoGated: true);
            if (e.RmsLevel > 0f && e.RmsLevel < echoThreshold)
                suppressEchoInVad = true;
        }

        if (captureToken is not { IsCancellationRequested: false } token)
            return;

        if (currentState != VoiceSessionState.Thinking)
        {
            if (suppressEchoInVad)
                EmitZeroSpectrum();
            else
                EmitSpectrum(PcmAudioUtilities.ComputeSpectrumBands(e.Pcm16Data.Span, e.SampleRate, GetBandCount(config), e.Channels));
        }

        if (!config.EnableVad)
            return;

        Interlocked.Increment(ref localVadFramesProcessed);
        float[] samples = suppressEchoInVad
            ? new float[e.Pcm16Data.Length / 2]
            : PcmAudioUtilities.Pcm16ToFloat32(e.Pcm16Data.Span);
        if (samples.Length == 0)
            return;

        if (config.EnableWakeWord && !wakeWordArmed && wakeWordDetector is { IsAvailable: true })
        {
            string? detected = wakeWordDetector.Detect(samples);
            if (!string.IsNullOrWhiteSpace(detected))
            {
                wakeWordArmed = true;
                WakeWordDetected?.Invoke(this, detected);
                TransitionTo(VoiceSessionState.Listening);
            }
        }

        bool speechDetected = vad.AcceptFrame(samples);
        UpdateSpeechDetected(speechDetected);

        while (vad.TryPopSpeechSegment(out float[] speechSamples))
        {
            UpdateSpeechDetected(false);
            if (PcmAudioUtilities.CalculateRms(speechSamples) < SpeechPreRoll.MinimumSpeechRms)
                continue;
            byte[] wav = PcmAudioUtilities.Float32ToWav(speechSamples, PcmAudioUtilities.TargetSampleRate);
            var encoded = new EncodedAudio("audio/wav", wav);
            QueueCapturedSpeechTurn(encoded, token);
        }
    }

    private TaskCompletionSource<bool?>? approval;
    public bool ListeningForApproval => Volatile.Read(ref approval) != null;

    public async Task<bool?> AskPermissionAsync(string summary, CancellationToken token)
    {
        if (!isListening || isMuted || disposed || string.IsNullOrWhiteSpace(summary)) return null;
        string message = $"Permission needed. {summary.Trim().TrimEnd('.')}. Say approve to continue or deny to cancel.";
        ClearSpeechQueue();
        if (!await EnqueueSpeechBatchAsync(message, SplitIntoSpeechChunks(message), true, token).ConfigureAwait(false))
            return null;
        await Task.Delay(EchoTailWindowMs + 70, token).ConfigureAwait(false);
        if (disposed || isMuted || !isListening || outputPlayer.IsPlaying) return null;
        var pending = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        vad.Reset();
        if (Interlocked.CompareExchange(ref approval, pending, null) != null) return null;
        try { return await pending.Task.WaitAsync(TimeSpan.FromSeconds(9), token).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
        finally { Interlocked.CompareExchange(ref approval, null, pending); }
    }

    internal static bool? ParseDecision(string phrase) =>
        phrase.Trim().TrimEnd('.', '!', '?').ToLowerInvariant() switch
        {
            "approve" or "yes" or "allow" or "confirm" or "go ahead" => true,
            "deny" or "no" or "cancel" or "stop" => false,
            _ => null
        };

    private void QueueCapturedSpeechTurn(EncodedAudio encoded, CancellationToken token)
    {
        Func<SenseVoiceTranscript, CancellationToken, Task<string?>>? handler;

        lock (stateGate)
        {
            handler = activeUtteranceHandler;
            if (handler is null || sessionCts?.Token != token || token.IsCancellationRequested)
                return;
        }

        // Capture the one-shot listener before recognition. Never route these words through
        // vocabulary substitutions, a cloud recognizer, or the next conversation turn.
        if (Volatile.Read(ref approval) is { } review)
        {
            if (Interlocked.CompareExchange(ref capturingTaskCommand, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await recognizer.TranscribeDetailedAsync(encoded, token).ConfigureAwait(false);
                    if (!token.IsCancellationRequested && !isMuted && isListening &&
                        ReferenceEquals(review, Volatile.Read(ref approval)))
                        review.TrySetResult(result.Confidence is < 0.75f ? null : ParseDecision(result.Text));
                }
                catch (Exception) { review.TrySetResult(null); }
                finally { Interlocked.Exchange(ref capturingTaskCommand, 0); }
            });
            return;
        }

        if (ActiveExecution?.Invoke() is { } execution && DuringExecution is { } duringExecution)
        {
            if (Interlocked.CompareExchange(ref capturingTaskCommand, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                bool ownsRecognitionSlot = true;
                try
                {
                    var recognized = await recognizer.TranscribeDetailedAsync(encoded, token).ConfigureAwait(false);
                    Interlocked.Exchange(ref capturingTaskCommand, 0);
                    ownsRecognitionSlot = false;
                    token.ThrowIfCancellationRequested();
                    string text = NormalizeTranscript(recognized);
                    bool stop = IsStopCommand(text);
                    int words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                        .Count(word => word.Any(char.IsLetterOrDigit));
                    if (!isMuted && recognized.Confidence is not < 0.60f && (stop || words >= 3))
                        await duringExecution(execution, recognized with { Text = text }, stop, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!disposed && !token.IsCancellationRequested) Faulted?.Invoke(this, ex);
                }
                finally { if (ownsRecognitionSlot) Interlocked.Exchange(ref capturingTaskCommand, 0); }
            });
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ProcessAudioTurnInternalAsync(encoded, handler, enforceWakeWord: true, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on StopListening or Interrupt.
            }
            catch (Exception ex)
            {
                if (!disposed && !token.IsCancellationRequested) Faulted?.Invoke(this, ex);
            }
        }, CancellationToken.None);
    }

    private string NormalizeTranscript(SenseVoiceTranscript transcript) =>
        SpeechNames.Correct(DesktopSpeechVocabulary.Apply(SenseVoiceTagParser.Parse(transcript.Text).Text,
            config.RecognitionLanguage == "en" || transcript.Language.Equals("en", StringComparison.OrdinalIgnoreCase)), config.Vocabulary);

    private VoiceSessionState GetRestingState() =>
        isListening
            ? (config.EnableWakeWord && !wakeWordArmed ? VoiceSessionState.Idle : VoiceSessionState.Listening)
            : VoiceSessionState.Idle;

    private void UpdateSpeechDetected(bool detected)
    {
        bool changed;
        lock (stateGate)
        {
            changed = lastSpeechDetected != detected;
            lastSpeechDetected = detected;
        }

        if (changed)
            SpeechActivityChanged?.Invoke(this, detected);
    }

    private void EmitZeroSpectrum()
    {
        EmitSpectrum(new float[GetBandCount(config)]);
    }

    private void EmitSpectrum(float[] bands)
    {
        lock (stateGate)
        {
            currentSpectrum = (float[])bands.Clone();
        }

        AudioSpectrumChanged?.Invoke(this, bands);
    }

    private static float[] BuildEnvelopeSpectrum(float rms, int bandCount)
    {
        float[] bands = new float[bandCount];
        float clamped = Math.Clamp(rms * 2.2f, 0f, 1f);
        if (clamped <= 0f)
            return bands;

        for (int i = 0; i < bandCount; i++)
        {
            float normalized = (float)i / Math.Max(1, bandCount - 1);
            float speechShape = MathF.Exp(-MathF.Pow((normalized - 0.32f) / 0.35f, 2f));
            bands[i] = Math.Clamp(clamped * (0.25f + 0.75f * speechShape), 0f, 1f);
        }

        return bands;
    }

    private static int GetBandCount(VoiceSessionConfig cfg) =>
        Math.Clamp(cfg.SpectrumBandCount, 4, 128);

    private static void AddTrimmedSegment(List<string> target, string source, int start, int length)
    {
        if (length <= 0 || start >= source.Length)
            return;

        string segment = source.Substring(start, Math.Min(length, source.Length - start)).Trim();
        if (!string.IsNullOrWhiteSpace(segment))
            target.Add(segment);
    }

    private static bool IsAbbreviationBeforePeriod(string text, int periodIndex)
    {
        int wordEnd = periodIndex;
        int wordStart = wordEnd;
        while (wordStart > 0 && (char.IsLetter(text[wordStart - 1]) || text[wordStart - 1] == '.'))
            wordStart--;

        if (wordStart >= wordEnd)
            return false;

        string token = text[wordStart..wordEnd];
        return NonSplittingAbbreviations.Contains(token);
    }

    private static void SplitOversizedSentence(string sentence, int maxLen, List<string> target)
    {
        int start = 0;
        while (start < sentence.Length)
        {
            int remaining = sentence.Length - start;
            if (remaining <= maxLen)
            {
                AddTrimmedSegment(target, sentence, start, remaining);
                break;
            }

            int splitAt = FindBestClauseBreak(sentence, start, maxLen);
            if (splitAt <= start)
                splitAt = start + maxLen;

            AddTrimmedSegment(target, sentence, start, splitAt - start);
            start = splitAt;
            while (start < sentence.Length && char.IsWhiteSpace(sentence[start]))
                start++;
        }
    }

    private static int FindBestClauseBreak(string text, int start, int maxLen)
    {
        int limit = Math.Min(text.Length - 1, start + maxLen);
        int minPreferred = start + maxLen / 3;

        for (int i = limit; i >= minPreferred; i--)
        {
            if (text[i] is ';' or ':' or ',')
                return i + 1;
        }

        for (int i = limit; i > start; i--)
        {
            if (char.IsWhiteSpace(text[i]))
                return i;
        }

        return -1;
    }

    private static bool TryStripWakeWord(string transcript, string wakeWord, out string remainder)
    {
        remainder = transcript;
        if (string.IsNullOrWhiteSpace(wakeWord))
            return true;

        int idx = transcript.IndexOf(wakeWord, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return false;

        remainder = transcript[(idx + wakeWord.Length)..].TrimStart(' ', ',', '.', ':', '!', '?').Trim();
        return true;
    }

    private void UpdateRecentOutputRms(float rms)
    {
        float clamped = Math.Clamp(rms, 0f, 1f);
        float prev = Volatile.Read(ref recentOutputRms);
        if (clamped > 0f)
        {
            Volatile.Write(ref recentOutputRms, Math.Max(clamped, prev * 0.85f));
            Interlocked.Exchange(ref lastOutputActivityTimestamp, Stopwatch.GetTimestamp());
        }
        else
        {
            float decayed = prev * 0.5f;
            Volatile.Write(ref recentOutputRms, decayed < 0.002f ? 0f : decayed);
        }
    }

    private bool IsWithinEchoTail()
    {
        long stamp = Interlocked.Read(ref lastOutputActivityTimestamp);
        if (stamp == 0)
            return false;

        double elapsedMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
        return elapsedMs >= 0 && elapsedMs <= EchoTailWindowMs;
    }

    private float ComputeEffectiveBargeInThreshold(bool isEchoGated)
    {
        float baseThreshold = Math.Clamp(config.BargeInRmsThreshold, 0.005f, 0.95f);
        if (!isEchoGated)
            return baseThreshold;

        float outputRms = Volatile.Read(ref recentOutputRms);
        float adaptiveEchoFloor = outputRms * BargeInEchoMarginMultiplier;
        return Math.Clamp(Math.Max(0.08f, adaptiveEchoFloor), baseThreshold, 0.95f);
    }

    private static bool HasSpeechBandEnergy(AudioFrameEventArgs e)
    {
        if (e.Pcm16Data.Length < 64)
            return true;

        float[] bands = PcmAudioUtilities.ComputeSpectrumBands(e.Pcm16Data.Span, e.SampleRate, 16, e.Channels);
        float peak = 0f;
        // Bands 1..13 emphasize vocal fundamentals and formants (~110Hz..4500Hz), ignoring DC thumps.
        int limit = Math.Min(bands.Length, 14);
        for (int i = 1; i < limit; i++)
        {
            if (bands[i] > peak)
                peak = bands[i];
        }

        return peak >= 0.15f;
    }

    private void FinishTurn(CancellationTokenSource turn)
    {
        try
        {
            VoiceSessionState resting;
            bool changed;
            float[] silence;
            lock (stateGate)
            {
                if (disposed || !ReferenceEquals(activeTurnCts, turn)) return;
                activeTurnCts = null;
                resting = GetRestingState();
                changed = state != resting;
                state = resting;
                Array.Clear(currentSpectrum);
                silence = new float[currentSpectrum.Length];
            }

            if (changed) StateChanged?.Invoke(this, resting);
            AudioSpectrumChanged?.Invoke(this, silence);
        }
        finally { turnGate.Release(); }
    }

    private void TransitionTo(VoiceSessionState next, CancellationTokenSource? owner = null)
    {
        bool changed;
        lock (stateGate)
        {
            if (disposed || (owner is not null && !ReferenceEquals(activeTurnCts, owner))) return;
            changed = state != next;
            state = next;
        }

        if (changed)
            StateChanged?.Invoke(this, next);
    }

    public void Dispose()
    {
        CancellationTokenSource? oldSession;
        CancellationTokenSource? oldTurn;
        lock (stateGate)
        {
            if (disposed) return;
            disposed = true;
            (oldSession, oldTurn) = DetachListeningLocked();
        }

        inputCapture.FrameCaptured -= OnInputFrameCaptured;
        inputCapture.AudioLevelChanged -= OnInputLevelChanged;
        outputPlayer.PlaybackLevelChanged -= OnOutputLevelChanged;
        outputPlayer.FramePlayed -= OnOutputFramePlayed;

        oldSession?.Cancel();
        CancelActiveTurn(oldTurn);
        CancelAndClearSpeechQueue();
        oldSession?.Dispose();

        if (ownsDependencies)
        {
            inputCapture.Dispose();
            outputPlayer.Dispose();
            (recognizer as IDisposable)?.Dispose();
            (synthesizer as IDisposable)?.Dispose();
            vad.Dispose();
            wakeWordDetector?.Dispose();
        }
    }

    private sealed class QueuedSpeechBatch
    {
        public QueuedSpeechBatch(
            string fullText,
            IReadOnlyList<string> chunks,
            bool raiseSpokenEvent,
            CancellationToken callerToken)
        {
            FullText = fullText;
            Chunks = chunks;
            RaiseSpokenEvent = raiseSpokenEvent;
            CallerToken = callerToken;
            Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public string FullText { get; }
        public IReadOnlyList<string> Chunks { get; }
        public bool RaiseSpokenEvent { get; }
        public CancellationToken CallerToken { get; }
        public TaskCompletionSource<bool> Completion { get; }
    }
}
