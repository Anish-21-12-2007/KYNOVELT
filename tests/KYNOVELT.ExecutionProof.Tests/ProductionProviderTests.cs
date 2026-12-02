using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace KYNOVELT.Tests;

public sealed class ProductionProviderTests
{
    private static ProviderConfiguration Config() => new("custom", new Uri("https://provider.invalid/v1"),
        ApiProtocol.Responses, "configured-model", new(true, false, ["effort"]), TimeSpan.FromSeconds(5), new(Guid.NewGuid()));
    private static string Marker() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    private sealed class Handler(Func<HttpRequestMessage, Task<string>> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            => new(HttpStatusCode.OK) { Content = new StringContent(await reply(request)) };
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("path")]
    [InlineData("provider")]
    [InlineData("protocol")]
    [InlineData("reference")]
    [InlineData("model")]
    public void CredentialCannotBeRedirectedOrUsedUnderAnotherProfile(string field)
    {
        var config = Config();
        var secret = Marker();
        using var credential = new SessionCredential(config, secret);
        var swapped = field switch
        {
            "origin" => config with { ApiBaseUrl = new("https://another.invalid/v1") },
            "path" => config with { ApiBaseUrl = new("https://provider.invalid/other") },
            "provider" => config with { ProviderId = "different" },
            "protocol" => config with { Protocol = ApiProtocol.Gemini },
            "reference" => config with { Credential = new(Guid.NewGuid()) },
            _ => config with { Model = "different" }
        };
        var error = Assert.Throws<UnauthorizedAccessException>(() => new ProviderConnection(swapped, credential));
        Assert.DoesNotContain(secret, error.ToString());
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(config));
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(credential));
        Assert.DoesNotContain(secret, credential.ToString()!);
    }

    [Fact]
    public void DisposedCredentialAndUnsupportedProtocolFailClosed()
    {
        var config = Config();
        using var credential = new SessionCredential(config, Marker());
        Assert.Throws<ArgumentException>(() => new ProviderConnection(config with { Protocol = (ApiProtocol)99 }, credential));
        Assert.Throws<ArgumentException>(() => new ProviderConnection(config with { Capabilities = new(false, true, []) }, credential));
        credential.Dispose();
        Assert.Throws<ObjectDisposedException>(() => new ProviderConnection(config, credential));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TextOnlyCapabilityDropsToolsAndRejectsUnsolicitedCalls(bool unsolicited)
    {
        var config = Config();
        var marker = Marker();
        using var secret = new SessionCredential(config, marker);
        using var provider = new ProviderConnection(config, secret, new Handler(async request =>
        {
            Assert.Equal("/v1/responses", request.RequestUri!.AbsolutePath);
            Assert.True(request.Headers.Authorization!.Parameter == marker);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.False(doc.RootElement.TryGetProperty("tools", out _));
            Assert.False(doc.RootElement.TryGetProperty("reasoning", out _));
            return unsolicited
                ? """{"status":"completed","output":[{"type":"function_call","name":"file_create","call_id":"x","arguments":"{}"}]}"""
                : """{"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"hello"}]}]}""";
        }));
        if (unsolicited) await Assert.ThrowsAsync<ProviderFailure>(() => provider.RequestAsync("hi", default));
        else Assert.Equal(new Conversation("hello"), await provider.RequestAsync("hi", default));
    }
}
