using KYNOVELT.Core;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace KYNOVELT.Voice;

internal sealed class WhisperTurbo(string path, VoiceSessionConfig config) : IEmotionAwareSpeechRecognizer, IDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private WhisperFactory? factory;
    private bool cpu;
    private bool disposed;
    private string prompt = InitialPrompt(config.Vocabulary);

    internal static string InitialPrompt(string? vocabulary) =>
        SpeechNames.Prompt(SpeechNames.Defaults + "\n" + vocabulary);

    internal void UpdateVocabulary(string? vocabulary) => Volatile.Write(ref prompt, InitialPrompt(vocabulary));

    internal static string? Find(string local, string? reference)
    {
        foreach (var directory in new[] { local, reference })
        {
            if (directory == null) continue;
            foreach (var name in new[] { "ggml-large-v3-turbo-q8_0.bin", "ggml-large-v3-turbo.bin" })
            {
                var file = new FileInfo(Path.Combine(directory, name));
                if (file.Exists && file.Length > 0 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return file.FullName;
            }
        }
        return null;
    }

    internal static string? Discover(string root)
    {
        if (!root.Equals(VoiceModelManager.GetDefaultModelsRoot(), StringComparison.OrdinalIgnoreCase))
            return Find(Path.Combine(root, "whisper"), null);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Find(Path.Combine(Path.GetDirectoryName(root)!, "whisper"),
            Path.Combine(home, "EVERYTHING", "KYNOVELT", "AI_REFERENCES", "IMPROVEMENT"));
    }

    public string BackendName => "Whisper Large-v3-Turbo · " +
        (cpu ? "CPU" : RuntimeOptions.LoadedLibrary?.ToString() ?? "CUDA / CPU");
    public bool IsAvailable => File.Exists(path);

    public async Task<string> TranscribeAsync(EncodedAudio speech, CancellationToken cancellation) =>
        (await TranscribeDetailedAsync(speech, cancellation).ConfigureAwait(false)).Text;

    public Task<SenseVoiceTranscript> TranscribeDetailedAsync(EncodedAudio speech, CancellationToken cancellation = default) =>
        Task.Run(async () =>
        {
            await gate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                float[] samples = PcmAudioUtilities.DecodeToMono16kFloat(speech);
                try { return await DecodeAsync(samples, cancellation).ConfigureAwait(false); }
                catch (Exception ex) when (!cpu && ex is not OperationCanceledException && !cancellation.IsCancellationRequested)
                {
                    // The loader tries CUDA then CPU. A loaded CUDA backend can still run out of VRAM.
                    factory?.Dispose();
                    factory = null;
                    cpu = true;
                    return await DecodeAsync(samples, cancellation).ConfigureAwait(false);
                }
            }
            finally { gate.Release(); }
        }, cancellation);

    private async Task<SenseVoiceTranscript> DecodeAsync(float[] samples, CancellationToken token)
    {
        factory ??= WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseGpu = !cpu });
        var builder = factory.CreateBuilder().WithNoContext().WithPrompt(Volatile.Read(ref prompt))
            .WithThreads(Math.Clamp(config.NumThreads, 1, Environment.ProcessorCount));
        if (config.RecognitionLanguage == "auto") builder.WithLanguageDetection();
        else builder.WithLanguage(config.RecognitionLanguage == "yue" ? "zh" : config.RecognitionLanguage);
        using var processor = builder.Build();
        List<string> words = [];
        await foreach (var segment in processor.ProcessAsync(samples, token).ConfigureAwait(false))
            words.Add(segment.Text.Trim());
        string text = string.Join(" ", words).Trim();
        return new(text, text, VoiceEmotion.Unknown, config.RecognitionLanguage, []);
    }

    public void Dispose()
    {
        gate.Wait();
        try { disposed = true; factory?.Dispose(); factory = null; }
        finally { gate.Release(); }
    }
}
