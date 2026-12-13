using KYNOVELT.Core;

namespace KYNOVELT.Voice;

/// <summary>
/// Factory and DI composition helpers for creating CPU-first offline Sherpa-ONNX or zero-setup Windows voice pipelines.
/// </summary>
public static class VoiceEngineFactory
{
    public static VoiceSessionCoordinator CreateCoordinator(
        VoiceSessionConfig? config = null,
        VoiceModelManager? modelManager = null)
    {
        config ??= new VoiceSessionConfig();
        modelManager ??= new VoiceModelManager(config.ModelsRootDirectory);

        IAudioInputCapture input = new WindowsAudioInputCapture();
        IAudioOutputPlayer output = new WindowsAudioOutputPlayer();
        IEmotionAwareSpeechRecognizer recognizer = CreateSpeechRecognizer(config, modelManager);
        ISpeechSynthesisProvider synthesizer = CreateSpeechSynthesizer(config, modelManager);
        IVoiceActivityDetector vad = CreateVoiceActivityDetector(config, modelManager);
        IWakeWordDetector? wakeWord = config.EnableWakeWord ? CreateWakeWordDetector(config, modelManager) : null;

        return new VoiceSessionCoordinator(
            input,
            output,
            recognizer,
            synthesizer,
            vad,
            wakeWord,
            config,
            ownsDependencies: true);
    }

    public static IEmotionAwareSpeechRecognizer CreateSpeechRecognizer(
        VoiceSessionConfig config,
        VoiceModelManager modelManager)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(modelManager);

        if (config.RecognitionBackend == VoiceBackendKind.Auto && config.EnglishModel == EnglishSpeechModel.Auto &&
            WhisperTurbo.Discover(modelManager.RootDirectory) is { } turbo)
            return new WhisperTurbo(turbo, config);

        if (config.RecognitionBackend != VoiceBackendKind.WindowsNative)
        {
            string language = VoiceSessionConfig.RecognitionLanguages.Contains(config.RecognitionLanguage)
                ? config.RecognitionLanguage : "en";
            var sherpa = new SherpaOnnxSpeechRecognizer(modelManager, config.NumThreads, language, englishModel: config.EnglishModel);
            if (sherpa.IsAvailable || config.RecognitionBackend == VoiceBackendKind.SherpaOnnx)
                return sherpa;

            sherpa.Dispose();
        }

        return new WindowsFallbackSpeechRecognizer();
    }

    public static ISpeechSynthesisProvider CreateSpeechSynthesizer(
        VoiceSessionConfig config,
        VoiceModelManager modelManager)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(modelManager);

        float speed = config.EffectiveSpeed;

        if (config.SynthesisBackend != VoiceBackendKind.WindowsNative)
        {
            int? explicitSpeakerId = string.IsNullOrWhiteSpace(config.VoiceId) && config.KokoroSpeakerId > 0
                ? config.KokoroSpeakerId
                : null;

            var kokoro = new SherpaOnnxSpeechSynthesizer(
                modelManager,
                voiceId: config.EffectiveKokoroVoice,
                speakerId: explicitSpeakerId,
                speed: speed,
                numThreads: config.NumThreads);

            if (kokoro.IsAvailable || config.SynthesisBackend == VoiceBackendKind.SherpaOnnx)
                return kokoro;

            kokoro.Dispose();
        }

        return new WindowsSpeechSynthesizer(config.EffectiveWindowsVoiceName, speed, config.Volume);
    }

    public static IVoiceActivityDetector CreateVoiceActivityDetector(
        VoiceSessionConfig config,
        VoiceModelManager modelManager)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(modelManager);

        string? sileroPath = modelManager.ResolveSileroVadPath();
        if (sileroPath is not null)
        {
            return new SherpaOnnxSileroVad(
                sileroPath,
                threshold: config.VadSpeechThreshold,
                minSilenceSeconds: Math.Max(0.2f, config.VadSilenceTimeoutMs / 1000.0f),
                numThreads: 1);
        }

        return new EnergyVoiceActivityDetector(
            rmsThreshold: 0.025f,
            silenceTimeoutMs: config.VadSilenceTimeoutMs);
    }

    public static IWakeWordDetector? CreateWakeWordDetector(
        VoiceSessionConfig config,
        VoiceModelManager modelManager)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(modelManager);

        var kws = new SherpaOnnxKeywordSpotter(modelManager, numThreads: 1);
        if (kws.IsAvailable)
            return kws;

        kws.Dispose();
        return null;
    }

    public static IReadOnlyList<VoiceOption> GetAvailableVoices(
        VoiceBackendKind backend,
        VoiceModelManager? modelManager = null)
    {
        return backend switch
        {
            VoiceBackendKind.SherpaOnnx => SherpaOnnxSpeechSynthesizer.KokoroVoices,
            VoiceBackendKind.WindowsNative => WindowsSpeechSynthesizer.GetInstalledVoices(),
            _ => GetAvailableVoices(modelManager)
        };
    }

    public static IReadOnlyList<VoiceOption> GetAvailableVoices(VoiceModelManager? modelManager = null)
    {
        var voices = new List<VoiceOption>();
        if (modelManager?.ResolveKokoroPaths() is not null)
            voices.AddRange(SherpaOnnxSpeechSynthesizer.KokoroVoices);

        voices.AddRange(WindowsSpeechSynthesizer.GetInstalledVoices());

        if (voices.Count == 0)
            voices.AddRange(SherpaOnnxSpeechSynthesizer.KokoroVoices);

        return voices.AsReadOnly();
    }

    public static IReadOnlyList<string> GetInputDevices() => WindowsAudioInputCapture.GetInputDevices();
}
