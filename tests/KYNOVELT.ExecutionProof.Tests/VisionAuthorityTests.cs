using System.Text.Json;
using KYNOVELT.Security;

namespace KYNOVELT.Tests;

public sealed class VisionAuthorityTests
{
    private static readonly UiWindow Window = new(12, 24, DateTime.UnixEpoch, "fixture.exe", "fixture-image",
        "Practice fixture", "Fixture window", 120, "-200, 5 · 640 × 420", "Fixture display", false);
    private static readonly ImageRoute Route = new(Guid.NewGuid(), "Synthetic provider", "fixture-model", "https://vision.invalid/image");

    [Theory]
    [InlineData("outside observation")]
    [InlineData("unknown element")]
    [InlineData("coordinates")]
    [InlineData("unavailable pattern")]
    public async Task GroundingRejectsUntrustedArguments(string change)
    {
        var (target, _, observation, _, tools, _) = await Fixture();
        var toggle = tools.Resolve("ui.toggle");
        Guid id = change == "outside observation" ? Guid.NewGuid() : observation.Id;
        string element = change switch
        {
            "unknown element" => Guid.NewGuid().ToString("N"),
            "unavailable pattern" => observation.State.Controls[1].Reference,
            _ => observation.State.Controls[0].Reference
        };
        string args = change == "coordinates" ? JsonSerializer.Serialize(new { observation = id, element, x = 30 }) :
            JsonSerializer.Serialize(new { observation = id, element });
        Assert.Throws<RejectedRequest>(() => toggle.Validate(args));
        Assert.Equal(0, target.Effects);
    }

    [Theory]
    [InlineData("geometry", ExecutionStatus.Rejected)]
    [InlineData("identity", ExecutionStatus.Rejected)]
    [InlineData("control", ExecutionStatus.Rejected)]
    [InlineData("new snapshot", ExecutionStatus.Rejected)]
    [InlineData("expired", ExecutionStatus.Rejected)]
    [InlineData("revoked", ExecutionStatus.Rejected)]
    public async Task StaleImageCannotReachTheProviderAfterApproval(string change, ExecutionStatus expected)
    {
        var (target, session, _, share, tools, clock) = await Fixture();
        var authority = new UserAuthority([new ScopeGrant(share.Schema.Name, session.Scope)]);
        using var task = new ExecutionTask(tools, authority.Policy, new Review(async (request, token) =>
        {
            var receipt = authority.Approve(request);
            switch (change)
            {
                case "geometry": target.Geometry = target.Geometry with { ClientX = 27 }; break;
                case "identity": target.Geometry = target.Geometry with { Window = Window with { CreatedUtc = Window.CreatedUtc.AddMinutes(1) } }; break;
                case "control": target.Control = target.Control with { Stamp = "changed" }; break;
                case "new snapshot": await session.InspectAsync(token); break;
                case "expired": clock.Now = clock.Now.AddMinutes(2); break;
                case "revoked": session.Revoke(); break;
            }
            return receipt;
        }), ExecutionBudget.Default);
        var provider = new Provider([]);
        var result = await Run(task, provider, share);
        Assert.Equal(expected, result.Status);
        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, target.Effects);
    }

    [Theory]
    [InlineData(false, ExecutionStatus.LimitReached)]
    [InlineData(true, ExecutionStatus.Rejected)]
    public async Task RejectsActionBatchesOrAnActionThatChangedAfterReview(bool changeTarget, ExecutionStatus expected)
    {
        var (target, session, observation, share, tools, _) = await Fixture();
        string args = JsonSerializer.Serialize(new { observation = observation.Id, element = observation.State.Controls[0].Reference });
        var authority = new UserAuthority([new ScopeGrant(share.Schema.Name, session.Scope), new ScopeGrant("ui.toggle", session.Scope)]);
        using var task = new ExecutionTask(tools, authority.Policy, new Review((request, _) =>
        {
            var receipt = authority.Approve(request);
            if (request.Action.Tool == "ui.toggle" && changeTarget) target.Control = target.Control with { Enabled = false };
            return Task.FromResult<ApprovalResponse?>(receipt);
        }), ExecutionBudget.Default);
        var provider = new Provider(changeTarget ? [new("one", "ui.toggle", args)] : [new("one", "ui.toggle", args), new("two", "ui.toggle", args)]);
        var result = await Run(task, provider, share);
        Assert.Equal(expected, result.Status);
        Assert.Equal(1, provider.Calls);
        await Assert.ThrowsAsync<RejectedRequest>(() => share.TakeAsync(provider.Request! with { Image = null }, default));
        Assert.Equal(0, target.Effects);
    }

    private static Task<AgentOutcome> Run(ExecutionTask task, Provider provider, VisionShareTool share) =>
        task.RunAgentAsync(new("Synthetic visual objective", InteractionChannel.Text), provider, [], true,
            TimeSpan.FromSeconds(5), new(MaxTurns: 1, MaxActions: 1), default, imageReview: share);

    private static async Task<(Target, GraphicalSession, VisionObservation, VisionShareTool, RegisteredTools, Clock)> Fixture()
    {
        var target = new Target();
        var session = new GraphicalSession(Window, target, new GraphicalWorker());
        var capture = await session.CaptureVisualAsync(default);
        var clock = new Clock { Now = capture.State.CapturedAt };
        var observation = new VisionObservation(Guid.NewGuid(), capture.State, new AgentPng(Convert.FromBase64String(VisionProtocolTests.Pixel)),
            clock.Now.AddSeconds(90));
        var share = new VisionShareTool(session, observation, Route, Guid.NewGuid(), "Fixture", "Synthetic goal", clock);
        return (target, session, observation, share, VisionGroundedTool.Register(session, observation, share, _ => false, clock), clock);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Target : IGraphicalTarget
    {
        internal UiCaptureGeometry Geometry { get; set; } = new(Window, -200, 5, 640, 420);
        internal UiNode Control { get; set; } = new("checkbox", "Sample checkbox", "CheckBox", "1.3", "", "-198,6,15,15", UiEffect.Toggle, true, false, "off", "Off");
        internal int Effects;
        public IReadOnlyList<UiNode> Inspect(UiWindow window, CancellationToken token) =>
            [Control, Control with { Id = "label", Runtime = "1.4", Effect = UiEffect.Observe }];
        public UiCaptureGeometry CaptureGeometry(UiWindow window) => Geometry;
        public UiPixels Capture(UiWindow window, CancellationToken token) => new(640, 420, 120, new byte[640 * 420 * 4], Geometry);
        public UiReadback Apply(UiWindow window, UiNode expected, string? text, int? position, Action beforeEffect, CancellationToken token)
        {
            beforeEffect();
            Interlocked.Increment(ref Effects);
            return new("Fixture changed", "Fixture read-back", true);
        }
    }

    private sealed class Provider(ToolRequest[] calls) : IAgentProvider
    {
        internal int Calls;
        internal AgentRequest? Request;
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation)
        {
            Assert.NotNull(request.Image);
            Assert.DoesNotContain(request.Tools, schema => schema.RequiredCapability == "host-image-review");
            Request = request;
            Calls++;
            return Task.FromResult(new AgentReply("Offline response", calls));
        }
    }

    private sealed class Review(Func<ApprovalRequest, CancellationToken, Task<ApprovalResponse?>> callback) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token) => callback(request, token);
    }
}
