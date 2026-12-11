using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Speech.Synthesis;
using KYNOVELT.Core;

namespace KYNOVELT.Voice;

/// <summary>
/// Zero-setup Windows SAPI text-to-speech provider (<c>System.Speech.Synthesis.SpeechSynthesizer</c>)
/// rendering WAV bytes in memory so Voice Mode speaks immediately before Kokoro-82M ONNX weights are downloaded.
/// </summary>
public sealed class WindowsSpeechSynthesizer : ISpeechSynthesisProvider, IDisposable
{
    private readonly string? voiceName;
    private readonly float speed;
    private readonly int volumePercent;
    private bool disposed;

    public WindowsSpeechSynthesizer(string? voiceName = null, float speed = 1.0f, float volume = 1.0f)
    {
        this.voiceName = string.IsNullOrWhiteSpace(voiceName) ? null : voiceName.Trim();
        this.speed = Math.Clamp(speed, 0.5f, 2.0f);
        volumePercent = (int)Math.Clamp(Math.Round(volume * 100f), 0, 100);
    }

    public string? VoiceName => voiceName;
    public float Speed => speed;
    public bool IsAvailable => GetInstalledVoices().Count > 0;

    public static string GetDiagnosticMessage()
    {
        IReadOnlyList<VoiceOption> voices = GetInstalledVoices();
        return voices.Count > 0
            ? $"Windows SAPI TTS ready ({voices.Count} enabled voice(s))."
            : "No enabled Windows SAPI text-to-speech voices are installed on this system. Install a Windows speech voice pack or download the offline Kokoro-82M voice model.";
    }

    public static IReadOnlyList<VoiceOption> GetInstalledVoices()
    {
        try
        {
            using var synth = new SpeechSynthesizer();
            return synth.GetInstalledVoices()
                .Where(v => v.Enabled)
                .Select(v => new VoiceOption(
                    Id: v.VoiceInfo.Name,
                    DisplayName: $"{v.VoiceInfo.Name} ({v.VoiceInfo.Culture.Name})",
                    Backend: "Windows SAPI",
                    Language: v.VoiceInfo.Culture.Name))
                .ToList()
                .AsReadOnly();
        }
        catch
        {
            return [];
        }
    }

    public Task<EncodedAudio> SynthesizeAsync(string text, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        cancellation.ThrowIfCancellationRequested();

        return Task.Run(() =>
        {
            using var synth = new SpeechSynthesizer();
            List<InstalledVoice> enabledVoices = synth.GetInstalledVoices().Where(v => v.Enabled).ToList();
            if (enabledVoices.Count == 0)
            {
                throw new InvalidOperationException(
                    "No enabled Windows SAPI text-to-speech voices are installed on this system. Install a Windows speech voice pack or download the offline Kokoro-82M voice model.");
            }

            using var ms = new MemoryStream();
            using CancellationTokenRegistration cancelReg = cancellation.Register(() =>
            {
                try { synth.SpeakAsyncCancelAll(); } catch { }
            });

            if (!string.IsNullOrWhiteSpace(voiceName))
            {
                try
                {
                    synth.SelectVoice(voiceName);
                }
                catch (ArgumentException)
                {
                    // Fall back to first enabled installed voice if requested voice is unavailable.
                    synth.SelectVoice(enabledVoices[0].VoiceInfo.Name);
                }
            }

            synth.Volume = volumePercent;
            synth.Rate = MapSpeedToSapiRate(speed);

            synth.SetOutputToWaveStream(ms);
            synth.Speak(text);
            cancellation.ThrowIfCancellationRequested();

            if (ms.Length <= 44)
                throw new InvalidOperationException("Windows SAPI speech synthesis produced an empty audio stream.");

            return new EncodedAudio("audio/wav", ms.ToArray());
        }, cancellation);
    }

    internal static int MapSpeedToSapiRate(float speed)
    {
        if (speed >= 1.0f)
            return (int)Math.Clamp(Math.Round((speed - 1.0f) * 10.0f), 0, 10);

        return (int)Math.Clamp(Math.Round((speed - 1.0f) * 20.0f), -10, 0);
    }

    public void Dispose()
    {
        disposed = true;
    }
}

/// <summary>
/// Zero-setup Windows desktop speech recognition fallback using <c>System.Speech.Recognition</c>
/// when SenseVoiceSmall ONNX weights are not yet installed. Gracefully reports unavailability
/// when no Windows speech recognizer language pack is present.
/// </summary>
public sealed class WindowsFallbackSpeechRecognizer : IEmotionAwareSpeechRecognizer, IDisposable
{
    private const float MinimumConfidence = 0.55f;
    private readonly SemaphoreSlim engineGate = new(1, 1);
    private SpeechRecognitionEngine? cachedEngine;
    private string cachedLanguage = "unknown";
    private bool disposed;

    public string BackendName => "Windows SAPI Speech";

