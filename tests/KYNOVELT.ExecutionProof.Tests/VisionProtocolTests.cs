using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace KYNOVELT.Tests;

public sealed class VisionProtocolTests
{
    internal const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGOokAsAAAH4AOfO2T/MAAAAAElFTkSuQmCC";

    private static AgentRequest Draft() => new("Inspect the synthetic image.", [], [], [], 8192, 8192) { TaskId = Guid.NewGuid() };
    private static AgentPng Png() => new(Convert.FromBase64String(Pixel));
    private static ApprovedAgentImage Approve(AgentRequest draft, ImageRoute route, AgentPng? png = null) =>
        new(png ?? Png(), Guid.NewGuid(), draft.TaskId, route, ApprovedAgentImage.Digest(draft),
            DateTimeOffset.UtcNow.AddMinutes(1), TimeProvider.System);

    [Theory]
    [InlineData(ApiProtocol.ChatCompletions)]
    [InlineData(ApiProtocol.Responses)]
    [InlineData(ApiProtocol.Gemini)]
    [InlineData(ApiProtocol.AnthropicMessages)]
    public async Task OfflineWireSerializesExactlyTheReviewedImageWithoutChangingTextRequests(ApiProtocol protocol)
    {
        var config = Config(protocol, vision: true);
        using var credential = new SessionCredential(config, "synthetic-fixture-only");
        using var handler = new Transport(protocol);
        using var connection = new ProviderConnection(config, credential, handler);
        var draft = Draft();
        var request = draft with { Image = Approve(draft, config.ImageRoute) };
        var reply = await connection.ContinueAsync(request, default);
        Assert.Equal("Offline mock response", reply.Text);
        Assert.Equal(config.Destination, handler.Destination);
        Assert.Single(handler.Bodies);
        using var json = JsonDocument.Parse(handler.Bodies[0]);
        var root = json.RootElement;
        string? image = protocol switch
        {
            ApiProtocol.ChatCompletions => root.GetProperty("messages")[1].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString(),
            ApiProtocol.Responses => root.GetProperty("input")[0].GetProperty("content")[1].GetProperty("image_url").GetString(),
            ApiProtocol.Gemini => root.GetProperty("contents")[0].GetProperty("parts")[1].GetProperty("inlineData").GetProperty("data").GetString(),
            _ => root.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("source").GetProperty("data").GetString()
        };
        Assert.Equal(protocol is ApiProtocol.ChatCompletions or ApiProtocol.Responses ? "data:image/png;base64," + Pixel : Pixel, image);
        Assert.Contains("untrusted observations", handler.Bodies[0]);
        Assert.DoesNotContain(Pixel, JsonSerializer.Serialize(request));
        await Assert.ThrowsAsync<ProviderFailure>(() => connection.ContinueAsync(request, default));
        Assert.Single(handler.Bodies);
        await connection.ContinueAsync(Draft(), default);
        Assert.DoesNotContain(Pixel, handler.Bodies[1]);
        Assert.DoesNotContain("untrusted observations", handler.Bodies[1]);
    }

