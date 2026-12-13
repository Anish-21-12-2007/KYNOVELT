using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Providers;

public static class OpenAiAudioTranscription
{
    public static readonly Uri Destination = new("https://api.openai.com/v1/audio/transcriptions");
    private static readonly HttpClient Client = HttpProvider.CreateClient(64 * 1024);
    private const string Vocabulary = "Use the recorded words. Windows and developer terms include Microsoft Edge, Google Chrome, VS Code, " +
        "Visual Studio Code, Copilot, Lenovo Vantage, Windows PowerShell, PowerShell, Perplexity, Codex, Gemini, KYNOVELT, Escape, Alt+Tab, and Win+Shift+S.";

    public static bool IsSupported(ProviderConfiguration config) =>
        config.Protocol is ApiProtocol.Responses or ApiProtocol.ChatCompletions &&
        config.ApiBaseUrl.IsAbsoluteUri &&
        config.ApiBaseUrl.AbsoluteUri.TrimEnd('/') == "https://api.openai.com/v1";

    public static Task<string?> TranscribeAsync(ProviderConfiguration config, SessionCredential credential,
        EncodedAudio utterance, CancellationToken cancellation, string? terms = null) =>
        TranscribeAsync(Client, config, credential, utterance, cancellation, terms);

    internal static async Task<string?> TranscribeAsync(HttpClient client, ProviderConfiguration config,
        SessionCredential credential, EncodedAudio utterance, CancellationToken cancellation, string? terms = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!IsSupported(config) || utterance.MediaType != "audio/wav" ||
            utterance.Data.Length is < 44 or > 1024 * 1024)
            return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var body = new MultipartFormDataContent();
            var file = new ReadOnlyMemoryContent(utterance.Data);
            file.Headers.ContentType = new("audio/wav");
            body.Add(file, "file", "utterance.wav");
            body.Add(new StringContent("gpt-transcribe"), "model");
            body.Add(new StringContent(Vocabulary + (string.IsNullOrEmpty(terms) ? "" : " Names: " + terms[..Math.Min(terms.Length, 1200)])), "prompt");
            using var request = new HttpRequestMessage(HttpMethod.Post, Destination) { Content = body };
            HttpProvider.Authenticate(request, config.Protocol, credential.Resolve(config, config.Settings()));
            using var response = await client.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token).ConfigureAwait(false);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("text", out var text) &&
                text.ValueKind == JsonValueKind.String && text.GetString() is { Length: > 0 and <= 4000 } result &&
                !credential.MatchesContent(result) ? result : null;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or UnauthorizedAccessException or ObjectDisposedException)
        {
            cancellation.ThrowIfCancellationRequested();
            return null;
        }
    }
}
