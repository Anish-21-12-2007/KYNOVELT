using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using KYNOVELT.Core;
using KYNOVELT.Voice;
using Xunit.Abstractions;

namespace KYNOVELT.Voice.Tests;

public sealed class VoiceModelManagerTests : IDisposable
{
    private readonly string tempDir;
    private readonly ITestOutputHelper output;

    public VoiceModelManagerTests(ITestOutputHelper output)
    {
        this.output = output;
        tempDir = Path.Combine(Path.GetTempPath(), "KYNOVELT_VoiceTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
    }

    [Theory]
    [InlineData(false, true, EnglishSpeechModel.Auto, "Parakeet")]
    [InlineData(true, true, EnglishSpeechModel.Auto, "Whisper Small EN")]
    [InlineData(true, true, EnglishSpeechModel.Parakeet, "Parakeet")]
    [InlineData(false, true, EnglishSpeechModel.WhisperSmallEnglish, "Parakeet")]
    [InlineData(false, false, EnglishSpeechModel.Auto, "SenseVoice")]
    public void EnglishModelSelectionUsesTheBestInstalledEngine(bool whisper, bool parakeet,
        EnglishSpeechModel preference, string expected)
    {
        using var manager = new VoiceModelManager(tempDir);
        InstallFiles(VoiceModelManager.SenseVoiceModelId, "model.int8.onnx", "tokens.txt");
        if (whisper)
            InstallFiles(VoiceModelManager.WhisperSmallEnglishModelId, "small.en-encoder.int8.onnx",
                "small.en-decoder.int8.onnx", "small.en-tokens.txt");
        if (parakeet)
            InstallFiles(VoiceModelManager.ParakeetModelId, "encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt");
        using var english = Assert.IsType<SherpaOnnxSpeechRecognizer>(
            VoiceEngineFactory.CreateSpeechRecognizer(new VoiceSessionConfig(EnglishModel: preference), manager));
        using var multilingual = Assert.IsType<SherpaOnnxSpeechRecognizer>(
            VoiceEngineFactory.CreateSpeechRecognizer(new VoiceSessionConfig(RecognitionLanguage: "auto", EnglishModel: preference), manager));
        Assert.True(english.IsAvailable);
        Assert.Contains(expected, english.BackendName, StringComparison.Ordinal);
        Assert.Contains("SenseVoice", multilingual.BackendName, StringComparison.Ordinal);

        void InstallFiles(string modelId, params string[] files)
        {
            var dir = Path.Combine(tempDir, modelId);
            Directory.CreateDirectory(dir);
            foreach (string file in files) File.WriteAllText(Path.Combine(dir, file), "Test fixture");
        }
    }

    [WhisperReleaseFact]
    public async Task OfficialWhisperReleaseInstallsAndTranscribesItsEnglishFixture()
    {
        string archive = Environment.GetEnvironmentVariable("KYNOVELT_WHISPER_FIXTURE_ARCHIVE")!;
        using var http = new HttpClient(new ReleaseArchiveHandler(archive, VoiceModelManager.WhisperSmallEnglishUrl));
        using var manager = new VoiceModelManager(tempDir, http);
        var installed = await manager.DownloadModelAsync(VoiceModelManager.WhisperSmallEnglishModelId);
        Assert.True(installed.IsInstalled);
        using var recognizer = Assert.IsType<SherpaOnnxSpeechRecognizer>(
            VoiceEngineFactory.CreateSpeechRecognizer(new VoiceSessionConfig(), manager));
        Assert.Contains("Whisper Small EN", recognizer.BackendName);
        string wavPath = Path.Combine(Path.GetDirectoryName(archive)!, "whisper-0.wav");
        var audio = new EncodedAudio("audio/wav", await File.ReadAllBytesAsync(wavPath));
        Assert.Equal("6bc58a4efdf20daac252b6b1502632601a71efe0308f6757dc1eda34891a7e4f",
            Convert.ToHexStringLower(SHA256.HashData(audio.Data.Span)));
        var transcript = await recognizer.TranscribeDetailedAsync(audio);
        Assert.Equal("en", transcript.Language);
        Assert.NotEmpty(transcript.Text);
        output.WriteLine($"Official Whisper 0.wav: {transcript.Text}");
    }

    [ParakeetReleaseFact]
    public async Task OfficialParakeetReleaseInstallsAndDecodesTheEnglishFixture()
    {
        string archive = Environment.GetEnvironmentVariable("KYNOVELT_PARAKEET_FIXTURE_ARCHIVE")!;
        using var http = new HttpClient(new ReleaseArchiveHandler(archive));
        using var manager = new VoiceModelManager(tempDir, http);
        var installed = await manager.DownloadModelAsync(VoiceModelManager.ParakeetModelId);
        Assert.True(installed.IsInstalled);
        using var recognizer = Assert.IsType<SherpaOnnxSpeechRecognizer>(
            VoiceEngineFactory.CreateSpeechRecognizer(new VoiceSessionConfig(), manager));
        Assert.Contains("Parakeet", recognizer.BackendName);
        string wavPath = Path.Combine(installed.DirectoryPath, "test_wavs", "0.wav");
        var audio = new EncodedAudio("audio/wav", await File.ReadAllBytesAsync(wavPath));
        var transcript = await recognizer.TranscribeDetailedAsync(audio);
        Assert.Equal("en", transcript.Language);
        Assert.Contains("turning away her eyes", transcript.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("like the old portrait", transcript.Text, StringComparison.OrdinalIgnoreCase);
        output.WriteLine($"Official 0.wav: {transcript.Text}");

        string silero = Path.Combine(Path.GetDirectoryName(archive)!, "silero_vad.onnx");
        Assert.Equal("9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6",
            Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(silero))));
        using var vad = new SherpaOnnxSileroVad(silero);
        float[] speech = PcmAudioUtilities.DecodeToMono16kFloat(audio);
        float[] silence = new float[16000 * 2];
        float[] stream = [.. silence, .. speech, .. silence, .. speech, .. silence];
        var random = new Random(583);
        for (int i = 0; i < stream.Length; i++)
            stream[i] += (random.NextSingle() - 0.5f) * 0.00001f;

        float[][] segments = ReadSegments(vad, stream);
        Assert.True(segments.Length >= 2);
        int nextStart = 0;
        foreach (float[] segment in segments)
        {
            int start = Array.IndexOf(stream, segment[0], nextStart);
            Assert.True(start >= nextStart);
            Assert.True(stream.AsSpan(start, segment.Length).SequenceEqual(segment));
            nextStart = start + segment.Length;
        }
        Assert.Empty(ReadSegments(vad, silence));
        var afterFlush = ReadSegments(vad, stream);
        Assert.Equal(segments.Length, afterFlush.Length);
        for (int i = 0; i < segments.Length; i++)
            Assert.Equal(segments[i], afterFlush[i]);
        output.WriteLine($"Silero returned {segments.Length} disjoint, sample-exact segments from a continuous fixture.");
    }

