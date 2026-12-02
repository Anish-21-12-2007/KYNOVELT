using System.Text.Json;
using KYNOVELT.Security;

namespace KYNOVELT.Tests;

public sealed class GraphicalContractTests
{
    private static readonly UiWindow Window = new(12, 567, DateTime.UnixEpoch, @"C:\Fixture\KYNOVELT.Desktop.exe", "fixture-fingerprint",
        "Practice fixture", "FixtureWindow", 144, "-800, 25 · 640 × 480", "Fixture display", false);

    private sealed class Target : IGraphicalTarget
    {
        public UiNode Node { get; set; } = new("fixture-text", "Fixture text", "ControlType.Edit", "1.2", "", "600,100,100,40", UiEffect.SetValue, true, false, "empty", "0 characters");
        public int Effects;
        public bool Verify { get; set; } = true;
        public IReadOnlyList<UiNode> Inspect(UiWindow window, CancellationToken token) => [Node];

        public UiReadback Apply(UiWindow window, UiNode expected, string? text, int? position, Action beforeEffect, CancellationToken token)
        {
            if (expected != Node) throw new RejectedRequest("Observed fixture state changed.");
            token.ThrowIfCancellationRequested();
            beforeEffect();
            Interlocked.Increment(ref Effects);
            return new UiReadback("Fixture summary", "Fixture verification", Verify);
        }

        public UiPixels Capture(UiWindow window, CancellationToken token) => throw new InvalidOperationException();
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("offscreen")]
    [InlineData("no pattern")]
    [InlineData("stale snapshot")]
    [InlineData("foreign reference")]
    [InlineData("revoked")]
    public async Task RejectsUnavailableOrUnboundElement(string state)
    {
        var target = new Target();
        target.Node = state switch
        {
            "disabled" => target.Node with { Enabled = false },
            "offscreen" => target.Node with { Offscreen = true },
            "no pattern" => target.Node with { Effect = UiEffect.Observe },
            _ => target.Node
        };
        var session = new GraphicalSession(Window, target, new GraphicalWorker());
        string reference = Assert.Single(await session.InspectAsync(default)).Reference;
        var tools = GraphicalTool.Register(session);
        if (state == "stale snapshot") await session.InspectAsync(default);
        if (state == "foreign reference") reference = Guid.NewGuid().ToString("N");
        if (state == "revoked") session.Revoke();
        Assert.Throws<RejectedRequest>(() => tools.Resolve("ui.set_value").Validate(SetValue(reference, "fixture")));
        Assert.Equal(0, target.Effects);
    }

    [Theory]
    [InlineData("ui.click")]
    [InlineData("ui.keypress")]
    [InlineData("ui.type_text")]
    [InlineData("window.focus")]
    [InlineData("screen.capture")]
    [InlineData("screen.share")]
    public void InputAndCaptureBypassesHaveNoRegistration(string name)
    {
        var session = new GraphicalSession(Window, new Target(), new GraphicalWorker());
        Assert.Throws<RejectedRequest>(() => GraphicalTool.Register(session).Resolve(name));
    }

    [Fact]
    public async Task RejectsControlCharactersSecretsAndModelSuppliedWindowOrCoordinates()
    {
        const string known = "fixture-disallowed-value";
        var session = new GraphicalSession(Window, new Target(), new GraphicalWorker());
        string reference = Assert.Single(await session.InspectAsync(default)).Reference;
        var tools = GraphicalTool.Register(session, value => value == known);
        var edit = tools.Resolve("ui.set_value");
        Assert.Throws<RejectedRequest>(() => edit.Validate(SetValue(reference, "text\r\nmore text")));
        Assert.Throws<RejectedRequest>(() => edit.Validate(SetValue(reference, new string('a', 121))));
        Assert.Throws<RejectedRequest>(() => edit.Validate(SetValue(reference, known)));
        Assert.Throws<RejectedRequest>(() => edit.Validate(JsonSerializer.Serialize(new { element = reference, text = "fixture", hwnd = 12 })));
        Assert.Throws<RejectedRequest>(() => edit.Validate(JsonSerializer.Serialize(new { element = reference, text = "fixture", x = 1, y = 2 })));
    }

    [Theory]
    [InlineData(false, PermissionMode.FullAccess, ExecutionStatus.Denied, 0)]
    [InlineData(true, PermissionMode.AskMe, ExecutionStatus.Unverified, 1)]
    [InlineData(true, PermissionMode.ApproveForMe, ExecutionStatus.Unverified, 1)]
    [InlineData(true, PermissionMode.FullAccess, ExecutionStatus.Unverified, 0)]
    public async Task AppliesSharedGrantsAndRequiresIndependentEvidence(bool granted, PermissionMode mode, ExecutionStatus status, int reviews)
    {
        var target = new Target { Verify = false };
        var session = new GraphicalSession(Window, target, new GraphicalWorker());
        string reference = Assert.Single(await session.InspectAsync(default)).Reference;
        var tools = GraphicalTool.Register(session);
        var authority = new UserAuthority([new ScopeGrant("ui.set_value", granted ? session.Scope : "ui://different-session")]);
        authority.ChangeMode(mode);
        int count = 0;
        using var task = new ExecutionTask(tools, authority.Policy, new Review(request =>
        {
            count++;
            Assert.Equal(Risk.Sensitive, request.Action.Risk);
            Assert.Contains("expected text", request.Action.Details.ReviewPreview);
            return authority.Approve(request);
        }), ExecutionBudget.Default);
        var result = await task.DispatchAsync(new("call", "ui.set_value", SetValue(reference, "expected text")), default);
        Assert.Equal(status, result.Status);
        Assert.Null(result.Evidence);
        Assert.Equal(reviews, count);
        Assert.Equal(granted ? 1 : 0, target.Effects);
    }

    [Fact]
    public async Task CaptureCannotRunAfterRevocation()
    {
        var session = new GraphicalSession(Window, new Target(), new GraphicalWorker());
        session.Revoke();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.CaptureAsync(default));
    }

    [Fact]
    public async Task CancellingAStalledCallDoesNotCreateAnotherWorker()
    {
        var worker = new GraphicalWorker();
        using var signal = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var work = worker.RunAsync(_ => { entered.TrySetResult(); return signal.Wait(TimeSpan.FromSeconds(3)); }, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
            await Assert.ThrowsAsync<RejectedRequest>(() => worker.RunAsync(_ => true, default));
        }
        finally { signal.Set(); }
    }

    private static string SetValue(string reference, string text) => JsonSerializer.Serialize(new { element = reference, text });

    private sealed class Review(Func<ApprovalRequest, ApprovalResponse?> approve) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token) => Task.FromResult(approve(request));
    }
}
