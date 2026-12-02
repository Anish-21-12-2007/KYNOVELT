using System.Net;
using System.Text.Json;

namespace KYNOVELT.Tests;

public sealed class AgentProtocolTests
{
    private static readonly ToolSchema Tool = new("fixture.check", "fixture_check", "Check fixture.", """{"type":"object"}""");
    private sealed class Transport(Func<HttpRequestMessage, Task<string>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new(HttpStatusCode.OK) { Content = new StringContent(await respond(request)) };
    }

    [Theory]
    [InlineData(ApiProtocol.ChatCompletions)]
    [InlineData(ApiProtocol.Responses)]
    [InlineData(ApiProtocol.Gemini)]
    [InlineData(ApiProtocol.AnthropicMessages)]
    public async Task NativePairsRoundTripInOrderWithDynamicDeclarations(ApiProtocol protocol)
    {
        var secret = Guid.NewGuid().ToString("N");
        var config = ProviderConfiguration.From("Fixture", "https://provider.invalid/v1", "fixture-model", 10, protocol);
        using var credential = new SessionCredential(config, secret);
        var captured = new List<JsonElement>();
        using var provider = new ProviderConnection(config, credential, new Transport(async request =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(secret, body);
            using var document = JsonDocument.Parse(body);
            captured.Add(document.RootElement.Clone());
            return captured.Count == 1 ? Batch(protocol) : Final(protocol);
        }));
        var turn = new AgentRequest("current", [new(ConversationRole.User, "previous"), new(ConversationRole.Assistant, "reply")],
            [Tool], [], AgentLimits.Default.MaxContextBytes, AgentLimits.Default.MaxOutputBytes);
        var proposal = await provider.ContinueAsync(turn, default);
        Assert.Equal(2, proposal.Calls.Count);
        Assert.All(proposal.Calls, c => Assert.Equal(Tool.Name, c.Name));
        var first = new ToolFeedback("Verified", "None", "independent evidence", true, 4);
        var second = new ToolFeedback("Rejected", "Validation", "invalid argument", false, null);
        Assert.Equal("done", (await provider.ContinueAsync(turn with { Exchanges = [new(proposal, [first, second])] }, default)).Text);
        var initial = captured[0].GetRawText();
        Assert.Contains("fixture_check", initial);
        Assert.DoesNotContain("file_create", initial);
        Assert.Contains("previous", initial);
        Assert.Contains("current", initial);
        var wire = captured[1];
        switch (protocol)
        {
            case ApiProtocol.ChatCompletions:
                var chat = wire.GetProperty("messages");
                Assert.Equal("opaque", chat[4].GetProperty("reasoning_details")[0].GetProperty("data").GetString());
                Assert.Equal(2, chat[4].GetProperty("tool_calls").GetArrayLength());
                Assert.Equal("a", chat[5].GetProperty("tool_call_id").GetString());
                Assert.Equal("b", chat[6].GetProperty("tool_call_id").GetString());
                Assert.Contains("Rejected", chat[6].GetProperty("content").GetString());
                break;
            case ApiProtocol.Responses:
                var items = wire.GetProperty("input");
                Assert.False(wire.GetProperty("store").GetBoolean());
                Assert.False(wire.TryGetProperty("previous_response_id", out _));
                Assert.Equal("opaque", items[3].GetProperty("encrypted_content").GetString());
                Assert.Equal("function_call_output", items[6].GetProperty("type").GetString());
                Assert.Equal("a", items[6].GetProperty("call_id").GetString());
                Assert.Equal("b", items[7].GetProperty("call_id").GetString());
                Assert.Contains("Rejected", items[7].GetProperty("output").GetString());
                break;
            case ApiProtocol.Gemini:
                var contents = wire.GetProperty("contents");
                Assert.Equal("model", contents[1].GetProperty("role").GetString());
                Assert.Equal("opaque", contents[3].GetProperty("parts")[0].GetProperty("thoughtSignature").GetString());
                var parts = contents[4].GetProperty("parts");
                Assert.Equal("a", parts[0].GetProperty("functionResponse").GetProperty("id").GetString());
                var unnumbered = parts[1].GetProperty("functionResponse");
                Assert.False(unnumbered.TryGetProperty("id", out _));
                Assert.True(unnumbered.GetProperty("response").TryGetProperty("error", out _));
                break;
            case ApiProtocol.AnthropicMessages:
                var messages = wire.GetProperty("messages");
                Assert.Equal("opaque", messages[3].GetProperty("content")[0].GetProperty("signature").GetString());
                Assert.Equal("user", messages[4].GetProperty("role").GetString());
                var results = messages[4].GetProperty("content");
                Assert.Equal("tool_result", results[0].GetProperty("type").GetString());
                Assert.Equal("a", results[0].GetProperty("tool_use_id").GetString());
                Assert.Equal("b", results[1].GetProperty("tool_use_id").GetString());
                Assert.True(results[1].GetProperty("is_error").GetBoolean());
                break;
        }
    }

    [Fact]
    public async Task AuthenticationMaterialInOpaqueContinuationIsRejected()
    {
        var config = ProviderConfiguration.From("Fixture", "https://provider.invalid/v1", "model", 10, ApiProtocol.Responses);
        var marker = Guid.NewGuid().ToString("N");
        using var credential = new SessionCredential(config, marker);
        using var provider = new ProviderConnection(config, credential, new Transport(_ => Task.FromResult(
            Batch(ApiProtocol.Responses).Replace("opaque", marker, StringComparison.Ordinal))));
        var ex = await Assert.ThrowsAsync<ProviderFailure>(() => provider.ContinueAsync(
            new("test", [], [Tool], [], 8192, 8192), default));
        Assert.DoesNotContain(marker, ex.Message);
    }

    [Fact]
    public async Task PartialNativeResultBatchIsRejectedBeforeTransport()
    {
        var config = ProviderConfiguration.From("Fixture", "https://provider.invalid/v1", "model", 10, ApiProtocol.Responses);
        using var credential = new SessionCredential(config, Guid.NewGuid().ToString("N"));
        using var provider = new ProviderConnection(config, credential, new Transport(_ => throw new InvalidOperationException()));
        var reply = new AgentReply("", [new("one", Tool.Name, "{}")], JsonSerializer.SerializeToElement(Array.Empty<object>()));
        var error = await Assert.ThrowsAsync<ProviderFailure>(() => provider.ContinueAsync(
            new("test", [], [Tool], [new(reply, [])], 8192, 8192), default));
        Assert.Contains("complete result", error.Message);
    }

    private static string Batch(ApiProtocol protocol) => protocol switch
    {
        ApiProtocol.ChatCompletions => """{"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":null,"reasoning_details":[{"type":"reasoning.encrypted","data":"opaque"}],"tool_calls":[{"id":"a","type":"function","function":{"name":"fixture_check","arguments":"{}"}},{"id":"b","type":"function","function":{"name":"fixture_check","arguments":"{}"}}]}}]}""",
        ApiProtocol.Responses => """{"status":"completed","output":[{"type":"reasoning","id":"rs_demo","summary":[],"encrypted_content":"opaque"},{"type":"function_call","id":"fc_a","call_id":"a","name":"fixture_check","arguments":"{}"},{"type":"function_call","id":"fc_b","call_id":"b","name":"fixture_check","arguments":"{}"}]}""",
        ApiProtocol.Gemini => """{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"thoughtSignature":"opaque","functionCall":{"id":"a","name":"fixture_check","args":{}}},{"functionCall":{"name":"fixture_check","args":{"other":1}}}]}}]}""",
        _ => """{"type":"message","role":"assistant","stop_reason":"tool_use","content":[{"type":"thinking","thinking":"internal fixture","signature":"opaque"},{"type":"tool_use","id":"a","name":"fixture_check","input":{}},{"type":"tool_use","id":"b","name":"fixture_check","input":{}}]}"""
    };

    private static string Final(ApiProtocol protocol) => protocol switch
    {
        ApiProtocol.ChatCompletions => """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"done"}}]}""",
        ApiProtocol.Responses => """{"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}""",
        ApiProtocol.Gemini => """{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"text":"done"}]}}]}""",
        _ => """{"type":"message","role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"done"}]}"""
    };
}