    public bool IsAvailable
    {
        get
        {
            try
            {
                return SpeechRecognitionEngine.InstalledRecognizers().Count > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    public string DiagnosticMessage
    {
        get
        {
            try
            {
                int recognizerCount = SpeechRecognitionEngine.InstalledRecognizers().Count;
                return recognizerCount > 0
                    ? $"Windows SAPI Speech ready ({recognizerCount} recognizer(s))."
                    : "No Windows SAPI speech recognition language pack is installed. Install a Windows Speech pack or download the offline SenseVoiceSmall model.";
            }
            catch (Exception ex)
            {
                return $"Windows SAPI Speech is unavailable: {ex.Message}";
            }
        }
    }

    public async Task<string> TranscribeAsync(EncodedAudio speech, CancellationToken cancellation)
    {
        SenseVoiceTranscript detailed = await TranscribeDetailedAsync(speech, cancellation).ConfigureAwait(false);
        return detailed.Text;
    }

    public async Task<SenseVoiceTranscript> TranscribeDetailedAsync(EncodedAudio speech, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(speech);
        cancellation.ThrowIfCancellationRequested();

        if (speech.Data.IsEmpty)
        {
            return new SenseVoiceTranscript(
                Text: string.Empty,
                RawText: string.Empty,
                Emotion: VoiceEmotion.Unknown,
                Language: "unknown",
                Events: []);
        }

        IReadOnlyCollection<RecognizerInfo> recognizers;
        try
        {
            recognizers = SpeechRecognitionEngine.InstalledRecognizers();
        }
        catch
        {
            recognizers = [];
        }

        if (recognizers.Count == 0)
        {
            return new SenseVoiceTranscript(
                Text: string.Empty,
                RawText: string.Empty,
                Emotion: VoiceEmotion.Unknown,
                Language: "unknown",
                Events: []);
        }

        float[] mono16k = PcmAudioUtilities.DecodeToMono16kFloat(speech);
        if (mono16k.Length == 0)
        {
            return new SenseVoiceTranscript(
                Text: string.Empty,
                RawText: string.Empty,
                Emotion: VoiceEmotion.Unknown,
                Language: recognizers.First().Culture.TwoLetterISOLanguageName,
                Events: []);
        }

        byte[] wav16k = PcmAudioUtilities.Float32ToWav(mono16k, PcmAudioUtilities.TargetSampleRate);

        await engineGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            SpeechRecognitionEngine engine = EnsureEngine(recognizers.First());
            using var ms = new MemoryStream(wav16k, writable: false);
            RecognitionResult? result = await RecognizeWaveStreamAsync(engine, ms, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();

            string text = result is { Confidence: >= MinimumConfidence } ? result.Text.Trim() : string.Empty;
            return new SenseVoiceTranscript(
                Text: text,
                RawText: text,
                Emotion: VoiceEmotion.Unknown,
                Language: cachedLanguage,
                Events: [],
                Confidence: result?.Confidence);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            ResetCachedEngine();
            throw;
        }
        finally
        {
            engineGate.Release();
        }
    }

    private SpeechRecognitionEngine EnsureEngine(RecognizerInfo info)
    {
        if (cachedEngine is not null)
            return cachedEngine;

        var engine = new SpeechRecognitionEngine(info);
        var dictation = new DictationGrammar
        {
            Name = "KynoveltDictation",
            Enabled = true
        };
        engine.LoadGrammar(dictation);
        engine.InitialSilenceTimeout = TimeSpan.FromSeconds(4);
        engine.BabbleTimeout = TimeSpan.FromSeconds(8);
        engine.EndSilenceTimeout = TimeSpan.FromMilliseconds(VoiceSessionConfig.DefaultEndSilenceMs);
        engine.EndSilenceTimeoutAmbiguous = engine.EndSilenceTimeout;

        cachedEngine = engine;
        cachedLanguage = info.Culture.TwoLetterISOLanguageName;
        return engine;
    }

    private static async Task<RecognitionResult?> RecognizeWaveStreamAsync(
        SpeechRecognitionEngine engine,
        MemoryStream waveStream,
        CancellationToken cancellation)
    {
        var completed = new TaskCompletionSource<RecognitionResult?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnCompleted(object? sender, RecognizeCompletedEventArgs e)
        {
            if (e.Error is not null)
                completed.TrySetException(e.Error);
            else if (e.Cancelled)
                completed.TrySetCanceled(cancellation);
            else
                completed.TrySetResult(e.Result);
        }

        engine.RecognizeCompleted += OnCompleted;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        using CancellationTokenRegistration cancelReg = timeoutCts.Token.Register(() =>
        {
            try { engine.RecognizeAsyncCancel(); } catch { }
            completed.TrySetCanceled(cancellation.IsCancellationRequested ? cancellation : timeoutCts.Token);
        });

        try
        {
            engine.SetInputToWaveStream(waveStream);
            engine.RecognizeAsync(RecognizeMode.Single);
            return await completed.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            engine.RecognizeCompleted -= OnCompleted;
            try { engine.SetInputToNull(); } catch { }
        }
    }

    private void ResetCachedEngine()
    {
        cachedEngine?.Dispose();
        cachedEngine = null;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        ResetCachedEngine();
        engineGate.Dispose();
    }
}