    private static float[][] ReadSegments(SherpaOnnxSileroVad vad, float[] stream)
    {
        var segments = new List<float[]>();
        for (int offset = 0; offset < stream.Length; offset += 333)
            vad.AcceptFrame(stream.AsSpan(offset, Math.Min(333, stream.Length - offset)));
        vad.Flush();
        while (vad.TryPopSpeechSegment(out var segment))
            segments.Add(segment);
        return segments.ToArray();
    }

    [Fact]
    public void EmptyDirectoryReportsMissingModelsWithoutNetworkCalls()
    {
        using var manager = new VoiceModelManager(tempDir);
        VoiceModelInventory inventory = manager.GetInventory();

        Assert.Equal(Path.GetFullPath(tempDir), inventory.RootDirectory);
        Assert.False(inventory.SileroVad.IsInstalled);
        Assert.False(inventory.SenseVoice.IsInstalled);
        Assert.False(inventory.Kokoro.IsInstalled);
        Assert.False(inventory.CanRunLocalVad);
        Assert.False(inventory.CanRunLocalAsr);
        Assert.False(inventory.CanRunLocalTts);
        Assert.Contains("silero_vad.onnx", inventory.SileroVad.MissingFiles);
        Assert.Contains("model.int8.onnx", inventory.SenseVoice.MissingFiles);
        Assert.Contains("voices.bin", inventory.Kokoro.MissingFiles);
        Assert.Equal(6, inventory.AsList().Count);
        Assert.Contains("encoder.int8.onnx", inventory.Parakeet!.MissingFiles);
        Assert.Contains("small.en-decoder.int8.onnx", inventory.WhisperSmallEnglish!.MissingFiles);
    }

