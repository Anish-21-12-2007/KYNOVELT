using System.Runtime.InteropServices;
using KYNOVELT.Core;
using SherpaOnnx;

namespace KYNOVELT.Voice;

/// <summary>
/// Offline CPU recognition through Sherpa-ONNX.
/// </summary>
public sealed class SherpaOnnxSpeechRecognizer : IEmotionAwareSpeechRecognizer, IDisposable
{
    private readonly string? modelPath;
    private readonly string? tokensPath;
    private readonly string? parakeetDirectory;
    private readonly string? whisperDirectory;
    private readonly int numThreads;
    private readonly string language;
    private readonly bool useInverseTextNormalization;
    private readonly object gate = new();
    private OfflineRecognizer? recognizer;
    private bool disposed;

    public SherpaOnnxSpeechRecognizer(VoiceModelManager modelManager, int numThreads = 2, string language = "auto",
        bool useInverseTextNormalization = true, EnglishSpeechModel englishModel = EnglishSpeechModel.Auto)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        if (language == "en")
        {
            if (englishModel == EnglishSpeechModel.Parakeet)
                parakeetDirectory = modelManager.ResolveParakeetDirectory();
            if (parakeetDirectory == null)
                whisperDirectory = modelManager.ResolveWhisperSmallEnglishDirectory();
            if (whisperDirectory == null)
                parakeetDirectory ??= modelManager.ResolveParakeetDirectory();
        }
        if (whisperDirectory != null)
            tokensPath = Path.Combine(whisperDirectory, VoiceModelManager.WhisperTokensFile);
        else if (parakeetDirectory != null)
            tokensPath = Path.Combine(parakeetDirectory, "tokens.txt");
        (string ModelPath, string TokensPath)? paths = modelManager.ResolveSenseVoicePaths();
        modelPath = paths?.ModelPath;
        tokensPath ??= paths?.TokensPath;
        this.numThreads = Math.Clamp(numThreads, 1, Environment.ProcessorCount);
        this.language = string.IsNullOrWhiteSpace(language) ? "auto" : language;
        this.useInverseTextNormalization = useInverseTextNormalization;
    }

    public SherpaOnnxSpeechRecognizer(string modelPath, string tokensPath, int numThreads = 2, string language = "auto", bool useInverseTextNormalization = true)
    {
        this.modelPath = modelPath;
        this.tokensPath = tokensPath;
        this.numThreads = Math.Clamp(numThreads, 1, Environment.ProcessorCount);
        this.language = string.IsNullOrWhiteSpace(language) ? "auto" : language;
        this.useInverseTextNormalization = useInverseTextNormalization;
    }

    public string BackendName => whisperDirectory != null ? "Whisper Small EN (int8)" :
        parakeetDirectory != null ? "Parakeet TDT (English, int8)" : "SenseVoiceSmall";

    public bool IsAvailable =>
        File.Exists(tokensPath) && (whisperDirectory != null
            ? File.Exists(Path.Combine(whisperDirectory, VoiceModelManager.WhisperEncoderFile)) &&
              File.Exists(Path.Combine(whisperDirectory, VoiceModelManager.WhisperDecoderFile))
            : parakeetDirectory != null
            ? File.Exists(Path.Combine(parakeetDirectory, "encoder.int8.onnx")) &&
              File.Exists(Path.Combine(parakeetDirectory, "decoder.int8.onnx")) &&
              File.Exists(Path.Combine(parakeetDirectory, "joiner.int8.onnx"))
            : File.Exists(modelPath));

    public async Task<string> TranscribeAsync(EncodedAudio speech, CancellationToken cancellation)
    {
        SenseVoiceTranscript detailed = await TranscribeDetailedAsync(speech, cancellation).ConfigureAwait(false);
        return detailed.Text;
    }

    public Task<SenseVoiceTranscript> TranscribeDetailedAsync(EncodedAudio speech, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(speech);
        cancellation.ThrowIfCancellationRequested();

        if (!IsAvailable)
        {
            throw new InvalidOperationException(
                "Speech recognition model files are missing. Download the offline voice pack in Voice & Audio.");
        }

        return Task.Run(() =>
        {
            float[] samples = PcmAudioUtilities.DecodeToMono16kFloat(speech);
            if (samples.Length == 0)
                return new SenseVoiceTranscript(string.Empty, string.Empty, VoiceEmotion.Unknown, "unknown", []);

            OfflineRecognizer rec = EnsureRecognizer();
            cancellation.ThrowIfCancellationRequested();

            lock (gate)
            {
                using OfflineStream stream = rec.CreateStream();
                stream.AcceptWaveform(PcmAudioUtilities.TargetSampleRate, samples);
                rec.Decode(stream);

                OfflineRecognizerResult result = stream.Result;
                cancellation.ThrowIfCancellationRequested();
                if (parakeetDirectory != null || whisperDirectory != null)
                    return new SenseVoiceTranscript(result.Text.Trim(), result.Text, VoiceEmotion.Unknown, "en", []);
                string? json = ReadStreamResultJson(stream.Handle);
                return SenseVoiceTagParser.Parse(result.Text, json);
            }
        }, cancellation);
    }

    private OfflineRecognizer EnsureRecognizer()
    {
        if (recognizer is not null)
            return recognizer;

        lock (gate)
        {
            if (recognizer is not null)
                return recognizer;

            var config = new OfflineRecognizerConfig();
            config.FeatConfig.SampleRate = PcmAudioUtilities.TargetSampleRate;
            config.FeatConfig.FeatureDim = 80;
            if (whisperDirectory != null)
            {
                config.ModelConfig.ModelType = "whisper";
                config.ModelConfig.Whisper.Encoder = Path.Combine(whisperDirectory, VoiceModelManager.WhisperEncoderFile);
                config.ModelConfig.Whisper.Decoder = Path.Combine(whisperDirectory, VoiceModelManager.WhisperDecoderFile);
                config.ModelConfig.Whisper.Language = "en";
                config.ModelConfig.Whisper.Task = "transcribe";
                config.DecodingMethod = "greedy_search";
            }
            else if (parakeetDirectory != null)
            {
                config.ModelConfig.ModelType = "nemo_transducer";
                config.ModelConfig.Transducer.Encoder = Path.Combine(parakeetDirectory, "encoder.int8.onnx");
                config.ModelConfig.Transducer.Decoder = Path.Combine(parakeetDirectory, "decoder.int8.onnx");
                config.ModelConfig.Transducer.Joiner = Path.Combine(parakeetDirectory, "joiner.int8.onnx");
                config.DecodingMethod = "greedy_search";
            }
            else
            {
                config.ModelConfig.SenseVoice.Model = modelPath!;
                config.ModelConfig.SenseVoice.Language = language;
                config.ModelConfig.SenseVoice.UseInverseTextNormalization = useInverseTextNormalization ? 1 : 0;
            }
            config.ModelConfig.Tokens = tokensPath!;
            config.ModelConfig.NumThreads = numThreads;
            config.ModelConfig.Provider = "cpu";
            config.ModelConfig.Debug = 0;

            recognizer = new OfflineRecognizer(config);
            return recognizer;
        }
    }

    private static string? ReadStreamResultJson(IntPtr streamHandle)
    {
        if (streamHandle == IntPtr.Zero)
            return null;

        IntPtr jsonPtr = SherpaNativeInterop.SherpaOnnxGetOfflineStreamResultAsJson(streamHandle);
        if (jsonPtr == IntPtr.Zero)
            return null;

        try
        {
            return Marshal.PtrToStringUTF8(jsonPtr);
        }
        finally
        {
            SherpaNativeInterop.SherpaOnnxDestroyOfflineStreamResultJson(jsonPtr);
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        lock (gate)
        {
            recognizer?.Dispose();
            recognizer = null;
        }
    }
}

