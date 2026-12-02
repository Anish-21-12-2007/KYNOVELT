using System.Net;
using System.Text.Json;
using KYNOVELT.Security;

namespace KYNOVELT.Tests;

public sealed class AgentRouterProviderTests
{
    private const string RequestId = "20261130153000123456789routerFixture";

    [Theory]
    [InlineData("https://agentrouter.org/v1", ApiProtocol.Responses, "/v1/responses")]
    [InlineData("https://agentrouter.org/v1", ApiProtocol.ChatCompletions, "/v1/chat/completions")]
    [InlineData("https://co.agentrouter.org/v1/", ApiProtocol.ChatCompletions, "/v1/chat/completions")]
    public async Task CheckUsesOnlyTheSelectedRouteModelAndBearerCredential(string baseUrl, ApiProtocol protocol, string path)
    {
        string key = Guid.NewGuid().ToString("N");
        var config = ProviderConfiguration.From("Custom provider", baseUrl, "gpt-6.2-sol", 5, protocol);
        using var credential = new SessionCredential(config, key);
        using var transport = new Fixture(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(config.ApiBaseUrl.Host, request.RequestUri!.Host);
            Assert.Equal(path, request.RequestUri.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.True(request.Headers.Authorization.Parameter == key);
            Assert.Empty(request.Headers.UserAgent);
            Assert.False(request.Headers.Contains("x-api-key"));
            string json = await request.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(key, json);
            using var document = JsonDocument.Parse(json);
            var body = document.RootElement;
            Assert.Equal("gpt-6.2-sol", body.GetProperty("model").GetString());
            Assert.False(body.TryGetProperty("tools", out _));
            if (protocol == ApiProtocol.Responses)
            {
                Assert.Equal("Reply with OK.", body.GetProperty("input").GetString());
                Assert.False(body.GetProperty("store").GetBoolean());
                return Reply(200, """{"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"OK"}]}]}""");
            }
            var message = Assert.Single(body.GetProperty("messages").EnumerateArray());
            Assert.Equal("user", message.GetProperty("role").GetString());
            Assert.Equal("Reply with OK.", message.GetProperty("content").GetString());
            return Reply(200, """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"OK"}}]}""");
        });
        using var connection = new ProviderConnection(config, credential, transport);
        await connection.CheckConnectionAsync(default);
        Assert.Equal(1, transport.Requests);
    }

    [Theory]
    [InlineData(401, "", "unauthorized_client_error", "rejected this client")]
    [InlineData(401, "invalid_api_key", "", "reported an invalid API key")]
    [InlineData(401, "insufficient_scope", "", "permission restriction")]
    [InlineData(401, "unknown", "", "unclassified authentication rejection")]
    [InlineData(401, "invalid_api_key", "unauthorized_client_error", "unclassified authentication rejection")]
    [InlineData(403, "model_not_found", "", "model is unavailable")]
    [InlineData(429, "insufficient_quota", "", "insufficient quota")]
    [InlineData(429, "rate_limit_exceeded", "", "reported a rate limit")]
    [InlineData(400, "unsupported_protocol", "", "rejected the API route or protocol")]
    public async Task ClassifiesAllowlistedErrorsWithoutExposingBodies(int status, string code, string type, string hint)
    {
        string key = Guid.NewGuid().ToString("N");
        var raw = JsonSerializer.Serialize(new { error = new { code, type, message = $"private-body {key}" } });
        using var transport = new Fixture(_ => Task.FromResult(Reply(status, raw, RequestId)));
        using var connection = Open(transport, key);
        var failure = await Assert.ThrowsAsync<ProviderFailure>(() => connection.CheckConnectionAsync(default));
        Assert.Contains($"HTTP {status}.", failure.Message);
        Assert.Contains(hint, failure.Message);
        Assert.Contains(RequestId, failure.Message);
        Assert.DoesNotContain("private-body", failure.ToString());
        Assert.DoesNotContain(key, failure.ToString());
        Assert.Equal(1, transport.Requests);
    }