    [Fact]
    public void DiscoversAndDeletesInstalledModelFiles()
    {
        File.WriteAllBytes(Path.Combine(tempDir, "silero_vad.onnx"), [1, 2, 3, 4]);

        string svDir = Path.Combine(tempDir, "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17");
        Directory.CreateDirectory(svDir);
        File.WriteAllBytes(Path.Combine(svDir, "model.int8.onnx"), [10, 20, 30]);
        File.WriteAllText(Path.Combine(svDir, "tokens.txt"), "a 0\n");

        string kokoroDir = Path.Combine(tempDir, "kokoro");
        Directory.CreateDirectory(kokoroDir);
        File.WriteAllBytes(Path.Combine(kokoroDir, "model.onnx"), [5, 6, 7]);
        File.WriteAllBytes(Path.Combine(kokoroDir, "voices.bin"), [8, 9]);
        File.WriteAllText(Path.Combine(kokoroDir, "tokens.txt"), "b 1\n");
        string dataDirectory = Path.Combine(kokoroDir, "espeak-ng-data");
        Directory.CreateDirectory(dataDirectory);
        foreach (string file in new[] { "phontab", "phonindex", "phondata", "intonations" })
            File.WriteAllBytes(Path.Combine(dataDirectory, file), [1]);

        using var manager = new VoiceModelManager(tempDir);
        VoiceModelInventory inventory = manager.GetInventory();

        Assert.True(inventory.CanRunLocalVad);
        Assert.True(inventory.CanRunLocalAsr);
        Assert.True(inventory.CanRunLocalTts);
        Assert.NotNull(manager.ResolveSileroVadPath());
        Assert.NotNull(manager.ResolveSenseVoicePaths());
        Assert.NotNull(manager.ResolveKokoroPaths());

        // Fixture bytes exercise backend selection without loading native ONNX engines.
        using var recognizer = Assert.IsType<SherpaOnnxSpeechRecognizer>(
            VoiceEngineFactory.CreateSpeechRecognizer(new VoiceSessionConfig(), manager));
        using var synthesizer = Assert.IsType<SherpaOnnxSpeechSynthesizer>(
            VoiceEngineFactory.CreateSpeechSynthesizer(new VoiceSessionConfig(), manager));
        Assert.True(recognizer.IsAvailable);
        Assert.True(synthesizer.IsAvailable);

        Assert.True(manager.DeleteModel(VoiceModelManager.SileroVadModelId));
        Assert.False(manager.GetStatus(VoiceModelManager.SileroVadModelId).IsInstalled);
    }

    [Fact]
    public async Task ExplicitDownloadWritesSileroVadAndReportsProgress()
    {
        byte[] fakeOnnx = new byte[2048];
        Random.Shared.NextBytes(fakeOnnx);

        using var handler = new FakeHttpHandler(fakeOnnx);
        using var http = new HttpClient(handler);
        using var manager = new VoiceModelManager(tempDir, http);

        var stages = new List<VoiceModelDownloadProgress>();
        var progress = new SyncProgress<VoiceModelDownloadProgress>(stages.Add);

        VoiceModelArtifactStatus status = await manager.DownloadModelAsync(
            VoiceModelManager.SileroVadModelId,
            Convert.ToHexStringLower(SHA256.HashData(fakeOnnx)),
            progress);

        Assert.True(status.IsInstalled);
        Assert.Equal(fakeOnnx.Length, status.TotalBytes);
        Assert.True(File.Exists(Path.Combine(tempDir, "silero_vad.onnx")));
        Assert.Contains(stages, s => s.Stage == "Completed" && s.Fraction == 1.0);
    }

    [Fact]
    public async Task InterruptedDownloadResumesAtTheLastByteAndVerifiesTheWholeArtifact()
    {
        byte[] artifact = [1, 2, 3, 4, 5, 6];
        using var handler = new ResumableModelHandler(artifact);
        using var http = new HttpClient(handler);
        using var manager = new VoiceModelManager(tempDir, http);
        var installed = await manager.DownloadModelAsync(VoiceModelManager.SileroVadModelId,
            Convert.ToHexStringLower(SHA256.HashData(artifact)));
        Assert.True(installed.IsInstalled);
        Assert.Equal(2, handler.Requests);
        Assert.Equal(artifact, await File.ReadAllBytesAsync(Path.Combine(tempDir, "silero_vad.onnx")));
        Assert.Single(Directory.GetFiles(tempDir));
    }