/// <summary>
/// Offline CPU Kokoro-82M text-to-speech synthesizer using <c>org.k2fsa.sherpa.onnx</c>.
/// </summary>
public sealed class SherpaOnnxSpeechSynthesizer : ISpeechSynthesisProvider, IDisposable
{
    private readonly string? modelPath;
    private readonly string? voicesPath;
    private readonly string? tokensPath;
    private readonly string lexiconPath;
    private readonly string dataDir;
    private readonly int numThreads;
    private readonly string voiceId;
    private readonly int speakerId;
    private readonly float speed;
    private readonly object gate = new();
    private OfflineTts? tts;
    private bool disposed;

    public static IReadOnlyList<VoiceOption> KokoroVoices { get; } =
    [
        new("af_heart", "Kokoro Heart (US Female)", "Sherpa-ONNX Kokoro", 0, "en-US"),
        new("af_bella", "Kokoro Bella (US Female)", "Sherpa-ONNX Kokoro", 1, "en-US"),
        new("af_nicole", "Kokoro Nicole (US Female)", "Sherpa-ONNX Kokoro", 2, "en-US"),
        new("af_sarah", "Kokoro Sarah (US Female)", "Sherpa-ONNX Kokoro", 3, "en-US"),
        new("af_sky", "Kokoro Sky (US Female)", "Sherpa-ONNX Kokoro", 4, "en-US"),
        new("am_adam", "Kokoro Adam (US Male)", "Sherpa-ONNX Kokoro", 5, "en-US"),
        new("am_michael", "Kokoro Michael (US Male)", "Sherpa-ONNX Kokoro", 6, "en-US"),
        new("bf_emma", "Kokoro Emma (UK Female)", "Sherpa-ONNX Kokoro", 7, "en-GB"),
        new("bf_isabella", "Kokoro Isabella (UK Female)", "Sherpa-ONNX Kokoro", 8, "en-GB"),
        new("bm_george", "Kokoro George (UK Male)", "Sherpa-ONNX Kokoro", 9, "en-GB"),
        new("bm_lewis", "Kokoro Lewis (UK Male)", "Sherpa-ONNX Kokoro", 10, "en-GB")
    ];