    [Fact]
    public async Task PublicGatewayErrorTypeBesideNestedMessageIsRecognized()
    {
        const string marker = "private-provider-message";
        var body = JsonSerializer.Serialize(new
        {
            error = new { message = marker },
            message = "UNAUTHENTICATED",
            success = false,
            type = "unauthorized_client_error"
        });
        var config = ProviderConfiguration.From("Agent Router", "https://agentrouter.org/v1", "fixture-model", 5, ApiProtocol.ChatCompletions);
        using var credential = new SessionCredential(config, Guid.NewGuid().ToString("N"));
        using var transport = new Fixture(_ => Task.FromResult(Reply(401, body, RequestId)));
        using var connection = new ProviderConnection(config, credential, transport);
        var failure = await Assert.ThrowsAsync<ProviderFailure>(() => connection.CheckConnectionAsync(default));
        Assert.Contains("rejected this client", failure.Message);
        Assert.Contains(RequestId, failure.Message);
        Assert.DoesNotContain(marker, failure.Message);
        Assert.Equal(1, transport.Requests);
    }

    [Fact]
    public async Task ConflictingPublicGatewayErrorTypesRemainUnclassified()
    {
        using var transport = new Fixture(_ => Task.FromResult(Reply(401,
            """{"error":{"code":"invalid_api_key"},"type":"unauthorized_client_error"}""")));
        using var connection = Open(transport, Guid.NewGuid().ToString("N"));
        var failure = await Assert.ThrowsAsync<ProviderFailure>(() => connection.CheckConnectionAsync(default));
        Assert.Contains("unclassified authentication rejection", failure.Message);
    }

    [Fact]
    public async Task RecognizesExactGatewayInvalidKeyMessageWithoutRelayingIt()
    {
        using var transport = new Fixture(_ => Task.FromResult(Reply(401, """{"message":"Invalid API Key"}""")));
        using var connection = Open(transport, Guid.NewGuid().ToString("N"));
        var failure = await Assert.ThrowsAsync<ProviderFailure>(() => connection.CheckConnectionAsync(default));
        Assert.Contains("reported an invalid API key", failure.Message);
    }

    [Theory]
    [InlineData("invalid-format")]
    [InlineData("duplicate")]
    [InlineData("credential-echo")]
    [InlineData("objective")]
    public async Task OmitsUntrustedOrNonDiagnosticRequestIds(string scenario)
    {
        string key = scenario == "credential-echo" ? RequestId : Guid.NewGuid().ToString("N");
        using var transport = new Fixture(_ =>
        {
            var response = Reply(401, """{"error":{"type":"bad","type":"unauthorized_client_error"}}""",
                scenario == "invalid-format" ? "untrusted/header:value" : RequestId);
            if (scenario == "duplicate") response.Headers.Add("X-Oneapi-Request-Id", RequestId);
            return Task.FromResult(response);
        });
        using var connection = Open(transport, key);
        var failure = await Assert.ThrowsAsync<ProviderFailure>(() => scenario == "objective"
            ? connection.RequestAsync("Hello.", default) : connection.CheckConnectionAsync(default));
        Assert.Contains("unclassified authentication rejection", failure.Message);
        Assert.DoesNotContain("Request ID", failure.Message);
        Assert.DoesNotContain(RequestId, failure.Message);
        Assert.DoesNotContain("untrusted/header:value", failure.Message);
    }

    [Fact]
    public async Task NetworkFailureDoesNotLeakTransportDiagnosticsOrRetry()
    {
        const string detail = "private-transport-detail";
        using var transport = new Fixture(_ => throw new HttpRequestException(detail));
        using var connection = Open(transport, Guid.NewGuid().ToString("N"));
        var failure = await Assert.ThrowsAsync<ProviderFailure>(() => connection.CheckConnectionAsync(default));
        Assert.Equal(FailureKind.Network, failure.Kind);
        Assert.DoesNotContain(detail, failure.ToString());
        Assert.Equal(1, transport.Requests);
    }

