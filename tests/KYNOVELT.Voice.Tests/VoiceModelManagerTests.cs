using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using KYNOVELT.Core;
using KYNOVELT.Voice;

namespace KYNOVELT.Voice.Tests;

public sealed class VoiceModelManagerTests : IDisposable
{
    private readonly string tempDir;

    public VoiceModelManagerTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "KYNOVELT_VoiceTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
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
        Assert.Equal(4, inventory.AsList().Count);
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
}