    public SherpaOnnxSpeechSynthesizer(
        VoiceModelManager modelManager,
        string? voiceId = null,
        int? speakerId = null,
        float speed = 1.0f,
        int numThreads = 2)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        var resolved = modelManager.ResolveKokoroPaths();
        modelPath = resolved?.ModelPath;
        voicesPath = resolved?.VoicesPath;
        tokensPath = resolved?.TokensPath;
        lexiconPath = resolved?.LexiconPath ?? string.Empty;
        dataDir = resolved?.DataDir ?? string.Empty;
        this.numThreads = Math.Clamp(numThreads, 1, Environment.ProcessorCount);
        this.speakerId = ResolveSpeakerId(voiceId, speakerId);
        this.voiceId = !string.IsNullOrWhiteSpace(voiceId)
            ? voiceId.Trim()
            : KokoroVoices.FirstOrDefault(v => v.SpeakerId == this.speakerId)?.Id ?? "af_heart";
        this.speed = Math.Clamp(speed, 0.5f, 2.0f);
    }

    public SherpaOnnxSpeechSynthesizer(
        string modelPath,
        string voicesPath,
        string tokensPath,
        string lexiconPath = "",
        string dataDir = "",
        int speakerId = 0,
        float speed = 1.0f,
        int numThreads = 2)
    {
        this.modelPath = modelPath;
        this.voicesPath = voicesPath;
        this.tokensPath = tokensPath;
        this.lexiconPath = lexiconPath;
        this.dataDir = dataDir;
        this.numThreads = Math.Clamp(numThreads, 1, Environment.ProcessorCount);
        this.speakerId = Math.Max(0, speakerId);
        voiceId = KokoroVoices.FirstOrDefault(v => v.SpeakerId == this.speakerId)?.Id ?? this.speakerId.ToString();
        this.speed = Math.Clamp(speed, 0.5f, 2.0f);
    }

    public string VoiceId => voiceId;
    public int SpeakerId => speakerId;
    public float Speed => speed;

    public bool IsAvailable =>
        !string.IsNullOrWhiteSpace(modelPath) &&
        !string.IsNullOrWhiteSpace(voicesPath) &&
        !string.IsNullOrWhiteSpace(tokensPath) &&
        File.Exists(modelPath) &&
        File.Exists(voicesPath) &&
        File.Exists(tokensPath);

    public static int ResolveSpeakerId(string? voiceId, int? explicitSpeakerId = null)
    {
        if (explicitSpeakerId is >= 0)
            return explicitSpeakerId.Value;

        if (!string.IsNullOrWhiteSpace(voiceId))
        {
            string trimmed = voiceId.Trim();
            VoiceOption? match = KokoroVoices.FirstOrDefault(v =>
                v.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (match?.SpeakerId is int sid)
                return sid;

            if (int.TryParse(trimmed, out int parsedId) && parsedId >= 0)
                return parsedId;
        }

        return 0;
    }

    public Task<EncodedAudio> SynthesizeAsync(string text, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        cancellation.ThrowIfCancellationRequested();

        if (!IsAvailable)
        {
            throw new InvalidOperationException(
                "Kokoro-82M ONNX model files are not installed. Use VoiceModelManager to download 'kokoro' first.");
        }

        return Task.Run(() =>
        {
            OfflineTts engine = EnsureTts();
            cancellation.ThrowIfCancellationRequested();

            lock (gate)
            {
                var genConfig = new OfflineTtsGenerationConfig
                {
                    Sid = speakerId,
                    Speed = speed,
                    SilenceScale = 0.2f
                };

                OfflineTtsGeneratedAudio generated = engine.GenerateWithConfig(
                    text,
                    genConfig,
                    (_, _, _, _) => cancellation.IsCancellationRequested ? 0 : 1);

                try
                {
                    cancellation.ThrowIfCancellationRequested();

                    int sampleRate = generated.SampleRate > 0 ? generated.SampleRate : engine.SampleRate;
                    float[] samples = generated.Samples;
                    if (samples.Length == 0)
                        throw new InvalidOperationException("Kokoro returned no audio for the response.");
                    byte[] wav = PcmAudioUtilities.Float32ToWav(samples, sampleRate);
                    return new EncodedAudio("audio/wav", wav);
                }
                finally
                {
                    generated.Dispose();
                }
            }
        }, cancellation);
    }

    private OfflineTts EnsureTts()
    {
        if (tts is not null)
            return tts;

        lock (gate)
        {
            if (tts is not null)
                return tts;

            var config = new OfflineTtsConfig();
            config.Model.Kokoro.Model = modelPath!;
            config.Model.Kokoro.Voices = voicesPath!;
            config.Model.Kokoro.Tokens = tokensPath!;
            config.Model.Kokoro.Lexicon = lexiconPath;
            config.Model.Kokoro.DataDir = dataDir;
            config.Model.Kokoro.Lang = "en";
            config.Model.NumThreads = numThreads;
            config.Model.Provider = "cpu";
            config.Model.Debug = 0;

            tts = new OfflineTts(config);
            return tts;
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        lock (gate)
        {
            tts?.Dispose();
            tts = null;
        }
    }
}

/// <summary>
/// Local Silero-VAD wrapper using <c>SherpaOnnx.VoiceActivityDetector</c>. Consumes zero AI tokens while listening.
/// </summary>
public sealed class SherpaOnnxSileroVad : IVoiceActivityDetector
{
    private const int WindowSize = 512;
    private const int TrailingContextSamples = SpeechPreRoll.SampleRate * 200 / 1000;
    private readonly VoiceActivityDetector? vad;
    private readonly List<float> pendingBuffer = new(WindowSize * 2);
    private readonly float[] windowScratch = new float[WindowSize];
    // Silero reports the absolute start only when a segment is available.
    private readonly SpeechPreRoll history = new(SpeechPreRoll.SampleRate * 32);
    private readonly Queue<float[]> completed = new();
    private readonly object gate = new();
    private bool disposed;

    public SherpaOnnxSileroVad(string sileroVadModelPath, float threshold = 0.5f, float minSilenceSeconds = 0.8f, float minSpeechSeconds = SpeechPreRoll.MinimumCommandMs / 1000f, int numThreads = 1)
    {
        if (string.IsNullOrWhiteSpace(sileroVadModelPath) || !File.Exists(sileroVadModelPath))
            return;

        var config = new VadModelConfig
        {
            SampleRate = PcmAudioUtilities.TargetSampleRate,
            NumThreads = Math.Clamp(numThreads, 1, 4),
            Provider = "cpu",
            Debug = 0
        };
        config.SileroVad.Model = sileroVadModelPath;
        config.SileroVad.Threshold = Math.Clamp(threshold, 0.05f, 0.95f);
        config.SileroVad.MinSilenceDuration = Math.Max(0.1f, minSilenceSeconds);
        config.SileroVad.MinSpeechDuration = Math.Max(0.05f, minSpeechSeconds);
        config.SileroVad.WindowSize = WindowSize;
        config.SileroVad.MaxSpeechDuration = 20.0f;

        vad = new VoiceActivityDetector(config, bufferSizeInSeconds: 30.0f);
    }

    public bool IsAvailable => vad is not null;

    public bool AcceptFrame(ReadOnlySpan<float> samples16kHz)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (vad is null || samples16kHz.IsEmpty)
            return false;

        lock (gate)
        {
            for (int i = 0; i < samples16kHz.Length; i++)
                pendingBuffer.Add(samples16kHz[i]);

            while (pendingBuffer.Count >= WindowSize)
            {
                pendingBuffer.CopyTo(0, windowScratch, 0, WindowSize);
                pendingBuffer.RemoveRange(0, WindowSize);
                history.Append(windowScratch);
                vad.AcceptWaveform(windowScratch);
            }

            CollectCompletedSegments();
            return vad.IsSpeechDetected();
        }
    }

    public bool TryPopSpeechSegment(out float[] samples)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (vad is null)
        {
            samples = [];
            return false;
        }

        lock (gate)
        {
            if (completed.TryDequeue(out var segment))
            {
                samples = segment;
                return true;
            }

            samples = [];
            return false;
        }
    }

    private void CollectCompletedSegments()
    {
        while (vad != null && !vad.IsEmpty())
        {
            SpeechSegment segment = vad.Front();
            vad.Pop();
            float[] speech = segment.Samples;
            float[] withPreRoll = history.Prepend(segment.Start, speech, TrailingContextSamples);
            if (withPreRoll.Length > 0 && speech.Length >= SpeechPreRoll.SampleRate * SpeechPreRoll.MinimumCommandMs / 1000 &&
                PcmAudioUtilities.CalculateRms(speech) >= SpeechPreRoll.MinimumSpeechRms)
                completed.Enqueue(withPreRoll);
        }
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (vad is null)
            return;

        lock (gate)
        {
            if (pendingBuffer.Count > 0)
            {
                var padded = new float[WindowSize];
                pendingBuffer.CopyTo(0, padded, 0, Math.Min(pendingBuffer.Count, WindowSize));
                pendingBuffer.Clear();
                history.Append(padded);
                vad.AcceptWaveform(padded);
            }

            vad.Flush();
            CollectCompletedSegments();
            vad.Reset();
            history.Reset();
        }
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (gate)
        {
            pendingBuffer.Clear();
            vad?.Reset();
            history.Reset();
            completed.Clear();
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        lock (gate)
        {
            vad?.Dispose();
        }
    }
}

