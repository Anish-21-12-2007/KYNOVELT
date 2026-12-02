using System.Net;
using System.Text.Json;

namespace KYNOVELT.Tests;

public sealed class Task05ProviderTests
{
    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }

    private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json) };

    private static ProviderConfiguration Config(ProviderKind kind, string model)
    {
        var p = ProviderPreset.For(kind);
        return ProviderConfiguration.From(p.Name, p.BaseUrl, model, 10, p.Protocol);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnthropicNativeWireFormatAndReplies(bool useTool)
    {
        var config = Config(ProviderKind.Anthropic, "example-model") with { AnthropicMaxTokens = 2048 };
        var marker = Guid.NewGuid().ToString("N");
        using var credential = new SessionCredential(config, marker);
        using var connection = new ProviderConnection(config, credential, new Transport(async request =>
        {
            Assert.Equal("https://api.anthropic.com/v1/messages", request.RequestUri!.AbsoluteUri);
            Assert.True(request.Headers.GetValues("x-api-key").Single() == marker);
            Assert.Equal("2023-06-01", request.Headers.GetValues("anthropic-version").Single());
            Assert.Null(request.Headers.Authorization);
            var raw = await request.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(marker, raw);
            using var doc = JsonDocument.Parse(raw);
            var payload = doc.RootElement;
            Assert.Equal(2048, payload.GetProperty("max_tokens").GetInt32());
            Assert.Equal("hello", payload.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Equal("file_create", payload.GetProperty("tools")[0].GetProperty("name").GetString());
            Assert.True(payload.GetProperty("tools")[0].GetProperty("input_schema").TryGetProperty("properties", out _));
            return Reply(useTool
                ? """{"type":"message","role":"assistant","stop_reason":"tool_use","content":[{"type":"text","text":"I can propose a file."},{"type":"tool_use","id":"tool-id","name":"file_create","input":{"fileName":"sample.txt","content":"sample"}}]}"""
                : """{"type":"message","role":"assistant","stop_reason":"end_turn","content":[{"type":"thinking","thinking":"hidden"},{"type":"text","text":"one "},{"type":"text","text":"two"}]}""");
        }));
        var reply = await connection.RequestAsync("hello", default);
        if (useTool)
        {
            var call = Assert.IsType<ToolRequest>(reply);
            Assert.Equal("file.create", call.Name);
            Assert.Equal("tool-id", call.Id);
            Assert.Contains("sample.txt", call.Arguments);
        }
        else Assert.Equal(new Conversation("one two"), reply);
    }

    [Theory]
    [InlineData("max_tokens", false)]
    [InlineData("end_turn", true)]
    public async Task AnthropicRejectsIncompleteOrUnexpectedToolBlocks(string stop, bool function)
    {
        var config = Config(ProviderKind.Anthropic, "example-model");
        using var credential = new SessionCredential(config, Guid.NewGuid().ToString("N"));
        using var connection = new ProviderConnection(config, credential, new Transport(_ => Task.FromResult(Reply($$"""
            {"type":"message","role":"assistant","stop_reason":"{{stop}}","content":[{{(function
                ? """{"type":"tool_use","id":"one","name":"file_create","input":{}}"""
                : """{"type":"text","text":"incomplete"}""")}}]}
            """))));
        await Assert.ThrowsAsync<ProviderFailure>(() => connection.RequestAsync("hello", default));
    }

    [Fact]
    public async Task AnthropicSanitizesErrorsAndRejectsCredentialEchoInToolPayload()
    {
        var config = Config(ProviderKind.Anthropic, "example-model");
        var marker = Guid.NewGuid().ToString("N");
        using var credential = new SessionCredential(config, marker);
        int attempt = 0;
        using var connection = new ProviderConnection(config, credential, new Transport(_ => Task.FromResult(
            ++attempt == 1
            ? Reply($$$"""{"error":{"message":"{{{marker}}}","type":"authentication_error"}}""", HttpStatusCode.Unauthorized)
            : Reply($$$"""{"type":"message","role":"assistant","stop_reason":"tool_use","content":[{"type":"tool_use","id":"one","name":"file_create","input":{"fileName":"sample.txt","content":"{{{marker}}}"}}]}"""))));
        var first = await Assert.ThrowsAsync<ProviderFailure>(() => connection.RequestAsync("hello", default));
        Assert.Contains("401", first.Message);
        var second = await Assert.ThrowsAsync<ProviderFailure>(() => connection.RequestAsync("hello", default));
        Assert.DoesNotContain(marker, first.ToString());
        Assert.DoesNotContain(marker, second.ToString());
    }

    [Fact]
    public async Task CompatibleChatCompletionsAdapterRetainsTextOnlyCapability()
    {
        var config = ProviderConfiguration.From("Offline fixture", "https://fixture.invalid/api/v1",
            "example/text-model", 10, ApiProtocol.ChatCompletions) with { Capabilities = new(true, false, []) };
        using var credential = new SessionCredential(config, Guid.NewGuid().ToString("N"));
        using var connection = new ProviderConnection(config, credential, new Transport(async request =>
        {
            Assert.Equal("https://fixture.invalid/api/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("example/text-model", body.RootElement.GetProperty("model").GetString());
            Assert.False(body.RootElement.TryGetProperty("tools", out _));
            Assert.False(body.RootElement.TryGetProperty("reasoning", out _));
            return Reply("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"hello"}}]}""");
        }));
        Assert.Equal(new Conversation("hello"), await connection.RequestAsync("hello", default));
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI, "https://api.openai.com/v1/models")]
    [InlineData(ProviderKind.Gemini, "https://generativelanguage.googleapis.com/v1beta/models")]
    [InlineData(ProviderKind.Anthropic, "https://api.anthropic.com/v1/models")]
    public async Task CatalogUsesOfficialFixedRoutesAndConservativeCapabilities(ProviderKind kind, string endpoint)
    {
        Assert.Equal(endpoint, ModelCatalog.GetDestination(kind));
        var marker = Guid.NewGuid().ToString("N");
        var models = await ModelCatalog.ListAsync(kind, marker, 10, default, new Transport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(endpoint, request.RequestUri!.AbsoluteUri);
            Assert.DoesNotContain(marker, request.RequestUri.AbsoluteUri);
            string? attached = kind switch
            {
                ProviderKind.Anthropic => request.Headers.GetValues("x-api-key").Single(),
                ProviderKind.Gemini => request.Headers.GetValues("x-goog-api-key").Single(),
                _ => request.Headers.Authorization?.Scheme == "Bearer" ? request.Headers.Authorization.Parameter : null
            };
            Assert.True(marker == attached);
            return Task.FromResult(Reply(kind == ProviderKind.Gemini
                ? """{"models":[{"name":"models/sample","supportedGenerationMethods":["generateContent"]},{"name":"models/embedding","supportedGenerationMethods":["embedContent"]}]}"""
                : """{"data":[{"id":"sample","supported_parameters":["tools"],"support_apis":["responses","chat","unknown"]}]}"""));
        }));
        var model = Assert.Single(models);
        Assert.Equal("sample", model.Id);
        Assert.Null(model.NativeFunctions);
    }

    [Fact]
    public async Task GeminiThinkingControlRequiresDocumentedModelAndEndpoint()
    {
        var config = Config(ProviderKind.Gemini, "gemini-3.1-flash-lite") with { GeminiThinkingLevel = "LOW" };
        using var credential = new SessionCredential(config, Guid.NewGuid().ToString("N"));
        using var connection = new ProviderConnection(config, credential, new Transport(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("LOW", body.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig")
                .GetProperty("thinkingLevel").GetString());
            return Reply("""{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"text":"hello"}]}}]}""");
        }));
        Assert.Equal(new Conversation("hello"), await connection.RequestAsync("hello", default));
        Assert.Throws<ArgumentException>(() => _ = (config with { Model = "unknown" }).Destination);
        Assert.Throws<ArgumentException>(() => _ = (config with { ApiBaseUrl = new("https://example.invalid/v1") }).Destination);
    }
}