    private sealed class ResumableModelHandler(byte[] artifact) : HttpMessageHandler
    {
        private readonly EntityTagHeaderValue tag = new("\"fixture-v1\"");
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Requests == 1)
            {
                var initial = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(artifact[..3]) };
                initial.Content.Headers.ContentLength = artifact.Length;
                initial.Headers.ETag = tag;
                return Task.FromResult(initial);
            }
            Assert.Equal(3, Assert.Single(request.Headers.Range!.Ranges).From);
            Assert.Equal(tag, request.Headers.IfRange?.EntityTag);
            var resumed = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(artifact[3..]) };
            resumed.Content.Headers.ContentRange = new ContentRangeHeaderValue(3, artifact.Length - 1, artifact.Length);
            resumed.Headers.ETag = tag;
            return Task.FromResult(resumed);
        }
    }

    [Fact]
    public async Task WhisperInstallerRejectsAnAlteredFileOfTheExpectedSize()
    {
        // Synthetic bzip2 tar with 835554 zero bytes in the expected token-table entry.
        byte[] archive = Convert.FromBase64String(
            "QlpoOTFBWSZTWcI8eWoAGetZhMiAQAP9gGJv3sAAAQAIIAB0GSNTImnpqPU8gnpqeUEVUYAAAADiX1RRQf0AKooM/EZXVFNIf0VFBQpJ/V+hZscwc0BCIhFJo2CxYtFUNc23YnuO1rG7P0hQZCwVJ614c9wdiz74rossM0hQAkgkA/xdyRThQkMI8eWo");
        using var http = new HttpClient(new FakeHttpHandler(archive));
        using var manager = new VoiceModelManager(tempDir, http);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            manager.DownloadModelAsync(VoiceModelManager.WhisperSmallEnglishModelId));

        Assert.Contains("SHA-256", error.Message);
        Assert.False(manager.GetStatus(VoiceModelManager.WhisperSmallEnglishModelId).IsInstalled);
        Assert.Empty(Directory.EnumerateFileSystemEntries(tempDir));
    }

    [Fact]
    public async Task DefaultDownloadRejectsBytesThatDoNotMatchThePinnedRelease()
    {
        using var http = new HttpClient(new FakeHttpHandler([1, 2, 3]));
        using var manager = new VoiceModelManager(tempDir, http);

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.DownloadModelAsync(VoiceModelManager.SileroVadModelId));
        Assert.Empty(Directory.EnumerateFileSystemEntries(tempDir));
    }

    [Fact]
    public void MissingModelsThrowClearInvalidOperationOnSherpaProvidersAndFactoryFallsBackToWindows()
    {
        using var manager = new VoiceModelManager(tempDir);
        using var recognizer = new SherpaOnnxSpeechRecognizer(manager);
        using var synthesizer = new SherpaOnnxSpeechSynthesizer(manager);

        Assert.False(recognizer.IsAvailable);
        Assert.False(synthesizer.IsAvailable);

        var config = new VoiceSessionConfig(ModelsRootDirectory: tempDir);
        ISpeechRecognitionProvider autoRec = VoiceEngineFactory.CreateSpeechRecognizer(config, manager);
        ISpeechSynthesisProvider autoSynth = VoiceEngineFactory.CreateSpeechSynthesizer(config, manager);
        using IVoiceActivityDetector autoVad = VoiceEngineFactory.CreateVoiceActivityDetector(config, manager);

        Assert.IsType<WindowsFallbackSpeechRecognizer>(autoRec);
        Assert.IsType<WindowsSpeechSynthesizer>(autoSynth);
        Assert.IsType<EnergyVoiceActivityDetector>(autoVad);

        (autoRec as IDisposable)?.Dispose();
        (autoSynth as IDisposable)?.Dispose();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup races.
        }
    }

    private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private sealed class FakeHttpHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            response.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(response);
        }
    }

    private sealed class ReleaseArchiveHandler(string archive, string url = VoiceModelManager.ParakeetUrl) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(url, request.RequestUri?.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(archive)) });
        }
    }
}

public sealed class ParakeetReleaseFactAttribute : FactAttribute
{
    public ParakeetReleaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KYNOVELT_PARAKEET_FIXTURE_ARCHIVE")))
            Skip = "Set KYNOVELT_PARAKEET_FIXTURE_ARCHIVE to the official archive with silero_vad.onnx beside it.";
    }
}

public sealed class WhisperReleaseFactAttribute : FactAttribute
{
    public WhisperReleaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KYNOVELT_WHISPER_FIXTURE_ARCHIVE")))
            Skip = "Set KYNOVELT_WHISPER_FIXTURE_ARCHIVE to the official archive with the published test_wavs/0.wav beside it as whisper-0.wav.";
    }
}
