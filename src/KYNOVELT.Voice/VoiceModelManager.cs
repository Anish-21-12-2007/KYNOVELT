using System.Diagnostics;
using System.Formats.Tar;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace KYNOVELT.Voice;

/// <summary>
/// Resolves, verifies, and explicitly downloads offline Sherpa-ONNX voice model weights into
/// <c>%LocalAppData%\KYNOVELT\models\voice\</c>. Never performs silent or automatic downloads.
/// </summary>
public sealed class VoiceModelManager : IDisposable
{
    public const string SileroVadModelId = "silero_vad";
    public const string SenseVoiceModelId = "sense-voice";
    public const string ParakeetModelId = "parakeet-english";
    private const string ParakeetDirectory = "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8";
    public const string ParakeetUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" + ParakeetDirectory + ".tar.bz2";
    private const string ParakeetSha256 = "6fc4426b54aa549a0019b8a75b8dea59164e71790a37ac56a045ad57f915f714";
    private static readonly string[] ParakeetFiles = ["encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt"];
    public const string WhisperSmallEnglishModelId = "whisper-small-en";
    private const string WhisperSmallEnglishDirectory = "sherpa-onnx-whisper-small.en";
    public const string WhisperSmallEnglishUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" + WhisperSmallEnglishDirectory + ".tar.bz2";
    internal const string WhisperEncoderFile = "small.en-encoder.int8.onnx";
    internal const string WhisperDecoderFile = "small.en-decoder.int8.onnx";
    internal const string WhisperTokensFile = "small.en-tokens.txt";
    // The upstream release has no archive digest. Pin the model files to the published
    // sherpa-onnx-whisper-small.en revision d9533f69affd85061aee349af7fea5cb2996dbbe.
    private static readonly IReadOnlyDictionary<string, (long Size, string Sha256)> WhisperFiles =
        new Dictionary<string, (long, string)>(StringComparer.Ordinal)
        {
            [WhisperEncoderFile] = (112442483, "8bdac288f369aa94ee2194059238c465ed82ea9d47ee8fa4a8c0a891873e462f"),
            [WhisperDecoderFile] = (262223042, "710ccf890e10f3faa15f51ec346081a2723c9f3adb6e4da81c6573a5a6f877fb"),
            [WhisperTokensFile] = (835554, "306cd27f03c1a714eca7108e03d66b7dc042abe8c258b44c199a7ed9838dd930")
        };
    public const string KokoroModelId = "kokoro";
    public const string KeywordSpotterModelId = "kws";

    public const string SileroVadUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx";
    private const string SenseVoiceDirectory = "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17";
    private const string LegacySenseVoiceDirectory = "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17";
    public const string SenseVoiceUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" + SenseVoiceDirectory + ".tar.bz2";
    public const string KokoroUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-en-v0_19.tar.bz2";
    public const string KeywordSpotterUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/kws-models/sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01.tar.bz2";
    private const string SileroVadSha256 = "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6";
    private const string SenseVoiceSha256 = "7d1efa2138a65b0b488df37f8b89e3d91a60676e416f515b952358d83dfd347e";
    private const string KokoroSha256 = "912804855a04745fa77a30be545b3f9a5d15c4d66db00b88cbcd4921df605ac7";
    private static readonly string[] KokoroPhonemeFiles = ["phontab", "phonindex", "phondata", "intonations"];

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private bool disposed;

    public VoiceModelManager(string? rootDirectory = null, HttpClient? httpClient = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? GetDefaultModelsRoot()
            : Path.GetFullPath(rootDirectory);

        if (httpClient is not null)
        {
            this.httpClient = httpClient;
            ownsHttpClient = false;
        }
        else
        {
            this.httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
            ownsHttpClient = true;
        }
    }

    public string RootDirectory { get; }