/// <summary>
/// Zero-setup CPU RMS energy voice activity detector used when Silero-VAD ONNX weights are not yet downloaded.
/// Consumes zero AI tokens.
/// </summary>
public sealed class EnergyVoiceActivityDetector : IVoiceActivityDetector
{
    private readonly float rmsThreshold;
    private readonly int silenceSamplesToCommit;
    private readonly int minSpeechSamples;
    private readonly List<float> activeSpeech = [];
    private readonly Queue<float[]> completedSegments = new();
    private readonly object gate = new();
    private readonly SpeechPreRoll history = new(SpeechPreRoll.PreRollSamples);
    private float[] prefix = [];
    private int voicedSamples;
    private bool inSpeech;
    private int silenceSamples;

    public EnergyVoiceActivityDetector(
        float rmsThreshold = 0.025f,
        int silenceTimeoutMs = VoiceSessionConfig.DefaultEndSilenceMs,
        int minSpeechMs = SpeechPreRoll.MinimumCommandMs)
    {
        this.rmsThreshold = Math.Clamp(rmsThreshold, 0.002f, 0.5f);
        silenceSamplesToCommit = PcmAudioUtilities.TargetSampleRate * Math.Max(10, silenceTimeoutMs) / 1000;
        minSpeechSamples = PcmAudioUtilities.TargetSampleRate * Math.Max(50, minSpeechMs) / 1000;
    }

