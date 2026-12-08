using System.Text;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Tests;

public sealed class HudPlatformTests
{
    private sealed class StubAgentProvider(Func<AgentRequest, CancellationToken, Task<AgentReply>> handler) : IAgentProvider
    {
        public Task<ProviderReply> RequestAsync(string instruction, CancellationToken cancellation) =>
            Task.FromResult<ProviderReply>(new Conversation("unused"));

        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation) =>
            handler(request, cancellation);
    }

    private sealed class AutoAllowChannel(UserAuthority owner) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation) =>
            Task.FromResult<ApprovalResponse?>(owner.Approve(request));
    }

    [Fact]
    public void PerformanceProfileControllerSwitchesBudgetsAndNotifiesListeners()
    {
        var controller = new PerformanceProfileController(PerformanceProfileKind.Lite);
        Assert.Equal(PerformanceProfileKind.Lite, controller.Current);
        Assert.False(controller.Budget.EnableWebGlOrb);
        Assert.Equal(1, controller.Budget.MaxConcurrentObjectives);

        var observed = new List<PerformanceBudget>();
        controller.ProfileChanged += b => observed.Add(b);

        controller.SetProfile(PerformanceProfileKind.Lite);
        Assert.Empty(observed);

        controller.SetProfile(PerformanceProfileKind.Balanced);
        controller.SetProfile(PerformanceProfileKind.Ultra);

        Assert.Equal(2, observed.Count);
        Assert.Equal(PerformanceProfileKind.Ultra, controller.Current);
        Assert.True(controller.Budget.EnableWebGlOrb);
        Assert.Equal(5, controller.Budget.MaxConcurrentObjectives);
        Assert.Equal(60, controller.Budget.UiOrOrbFps);
    }

    [Fact]
    public async Task ObjectiveHubCoordinatesParallelRolesPauseResumeAndEmergencyStop()
    {
        var profiles = new PerformanceProfileController(PerformanceProfileKind.Balanced);
        using var hub = new ObjectiveHub(profiles);
        using var orchestrator = new MultiAgentOrchestrator(hub);

        Assert.Equal(AgentRoleKind.Browser, MultiAgentOrchestrator.ClassifyRole("Open browser and inspect URL"));
        Assert.Equal(AgentRoleKind.Code, MultiAgentOrchestrator.ClassifyRole("Refactor and patch git diff"));
        Assert.Equal(AgentRoleKind.System, MultiAgentOrchestrator.ClassifyRole("Check Blender and CPU process"));
        Assert.Equal(AgentRoleKind.Research, MultiAgentOrchestrator.ClassifyRole("Analyze and compare docs"));
        Assert.Equal(AgentRoleKind.Orchestrator, MultiAgentOrchestrator.ClassifyRole("Hello world"));

        using var dir = Workspace.Create();
        var auth1 = new UserAuthority([new ScopeGrant(FileCreationSchema.Definition.Name, dir.Root)]);
        var auth2 = new UserAuthority([new ScopeGrant(FileCreationSchema.Definition.Name, dir.Root)]);
        using var t1 = new ExecutionTask(new RegisteredTools(), auth1.Policy, new AutoAllowChannel(auth1), ExecutionBudget.Default);
        using var t2 = new ExecutionTask(new RegisteredTools(), auth2.Policy, new AutoAllowChannel(auth2), ExecutionBudget.Default);

        var p1 = new StubAgentProvider((_, _) => Task.FromResult(new AgentReply("Code done", [])));
        var p2 = new StubAgentProvider((_, _) => Task.FromResult(new AgentReply("Browser done", [])));

        var outcomes = await orchestrator.RunParallelObjectivesAsync([
            ("Task 1", AgentRoleKind.Code, t1, new UserInstruction("Patch code"), p1, Array.Empty<ConversationMessage>(), false, TimeSpan.FromSeconds(5)),
            ("Task 2", AgentRoleKind.Browser, t2, new UserInstruction("Check page"), p2, Array.Empty<ConversationMessage>(), false, TimeSpan.FromSeconds(5))
        ]);

        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, o => Assert.Equal(ExecutionStatus.ConversationalReply, o.Status));
        Assert.Equal(2, hub.GetSnapshots().Count);
        Assert.NotEmpty(hub.GetEvents());

        // Emergency Stop blocks new objectives until ResetEmergencyStop.
        hub.Stop();
        Assert.True(hub.IsEmergencyStopped);
        using var blockedTask = new ExecutionTask(new RegisteredTools(), auth1.Policy, new AutoAllowChannel(auth1), ExecutionBudget.Default);
        Assert.Throws<RejectedRequest>(() => hub.StartObjective(
            "Blocked", AgentRoleKind.Orchestrator, blockedTask, new UserInstruction("Hi"), p1, [], false, TimeSpan.FromSeconds(5)));

        hub.ResetEmergencyStop();
        Assert.False(hub.IsEmergencyStopped);
    }

    [Fact]
    public async Task BackgroundSchedulerSupportsEventAndOneShotTasksWithZeroIdleTokensAndStop()
    {
        var profiles = new PerformanceProfileController(PerformanceProfileKind.Ultra);
        using var scheduler = new BackgroundScheduler(profiles);
        Assert.Equal(0, scheduler.AiTokenCallsDuringIdle);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventId = scheduler.ScheduleOnEvent("BuildReady", "build.completed", (payload, _) =>
        {
            tcs.TrySetResult(payload);
            return Task.FromResult<string?>("Handled " + payload);
        });

        Assert.Equal(0, scheduler.TriggerEvent("unrelated.event"));
        Assert.Equal(1, scheduler.TriggerEvent("build.completed", "ok-42"));
        Assert.Equal("ok-42", await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Pause and Resume
        var oneShotTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shotId = scheduler.ScheduleOneShot("ImmediateShot", DateTimeOffset.UtcNow.AddMilliseconds(-10), _ =>
        {
            oneShotTcs.TrySetResult(true);
            return Task.FromResult<string?>("done");
        });
        Assert.True(scheduler.Pause(shotId));
        scheduler.Start();
        await Task.Delay(120);
        Assert.False(oneShotTcs.Task.IsCompleted);

        Assert.True(scheduler.Resume(shotId));
        Assert.True(await oneShotTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(scheduler.Cancel(eventId));

        scheduler.Stop();
        Assert.True(scheduler.IsEmergencyStopped);
        Assert.Throws<RejectedRequest>(() => scheduler.Start());
    }

    [Fact]
    public void SystemMetricsServiceSamplesRealWindowsTelemetry()
    {
        var profiles = new PerformanceProfileController(PerformanceProfileKind.Balanced);
        using var metrics = new SystemMetricsService(profiles);
        var first = metrics.Sample(force: true);
        var second = metrics.Sample(force: true);

        Assert.InRange(second.CpuPercent, 0, 100);
        Assert.True(second.MemoryTotalBytes > 0);
        Assert.InRange(second.MemoryPercent, 0, 100);
        Assert.True(second.DiskTotalBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(second.GpuName));
        Assert.Equal(PerformanceProfileKind.Balanced, second.Profile);
        Assert.True(first.TimestampUtc <= second.TimestampUtc);
    }

    [Fact]
    public async Task ConPtyManagerEnforcesPolicyAndRunsIsolatedCmdSession()
    {
        using var dir = Workspace.Create();
        bool allowed = false;
        using var manager = new ConPtyManager(() => allowed, dir.Root);

        Assert.Throws<RejectedRequest>(() => manager.CreateSession(new ConPtyLaunchOptions(dir.Root, "cmd")));

        allowed = true;
        using var session = manager.CreateSession(new ConPtyLaunchOptions(dir.Root, "cmd", 100, 30));
        Assert.True(session.ProcessId > 0);

        var output = new StringBuilder();
        var seenMarker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OutputReceived += chunk =>
        {
            lock (output)
            {
                output.Append(chunk);
                if (output.ToString().Contains("KYNOVELT_PTY_VERIFIED", StringComparison.Ordinal))
                    seenMarker.TrySetResult(true);
            }
        };

        await session.WriteInputAsync("echo KYNOVELT_PTY_VERIFIED\r\nexit\r\n");
        var completed = await Task.WhenAny(seenMarker.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        string captured;
        lock (output) captured = output.ToString();
        Assert.True(completed == seenMarker.Task, $"ConPTY marker not found. IsRunning={session.IsRunning}, ExitCode={session.ExitCode}, Output={captured}");
        session.Resize(120, 35);

        manager.Stop();
        Assert.True(manager.IsEmergencyStopped);
        Assert.Throws<RejectedRequest>(() => manager.CreateSession(new ConPtyLaunchOptions(dir.Root, "cmd")));
    }

    [Fact]
    public void ProviderErrorClassifierAndBlenderDiscoveryMatchExpectedContracts()
    {
        var quota = ProviderErrorClassifier.Classify(new ChatGptFailure(ChatGptStatus.LimitReached, "Plan quota reached", httpStatus: 429, requestId: "req-1", retryAfterSeconds: 30));
        Assert.Equal(ProviderErrorCategory.UsageQuotaExhausted, quota.Category);
        Assert.Equal(429, quota.HttpStatus);
        Assert.Equal(30, quota.RetryAfterSeconds);
        Assert.Equal("req-1", quota.RequestId);
        Assert.True(quota.NoPaidApiFallback);

        var auth = ProviderErrorClassifier.Classify(new ProviderFailure("Unauthorized") { HttpStatus = 401 });
        Assert.Equal(ProviderErrorCategory.Authentication, auth.Category);

        var blenderCatalog = CommandCatalog.Create(new CommandCatalogOptions(AllowBlender: true));
        Assert.False(blenderCatalog.IsCommandEnabled("blender"));
        string? discovered = CommandCatalog.DiscoverBlenderExecutable();
        Assert.Equal(discovered != null, blenderCatalog.IsCommandEnabled("blender-version"));
        if (discovered != null)
        {
            var entry = blenderCatalog.Find("blender-version");
            Assert.NotNull(entry);
            Assert.True(entry!.Enabled);
            Assert.Equal(discovered, entry.ExecutablePath);
        }
    }
}
