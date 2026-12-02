using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public async Task ActualWindowsPracticePatternsAndScopedCaptureUseVerifiedReadback()
    {
        using var practice = OpenPractice();
        var window = await DiscoverPracticeAsync(practice);
        Assert.True(window.Dpi >= 96);
        Assert.NotEmpty(window.Display);
        Assert.Throws<RejectedRequest>(() => practice.RequireWindow(window with { ProcessId = Environment.ProcessId }));
        Assert.Throws<RejectedRequest>(() => practice.RequireWindow(window with { CreatedUtc = window.CreatedUtc.AddTicks(1) }));
        Assert.Throws<RejectedRequest>(() => practice.RequireWindow(window with { Handle = window.Handle + 1 }));
        Assert.Throws<RejectedRequest>(() => practice.Capture(window with { Handle = window.Handle + 1 }, default));
        var session = new GraphicalSession(window, practice, new GraphicalWorker());
        var tools = GraphicalTool.Register(session);
        var owner = new UserAuthority(tools.Declarations.Select(tool => new ScopeGrant(tool.Name, session.Scope)));
        using var run = new ExecutionTask(tools, owner.Policy, new PracticeReview(owner), ExecutionBudget.Default);

        foreach (var (action, id, value, state) in new (string, string, object?, string)[]
        {
            ("ui.set_value", "practice-text", "sample only", "11 characters"),
            ("ui.invoke", "practice-press", null, "Count 1"),
            ("ui.toggle", "practice-check", null, "On"),
            ("ui.select", "practice-gold", null, "Selected"),
            ("ui.scroll", "practice-scroll", 100, "100%")
        })
        {
            var observed = await session.InspectAsync(default);
            var control = Assert.Single(observed, o => o.Node.Id == id);
            string args = value switch
            {
                string text => JsonSerializer.Serialize(new { element = control.Reference, text }),
                int percent => JsonSerializer.Serialize(new { element = control.Reference, percent }),
                _ => JsonSerializer.Serialize(new { element = control.Reference })
            };
            var effect = await run.DispatchAsync(new ToolRequest(Guid.NewGuid().ToString("N"), action, args), default);
            Assert.True(effect.Status == ExecutionStatus.Verified, $"{action} returned {effect.Status} · {effect.Message}");
            Assert.Contains(state, Assert.IsType<UiEvidence>(effect.Evidence).Outcome);
            Assert.Null(effect.ModelData);
        }

        try
        {
            var pixels = await session.CaptureAsync(default);
            Assert.InRange(pixels.Width, 1, 1600);
            Assert.InRange(pixels.Height, 1, 1000);
            Assert.Equal(window.Dpi, pixels.Dpi);
            Assert.Equal(pixels.Width * pixels.Height * 4, pixels.Bgr32.Length);
        }
        catch (RejectedRequest e) when (e.Message.StartsWith("Windows", StringComparison.Ordinal))
        {
            // A DWM/GDI capture can be unavailable on test hosts. Rejection is verified separately from UIA effects.
            Assert.Null(run.Events.LastOrDefault(e => e.RegisteredTool == "screen.capture"));
        }
        Assert.DoesNotContain(tools.Declarations, s => s.Name is "screen.capture" or "ui.click" or "ui.keypress" or "window.focus");
    }

    [Fact]
    public async Task RealChangedTargetAfterReviewRejectsWithoutOverwritingTheManualState()
    {
        using var practice = OpenPractice();
        var window = await DiscoverPracticeAsync(practice);
        var worker = new GraphicalWorker();
        var session = new GraphicalSession(window, practice, worker);
        var tools = GraphicalTool.Register(session);
        var owner = new UserAuthority([new ScopeGrant("ui.set_value", session.Scope)]);
        var observed = Assert.Single(await session.InspectAsync(default), o => o.Node.Id == "practice-text");
        using var run = new ExecutionTask(tools, owner.Policy, new PracticeReview(owner, async () =>
        {
            var result = await worker.RunAsync(token => practice.Apply(window, observed.Node, "manual", null, () => { }, token), default);
            Assert.True(result.Matched);
        }), ExecutionBudget.Default);
        var effect = await run.DispatchAsync(new ToolRequest("stale", "ui.set_value",
            JsonSerializer.Serialize(new { element = observed.Reference, text = "outdated proposal" })), default);
        Assert.Equal(ExecutionStatus.Rejected, effect.Status);
        Assert.Contains("changed", effect.Message);
        var after = Assert.Single(await session.InspectAsync(default), o => o.Node.Id == "practice-text");
        Assert.Equal("6 characters", after.Node.DisplayState);
        practice.Dispose();
        Assert.Throws<RejectedRequest>(() => practice.RequireWindow(window));
    }

    [Fact]
    public Task GraphicalObjectiveRunsThroughDesktopDispatcherAndDoesNotPersistItsGrant() => OnDesktop(async () =>
    {
        await using var vm = AgentDesktop(new AgentFixture((request, _) => Task.FromResult(PracticePlan(request))));
        await AuthorizePracticeAsync(vm);
        vm.BeginGraphicalObjective();
        vm.Input = "Check the synthetic controls and apply the three reviewed sample changes.";
        var task = vm.SubmitAsync();
        try
        {
            for (int i = 0; i < 6; ++i)
            {
                await WaitForReview(vm);
                Assert.True(vm.Decide(vm.Pending, true));
            }
            await task;
        }
        finally { if (!task.IsCompleted) { vm.CancelCurrent(); await task; } }
        Assert.Equal("Verified", vm.Inspected!.State);
        Assert.Equal(6, vm.Inspected.Steps.Count);
        Assert.Contains("Separate UI Automation state read-back", vm.Inspected.Evidence);
        Assert.False(vm.GraphicalIntent);
        Assert.True(vm.HasGraphicalGrant);
        vm.RevokeGraphical.Execute(null);
        Assert.False(vm.HasGraphicalGrant);
        Assert.Empty(vm.GraphicalControls);
        await using var fresh = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        Assert.False(fresh.HasGraphicalGrant);
        Assert.False(fresh.GraphicalIntent);
    });

    [Theory]
    [InlineData("deny")]
    [InlineData("cancel")]
    [InlineData("revoke")]
    [InlineData("emergency")]
    public Task GraphicalReviewCannotProceedAfterTrustedStop(string choice) => OnDesktop(async () =>
    {
        await using var vm = AgentDesktop(new AgentFixture((request, _) => Task.FromResult(PracticePlan(request))));
        await AuthorizePracticeAsync(vm);
        vm.BeginGraphicalObjective();
        vm.Input = "Try one reviewed sample operation.";
        var task = vm.SubmitAsync();
        try
        {
            await WaitForReview(vm);
            Assert.True(vm.Decide(vm.Pending, true));
            await WaitForReview(vm);
            var pending = Assert.IsType<ApprovalRequest>(vm.Pending);
            Assert.Equal("ui.set_value", pending.Action.Tool);
            switch (choice)
            {
                case "deny": Assert.True(vm.Decide(pending, false)); break;
                case "cancel": vm.CancelCurrent(); break;
                case "revoke": vm.RevokeGraphical.Execute(null); break;
                default: vm.EmergencyStop(); break;
            }
            Assert.False(vm.Decide(pending, true));
            await task;
        }
        finally { if (!task.IsCompleted) { vm.CancelCurrent(); await task; } }
        Assert.DoesNotContain(vm.Inspected!.Steps, step => step.Name == "ui.set_value" && step.State == "Verified");
        if (choice is "deny" or "cancel")
        {
            await vm.InspectGraphicalWindowAsync();
            Assert.Equal("0 characters", vm.GraphicalControls.Single(o => o.Node.Id == "practice-text").Node.DisplayState);
        }
        if (choice == "emergency")
        {
            Assert.False(vm.HasGraphicalGrant);
            Assert.False(vm.CanOpenPractice);
            Assert.Equal("Emergency stopped", vm.Activity);
        }
    });

    private static GraphicalWindows OpenPractice() => GraphicalWindows.Start(Path.Combine(AppContext.BaseDirectory, "KYNOVELT.Desktop.exe"), default);

    private static async Task<UiWindow> DiscoverPracticeAsync(GraphicalWindows practice)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        while (true)
        {
            if (practice.Discover().SingleOrDefault() is { } window) return window;
            await Task.Delay(65, deadline.Token);
        }
    }

    private static async Task AuthorizePracticeAsync(WorkspaceViewModel vm)
    {
        vm.ComputerUse.Execute(null);
        await vm.OpenGraphicalPracticeAsync();
        Assert.False(vm.HasGraphicalGrant);
        Assert.True(vm.CanAuthorizeGraphical, vm.GraphicalStatus);
        vm.AuthorizeGraphicalWindow();
        Assert.True(vm.HasGraphicalGrant, vm.GraphicalStatus);
    }

    private static AgentReply PracticePlan(AgentRequest request)
    {
        Assert.Equal(6, request.Tools.Count);
        Assert.All(request.Tools, tool => Assert.StartsWith("ui.", tool.Name));
        Assert.Empty(request.History);
        int index = request.Exchanges.Count;
        if (index > 0 && !Assert.Single(request.Exchanges[^1].Results).Verified) return new("The fixture stopped after the action was declined or interrupted.", []);
        if (index == 6) return new("Sample text, counter and checkbox were independently verified.", []);
        if (index % 2 == 0) return new("Inspect authorized practice controls.", [new($"practice-{index}", "ui.tree", "{}")]);
        string id = index switch { 1 => "practice-text", 3 => "practice-press", _ => "practice-check" };
        using var tree = JsonDocument.Parse(Assert.Single(request.Exchanges[^1].Results).Data!);
        string reference = tree.RootElement.EnumerateArray().Single(o => o.GetProperty("id").GetString() == id).GetProperty("element").GetString()!;
        return index switch
        {
            1 => new("Enter the sample text.", [new("practice-text", "ui.set_value", JsonSerializer.Serialize(new { element = reference, text = "Offline sample" }))]),
            3 => new("Increment the practice counter.", [new("practice-press", "ui.invoke", JsonSerializer.Serialize(new { element = reference }))]),
            _ => new("Toggle the sample checkbox.", [new("practice-toggle", "ui.toggle", JsonSerializer.Serialize(new { element = reference }))])
        };
    }

    private static async Task VerifyAndCaptureGraphicalWorkspace(App app, bool capture)
    {
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher,
            (_, _) => new AgentFixture((request, _) => Task.FromResult(PracticePlan(request))));
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.Protocol = ApiProtocol.ChatCompletions;
        vm.Form.DisplayName = "Offline graphical fixture";
        vm.Form.Model = "synthetic-graphical";
        vm.Form.Tools = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
        var view = new MainWindow(vm) { Width = 1120, Height = 850, ShowInTaskbar = false, ShowActivated = false };
        view.Show();
        try
        {
            app.SetDark(false);
            vm.ComputerUse.Execute(null);
            await RenderCodexWindowAsync(view);
            var panel = Assert.IsType<GraphicalView>(view.FindName("GraphicalPanel"));
            Assert.True(panel.IsVisible);
            if (capture) CaptureCodexWindow(view, "task10-graphical-off.png");

            await AuthorizePracticeAsync(vm);
            await vm.InspectGraphicalWindowAsync();
            Assert.Contains(vm.GraphicalControls, item => item.Node.Id == "practice-text");
            Assert.DoesNotContain(vm.GraphicalControls, item => item.Node.Name.Contains("another window", StringComparison.OrdinalIgnoreCase));
            vm.GraphicalSelectedControl = vm.GraphicalControls.Single(item => item.Node.Id == "practice-text");
            await vm.CaptureGraphicalPreviewAsync();
            if (vm.GraphicalPreview is { } image)
            {
                Assert.InRange(image.PixelWidth, 1, 1600);
                Assert.InRange(image.PixelHeight, 1, 1000);
                if (capture)
                {
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(image));
                    using var file = File.Create(Path.Combine(AppContext.BaseDirectory, "task10-graphical-window-capture.png"));
                    png.Save(file);
                }
            }
            else Assert.StartsWith("Windows", vm.GraphicalStatus);
            await RenderCodexWindowAsync(view);
            if (capture)
            {
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "task10-capture-status.txt"),
                    vm.GraphicalCaptureDescription ?? vm.GraphicalStatus);
                CaptureCodexWindow(view, "task10-graphical-preview.png");
            }

            vm.BeginGraphicalObjective();
            vm.Input = "Set practice text and verify the sample changes with the offline provider.";
            var turn = vm.SubmitAsync();
            try
            {
                for (int i = 0; i < 6; ++i)
                {
                    await WaitForReview(vm);
                    if (i == 1)
                    {
                        Assert.Contains("Offline sample", vm.Inspected!.Proposal);
                        await RenderCodexWindowAsync(view);
                        if (capture) CaptureCodexWindow(view, "task10-graphical-review.png");
                    }
                    Assert.True(vm.Decide(vm.Pending, true));
                }
                await turn;
            }
            finally { if (!turn.IsCompleted) { vm.CancelCurrent(); await turn; } }
            Assert.Equal("Verified", vm.LastGraphicalRun!.State);
            vm.ComputerUse.Execute(null);
            app.SetDark(true);
            view.Width = 800;
            view.Height = 560;
            await RenderCodexWindowAsync(view);
            var scroll = Assert.IsType<ScrollViewer>(panel.FindName("GraphicalScroll"));
            Assert.InRange(scroll.ScrollableWidth, 0, 1);
            scroll.ScrollToBottom();
            await RenderCodexWindowAsync(view);
            if (capture) CaptureCodexWindow(view, "task10-graphical-result-dark.png");

            if (capture)
            {
                app.SetDark(false);
                view.Width = 1120;
                view.Height = 850;
                vm.BeginGraphicalObjective();
                vm.Input = "Cancel the next practice write during approval.";
                var cancelled = vm.SubmitAsync();
                try
                {
                    await WaitForReview(vm);
                    Assert.True(vm.Decide(vm.Pending, true));
                    await WaitForReview(vm);
                    vm.CancelCurrent();
                    await cancelled;
                }
                finally { if (!cancelled.IsCompleted) { vm.CancelCurrent(); await cancelled; } }
                Assert.Equal("Cancelled", vm.Inspected!.State);
                await RenderCodexWindowAsync(view);
                CaptureCodexWindow(view, "task10-graphical-cancelled.png");
            }
        }
        finally { view.Close(); app.SetDark(false); }
    }

    private sealed class PracticeReview(UserAuthority authority, Func<Task>? before = null) : IApprovalChannel
    {
        public async Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            Assert.Contains("KYNOVELT practice window", request.Action.Details.ReviewPreview);
            Assert.Contains("Expected result", request.Action.Details.ReviewPreview);
            if (before != null) await before();
            return authority.Approve(request);
        }
    }
}
