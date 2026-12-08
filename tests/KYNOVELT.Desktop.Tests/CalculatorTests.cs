using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Theory]
    [InlineData("{\"left\":7,\"operation\":\"divide\",\"right\":2}")]
    [InlineData("{}")]
    [InlineData("{\"left\":-1,\"operation\":\"add\",\"right\":0}")]
    [InlineData("{\"left\":100,\"operation\":\"multiply\",\"right\":0}")]
    [InlineData("{\"left\":1,\"operation\":\"divide\",\"right\":0}")]
    [InlineData("{\"left\":1,\"operation\":\"add\",\"right\":0,\"button\":\"HistoryButton\"}")]
    [InlineData("{\"left\":1,\"left\":2,\"operation\":\"add\"}")]
    public void CalculatorRejectsArgumentsOutsideTypedArithmetic(string args) => Assert.Throws<RejectedRequest>(() => CalculatorTool.Parse(args));

    [Fact]
    public void CalculatorReadbackRejectsADifferentExpressionWithTheSameResult()
    {
        Assert.True(CalculatorWindows.MatchesExpression("Expression is 2 + 3 =", "2+3="));
        Assert.True(CalculatorWindows.MatchesExpression("Expression is 8 – 1 =", "8-1="));
        Assert.True(CalculatorWindows.MatchesExpression("Expression is 8 Minus ( 1=", "8-1="));
        Assert.False(CalculatorWindows.MatchesExpression("Expression is 4 + 1 =", "2+3="));
    }

    private sealed class WindowsCalculatorFactAttribute : FactAttribute
    {
        public WindowsCalculatorFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("KYNOVELT_TEST_CALCULATOR") != "1")
                Skip = "Requires opt-in and one dedicated synthetic Windows Calculator in English Standard mode.";
        }
    }

    [WindowsCalculatorFact]
    public Task CalculatorUsesTheAuthorizedWindowsControlAndReadsItsResult() => OnDesktop(async () =>
    {
        var worker = new GraphicalWorker();
        var existing = DesktopTarget.Discover([], default).Where(candidate => candidate.Application == "Calculator").ToArray();
        using var launched = existing.Length == 0
            ? Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "calc.exe")) { UseShellExecute = false })
            : null;
        DesktopCandidate? scratch = null;
        try
        {
            if (launched != null)
            {
                using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                while (scratch == null)
                {
                    scratch = DesktopTarget.Discover([], startup.Token).SingleOrDefault(candidate => candidate.Application == "Calculator");
                    if (scratch == null) await Task.Delay(100, startup.Token);
                }
            }
            using var calculator = await worker.RunAsync(CalculatorWindows.Discover, default);
            var before = await worker.RunAsync(calculator.Observe, default);
            int result = await worker.RunAsync(ct => calculator.Calculate(before,
                ["clearButton", "num2Button", "plusButton", "num3Button", "equalButton"], 5, "2+3=", () => { }, ct), default);
            Assert.Equal(5, result);
            Assert.Contains("5", (await worker.RunAsync(calculator.Observe, default)).Display);
            var positive = await worker.RunAsync(calculator.Observe, default);
            int negative = await worker.RunAsync(ct => calculator.Calculate(positive,
                ["clearButton", "num2Button", "minusButton", "num5Button", "equalButton"], -3, "2-5=", () => { }, ct), default);
            Assert.Equal(-3, negative);
            var dividend = await worker.RunAsync(calculator.Observe, default);
            int quotient = await worker.RunAsync(ct => calculator.Calculate(dividend,
                ["clearButton", "num8Button", "num4Button", "divideButton", "num7Button", "equalButton"], 12, "84÷7=", () => { }, ct), default);
            Assert.Equal(12, quotient);

            foreach (string scenario in new[] { "approve", "deny", "stale", "minimize", "lock", "emergency" })
                await RunCalculatorFixture(scenario, worker, calculator);

            await using var fresh = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
            Assert.False(fresh.CanStartCalculator);
            Assert.False(fresh.CanRevokeCalculator);
        }
        finally
        {
            if (scratch != null && DesktopTarget.Discover([], default).Any(candidate =>
                candidate.Handle == scratch.Handle && candidate.Pid == scratch.Pid && candidate.Started == scratch.Started))
                PostMessageW(scratch.Handle, 0x0010, 0, 0);
        }
    });

    private static AgentReply CalculatorProposal(AgentRequest request)
    {
        Assert.Equal(CalculatorTool.Definition, Assert.Single(request.Tools));
        Assert.Empty(request.History);
        if (request.Exchanges.Count == 0)
            return new("", [new("calculate", CalculatorTool.Definition.Name, """{"left":24,"operation":"multiply","right":3}""")],
                System.Text.Json.JsonSerializer.SerializeToElement(new { id = "calculator-fixture" }));
        Assert.Equal("72", Assert.Single(Assert.Single(request.Exchanges).Results).Data);
        return new("The fixture verified 72.", []);
    }

    private static async Task RunCalculatorFixture(string scenario, GraphicalWorker worker, CalculatorWindows calculator)
    {
        var session = new FakeSessionLifecycleSource();
        var services = new BackgroundServices(() => new FakeTrayHost(), () => new FakeGlobalShortcutHost(),
            new InMemoryStartupRegistration(), () => session);
        var provider = new AgentFixture((request, _) => Task.FromResult(CalculatorProposal(request)));
        await using var vm = BackgroundDesktop(provider, null, services);
        await vm.DiscoverCalculatorAsync();
        Assert.True(vm.CanAuthorizeCalculator, vm.CalculatorStatus);
        Assert.False(vm.CanStartCalculator);
        await vm.AuthorizeCalculatorAsync();
        Assert.True(vm.CanStartCalculator, vm.CalculatorStatus);
        if (scenario == "approve")
        {
            vm.TogglePause();
            Assert.False(vm.CanStartCalculator);
            vm.TogglePause();
        }
        vm.BeginCalculatorObjective();
        vm.Input = "Multiply 24 by 3 in the synthetic Calculator fixture.";
        var original = await worker.RunAsync(calculator.Observe, default);
        var turn = vm.SubmitAsync();
        try
        {
            await WaitForReview(vm);
            var pending = Assert.IsType<ApprovalRequest>(vm.Pending);
            Assert.Equal(PermissionMode.AskMe, pending.Mode);
            Assert.Contains("24 × 3", pending.Action.Details.ReviewPreview);
            Assert.Contains("Expected result 72", pending.Action.Details.ReviewPreview);
            switch (scenario)
            {
                case "approve": Assert.True(vm.Decide(pending, true)); break;
                case "deny": Assert.True(vm.Decide(pending, false)); break;
                case "stale":
                    try
                    {
                        await worker.RunAsync(ct => calculator.Calculate(original,
                            ["clearButton", "num8Button", "minusButton", "num1Button", "equalButton"], 7, "8-1=", () => { }, ct), default);
                    }
                    catch (RejectedRequest ex)
                    {
                        var observed = await worker.RunAsync(calculator.Observe, default);
                        throw new InvalidOperationException($"Scratch Calculator reported '{observed.Display}', '{observed.Expression}'.", ex);
                    }
                    Assert.True(vm.Decide(pending, true));
                    break;
                case "minimize": vm.SetPresentationState(WindowPresentationState.Minimized); break;
                case "lock": session.RaiseLock(); await Dispatcher.Yield(DispatcherPriority.Background); break;
                default: vm.EmergencyStop(); break;
            }
            Assert.False(vm.Decide(pending, true));
            await turn;
        }
        finally { if (!turn.IsCompleted) { vm.CancelCurrent(); await turn; } }

        string status = scenario switch { "approve" => "Verified", "stale" => "LimitReached", "deny" => "Denied", _ => "Cancelled" };
        Assert.True(vm.Inspected!.State == status, $"{scenario}: {vm.Inspected.State} · {vm.Inspected.Detail}");
        var after = await worker.RunAsync(calculator.Observe, default);
        if (scenario == "approve")
        {
            Assert.Contains("read-back", vm.Inspected.Evidence);
            Assert.Equal("Display is 72", after.Display);
        }
        else if (scenario == "stale")
        {
            Assert.Equal("Display is 7", after.Display);
            Assert.Contains(vm.Inspected.Steps, step => step.State == "Rejected");
        }
        else Assert.Equal(original, after);
        if (scenario is "minimize" or "lock" or "emergency") Assert.False(vm.CanRevokeCalculator);
    }

    private static async Task VerifyAndCaptureCalculatorWorkspaceAsync(App app)
    {
        await using var vm = AgentDesktop(new AgentFixture((request, _) => Task.FromResult(CalculatorProposal(request))));
        var view = new MainWindow(vm) { Width = 1120, Height = 900, ShowActivated = false, ShowInTaskbar = false };
        app.SetDark(false);
        view.Show();
        try
        {
            vm.ComputerUse.Execute(null);
            await vm.DiscoverCalculatorAsync();
            Assert.True(vm.CanAuthorizeCalculator, vm.CalculatorStatus);
            await vm.AuthorizeCalculatorAsync();
            await RenderCodexWindowAsync(view);
            CaptureCodexWindow(view, "task13a-calculator-workspace.png");
            vm.BeginCalculatorObjective();
            vm.Input = "Multiply 24 by 3 in the synthetic Calculator fixture.";
            var run = vm.SubmitAsync();
            try
            {
                await WaitForReview(vm);
                await RenderCodexWindowAsync(view);
                CaptureCodexWindow(view, "task13a-calculator-review.png");
                Assert.True(vm.Decide(vm.Pending, true));
                await run;
            }
            finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }
            Assert.Equal("Verified", vm.Inspected!.State);
            app.SetDark(true);
            view.Width = 800; view.Height = 560;
            await RenderCodexWindowAsync(view);
            CaptureCodexWindow(view, "task13a-calculator-verified-dark.png");
        }
        finally { view.Close(); app.SetDark(false); }
    }
}
