using KYNOVELT.Core;

namespace KYNOVELT.Voice;

/// <summary>
/// High-level lifecycle states for an interactive voice session.
/// </summary>
public enum VoiceSessionState
{
    Idle,
    Listening,
    Thinking,
    Speaking,
    Interrupted
}

/// <summary>
/// Selects which speech backend to prefer for recognition or synthesis.
/// </summary>
public enum VoiceBackendKind
{
    /// <summary>Prefer local Sherpa-ONNX models when installed; fall back to Windows native speech.</summary>
    Auto,
    /// <summary>Require local Sherpa-ONNX models.</summary>
    SherpaOnnx,
    /// <summary>Use built-in Windows SAPI / Win32 audio without ONNX weights.</summary>
    WindowsNative
}

/// <summary>
/// Vocal emotion recognized by SenseVoiceSmall (or Unknown when unavailable).
/// </summary>
public enum VoiceEmotion
{
    Unknown,
    Neutral,
    Happy,
    Sad,
    Angry,
    Fearful,
    Disgusted,
    Surprised
}

/// <summary>
/// Structured speech recognition output including SenseVoice emotion, language, and acoustic events.
/// </summary>
public sealed record SenseVoiceTranscript(
    string Text,
    string RawText,
    VoiceEmotion Emotion,
    string Language,
    IReadOnlyList<string> Events,
    string? RawJson = null,
    float? Confidence = null);

/// <summary>
/// Canonical PCM audio format parameters used by the voice pipeline.
/// </summary>
public sealed record VoiceAudioFormat(int SampleRate = 16000, int Channels = 1, int BitsPerSample = 16);

/// <summary>
/// Installation status of a local voice model directory or artifact under %LocalAppData%\KYNOVELT\models\voice.
/// </summary>
public sealed record VoiceModelArtifactStatus(
    string ModelId,
    string DisplayName,
    string DirectoryPath,
    bool IsInstalled,
    long TotalBytes,
    IReadOnlyList<string> PresentFiles,
    IReadOnlyList<string> MissingFiles,
    string DownloadUrl,
    string License);

/// <summary>
/// Snapshot of all managed voice model artifacts on disk.
/// </summary>
public sealed record VoiceModelInventory(
    string RootDirectory,
    VoiceModelArtifactStatus SileroVad,
    VoiceModelArtifactStatus SenseVoice,
    VoiceModelArtifactStatus Kokoro,
    VoiceModelArtifactStatus? KeywordSpotter = null,
    VoiceModelArtifactStatus? Parakeet = null,
    VoiceModelArtifactStatus? WhisperSmallEnglish = null)
{
    public bool CanRunLocalVad => SileroVad.IsInstalled;
    public bool CanRunLocalAsr => WhisperSmallEnglish?.IsInstalled == true || Parakeet?.IsInstalled == true || SenseVoice.IsInstalled;
    public bool CanRunLocalTts => Kokoro.IsInstalled;

    public IReadOnlyList<VoiceModelArtifactStatus> AsList()
    {
        var list = new List<VoiceModelArtifactStatus> { SileroVad, SenseVoice, Kokoro };
        if (Parakeet is not null)
            list.Add(Parakeet);
        if (WhisperSmallEnglish is not null)
            list.Add(WhisperSmallEnglish);
        if (KeywordSpotter is not null)
            list.Add(KeywordSpotter);
        return list.AsReadOnly();
    }
}

/// <summary>
/// Progress report emitted during explicit user-triggered model downloads.
/// </summary>
public sealed record VoiceModelDownloadProgress(
    string ModelId,
    long BytesReceived,
    long? TotalBytes,
    double? Fraction,
    string Stage);

/// <summary>
/// Descriptor for a selectable Kokoro-82M voice or Windows SAPI voice.
/// </summary>
public sealed record VoiceOption(
    string Id,
    string DisplayName,
    string Backend,
    int? SpeakerId = null,
    string? Language = null);