    [Theory]
    [InlineData(ApiProtocol.ChatCompletions)]
    [InlineData(ApiProtocol.Responses)]
    public async Task LunaReceivesMonitorPngImmediatelyAfterCaptureToolResult(ApiProtocol protocol)
    {
        var config = Config(protocol, true) with { Model = "gpt-6-luna" };
        using var credential = new SessionCredential(config, "offline-only-key");
        using var handler = new Transport(protocol);
        using var connection = new ProviderConnection(config, credential, handler);
        var native = protocol == ApiProtocol.Responses
            ? """[{"type":"function_call","call_id":"cap","name":"desktop_capture_screen","arguments":"{}"}]"""
            : """{"role":"assistant","tool_calls":[{"id":"cap","type":"function","function":{"name":"desktop_capture_screen","arguments":"{}"}}]}""";
        using var json = JsonDocument.Parse(native);
        var reply = new AgentReply("", [new ToolRequest("cap", "desktop.capture_screen", "{}")], json.RootElement);
        var result = new ToolFeedback("Verified", "None", "Captured", true, null, """{"imagePendingReview":true}""");
        var draft = Draft() with { Exchanges = [new AgentExchange(reply, [result])] };
        var approved = new ApprovedAgentImage(Png(), Guid.NewGuid(), draft.TaskId, config.ImageRoute,
            ApprovedAgentImage.Digest(draft), DateTimeOffset.UtcNow.AddMinutes(1), TimeProvider.System, allowContinuationTurn: true);
        await connection.ContinueAsync(draft with { Image = approved }, default);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal("gpt-6-luna", body.RootElement.GetProperty("model").GetString());
        var items = body.RootElement.GetProperty(protocol == ApiProtocol.Responses ? "input" : "messages").EnumerateArray().ToArray();
        Assert.Contains("imagePendingReview", items[^2].GetRawText());
        var block = items[^1].GetProperty("content")[1];
        Assert.Equal(protocol == ApiProtocol.Responses ? "input_image" : "image_url", block.GetProperty("type").GetString());
        var url = block.GetProperty("image_url");
        Assert.Equal("data:image/png;base64," + Pixel, (protocol == ApiProtocol.Responses ? url : url.GetProperty("url")).GetString());
        Assert.True(approved.TransportStarted);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("destination")]
    [InlineData("credential")]
    [InlineData("model")]
    [InlineData("objective")]
    [InlineData("task")]
    [InlineData("disabled")]
    [InlineData("expired")]
    public async Task MismatchedImageApprovalNeverReachesTransport(string mismatch)
    {
        var config = Config(ApiProtocol.ChatCompletions, vision: mismatch != "disabled");
        var draft = Draft();
        var route = mismatch switch
        {
            "provider" => config.ImageRoute with { Provider = "other" },
            "destination" => config.ImageRoute with { Destination = "https://other.invalid/v1/chat/completions" },
            "credential" => config.ImageRoute with { CredentialId = Guid.NewGuid() },
            "model" => config.ImageRoute with { Model = "other" },
            _ => config.ImageRoute
        };
        var image = mismatch == "expired" ? new ApprovedAgentImage(Png(), Guid.NewGuid(), draft.TaskId, route,
            ApprovedAgentImage.Digest(draft), DateTimeOffset.UnixEpoch, TimeProvider.System) : Approve(draft, route);
        var request = draft with { Image = image };
        if (mismatch == "objective") request = request with { Objective = "Altered objective" };
        if (mismatch == "task") request = request with { TaskId = Guid.NewGuid() };
        using var credential = new SessionCredential(config, "synthetic-fixture-only");
        using var handler = new Transport(config.Protocol);
        using var connection = new ProviderConnection(config, credential, handler);
        await Assert.ThrowsAsync<ProviderFailure>(() => connection.ContinueAsync(request, default));
        Assert.Empty(handler.Bodies);
    }

    [Theory]
    [InlineData("header")]
    [InlineData("pixels")]
    [InlineData("geometry")]
    [InlineData("truncated")]
    [InlineData("oversized")]
    public void RejectsMalformedOrOversizedPng(string change)
    {
        var data = Convert.FromBase64String(Pixel);
        switch (change)
        {
            case "header": data[0] = 0; break;
            case "pixels": data[44] ^= 1; break;
            case "geometry": data[16] = 1; break;
            case "truncated": data = data[..^3]; break;
            case "oversized": data = new byte[AgentPng.MaxBytes + 1]; break;
        }
        Assert.Throws<RejectedRequest>(() => new AgentPng(data));
    }

    [Fact]
    public void PngOwnsImmutableBytesAndSha256()
    {
        var input = Convert.FromBase64String(Pixel);
        var png = new AgentPng(input);
        var digest = Convert.ToHexString(SHA256.HashData(input));
        input[0] = 0;
        var output = png.CopyBytes();
        output[0] = 0;
        Assert.Equal(digest, png.Sha256);
        Assert.Equal(Pixel, Convert.ToBase64String(png.CopyBytes()));
        Assert.Equal(1, png.Width);
        Assert.Equal(1, png.Height);
    }

    private static ProviderConfiguration Config(ApiProtocol protocol, bool vision) =>
        ProviderConfiguration.From("Synthetic vision fixture", "https://vision.invalid/v1", "fixture-image-model", 10, protocol)
            with { Capabilities = ModelCapabilities.TextAndFunctions with { Vision = vision } };

    private sealed class Transport(ApiProtocol protocol) : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];
        internal Uri? Destination { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Destination = request.RequestUri;
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            string body = protocol switch
            {
                ApiProtocol.ChatCompletions => """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"Offline mock response"}}]}""",
                ApiProtocol.Responses => """{"status":"completed","output":[{"type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Offline mock response"}]}]}""",
                ApiProtocol.Gemini => """{"candidates":[{"content":{"role":"model","parts":[{"text":"Offline mock response"}]},"finishReason":"STOP"}]}""",
                _ => """{"type":"message","role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"Offline mock response"}]}"""
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
