using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KYNOVELT.ExecutionProof;

namespace KYNOVELT.Tests;

public sealed class ProviderTests
{
    private static ProviderSettings Settings => ProviderSettings.From("Test", "https://provider.invalid/compatible/v1/", "chosen-model", 5);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            => send(request, cancellation);
    }

    private static string Completion(string args, string name = "file_create", string finish = "tool_calls") =>
        JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = finish, message = new
        {
            role = "assistant", tool_calls = new[] { new { id = "request-1", type = "function", function = new { name, arguments = args } } }
        } } } });

    private static HttpResponseMessage Response(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string TransientMarker() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    [Fact]
    public async Task WireRequestUsesNativeToolsAndOnlyConfiguredDestination()
    {
        string marker = TransientMarker();
        const string instruction = "Please create notes.txt";
        const string arguments = """{"fileName":"notes.txt","content":"from the provider"}""";
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://provider.invalid/compatible/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.True(request.Headers.Authorization.Parameter == marker);
            string payload = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain(marker, payload);
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            Assert.Equal(3, root.GetPropertyCount());
            Assert.Equal("chosen-model", root.GetProperty("model").GetString());
            Assert.Equal(2, root.GetProperty("messages").GetArrayLength());
            Assert.Equal(instruction, root.GetProperty("messages")[1].GetProperty("content").GetString());
            var function = root.GetProperty("tools")[0].GetProperty("function");
            Assert.Equal("file_create", function.GetProperty("name").GetString());
            Assert.False(function.GetProperty("parameters").GetProperty("additionalProperties").GetBoolean());
            return Response(Completion(arguments));
        }));
        var call = await new ChatCompletions(client, Settings, marker).RequestAsync(instruction, default);
        Assert.Equal(new ToolRequest("request-1", "file.create", arguments), call);
    }

    [Theory]
    [InlineData("http://provider.invalid/v1")]
    [InlineData("file:///C:/workspace")]
    [InlineData("https://user@provider.invalid/v1")]
    [InlineData("https://provider.invalid/v1?token=query")]
    [InlineData("https://provider.invalid/v1#fragment")]
    public void UnsafeBaseUrlsRejected(string url)
        => Assert.Throws<ArgumentException>(() => ProviderSettings.From("name", url, "model", 30));

    [Theory]
    [InlineData(0)]
    [InlineData(121)]
    public void TimeoutMustBeBounded(int seconds)
        => Assert.Throws<ArgumentException>(() => ProviderSettings.From("name", "https://provider.invalid", "model", seconds));

    [Theory]
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":"APPROVE"}}]}""")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","tool_calls":[]}}]}""")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","tool_calls":[{},{}]}}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"length","message":{}}]}""")]
    [InlineData("""{"choices":[],"choices":[]}""")]
    [InlineData("<html>error</html>")]
    public async Task TextOnlyMalformedOrAmbiguousRepliesCannotTriggerTools(string body)
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Response(body))));
        await Assert.ThrowsAsync<ProviderFailure>(() => new ChatCompletions(client, Settings, TransientMarker()).RequestAsync("create", default));
    }

    [Fact]
    public async Task UnknownWireNameRejectedEvenWhenItMatchesInternalSpelling()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Response(Completion("{}", "file.create")))));
        await Assert.ThrowsAsync<RejectedRequest>(() => new ChatCompletions(client, Settings, TransientMarker()).RequestAsync("create", default));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(307)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(422)]
    [InlineData(500)]
    public async Task ErrorBodyReasonPhraseAndRedirectAreNeverReported(int status)
    {
        string marker = TransientMarker();
        int sends = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            sends++;
            var response = Response(marker, (HttpStatusCode)status);
            response.ReasonPhrase = marker;
            response.Headers.Location = new Uri("https://elsewhere.invalid/" + marker);
            return Task.FromResult(response);
        }));
        var failure = await Assert.ThrowsAsync<ProviderFailure>(() => new ChatCompletions(client, Settings, marker).RequestAsync("create", default));
        Assert.DoesNotContain(marker, failure.ToString());
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task TransportExceptionAndEchoedSecretCannotReachOutput()
    {
        string marker = TransientMarker();
        using var broken = new HttpClient(new Handler((_, _) => throw new HttpRequestException(marker)));
        var error = await Assert.ThrowsAsync<ProviderFailure>(() => new ChatCompletions(broken, Settings, marker).RequestAsync("create", default));
        Assert.DoesNotContain(marker, error.ToString());

        string args = JsonSerializer.Serialize(new { fileName = "new.txt", content = marker });
        using var echo = new HttpClient(new Handler((_, _) => Task.FromResult(Response(Completion(args)))));
        var blocked = await Assert.ThrowsAsync<ProviderFailure>(() => new ChatCompletions(echo, Settings, marker).RequestAsync("create", default));
        Assert.DoesNotContain(marker, blocked.ToString());
    }

    [Fact]
    public async Task AdapterPropagatesCancellationIntoTransport()
    {
        using var client = new HttpClient(new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Response("");
        }));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ChatCompletions(client, Settings, TransientMarker()).RequestAsync("create", stop.Token));
    }
}