    public bool IsAvailable => true;

    public bool AcceptFrame(ReadOnlySpan<float> samples16kHz)
    {
        if (samples16kHz.IsEmpty)
            return inSpeech;

        float rms = PcmAudioUtilities.CalculateRms(samples16kHz);
        lock (gate)
        {
            if (rms >= rmsThreshold)
            {
                if (!inSpeech)
                    prefix = history.Prepend(history.End, []);

                voicedSamples += samples16kHz.Length;
                inSpeech = true;
                silenceSamples = 0;
                for (int i = 0; i < samples16kHz.Length; i++)
                    activeSpeech.Add(samples16kHz[i]);
            }
            else if (inSpeech)
            {
                silenceSamples += samples16kHz.Length;
                for (int i = 0; i < samples16kHz.Length; i++)
                    activeSpeech.Add(samples16kHz[i]);

                if (silenceSamples >= silenceSamplesToCommit)
                    CommitActiveSegment();
            }
            else
            {
                history.Append(samples16kHz);
            }

            return inSpeech;
        }
    }

    public bool TryPopSpeechSegment(out float[] samples)
    {
        lock (gate)
        {
            if (completedSegments.Count > 0)
            {
                samples = completedSegments.Dequeue();
                return true;
            }

            samples = [];
            return false;
        }
    }