    [Fact]
    public async Task ResponsesFixtureUsesAskMeAndVerifiesActualFileBytes()
    {
        using var workspace = Workspace.Create();
        var path = Path.Combine(workspace.Root, "router-check.txt");
        const string expected = "KYNOVELT Router check";
        var tool = new FileCreate(workspace, new FileVerifier());
        var authority = new UserAuthority([new ScopeGrant(tool.Schema.Name, workspace.Root)]);
        var review = new Review(request =>
        {
            Assert.Equal("file.create", request.Action.Tool);
            Assert.Equal(path, request.Action.Details.Target);
            Assert.Contains(expected, request.Action.Details.Payload);
            Assert.False(File.Exists(path));
            return authority.Approve(request);
        });
        using var task = new ExecutionTask(new RegisteredTools((tool.Schema, () => tool)), authority.Policy, review, ExecutionTask.AgentBudget);
        using var transport = new Fixture(async request =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var input = document.RootElement.GetProperty("input");
            if (input.GetArrayLength() == 1)
            {
                Assert.Equal("file_create", document.RootElement.GetProperty("tools")[0].GetProperty("name").GetString());
                return Reply(200, """{"status":"completed","output":[{"type":"function_call","name":"file_create","call_id":"synthetic-call","arguments":"{\"fileName\":\"router-check.txt\",\"content\":\"KYNOVELT Router check\"}"}]}""");
            }
            var output = input.EnumerateArray().Last();
            Assert.Equal("function_call_output", output.GetProperty("type").GetString());
            Assert.Equal("synthetic-call", output.GetProperty("call_id").GetString());
            Assert.Equal(expected, await File.ReadAllTextAsync(path));
            return Reply(200, """{"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Verified synthetic file."}]}]}""");
        });
        using var connection = Open(transport, Guid.NewGuid().ToString("N"));
        try
        {
            var result = await task.RunAgentAsync(new("Create the synthetic router check file."), connection, [], true,
                TimeSpan.FromSeconds(5), AgentLimits.Default, default);
            Assert.Equal(ExecutionStatus.Verified, result.Status);
            Assert.IsType<FileReadbackEvidence>(Assert.Single(result.Actions).Result.Evidence);
            Assert.Equal(expected, await File.ReadAllTextAsync(path));
            Assert.Equal(1, review.Count);
            Assert.Equal(2, transport.Requests);
        }
        finally { workspace.Dispose(); TestDirectory.Remove(workspace.Root); }
    }

    [Theory]
    [InlineData("https://agentrouter.org")]
    [InlineData("https://agentrouter.org/v1/responses")]
    [InlineData("https://co.agentrouter.org/v1/chat/completions/")]
    public void KnownGatewayRequiresTheBaseInsteadOfFullRoute(string url)
    {
        var failure = Assert.Throws<ArgumentException>(() => ProviderConfiguration.From("Agent Router", url, "example", 5, ApiProtocol.Responses));
        Assert.Contains("base URL ending in /v1", failure.Message);
    }

    private static ProviderConnection Open(Fixture transport, string key)
    {
        var config = ProviderConfiguration.From("Agent Router", "https://agentrouter.org/v1", "example", 5, ApiProtocol.Responses);
        using var credential = new SessionCredential(config, key);
        return new ProviderConnection(config, credential, transport);
    }

    private static HttpResponseMessage Reply(int status, string json, string? requestId = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json) };
        if (requestId != null) response.Headers.Add("X-Oneapi-Request-Id", requestId);
        return response;
    }

    private sealed class Fixture(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return send(request);
        }
    }

    private sealed class Review(Func<ApprovalRequest, ApprovalResponse?> approve) : IApprovalChannel
    {
        public int Count { get; private set; }
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            Count++;
            return Task.FromResult(approve(request));
        }
    }
}