/// <summary>
/// Configuration for <see cref="VoiceSessionCoordinator"/> and factory helpers.
/// </summary>
public sealed record VoiceSessionConfig(
    VoiceBackendKind RecognitionBackend = VoiceBackendKind.Auto,
    VoiceBackendKind SynthesisBackend = VoiceBackendKind.Auto,
    string? ModelsRootDirectory = null,
    string KokoroVoice = "af_heart",
    int KokoroSpeakerId = 0,
    float SpeechSpeed = 1.0f,
    float Volume = 1.0f,
    string? WindowsVoiceName = null,
    bool EnableVad = true,
    bool EnableWakeWord = false,
    string WakeWord = "Kynovelt",
    float VadSpeechThreshold = 0.5f,
    int VadSilenceTimeoutMs = VoiceSessionConfig.DefaultEndSilenceMs,
    bool AllowBargeIn = true,
    float BargeInRmsThreshold = 0.05f,
    int SampleRate = 16000,
    int NumThreads = 2,
    string? VoiceId = null,
    float? Speed = null,
    int SpectrumBandCount = 32,
    string RecognitionLanguage = "en",
    EnglishSpeechModel EnglishModel = EnglishSpeechModel.Auto,
    string? Vocabulary = null)
{
    public const int DefaultEndSilenceMs = 1100;
    public const float MinSpeed = 0.75f;
    public const float MaxSpeed = 1.5f;

    public static IReadOnlyList<string> RecognitionLanguages { get; } =
        Array.AsReadOnly(new[] { "auto", "en", "zh", "yue", "ja", "ko" });

    public float EffectiveSpeed => Math.Clamp(Speed ?? SpeechSpeed, MinSpeed, MaxSpeed);

    public string EffectiveKokoroVoice =>
        !string.IsNullOrWhiteSpace(VoiceId) ? VoiceId.Trim() : KokoroVoice;

    public string? EffectiveWindowsVoiceName =>
        !string.IsNullOrWhiteSpace(VoiceId) ? VoiceId.Trim() : WindowsVoiceName;
}

public enum EnglishSpeechModel { Auto, WhisperSmallEnglish, Parakeet }

/// <summary>
/// Outcome of a single voice interaction turn.
/// </summary>
public sealed record VoiceTurnResult(
    SenseVoiceTranscript Transcript,
    string? AssistantReply,
    bool WasInterrupted);

/// <summary>
/// Captured or rendered 16-bit PCM frame and its computed normalized RMS level [0..1].
/// </summary>
public sealed class AudioFrameEventArgs : EventArgs
{
    public AudioFrameEventArgs(
        ReadOnlyMemory<byte> pcm16Data,
        float rmsLevel,
        int sampleRate,
        DateTimeOffset timestamp,
        short channels = 1)
    {
        Pcm16Data = pcm16Data;
        RmsLevel = rmsLevel;
        SampleRate = sampleRate;
        Timestamp = timestamp;
        Channels = channels <= 0 ? (short)1 : channels;
    }

    public ReadOnlyMemory<byte> Pcm16Data { get; }
    public float RmsLevel { get; }
    public int SampleRate { get; }
    public DateTimeOffset Timestamp { get; }
    public short Channels { get; }
}

/// <summary>
/// Real-time microphone audio capture abstraction.
/// </summary>
public interface IAudioInputCapture : IDisposable
{
    bool IsCapturing { get; }
    int SampleRate { get; }
    event EventHandler<AudioFrameEventArgs>? FrameCaptured;
    event EventHandler<float>? AudioLevelChanged;
    Task StartAsync(CancellationToken cancellation = default);
    Task StopAsync(CancellationToken cancellation = default);
}

/// <summary>
/// Interruptible audio playback abstraction supporting live playback RMS metering and optional PCM frame telemetry.
/// </summary>
public interface IAudioOutputPlayer : IDisposable
{
    bool IsPlaying { get; }
    float Volume { get; set; }
    event EventHandler<float>? PlaybackLevelChanged;
    event EventHandler<AudioFrameEventArgs>? FramePlayed
    {
        add { }
        remove { }
    }
    Task PlayAsync(EncodedAudio audio, CancellationToken cancellation = default);
    void Stop();
}

/// <summary>
/// Extended speech recognition contract returning SenseVoice emotion, language, and acoustic events.
/// </summary>
public interface IEmotionAwareSpeechRecognizer : ISpeechRecognitionProvider
{
    string BackendName { get; }
    bool IsAvailable { get; }
    Task<SenseVoiceTranscript> TranscribeDetailedAsync(EncodedAudio speech, CancellationToken cancellation = default);
}

/// <summary>
/// Local voice activity detection contract operating on 16kHz float frames with zero AI tokens.
/// </summary>
public interface IVoiceActivityDetector : IDisposable
{
    bool IsAvailable { get; }
    bool AcceptFrame(ReadOnlySpan<float> samples16kHz);
    bool TryPopSpeechSegment(out float[] samples);
    void Flush();
    void Reset();
}

/// <summary>
/// Local wake-word detector operating on 16kHz float frames with zero AI tokens.
/// </summary>
public interface IWakeWordDetector : IDisposable
{
    bool IsAvailable { get; }
    string? Detect(ReadOnlySpan<float> samples16kHz);
    void Reset();
}