    public void Flush()
    {
        lock (gate)
        {
            if (inSpeech)
                CommitActiveSegment();
            history.Reset();
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            activeSpeech.Clear();
            completedSegments.Clear();
            history.Reset();
            prefix = [];
            voicedSamples = 0;
            inSpeech = false;
            silenceSamples = 0;
        }
    }

    private void CommitActiveSegment()
    {
        if (voicedSamples >= minSpeechSamples)
        {
            var segment = new float[prefix.Length + activeSpeech.Count - silenceSamples];
            prefix.CopyTo(segment, 0);
            activeSpeech.CopyTo(0, segment, prefix.Length, segment.Length - prefix.Length);
            completedSegments.Enqueue(segment);
        }

        history.Reset();
        history.Append(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(activeSpeech)[^silenceSamples..]);
        activeSpeech.Clear();
        prefix = [];
        voicedSamples = 0;
        inSpeech = false;
        silenceSamples = 0;
    }

    public void Dispose()
    {
        Reset();
    }
}

/// <summary>
/// Local Sherpa-ONNX streaming keyword spotter (wake-word detector). Consumes zero AI tokens while waiting.
/// </summary>
public sealed class SherpaOnnxKeywordSpotter : IWakeWordDetector
{
    private readonly KeywordSpotter? spotter;
    private OnlineStream? stream;
    private readonly object gate = new();
    private bool disposed;

    public SherpaOnnxKeywordSpotter(
        VoiceModelManager modelManager,
        string? customKeywords = null,
        float keywordsScore = 1.0f,
        float keywordsThreshold = 0.25f,
        int numThreads = 1)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        var paths = modelManager.ResolveKeywordSpotterPaths();
        if (paths is null)
            return;

        var config = new KeywordSpotterConfig();
        config.FeatConfig.SampleRate = PcmAudioUtilities.TargetSampleRate;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = paths.Value.EncoderPath;
        config.ModelConfig.Transducer.Decoder = paths.Value.DecoderPath;
        config.ModelConfig.Transducer.Joiner = paths.Value.JoinerPath;
        config.ModelConfig.Tokens = paths.Value.TokensPath;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.NumThreads = Math.Clamp(numThreads, 1, 4);
        config.KeywordsScore = keywordsScore;
        config.KeywordsThreshold = keywordsThreshold;

        if (!string.IsNullOrWhiteSpace(customKeywords))
            config.KeywordsBuf = customKeywords;
        else if (!string.IsNullOrWhiteSpace(paths.Value.KeywordsFile))
            config.KeywordsFile = paths.Value.KeywordsFile;
        else
            return;

        spotter = new KeywordSpotter(config);
        stream = spotter.CreateStream();
    }

    public bool IsAvailable => spotter is not null && stream is not null;

    public string? Detect(ReadOnlySpan<float> samples16kHz)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (spotter is null || stream is null || samples16kHz.IsEmpty)
            return null;

        lock (gate)
        {
            stream.AcceptWaveform(PcmAudioUtilities.TargetSampleRate, samples16kHz.ToArray());
            while (spotter.IsReady(stream))
            {
                spotter.Decode(stream);
                KeywordResult res = spotter.GetResult(stream);
                if (!string.IsNullOrWhiteSpace(res.Keyword))
                {
                    spotter.Reset(stream);
                    return res.Keyword.Trim();
                }
            }

            return null;
        }
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (gate)
        {
            if (spotter is not null && stream is not null)
                spotter.Reset(stream);
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        lock (gate)
        {
            stream?.Dispose();
            stream = null;
            spotter?.Dispose();
        }
    }
}

internal static class SherpaNativeInterop
{
    private const string Library = "sherpa-onnx-c-api";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr SherpaOnnxGetOfflineStreamResultAsJson(IntPtr stream);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void SherpaOnnxDestroyOfflineStreamResultJson(IntPtr s);
}
