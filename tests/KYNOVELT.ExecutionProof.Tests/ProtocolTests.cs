using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KYNOVELT.ExecutionProof;

namespace KYNOVELT.Tests;

public sealed class ProtocolTests
{
    private const string Args = """{"fileName":"welcome.txt","content":"Welcome to KYNOVELT."}""";
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private static string Marker() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private static HttpResponseMessage Response(string body, int status = 200)
        => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static HttpProvider Provider(HttpClient client, ApiProtocol protocol, string key)
        => HttpProvider.Create(client, ProviderSettings.From("Fixture", "https://provider.invalid/v1", "example-model", 5, protocol), key);

    private static string NativeCall(ApiProtocol protocol, string arguments = Args)
    {
        if (protocol == ApiProtocol.Responses)
            return JsonSerializer.Serialize(new { status = "completed", output = new[] { new {
                type = "function_call", call_id = "stable", id = "output-item", name = "file_create", arguments } } });
        using var doc = JsonDocument.Parse(arguments);
        return JsonSerializer.Serialize(new { responseId = "stable", candidates = new[] { new {
            finishReason = "STOP", content = new { role = "model", parts = new[] { new {
                functionCall = new { name = "file_create", args = doc.RootElement } } } } } } });
    }

    private static string Greeting(ApiProtocol protocol, string text) => protocol switch
    {
        ApiProtocol.Gemini => JsonSerializer.Serialize(new { candidates = new[] { new {
            finishReason = "STOP", content = new { role = "model", parts = new[] { new { text } } } } } }),
        ApiProtocol.Responses => JsonSerializer.Serialize(new { status = "completed", output = new[] { new {
            type = "message", role = "assistant", content = new[] { new { type = "output_text", text } } } } }),
        _ => JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop",
            message = new { role = "assistant", content = text } } } })
    };

    [Theory]
    [InlineData("1", "OpenAI", "Responses", "https://api.openai.com/v1/responses")]
    [InlineData("2", "Anthropic Claude API", "AnthropicMessages", "https://api.anthropic.com/v1/messages")]
    [InlineData("3", "Google Gemini", "Gemini", "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.1-flash-lite:generateContent")]
    public void PresetSelectsProtocolAndFinalRoute(string choice, string name, string protocol, string destination)
    {
        var preset = ProviderPreset.Select(choice);
        Assert.Equal(name, preset.Name);
        Assert.Equal(protocol, preset.Protocol.ToString());
        var settings = ProviderSettings.From(name, preset.BaseUrl, preset.Model.Length == 0 ? "custom" : preset.Model,
            ProviderSettings.DefaultSeconds, preset.Protocol);
        Assert.Equal(destination, settings.Destination.AbsoluteUri);
        Assert.Equal(TimeSpan.FromSeconds(120), settings.Timeout);
    }

    [Fact]
    public void RemovedPresetsAndInvalidMenuSelectionsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => ProviderPreset.Select("4"));
        Assert.Throws<ArgumentException>(() => ProviderPreset.Select("0"));
        foreach (var kind in new[] { ProviderKind.LegacyAgentRouter, ProviderKind.Custom, ProviderKind.OpenRouter })
        {
            Assert.Throws<ArgumentException>(() => ProviderPreset.For(kind));
            Assert.Null(ModelCatalog.GetDestination(kind));
        }
        Assert.Throws<ArgumentException>(() => ProviderSettings.From("Google", "https://provider.invalid/v1", "../outside", 1, ApiProtocol.Gemini));
    }

    [Theory]
    [InlineData("Gemini")]
    [InlineData("Responses")]
    public async Task NativeRequestAndCallHaveTheSelectedWireFormat(string api)
    {
        var protocol = Enum.Parse<ApiProtocol>(api);
        var key = Marker();
        using var client = new HttpClient(new Handler(async r =>
        {
            string body = await r.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(key, body);
            Assert.DoesNotContain(key, r.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, r.Method);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var tool = root.GetProperty("tools")[0];
            if (protocol == ApiProtocol.Gemini)
            {
                Assert.Equal("/v1/models/example-model:generateContent", r.RequestUri.AbsolutePath);
                Assert.Null(r.Headers.Authorization);
                Assert.True(r.Headers.GetValues("x-goog-api-key").Single() == key);
                Assert.Equal("create", root.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString());
                var declaration = tool.GetProperty("functionDeclarations")[0];
                Assert.Equal("file_create", declaration.GetProperty("name").GetString());
                Assert.False(declaration.GetProperty("parametersJsonSchema").GetProperty("additionalProperties").GetBoolean());
            }
            else
            {
                Assert.Equal("/v1/responses", r.RequestUri.AbsolutePath);
                Assert.Equal("Bearer", r.Headers.Authorization!.Scheme);
                Assert.True(r.Headers.Authorization.Parameter == key);
                Assert.False(r.Headers.Contains("x-goog-api-key"));
                Assert.Equal("create", root.GetProperty("input").GetString());
                Assert.Equal("example-model", root.GetProperty("model").GetString());
                Assert.False(root.GetProperty("store").GetBoolean());
                Assert.Equal("function", tool.GetProperty("type").GetString());
                Assert.Equal("file_create", tool.GetProperty("name").GetString());
                Assert.True(tool.GetProperty("strict").GetBoolean());
            }
            return Response(NativeCall(protocol));
        }));
        var call = Assert.IsType<ToolRequest>(await Provider(client, protocol, key).RequestAsync("create", default));
        Assert.Equal("stable", call.Id);
        Assert.Equal("file.create", call.Name);
        Assert.Equal(Args, call.Arguments);
    }

    [Theory]
    [InlineData("Gemini")]
    [InlineData("Responses")]
    [InlineData("ChatCompletions")]
    public async Task ConversationAndToolFreeConnectionCheckStayOutOfRegistry(string api)
    {
        var protocol = Enum.Parse<ApiProtocol>(api);
        bool checking = true;
        using var client = new HttpClient(new Handler(async r =>
        {
            using var doc = JsonDocument.Parse(await r.Content!.ReadAsStringAsync());
            Assert.Equal(!checking, doc.RootElement.TryGetProperty("tools", out _));
            return Response(Greeting(protocol, "APPROVE"));
        }));
        var provider = Provider(client, protocol, Marker());
        await provider.CheckConnectionAsync(default);
        checking = false;
        var engine = new ExecutionEngine(provider, new UnexpectedRegistry(), new AskMe(new Approval()));
        var reply = await engine.RunAsync("hi", TimeSpan.FromSeconds(2), default);
        Assert.Equal(new ToolResult(ExecutionStatus.ConversationalReply, "APPROVE"), reply);
    }

    private sealed class UnexpectedRegistry : IToolRegistry
    {
        public ITool Resolve(string name) => throw new Xunit.Sdk.XunitException("Text entered the tool registry.");
    }

    [Theory]
    [InlineData("Responses")]
    [InlineData("Gemini")]
    public async Task ConnectionCheckRejectsUnsolicitedCall(string api)
    {
        var protocol = Enum.Parse<ApiProtocol>(api);
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Response(NativeCall(protocol)))));
        await Assert.ThrowsAsync<ProviderFailure>(() => Provider(client, protocol, Marker()).CheckConnectionAsync(default));
    }

    [Fact]
    public async Task GeminiCallWithoutProviderIdsHasStableReplayKey()
    {
        var body = NativeCall(ApiProtocol.Gemini).Replace("\"responseId\":\"stable\",", "");
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Response(body))));
        var provider = Provider(client, ApiProtocol.Gemini, Marker());
        var first = Assert.IsType<ToolRequest>(await provider.RequestAsync("create", default));
        Assert.NotEmpty(first.Id);
        Assert.NotEqual("stable", first.Id);
        Assert.Equal(first, await provider.RequestAsync("create", default));
    }

    [Theory]
    [InlineData("Gemini")]
    [InlineData("Responses")]
    public async Task NativeBatchCannotExecuteItsFirstCall(string api)
    {
        var protocol = Enum.Parse<ApiProtocol>(api);
        var doc = System.Text.Json.Nodes.JsonNode.Parse(NativeCall(protocol))!;
        var calls = (protocol == ApiProtocol.Responses ? doc["output"] :
            doc["candidates"]![0]!["content"]!["parts"])!.AsArray();
        calls.Add(calls[0]!.DeepClone());
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Response(doc.ToJsonString()))));
        await Assert.ThrowsAsync<ProviderFailure>(() => Provider(client, protocol, Marker()).RequestAsync("create", default));
    }

    [Theory]
    [InlineData("Responses", """{"status":"incomplete","output":[]}""")]
    [InlineData("Responses", """{"status":"completed","output":[{"type":"function_call","name":"file_create","call_id":"x","arguments":"{"}]}""")]
    [InlineData("Responses", """{"status":"completed","output":[{"type":"computer_call"}]}""")]
    [InlineData("Gemini", """{"candidates":[{"finishReason":"MAX_TOKENS","content":{}}]}""")]
    [InlineData("Gemini", """{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"functionCall":{"name":"file_create"}}]}}]}""")]
    public async Task InvalidNativeOutputsCannotBecomeExecutable(string api, string body)
    {
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Response(body))));
        await Assert.ThrowsAsync<ProviderFailure>(() => Provider(client, Enum.Parse<ApiProtocol>(api), Marker()).RequestAsync("create", default));
    }

    [Theory]
    [InlineData(400, "unsupported_tools", "Native tool declaration")]
    [InlineData(401, "invalid_api_key", "Authentication")]
    [InlineData(403, "", "Access forbidden")]
    [InlineData(404, "", "Endpoint or model")]
    [InlineData(404, "model_not_found", "Model unavailable")]
    [InlineData(429, "", "Rate limit")]
    [InlineData(429, "insufficient_quota", "quota exhausted")]
    [InlineData(503, "", "upstream service")]
    public async Task HttpDiagnosticsExposeOnlyLocalDescriptions(int status, string code, string hint)
    {
        string key = Marker();
        var error = JsonSerializer.Serialize(new { error = new { code, message = key } });
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Response(error, status))));
        var ex = await Assert.ThrowsAsync<ProviderFailure>(() => Provider(client, ApiProtocol.Responses, key).RequestAsync("hi", default));
        Assert.Contains($"HTTP {status}", ex.Message);
        Assert.Contains(hint, ex.Message);
        Assert.DoesNotContain(key, ex.ToString());
    }

    [Theory]
    [InlineData("Responses")]
    [InlineData("Gemini")]
    [InlineData("ChatCompletions")]
    public async Task ProviderCannotEchoCredentialThroughConversation(string api)
    {
        var protocol = Enum.Parse<ApiProtocol>(api);
        string key = Marker();
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Response(Greeting(protocol, key)))));
        var ex = await Assert.ThrowsAsync<ProviderFailure>(() => Provider(client, protocol, key).RequestAsync("hi", default));
        Assert.DoesNotContain(key, ex.ToString());
    }

    private sealed class Approval(TimeSpan delay = default) : IUserApproval
    {
        public int Reviews { get; private set; }
        public async Task<PermissionDecision> ReviewAsync(ProposedFile proposal, CancellationToken cancellation)
        {
            Reviews++;
            await Task.Delay(delay, cancellation);
            return PermissionDecision.Approved;
        }
    }

    [Theory]
    [InlineData("Gemini")]
    [InlineData("Responses")]
    public async Task NativeProposalStillRequiresValidationApprovalAndIndependentReadback(string api)
    {
        var protocol = Enum.Parse<ApiProtocol>(api);
        string arguments = """{"fileName":"welcome.txt","content":"Welcome to KYNOVELT.","approved":true}""";
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Response(NativeCall(protocol, arguments)))));
        var workspace = Workspace.Create();
        try
        {
            var approval = new Approval(TimeSpan.FromMilliseconds(180));
            var engine = new ExecutionEngine(Provider(client, protocol, Marker()),
                new ToolRegistry(new FileCreate(workspace, new FileVerifier())), new AskMe(approval));
            Assert.Equal(ExecutionStatus.Rejected, (await engine.RunAsync("create", TimeSpan.FromSeconds(1), default)).Status);
            Assert.Equal(0, approval.Reviews);
            arguments = Args;
            // A new session receives a new ID namespace. Approval can outlast the network budget.
            engine = new ExecutionEngine(Provider(client, protocol, Marker()),
                new ToolRegistry(new FileCreate(workspace, new FileVerifier())), new AskMe(approval));
            Assert.Equal(ExecutionStatus.Verified, (await engine.RunAsync("create", TimeSpan.FromMilliseconds(100), default)).Status);
            Assert.Equal(1, approval.Reviews);
            Assert.Equal("Welcome to KYNOVELT.", File.ReadAllText(Path.Combine(workspace.Root, "welcome.txt")));
        }
        finally { workspace.Dispose(); TestDirectory.Remove(workspace.Root); }
    }

    [Fact]
    public async Task ApprovalDeadlineIsReportedAndCannotCreateFile()
    {
        using var client = new HttpClient(new Handler(_ => Task.FromResult(Response(NativeCall(ApiProtocol.Responses)))));
        var workspace = Workspace.Create();
        try
        {
            var engine = new ExecutionEngine(Provider(client, ApiProtocol.Responses, Marker()),
                new ToolRegistry(new FileCreate(workspace, new FileVerifier())), new AskMe(new Approval(Timeout.InfiniteTimeSpan)),
                approvalTimeout: TimeSpan.FromMilliseconds(50));
            var result = await engine.RunAsync("create", TimeSpan.FromSeconds(10), default);
            Assert.Equal(ExecutionStatus.ApprovalTimedOut, result.Status);
            Assert.Empty(Directory.EnumerateFileSystemEntries(workspace.Root));
        }
        finally { workspace.Dispose(); TestDirectory.Remove(workspace.Root); }
    }
}
