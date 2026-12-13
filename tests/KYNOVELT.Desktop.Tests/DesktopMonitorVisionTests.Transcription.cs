using System.Net;
using System.Net.Http;
using KYNOVELT.Core;
using KYNOVELT.Providers;

namespace KYNOVELT.Desktop.Tests;

public sealed partial class DesktopMonitorVisionTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK, "Open Microsoft Edge.")]
    [InlineData(HttpStatusCode.TooManyRequests, null)]
    public async Task OptionalAudioTranscriptionUsesThePinnedApiAndSupportsOfflineFallback(HttpStatusCode status, string? expected)
    {
        var config = ProviderConfiguration.From("OpenAI", "https://api.openai.com/v1", "text-fixture", 20, ApiProtocol.Responses);
        const string fakeKey = "offline-audio-fixture";
        using var credential = new SessionCredential(config, fakeKey);
        int calls = 0;
        using var client = new HttpClient(new TranscriptionHandler(async (request, token) =>
        {
            calls++;
            Assert.Equal(OpenAiAudioTranscription.Destination, request.RequestUri);
            Assert.Equal(fakeKey, request.Headers.Authorization?.Parameter);
            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            var model = Assert.Single(multipart, part => part.Headers.ContentDisposition?.Name?.Trim('"') == "model");
            Assert.Equal("gpt-transcribe", await model.ReadAsStringAsync(token));
            var file = Assert.Single(multipart, part => part.Headers.ContentDisposition?.Name?.Trim('"') == "file");
            Assert.Equal("audio/wav", file.Headers.ContentType?.MediaType);
            var prompt = Assert.Single(multipart, part => part.Headers.ContentDisposition?.Name?.Trim('"') == "prompt");
            Assert.Contains("Microsoft Edge", await prompt.ReadAsStringAsync(token));
            Assert.Contains("Test Name", await prompt.ReadAsStringAsync(token));
            return new HttpResponseMessage(status) { Content = new StringContent("""{"text":"Open Microsoft Edge."}""") };
        }));
        var audio = new EncodedAudio("audio/wav", KYNOVELT.Voice.PcmAudioUtilities.WrapWav(new byte[100]));

        Assert.Equal(expected, await OpenAiAudioTranscription.TranscribeAsync(client, config, credential, audio, CancellationToken.None, "Test Name"));
        Assert.Null(await OpenAiAudioTranscription.TranscribeAsync(client,
            config with { ApiBaseUrl = new Uri("https://example.invalid/v1") }, credential, audio, CancellationToken.None));
        Assert.Equal(1, calls);
    }

    private sealed class TranscriptionHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reply(request, cancellationToken);
    }
}