    public static string GetDefaultModelsRoot()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = AppContext.BaseDirectory;
        return Path.Combine(localAppData, "KYNOVELT", "models", "voice");
    }

    /// <summary>
    /// Inspects disk state under <see cref="RootDirectory"/> without performing any network calls.
    /// </summary>
    public VoiceModelInventory GetInventory()
    {
        return new VoiceModelInventory(
            RootDirectory: RootDirectory,
            SileroVad: InspectSileroVad(),
            SenseVoice: InspectSenseVoice(),
            Kokoro: InspectKokoro(),
            KeywordSpotter: InspectKeywordSpotter(), Parakeet: InspectParakeet(), WhisperSmallEnglish: InspectWhisperSmallEnglish());
    }

    public VoiceModelArtifactStatus GetStatus(string modelId)
    {
        return modelId switch
        {
            SileroVadModelId => InspectSileroVad(),
            SenseVoiceModelId => InspectSenseVoice(),
            ParakeetModelId => InspectParakeet(),
            WhisperSmallEnglishModelId => InspectWhisperSmallEnglish(),
            KokoroModelId => InspectKokoro(),
            KeywordSpotterModelId => InspectKeywordSpotter(),
            _ => throw new ArgumentException($"Unknown voice model id '{modelId}'.", nameof(modelId))
        };
    }

    public string? ResolveSileroVadPath()
    {
        string direct = Path.Combine(RootDirectory, "silero_vad.onnx");
        if (IsNonEmptyFile(direct))
            return direct;

        string nested = Path.Combine(RootDirectory, "silero_vad", "silero_vad.onnx");
        return IsNonEmptyFile(nested) ? nested : null;
    }

    public (string ModelPath, string TokensPath)? ResolveSenseVoicePaths()
    {
        string dir = ResolveSenseVoiceDirectory();
        string? model = FirstExistingFile(
            Path.Combine(dir, "model.int8.onnx"),
            Path.Combine(dir, "model.onnx"));
        string tokens = Path.Combine(dir, "tokens.txt");

        return model is not null && IsNonEmptyFile(tokens) ? (model, tokens) : null;
    }

    internal string? ResolveParakeetDirectory()
    {
        var status = InspectParakeet();
        return status.IsInstalled ? status.DirectoryPath : null;
    }

    internal string? ResolveWhisperSmallEnglishDirectory()
    {
        var status = InspectWhisperSmallEnglish();
        return status.IsInstalled ? status.DirectoryPath : null;
    }

    public (string ModelPath, string VoicesPath, string TokensPath, string LexiconPath, string DataDir)? ResolveKokoroPaths()
    {
        string dir = ResolveModelSubdirectory(KokoroModelId, "kokoro-en-v0_19");
        string? model = FirstExistingFile(
            Path.Combine(dir, "model.int8.onnx"),
            Path.Combine(dir, "model.onnx"));
        string voices = Path.Combine(dir, "voices.bin");
        string tokens = Path.Combine(dir, "tokens.txt");

        if (model is null || !IsNonEmptyFile(voices) || !IsNonEmptyFile(tokens))
            return null;

        string lexicon = FirstExistingFile(
            Path.Combine(dir, "lexicon-en-us.txt"),
            Path.Combine(dir, "lexicon-us-en.txt"),
            Path.Combine(RootDirectory, "lexicon-en-us.txt")) ?? string.Empty;

        string dataDir = Path.Combine(dir, "espeak-ng-data");
        if (!KokoroPhonemeFiles.All(file => IsNonEmptyFile(Path.Combine(dataDir, file))))
            return null;

        return (model, voices, tokens, lexicon, dataDir);
    }

    public (string EncoderPath, string DecoderPath, string JoinerPath, string TokensPath, string KeywordsFile)? ResolveKeywordSpotterPaths()
    {
        string dir = ResolveModelSubdirectory(KeywordSpotterModelId, "sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01");
        if (!Directory.Exists(dir))
            return null;

        string? encoder = FindSingleMatchingFile(dir, "encoder*.onnx");
        string? decoder = FindSingleMatchingFile(dir, "decoder*.onnx");
        string? joiner = FindSingleMatchingFile(dir, "joiner*.onnx");
        string tokens = Path.Combine(dir, "tokens.txt");
        string keywords = FirstExistingFile(
            Path.Combine(dir, "keywords.txt"),
            Path.Combine(dir, "test_wavs", "test_keywords.txt")) ?? string.Empty;

        return encoder is not null && decoder is not null && joiner is not null && IsNonEmptyFile(tokens)
            ? (encoder, decoder, joiner, tokens, keywords)
            : null;
    }

    /// <summary>
    /// Computes the lowercase hexadecimal SHA-256 digest of a file on disk.
    /// </summary>
    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Explicitly downloads and verifies a model artifact from official k2-fsa/sherpa-onnx GitHub releases.
    /// Must only be invoked by an explicit user action.
    /// </summary>
    public Task<VoiceModelArtifactStatus> DownloadModelAsync(
        string modelId,
        IProgress<VoiceModelDownloadProgress>? progress = null,
        CancellationToken cancellation = default) =>
        DownloadModelAsync(modelId, expectedSha256: null, progress, cancellation);

    /// <summary>
    /// Explicitly downloads, validates size/checksum, and installs a model artifact.
    /// Must only be invoked by an explicit user action.
    /// </summary>
    public async Task<VoiceModelArtifactStatus> DownloadModelAsync(
        string modelId,
        string? expectedSha256,
        IProgress<VoiceModelDownloadProgress>? progress = null,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        Directory.CreateDirectory(RootDirectory);

        switch (modelId)
        {
            case SileroVadModelId:
            {
                string dest = Path.Combine(RootDirectory, "silero_vad.onnx");
                await DownloadFileAsync(SileroVadModelId, SileroVadUrl, dest, expectedSha256 ?? SileroVadSha256, progress, cancellation).ConfigureAwait(false);
                break;
            }
            case ParakeetModelId:
            {
                string targetDir = Path.Combine(RootDirectory, ParakeetModelId);
                await DownloadAndExtractTarBz2Async(ParakeetModelId, ParakeetUrl, targetDir, expectedSha256 ?? ParakeetSha256, progress, cancellation).ConfigureAwait(false);
                break;
            }
            case WhisperSmallEnglishModelId:
            {
                string targetDir = Path.Combine(RootDirectory, WhisperSmallEnglishModelId);
                await DownloadAndExtractTarBz2Async(WhisperSmallEnglishModelId, WhisperSmallEnglishUrl, targetDir,
                    expectedSha256, progress, cancellation).ConfigureAwait(false);
                break;
            }
            case SenseVoiceModelId:
            {
                string targetDir = Path.Combine(RootDirectory, SenseVoiceModelId);
                await DownloadAndExtractTarBz2Async(SenseVoiceModelId, SenseVoiceUrl, targetDir, expectedSha256 ?? SenseVoiceSha256, progress, cancellation).ConfigureAwait(false);
                break;
            }
            case KokoroModelId:
            {
                string targetDir = Path.Combine(RootDirectory, KokoroModelId);
                await DownloadAndExtractTarBz2Async(KokoroModelId, KokoroUrl, targetDir, expectedSha256 ?? KokoroSha256, progress, cancellation).ConfigureAwait(false);
                break;
            }
            case KeywordSpotterModelId:
            {
                string targetDir = Path.Combine(RootDirectory, KeywordSpotterModelId);
                await DownloadAndExtractTarBz2Async(KeywordSpotterModelId, KeywordSpotterUrl, targetDir, expectedSha256, progress, cancellation).ConfigureAwait(false);
                break;
            }
            default:
                throw new ArgumentException($"Unknown voice model id '{modelId}'.", nameof(modelId));
        }

        VoiceModelArtifactStatus status = GetStatus(modelId);
        if (!status.IsInstalled || status.TotalBytes <= 0)
        {
            throw new InvalidOperationException(
                $"Download completed for '{modelId}' but expected files are missing or empty: {string.Join(", ", status.MissingFiles)}.");
        }

        progress?.Report(new VoiceModelDownloadProgress(modelId, status.TotalBytes, status.TotalBytes, 1.0, "Completed"));
        return status;
    }

    /// <summary>
    /// Removes a previously downloaded model artifact from disk.
    /// </summary>
    public bool DeleteModel(string modelId)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        switch (modelId)
        {
            case SileroVadModelId:
            {
                string? existing = ResolveSileroVadPath();
                if (existing is null)
                    return false;
                TryDeleteFile(existing);
                return !File.Exists(existing);
            }
            case SenseVoiceModelId:
            case ParakeetModelId:
            case WhisperSmallEnglishModelId:
            case KokoroModelId:
            case KeywordSpotterModelId:
            {
                VoiceModelArtifactStatus status = GetStatus(modelId);
                if (!Directory.Exists(status.DirectoryPath))
                    return false;
                TryDeleteDirectory(status.DirectoryPath);
                return !Directory.Exists(status.DirectoryPath);
            }
            default:
                throw new ArgumentException($"Unknown voice model id '{modelId}'.", nameof(modelId));
        }
    }

    private VoiceModelArtifactStatus InspectSileroVad()
    {
        string? resolved = ResolveSileroVadPath();
        string defaultPath = Path.Combine(RootDirectory, "silero_vad.onnx");
        var present = new List<string>();
        var missing = new List<string>();
        long totalBytes = 0;

        if (resolved is not null)
        {
            present.Add("silero_vad.onnx");
            totalBytes = new FileInfo(resolved).Length;
        }
        else
        {
            missing.Add("silero_vad.onnx");
        }

        return new VoiceModelArtifactStatus(
            ModelId: SileroVadModelId,
            DisplayName: "Silero VAD v5",
            DirectoryPath: resolved is not null ? Path.GetDirectoryName(resolved)! : defaultPath,
            IsInstalled: missing.Count == 0,
            TotalBytes: totalBytes,
            PresentFiles: present.AsReadOnly(),
            MissingFiles: missing.AsReadOnly(),
            DownloadUrl: SileroVadUrl,
            License: "MIT");
    }

    private VoiceModelArtifactStatus InspectSenseVoice(string? modelDirectory = null)
    {
        string dir = modelDirectory ?? ResolveSenseVoiceDirectory();
        var present = new List<string>();
        var missing = new List<string>();
        long totalBytes = 0;

        string? model = FirstExistingFile(
            Path.Combine(dir, "model.int8.onnx"),
            Path.Combine(dir, "model.onnx"));
        if (model is not null)
        {
            present.Add(Path.GetFileName(model));
            totalBytes += new FileInfo(model).Length;
        }
        else
        {
            missing.Add("model.int8.onnx");
        }

        string tokens = Path.Combine(dir, "tokens.txt");
        if (IsNonEmptyFile(tokens))
        {
            present.Add("tokens.txt");
            totalBytes += new FileInfo(tokens).Length;
        }
        else
        {
            missing.Add("tokens.txt");
        }

        return new VoiceModelArtifactStatus(
            ModelId: SenseVoiceModelId,
            DisplayName: "SenseVoiceSmall (Multilingual ASR + Emotion)",
            DirectoryPath: dir,
            IsInstalled: missing.Count == 0,
            TotalBytes: totalBytes,
            PresentFiles: present.AsReadOnly(),
            MissingFiles: missing.AsReadOnly(),
            DownloadUrl: SenseVoiceUrl,
            License: "MIT");
    }

    private VoiceModelArtifactStatus InspectParakeet(string? modelDirectory = null)
    {
        string dir = modelDirectory ?? ResolveModelSubdirectory(ParakeetModelId, ParakeetDirectory);
        var present = new List<string>();
        var missing = new List<string>();
        long totalBytes = 0;
        foreach (string file in ParakeetFiles)
            CheckRequiredFile(dir, file, present, missing, ref totalBytes);
        return new(ParakeetModelId, "Parakeet TDT English (int8)", dir, missing.Count == 0,
            totalBytes, present.AsReadOnly(), missing.AsReadOnly(), ParakeetUrl, "CC-BY-4.0");
    }

    private VoiceModelArtifactStatus InspectWhisperSmallEnglish(string? modelDirectory = null)
    {
        string dir = modelDirectory ?? ResolveModelSubdirectory(WhisperSmallEnglishModelId, WhisperSmallEnglishDirectory);
        var present = new List<string>();
        var missing = new List<string>();
        long totalBytes = 0;
        foreach (string file in WhisperFiles.Keys)
            CheckRequiredFile(dir, file, present, missing, ref totalBytes);
        return new(WhisperSmallEnglishModelId, "Whisper Small EN (int8)", dir, missing.Count == 0,
            totalBytes, present.AsReadOnly(), missing.AsReadOnly(), WhisperSmallEnglishUrl, "MIT");
    }

    private VoiceModelArtifactStatus InspectKokoro(string? modelDirectory = null)
    {
        string dir = modelDirectory ?? ResolveModelSubdirectory(KokoroModelId, "kokoro-en-v0_19");
        var present = new List<string>();
        var missing = new List<string>();
        long totalBytes = 0;

        string? model = FirstExistingFile(
            Path.Combine(dir, "model.int8.onnx"),
            Path.Combine(dir, "model.onnx"));
        if (model is not null)
        {
            present.Add(Path.GetFileName(model));
            totalBytes += new FileInfo(model).Length;
        }
        else
        {
            missing.Add("model.onnx");
        }

        CheckRequiredFile(dir, "voices.bin", present, missing, ref totalBytes);
        CheckRequiredFile(dir, "tokens.txt", present, missing, ref totalBytes);
        foreach (string file in KokoroPhonemeFiles)
            CheckRequiredFile(dir, Path.Combine("espeak-ng-data", file), present, missing, ref totalBytes);

        return new VoiceModelArtifactStatus(
            ModelId: KokoroModelId,
            DisplayName: "Kokoro-82M English TTS",
            DirectoryPath: dir,
            IsInstalled: missing.Count == 0,
            TotalBytes: totalBytes,
            PresentFiles: present.AsReadOnly(),
            MissingFiles: missing.AsReadOnly(),
            DownloadUrl: KokoroUrl,
            License: "Apache-2.0");
    }

    private VoiceModelArtifactStatus InspectKeywordSpotter(string? modelDirectory = null)
    {
        string dir = modelDirectory ?? ResolveModelSubdirectory(KeywordSpotterModelId, "sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01");
        var present = new List<string>();
        var missing = new List<string>();
        long totalBytes = 0;

        string? encoder = Directory.Exists(dir) ? FindSingleMatchingFile(dir, "encoder*.onnx") : null;
        string? decoder = Directory.Exists(dir) ? FindSingleMatchingFile(dir, "decoder*.onnx") : null;
        string? joiner = Directory.Exists(dir) ? FindSingleMatchingFile(dir, "joiner*.onnx") : null;

        if (encoder is not null) { present.Add(Path.GetFileName(encoder)); totalBytes += new FileInfo(encoder).Length; }
        else { missing.Add("encoder*.onnx"); }

        if (decoder is not null) { present.Add(Path.GetFileName(decoder)); totalBytes += new FileInfo(decoder).Length; }
        else { missing.Add("decoder*.onnx"); }

        if (joiner is not null) { present.Add(Path.GetFileName(joiner)); totalBytes += new FileInfo(joiner).Length; }
        else { missing.Add("joiner*.onnx"); }

        CheckRequiredFile(dir, "tokens.txt", present, missing, ref totalBytes);

        return new VoiceModelArtifactStatus(
            ModelId: KeywordSpotterModelId,
            DisplayName: "Zipformer Keyword Spotter (Wake Word)",
            DirectoryPath: dir,
            IsInstalled: missing.Count == 0,
            TotalBytes: totalBytes,
            PresentFiles: present.AsReadOnly(),
            MissingFiles: missing.AsReadOnly(),
            DownloadUrl: KeywordSpotterUrl,
            License: "Apache-2.0");
    }

    private string ResolveSenseVoiceDirectory()
    {
        string current = ResolveModelSubdirectory(SenseVoiceModelId, SenseVoiceDirectory);
        if (IsNonEmptyFile(Path.Combine(current, "tokens.txt")))
            return current;
        return ResolveModelSubdirectory(SenseVoiceModelId, LegacySenseVoiceDirectory);
    }

    private string ResolveModelSubdirectory(string primaryName, string upstreamArchiveDirName)
    {
        string primary = Path.Combine(RootDirectory, primaryName);
        if (Directory.Exists(primary))
        {
            string nested = Path.Combine(primary, upstreamArchiveDirName);
            if (Directory.Exists(nested))
                return nested;
            return primary;
        }

        string directUpstream = Path.Combine(RootDirectory, upstreamArchiveDirName);
        return Directory.Exists(directUpstream) ? directUpstream : primary;
    }

    private async Task DownloadFileAsync(
        string modelId,
        string url,
        string destinationPath,
        string? expectedSha256,
        IProgress<VoiceModelDownloadProgress>? progress,
        CancellationToken cancellation)
    {
        string tempPath = destinationPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using var download = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            download.CancelAfter(TimeSpan.FromMinutes(15));
            EntityTagHeaderValue? validator = null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await DownloadAttemptAsync().ConfigureAwait(false);
                    break;
                }
                catch (Exception error) when (attempt < 2 && !download.IsCancellationRequested && Retryable(error))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350 * (attempt + 1)), download.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                { throw new TimeoutException($"The download for '{modelId}' timed out."); }
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                await using var file = File.OpenRead(tempPath);
                string actualHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellation).ConfigureAwait(false));
                string normalizedExpected = expectedSha256.Trim().ToLowerInvariant();
                if (!string.Equals(actualHash, normalizedExpected, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"SHA-256 verification failed for '{modelId}': expected {normalizedExpected}, actual {actualHash}.");
                }
            }

            cancellation.ThrowIfCancellationRequested();
            File.Move(tempPath, destinationPath, overwrite: true);

            async Task DownloadAttemptAsync()
            {
                long offset = validator != null && File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (offset > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(offset, null);
                    request.Headers.IfRange = new RangeConditionHeaderValue(validator!);
                }
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(download.Token);
                readDeadline.CancelAfter(TimeSpan.FromSeconds(45));
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    readDeadline.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var range = response.Content.Headers.ContentRange;
                bool partial = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
                if (partial && (offset == 0 || range?.From != offset || range?.Length is not long length ||
                    range?.To != length - 1 || response.Headers.ETag != validator))
                {
                    validator = null;
                    throw new IOException("The server returned a different or incomplete byte range.");
                }
                if (!partial) offset = 0;
                validator = response.Headers.ETag is { IsWeak: false } tag ? tag : null;
                long? total = partial ? range!.Length : response.Content.Headers.ContentLength;
                const long maxBytes = 2L * 1024 * 1024 * 1024;
                if (total > maxBytes) throw new InvalidDataException("The voice model download exceeds the size limit.");
                progress?.Report(new(modelId, offset, total, null, partial ? "Resuming" : "Downloading"));
                await using var network = await response.Content.ReadAsStreamAsync(readDeadline.Token).ConfigureAwait(false);
                await using var file = new FileStream(tempPath, partial ? FileMode.Append : FileMode.Create, FileAccess.Write,
                    FileShare.None, 81920, useAsync: true);
                long received = offset, lastReported = offset;
                var buffer = new byte[81920];
                while (true)
                {
                    readDeadline.CancelAfter(TimeSpan.FromSeconds(45));
                    int read = await network.ReadAsync(buffer, readDeadline.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    received += read;
                    if (received > maxBytes || received > total) throw new InvalidDataException("The voice model exceeded its declared size.");
                    await file.WriteAsync(buffer.AsMemory(0, read), download.Token).ConfigureAwait(false);
                    if (received - lastReported < 256 * 1024 && received != total) continue;
                    progress?.Report(new(modelId, received, total, total > 0 ? (double)received / total : null, "Downloading"));
                    lastReported = received;
                }
                if (received == 0) throw new InvalidDataException($"Downloaded artifact for '{modelId}' is empty (0 bytes).");
                if (total.HasValue && received != total)
                    throw new IOException($"The download for '{modelId}' ended before all bytes arrived.");
            }
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static bool Retryable(Exception error) => error switch
    {
        HttpRequestException http => http.StatusCode == null || (int)http.StatusCode is 408 or 429 or >= 500,
        OperationCanceledException or IOException => true,
        _ => false
    };

    private async Task DownloadAndExtractTarBz2Async(
        string modelId,
        string url,
        string targetDirectory,
        string? expectedSha256,
        IProgress<VoiceModelDownloadProgress>? progress,
        CancellationToken cancellation)
    {
        string tempArchive = Path.Combine(RootDirectory, $"{modelId}.{Guid.NewGuid():N}.tar.bz2");
        string stagingDir = Path.Combine(RootDirectory, $".staging-{modelId}-{Guid.NewGuid():N}");

        try
        {
            await DownloadFileAsync(modelId, url, tempArchive, expectedSha256, progress, cancellation).ConfigureAwait(false);

            ValidateBZip2Header(tempArchive, modelId);

            long downloadedBytes = new FileInfo(tempArchive).Length;
            progress?.Report(new VoiceModelDownloadProgress(modelId, downloadedBytes, downloadedBytes, 1, "Extracting"));
            Directory.CreateDirectory(stagingDir);

            if (modelId == WhisperSmallEnglishModelId)
                await ExtractVerifiedWhisperAsync(tempArchive, stagingDir, cancellation).ConfigureAwait(false);
            else
                await ExtractTarBz2WithFallbackAsync(tempArchive, stagingDir, cancellation).ConfigureAwait(false);

            string[] extractedDirs = Directory.GetDirectories(stagingDir);
            string sourceRoot = extractedDirs.Length == 1 && Directory.GetFiles(stagingDir).Length == 0
                ? extractedDirs[0]
                : stagingDir;

            VoiceModelArtifactStatus staged = modelId switch
            {
                SenseVoiceModelId => InspectSenseVoice(sourceRoot),
                ParakeetModelId => InspectParakeet(sourceRoot),
                WhisperSmallEnglishModelId => InspectWhisperSmallEnglish(sourceRoot),
                KokoroModelId => InspectKokoro(sourceRoot),
                _ => InspectKeywordSpotter(sourceRoot)
            };
            if (!staged.IsInstalled)
                throw new InvalidDataException($"The {modelId} archive is missing {string.Join(", ", staged.MissingFiles)}.");

            cancellation.ThrowIfCancellationRequested();
            string backup = stagingDir + ".previous";
            if (Directory.Exists(targetDirectory))
                Directory.Move(targetDirectory, backup);
            try
            {
                Directory.Move(sourceRoot, targetDirectory);
            }
            catch
            {
                if (Directory.Exists(backup))
                    Directory.Move(backup, targetDirectory);
                throw;
            }
            TryDeleteDirectory(backup);
        }
        finally
        {
            TryDeleteFile(tempArchive);
            TryDeleteDirectory(stagingDir);
        }
    }

    private static async Task ExtractVerifiedWhisperAsync(string archivePath, string stagingDir, CancellationToken token)
    {
        await using var archive = File.OpenRead(archivePath);
        await using var bzip = new ManagedBZip2InputStream(archive);
        await using var tar = new TarReader(bzip);
        var copied = new HashSet<string>(StringComparer.Ordinal);
        while (await tar.GetNextEntryAsync(copyData: false, token).ConfigureAwait(false) is { } entry)
        {
            string name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
            string prefix = WhisperSmallEnglishDirectory + "/";
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string filename = name[prefix.Length..];
            if (!WhisperFiles.TryGetValue(filename, out var expected)) continue;
            if (!copied.Add(filename) || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                entry.Length != expected.Size || entry.DataStream == null)
                throw new InvalidDataException($"The Whisper archive contains an invalid {filename}.");
            await using var output = new FileStream(Path.Combine(stagingDir, filename), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true);
            await entry.DataStream.CopyToAsync(output, token).ConfigureAwait(false);
            output.Position = 0;
            string sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(output, token).ConfigureAwait(false));
            if (!string.Equals(sha256, expected.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"SHA-256 verification failed for {filename}.");
        }
    }

    private static void ValidateBZip2Header(string archivePath, string modelId)
    {
        Span<byte> magic = stackalloc byte[4];
        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        int read = fs.Read(magic);
        if (read < 4 || magic[0] != (byte)'B' || magic[1] != (byte)'Z' || magic[2] != (byte)'h' || magic[3] < (byte)'1' || magic[3] > (byte)'9')
        {
            throw new InvalidDataException(
                $"Downloaded archive for '{modelId}' does not have a valid BZip2 (.tar.bz2) header.");
        }
    }

    private static async Task ExtractTarBz2WithFallbackAsync(
        string archivePath,
        string stagingDir,
        CancellationToken cancellation)
    {
        Exception? tarExeFailure = null;
        string systemTar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");
        string tarExe = systemTar;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = tarExe,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-xjf");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(stagingDir);

            using var process = Process.Start(psi);
            if (process is not null)
            {
                Task<string> errorOutput = process.StandardError.ReadToEndAsync();
                Task standardOutput = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                try
                {
                    await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync().ConfigureAwait(false);
                    throw;
                }
                string stderr = await errorOutput.ConfigureAwait(false);
                await standardOutput.ConfigureAwait(false);
                if (process.ExitCode == 0)
                    return;

                tarExeFailure = new InvalidOperationException($"tar.exe exited with code {process.ExitCode}: {stderr}");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            tarExeFailure = ex;
        }

        // Managed fallback: decode BZip2 stream + System.Formats.Tar.TarReader with safe path containment.
        try
        {
            CleanDirectoryContents(stagingDir);
            await ExtractTarBz2ManagedAsync(archivePath, stagingDir, cancellation).ConfigureAwait(false);
        }
        catch (Exception managedEx) when (managedEx is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Failed to extract .tar.bz2 archive via tar.exe ({tarExeFailure?.Message ?? "unavailable"}) and managed fallback ({managedEx.Message}).",
                managedEx);
        }
    }

    internal static async Task ExtractTarBz2ManagedAsync(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellation = default)
    {
        string fullRoot = Path.GetFullPath(destinationDirectory);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
            fullRoot += Path.DirectorySeparatorChar;

        await using var fileStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var bzipStream = new ManagedBZip2InputStream(fileStream);
        await using var tarReader = new TarReader(bzipStream);

        while (await tarReader.GetNextEntryAsync(copyData: false, cancellation).ConfigureAwait(false) is { } entry)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.Name))
                continue;

            string relative = entry.Name.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            string targetPath = Path.GetFullPath(Path.Combine(fullRoot, relative));
            if (!targetPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Archive entry '{entry.Name}' escapes target directory.");

            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                string? parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                await using var outFile = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                if (entry.DataStream is not null)
                    await entry.DataStream.CopyToAsync(outFile, cancellation).ConfigureAwait(false);
            }
        }
    }

    private static void CleanDirectoryContents(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        foreach (string file in Directory.GetFiles(directory))
            TryDeleteFile(file);
        foreach (string dir in Directory.GetDirectories(directory))
            TryDeleteDirectory(dir);
    }

    private static void CheckRequiredFile(
        string dir,
        string fileName,
        List<string> present,
        List<string> missing,
        ref long totalBytes)
    {
        string path = Path.Combine(dir, fileName);
        if (IsNonEmptyFile(path))
        {
            present.Add(fileName);
            totalBytes += new FileInfo(path).Length;
        }
        else
        {
            missing.Add(fileName);
        }
    }

    private static string? FirstExistingFile(params string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            if (IsNonEmptyFile(candidate))
                return candidate;
        }

        return null;
    }

    private static string? FindSingleMatchingFile(string directory, string pattern)
    {
        if (!Directory.Exists(directory))
            return null;

        return Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly)
            .FirstOrDefault(IsNonEmptyFile);
    }

    private static bool IsNonEmptyFile(string path)
    {
        if (!File.Exists(path))
            return false;

        return new FileInfo(path).Length > 0;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temp download file.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp staging dir.
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        if (ownsHttpClient)
            httpClient.Dispose();
    }

    /// <summary>
    /// Pure managed BZip2 decompressor stream used as a fallback when <c>tar.exe</c> is unavailable.
    /// </summary>
    private sealed class ManagedBZip2InputStream : Stream
    {
        private const int MaxAlphaSize = 258;
        private const int MaxCodeLen = 23;
        private const int MaxGroups = 6;
        private const int GroupSize = 50;
        private const int MaxSelectors = 18002;

        private readonly Stream inner;
        private readonly bool[] inUse = new bool[256];
        private readonly byte[] seqToUnseq = new byte[256];
        private readonly byte[] mtf = new byte[256];
        private readonly int[] unzftab = new int[256];
        private readonly int[] cftab = new int[257];
        private readonly int[][] limit = CreateIntMatrix(MaxGroups, MaxCodeLen + 1);
        private readonly int[][] baseTable = CreateIntMatrix(MaxGroups, MaxCodeLen + 1);
        private readonly int[][] perm = CreateIntMatrix(MaxGroups, MaxAlphaSize);
        private readonly int[] minLens = new int[MaxGroups];
        private readonly byte[] selectors = new byte[MaxSelectors];
        private readonly int maxBlockSize;

        private uint[] tt = [];
        private ulong bitBuffer;
        private int bitCount;
        private bool endOfStream;

        private int blockRemaining;
        private int tPos;
        private int rleRepeat;
        private int rleLastByte = -1;
        private int rleSameCount;

        public ManagedBZip2InputStream(Stream stream)
        {
            inner = stream ?? throw new ArgumentNullException(nameof(stream));
            int b0 = inner.ReadByte();
            int b1 = inner.ReadByte();
            int b2 = inner.ReadByte();
            int b3 = inner.ReadByte();
            if (b0 != 'B' || b1 != 'Z' || b2 != 'h' || b3 < '1' || b3 > '9')
                throw new InvalidDataException("Invalid BZip2 stream header.");

            maxBlockSize = 100_000 * (b3 - '0');
            tt = new uint[maxBlockSize];
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (offset + count > buffer.Length)
                throw new ArgumentException("Buffer too small.");
            if (count == 0)
                return 0;

            int written = 0;
            while (written < count)
            {
                int b = ReadDecompressedByte();
                if (b < 0)
                    break;
                buffer[offset + written++] = (byte)b;
            }
            return written;
        }

        private int ReadDecompressedByte()
        {
            if (rleRepeat > 0)
            {
                rleRepeat--;
                return rleLastByte;
            }

            while (true)
            {
                if (blockRemaining <= 0)
                {
                    if (endOfStream || !LoadNextBlock())
                        return -1;
                }

                uint entry = tt[tPos];
                byte nextByte = (byte)(entry & 0xFF);
                tPos = (int)(entry >> 8);
                blockRemaining--;

                if (rleSameCount == 4)
                {
                    rleSameCount = 0;
                    if (nextByte > 0)
                    {
                        rleRepeat = nextByte - 1;
                        return rleLastByte;
                    }
                    continue;
                }

                if (nextByte == rleLastByte)
                    rleSameCount++;
                else
                {
                    rleLastByte = nextByte;
                    rleSameCount = 1;
                }

                return nextByte;
            }
        }

        private bool LoadNextBlock()
        {
            ulong magic = ((ulong)ReadBits(24) << 24) | (uint)ReadBits(24);
            if (magic == 0x177245385090UL)
            {
                _ = ReadBits(16);
                _ = ReadBits(16); // combined CRC
                endOfStream = true;
                return false;
            }

            if (magic != 0x314159265359UL)
                throw new InvalidDataException("Corrupt BZip2 block header magic.");

            _ = ReadBits(16);
            _ = ReadBits(16); // block CRC
            if (ReadBits(1) != 0)
                throw new NotSupportedException("Randomized BZip2 blocks are not supported.");

            int origPtr = ReadBits(24);
            if (origPtr < 0 || origPtr >= maxBlockSize)
                throw new InvalidDataException("Invalid BZip2 origPtr.");

            int inUse16 = ReadBits(16);
            Array.Clear(inUse);
            int nInUse = 0;
            for (int i = 0; i < 16; i++)
            {
                if ((inUse16 & (1 << (15 - i))) == 0)
                    continue;
                int mask = ReadBits(16);
                for (int j = 0; j < 16; j++)
                {
                    if ((mask & (1 << (15 - j))) != 0)
                    {
                        int sym = i * 16 + j;
                        inUse[sym] = true;
                        seqToUnseq[nInUse++] = (byte)sym;
                    }
                }
            }

            if (nInUse == 0)
                throw new InvalidDataException("BZip2 block has empty symbol map.");

            int alphaSize = nInUse + 2;
            int nGroups = ReadBits(3);
            int nSelectors = ReadBits(15);
            if (nGroups is < 2 or > MaxGroups || nSelectors <= 0 || nSelectors > MaxSelectors)
                throw new InvalidDataException("Invalid BZip2 Huffman group/selector count.");

            Span<byte> pos = stackalloc byte[MaxGroups];
            for (int i = 0; i < nGroups; i++)
                pos[i] = (byte)i;

            for (int i = 0; i < nSelectors; i++)
            {
                int j = 0;
                while (ReadBits(1) == 1)
                {
                    j++;
                    if (j >= nGroups)
                        throw new InvalidDataException("Invalid BZip2 selector index.");
                }
                byte tmp = pos[j];
                while (j > 0)
                {
                    pos[j] = pos[j - 1];
                    j--;
                }
                pos[0] = tmp;
                selectors[i] = tmp;
            }

            Span<byte> lengths = stackalloc byte[MaxAlphaSize];
            for (int t = 0; t < nGroups; t++)
            {
                int curr = ReadBits(5);
                for (int i = 0; i < alphaSize; i++)
                {
                    while (ReadBits(1) == 1)
                        curr += ReadBits(1) == 0 ? 1 : -1;
                    if (curr is < 1 or > 20)
                        throw new InvalidDataException("Invalid BZip2 Huffman code length.");
                    lengths[i] = (byte)curr;
                }
                BuildHuffmanTables(t, lengths, alphaSize);
            }

            for (int i = 0; i < 256; i++)
                mtf[i] = (byte)i;
            Array.Clear(unzftab);

            int eob = nInUse + 1;
            int lastBlockIdx = -1;
            int groupNo = -1;
            int groupPos = 0;
            int currentTable = 0;
            int runMultiplier = 1;
            int runAccum = 0;

            while (true)
            {
                if (groupPos == 0)
                {
                    groupNo++;
                    if (groupNo >= nSelectors)
                        throw new InvalidDataException("BZip2 selector overflow.");
                    currentTable = selectors[groupNo];
                    groupPos = GroupSize;
                }
                groupPos--;

                int sym = DecodeHuffmanSymbol(currentTable);
                if (sym is 0 or 1)
                {
                    runAccum += (sym == 0 ? 1 : 2) * runMultiplier;
                    runMultiplier <<= 1;
                    continue;
                }

                if (runAccum > 0)
                {
                    byte runVal = seqToUnseq[mtf[0]];
                    unzftab[runVal] += runAccum;
                    while (runAccum-- > 0)
                    {
                        if (++lastBlockIdx >= maxBlockSize)
                            throw new InvalidDataException("BZip2 block overflow.");
                        tt[lastBlockIdx] = runVal;
                    }
                    runAccum = 0;
                    runMultiplier = 1;
                }

                if (sym == eob)
                    break;

                int mtfIdx = sym - 1;
                byte mtfVal = mtf[mtfIdx];
                for (int k = mtfIdx; k > 0; k--)
                    mtf[k] = mtf[k - 1];
                mtf[0] = mtfVal;

                byte ch = seqToUnseq[mtfVal];
                unzftab[ch]++;
                if (++lastBlockIdx >= maxBlockSize)
                    throw new InvalidDataException("BZip2 block overflow.");
                tt[lastBlockIdx] = ch;
            }

            int blockLen = lastBlockIdx + 1;
            if (origPtr >= blockLen)
                throw new InvalidDataException("Invalid BZip2 origPtr beyond block length.");

            cftab[0] = 0;
            for (int i = 0; i < 256; i++)
                cftab[i + 1] = cftab[i] + unzftab[i];

            for (int i = 0; i < blockLen; i++)
            {
                byte ch = (byte)(tt[i] & 0xFF);
                tt[cftab[ch]++] |= (uint)(i << 8);
            }

            tPos = (int)(tt[origPtr] >> 8);
            blockRemaining = blockLen;
            rleLastByte = -1;
            rleSameCount = 0;
            rleRepeat = 0;
            return true;
        }

        private void BuildHuffmanTables(int group, ReadOnlySpan<byte> lengths, int alphaSize)
        {
            int minLen = 32;
            int maxLen = 0;
            for (int i = 0; i < alphaSize; i++)
            {
                if (lengths[i] < minLen) minLen = lengths[i];
                if (lengths[i] > maxLen) maxLen = lengths[i];
            }
            minLens[group] = minLen;

            int[] lim = limit[group];
            int[] bas = baseTable[group];
            int[] prm = perm[group];
            Array.Clear(lim);
            Array.Clear(bas);

            int pp = 0;
            for (int len = minLen; len <= maxLen; len++)
            {
                for (int i = 0; i < alphaSize; i++)
                {
                    if (lengths[i] == len)
                        prm[pp++] = i;
                }
            }

            for (int i = 0; i < alphaSize; i++)
                bas[lengths[i] + 1]++;
            for (int i = 1; i <= MaxCodeLen; i++)
                bas[i] += bas[i - 1];

            int vec = 0;
            for (int len = minLen; len <= maxLen; len++)
            {
                vec += bas[len + 1] - bas[len];
                lim[len] = vec - 1;
                vec <<= 1;
            }
            for (int len = minLen + 1; len <= maxLen; len++)
                bas[len] = ((lim[len - 1] + 1) << 1) - bas[len];
        }

        private int DecodeHuffmanSymbol(int group)
        {
            int len = minLens[group];
            int vec = ReadBits(len);
            int[] lim = limit[group];
            while (len <= 20 && vec > lim[len])
            {
                len++;
                vec = (vec << 1) | ReadBits(1);
            }
            if (len > 20)
                throw new InvalidDataException("Corrupt BZip2 Huffman code.");
            return perm[group][vec - baseTable[group][len]];
        }

        private int ReadBits(int count)
        {
            while (bitCount < count)
            {
                int next = inner.ReadByte();
                if (next < 0)
                    throw new EndOfStreamException("Unexpected end of BZip2 stream.");
                bitBuffer = (bitBuffer << 8) | (uint)next;
                bitCount += 8;
            }
            int shift = bitCount - count;
            int result = (int)((bitBuffer >> shift) & ((1UL << count) - 1UL));
            bitCount = shift;
            bitBuffer &= (1UL << shift) - 1UL;
            return result;
        }

        private static int[][] CreateIntMatrix(int rows, int cols)
        {
            var matrix = new int[rows][];
            for (int i = 0; i < rows; i++)
                matrix[i] = new int[cols];
            return matrix;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
