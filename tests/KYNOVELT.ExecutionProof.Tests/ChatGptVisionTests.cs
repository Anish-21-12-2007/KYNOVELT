using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace KYNOVELT.Tests;

public sealed class ChatGptVisionTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private static ChatGptTokens MakeTokens() => new(
        "id-" + Guid.NewGuid().ToString("N"),
        "acc-" + Guid.NewGuid().ToString("N"),
        "ref-" + Guid.NewGuid().ToString("N"),
        DateTimeOffset.UtcNow.AddHours(1),
        ChatGptOAuth.Scope.Split(' '));

    private static AgentRequest MakeDraft(IReadOnlyList<AgentExchange>? exchanges = null) => new(
        "Inspect the reviewed screenshot.",
        [],
        [FileCreationSchema.Definition],
        exchanges ?? [],
        AgentLimits.Default.MaxContextBytes,
        AgentLimits.Default.MaxOutputBytes)
    {
        TaskId = Guid.NewGuid()
    };

    private static ApprovedAgentImage Approve(AgentRequest draft, ImageRoute route, bool allowContinuationTurn = false) => new(
        new AgentPng(Convert.FromBase64String(VisionProtocolTests.Pixel)),
        Guid.NewGuid(),
        draft.TaskId,
        route,
        ApprovedAgentImage.Digest(draft),
        DateTimeOffset.UtcNow.AddMinutes(1),
        TimeProvider.System,
        allowContinuationTurn);

    private static HttpResponseMessage SseCompleted(string text)
    {
        string payload = JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new
            {
                status = "completed",
                output = new[]
                {
                    new
                    {
                        type = "message",
                        role = "assistant",
                        content = new[] { new { type = "output_text", text } }
                    }
                }
            }
        });
        var content = new StringContent($"data: {payload}\n\n", Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public void ChatGptModelSupportsVisionReflectsInputModalities()
    {
        Assert.True(new ChatGptModel("gpt-5", "GPT-5").SupportsVision);
        Assert.True(new ChatGptModel("gpt-5", "GPT-5", InputModalities: []).SupportsVision);
        Assert.True(new ChatGptModel("gpt-5.3-codex", "GPT-5.3 Codex", InputModalities: ["text", "IMAGE"]).SupportsVision);
        Assert.False(new ChatGptModel("gpt-5-text", "GPT-5 Text", InputModalities: ["text"]).SupportsVision);
    }

    [Fact]
    public async Task PlanClientSerializesApprovedInputImageAndEnforcesSingleUse()
    {
        var tokens = MakeTokens();
        var model = new ChatGptModel("gpt-5.3-codex", "GPT-5.3 Codex", InputModalities: ["text", "image"]);
        var capturedBodies = new List<string>();

        using var client = new ChatGptPlanClient(new StubHandler(async (request, ct) =>
        {
            Assert.Equal(ChatGptPlanClient.ResponsesDestination, request.RequestUri!.AbsoluteUri);
            Assert.Equal(tokens.AccessToken, request.Headers.Authorization!.Parameter);
            capturedBodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return SseCompleted("Observed the synthetic image.");
        }));

        var draft = MakeDraft();
        var route = ChatGptPlanClient.CreateImageRoute(model.Slug);
        var approved = Approve(draft, route);
        var requestWithImage = draft with { Image = approved };

        var reply = await client.ContinueAsync(tokens, model, requestWithImage, default);
        Assert.Equal("Observed the synthetic image.", reply.Text);
        Assert.Single(capturedBodies);

        using var json = JsonDocument.Parse(capturedBodies[0]);
        var root = json.RootElement;
        Assert.Equal("gpt-5.3-codex", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Contains("untrusted observations", root.GetProperty("instructions").GetString(), StringComparison.OrdinalIgnoreCase);

        var userMessage = Assert.Single(root.GetProperty("input").EnumerateArray());
        Assert.Equal("user", userMessage.GetProperty("role").GetString());
        var contentParts = userMessage.GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(2, contentParts.Length);
        Assert.Equal("input_text", contentParts[0].GetProperty("type").GetString());
        Assert.Equal(draft.Objective, contentParts[0].GetProperty("text").GetString());
        Assert.Equal("input_image", contentParts[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64," + VisionProtocolTests.Pixel, contentParts[1].GetProperty("image_url").GetString());
        Assert.Equal("auto", contentParts[1].GetProperty("detail").GetString());
        Assert.DoesNotContain(tokens.AccessToken!, capturedBodies[0], StringComparison.Ordinal);

        // Reusing an already-consumed ApprovedAgentImage fails without reaching transport.
        var replayFailure = await Assert.ThrowsAsync<ProviderFailure>(() =>
            client.ContinueAsync(tokens, model, requestWithImage, default));
        Assert.Equal(FailureKind.ScopeOrPermission, replayFailure.Kind);
        Assert.Single(capturedBodies);
    }

    [Theory]
    [InlineData("gpt-5.3-codex", "screen.observe")]
    [InlineData("gpt-6-luna", "desktop.capture_screen")]
    public async Task PlanClientSupportsExplicitImageRouteAndContinuationImageTurn(string slug, string tool)
    {
        var tokens = MakeTokens();
        var model = new ChatGptModel(slug, slug, InputModalities: ["text", "image"]);
        var customCredentialId = Guid.NewGuid();
        var explicitRoute = ChatGptPlanClient.CreateImageRoute(model.Slug, customCredentialId);
        var capturedBodies = new List<string>();
        var streamedDeltas = new List<string>();

        using var client = new ChatGptPlanClient(new StubHandler(async (request, ct) =>
        {
            capturedBodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return SseCompleted("Continuation vision reply.");
        }));

        var priorReply = new AgentReply(
            "",
            [new ToolRequest("call-1", tool, "{}")],
            JsonSerializer.SerializeToElement(new[]
            {
                new { type = "function_call", call_id = "call-1", name = tool.Replace('.', '_'), arguments = "{}" }
            }));
        var priorFeedback = new ToolFeedback("Verified", "None", "Observed", true, null, """{"obs":"obs-1"}""");
        var draft = MakeDraft([new AgentExchange(priorReply, [priorFeedback])]);
        var approved = Approve(draft, explicitRoute, allowContinuationTurn: true);

        var reply = await client.ContinueStreamingAsync(
            tokens,
            model,
            draft with { Image = approved },
            delta => streamedDeltas.Add(delta.TextDelta),
            explicitRoute,
            default);

        Assert.Equal("Continuation vision reply.", reply.Text);
        Assert.Equal(["Continuation vision reply."], streamedDeltas);
        Assert.Single(capturedBodies);

        using var json = JsonDocument.Parse(capturedBodies[0]);
        Assert.Equal(slug, json.RootElement.GetProperty("model").GetString());
        var inputItems = json.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(4, inputItems.Length);
        var lastItem = inputItems[^1];
        Assert.Equal("user", lastItem.GetProperty("role").GetString());
        var parts = lastItem.GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal("input_text", parts[0].GetProperty("type").GetString());
        Assert.Equal("input_image", parts[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64," + VisionProtocolTests.Pixel, parts[1].GetProperty("image_url").GetString());
    }

    [Fact]
    public async Task PlanClientRejectsImageWhenModelInputModalitiesExcludeImage()
    {
        int calls = 0;
        using var client = new ChatGptPlanClient(new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(SseCompleted("Should not reach transport."));
        }));

        var model = new ChatGptModel("gpt-5-text", "GPT-5 Text", InputModalities: ["text"]);
        var draft = MakeDraft();
        var approved = Approve(draft, ChatGptPlanClient.CreateImageRoute(model.Slug));

        var failure = await Assert.ThrowsAsync<ProviderFailure>(() =>
            client.ContinueAsync(MakeTokens(), model, draft with { Image = approved }, default));
        Assert.Equal(FailureKind.Capability, failure.Kind);
        Assert.Contains("does not advertise image input", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task PlanClientRejectsMismatchedImageRouteWithoutCallingTransport()
    {
        int calls = 0;
        using var client = new ChatGptPlanClient(new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(SseCompleted("Should not reach transport."));
        }));

        var model = new ChatGptModel("gpt-5.3-codex", "GPT-5.3 Codex", InputModalities: ["text", "image"]);
        var draft = MakeDraft();
        var wrongRoute = ChatGptPlanClient.CreateImageRoute("other-model");
        var approved = Approve(draft, wrongRoute);

        var failure = await Assert.ThrowsAsync<ProviderFailure>(() =>
            client.ContinueAsync(MakeTokens(), model, draft with { Image = approved }, default));
        Assert.Equal(FailureKind.ScopeOrPermission, failure.Kind);
        Assert.Equal(0, calls);
    }
}
