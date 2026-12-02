using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public sealed class UnifiedExecutionTests
{
    private sealed class CapturingAgentConnection(Func<AgentRequest, CancellationToken, Task<AgentReply>> respond)
        : IDesktopConnection, IAgentProvider
    {
        public int Calls;
        public List<AgentRequest> Requests { get; } = [];
        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token) =>
            throw new InvalidOperationException("Expected agent request.");
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            lock (Requests) Requests.Add(request);
            return respond(request, token);
        }
        public void Dispose() { }
    }

    private sealed class FakeGraphicalTarget : IGraphicalTarget
    {
        private int inspectCalls;
        private int applyCalls;
        private int captureCalls;
        public int InspectCalls => Volatile.Read(ref inspectCalls);
        public int ApplyCalls => Volatile.Read(ref applyCalls);
        public int CaptureCalls => Volatile.Read(ref captureCalls);
        public bool FailOnApply { get; set; }
        public string TextState { get; private set; } = "0 characters";

        public IReadOnlyList<UiNode> Inspect(UiWindow window, CancellationToken token)
        {
            Interlocked.Increment(ref inspectCalls);
            token.ThrowIfCancellationRequested();
            return
            [
                new UiNode("practice-text", "Sample text input", "Edit", "1.1", "", "10,10,200,40",
                    UiEffect.SetValue, Enabled: true, Offscreen: false, Stamp: TextState, DisplayState: TextState),
                new UiNode("practice-press", "Increment counter", "Button", "1.2", "", "10,50,140,80",
                    UiEffect.Invoke, Enabled: true, Offscreen: false, Stamp: "Count 0", DisplayState: "Count 0")
            ];
        }

        public UiReadback Apply(UiWindow window, UiNode expected, string? text, int? position, Action beforeEffect, CancellationToken token)
        {
            Interlocked.Increment(ref applyCalls);
            token.ThrowIfCancellationRequested();
            if (FailOnApply)
                throw new InvalidOperationException("Simulated apply failure.");
            beforeEffect();
            if (expected.Effect == UiEffect.SetValue)
            {
                TextState = $"{text?.Length ?? 0} characters";
                return new UiReadback($"Set text to {TextState}.", "Separate UI Automation state read-back", Matched: true);
            }
            return new UiReadback("Invoked button (Count 1).", "Separate UI Automation state read-back", Matched: true);
        }

        public UiPixels Capture(UiWindow window, CancellationToken token)
        {
            Interlocked.Increment(ref captureCalls);
            return new UiPixels(2, 2, 96, new byte[16], new UiCaptureGeometry(window, 0, 0, 2, 2));
        }

        public UiCaptureGeometry CaptureGeometry(UiWindow window) => new(window, 0, 0, 2, 2);
    }

    private sealed class TestCompositeRegistry : IToolRegistry
    {
        private readonly Dictionary<string, IToolRegistry> owners = new(StringComparer.Ordinal);
        public IReadOnlyList<ToolSchema> Declarations { get; }

        public TestCompositeRegistry(params IToolRegistry[] registries)
        {
            var schemas = new List<ToolSchema>();
            var wireNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var registry in registries)
            {
                foreach (var schema in registry.Declarations)
                {
                    if (!owners.TryAdd(schema.Name, registry))
                        throw new ArgumentException($"Duplicate tool '{schema.Name}'.", nameof(registries));
                    if (!wireNames.Add(schema.WireName))
                        throw new ArgumentException($"Duplicate wire tool '{schema.WireName}'.", nameof(registries));
                    schemas.Add(schema);
                }
            }
            Declarations = schemas.AsReadOnly();
        }

        public ITool Resolve(string name) =>
            owners.TryGetValue(name, out var registry) ? registry.Resolve(name) : throw new RejectedRequest("Unsupported tool.");
    }

    private sealed class RecordingApprovalChannel(Func<ApprovalRequest, bool> shouldApprove) : IApprovalChannel
    {
        private readonly UserAuthority? authority;
        public List<ApprovalRequest> Requests { get; } = [];

        public RecordingApprovalChannel(UserAuthority authority, Func<ApprovalRequest, bool> shouldApprove)
            : this(shouldApprove) => this.authority = authority;

        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            Requests.Add(request);
            bool approve = shouldApprove(request);
            return Task.FromResult(approve ? authority!.Approve(request) : null);
        }
    }

    private sealed class FakeTrayHost : ITrayHost
    {
        public bool IsAvailable => true;
        public string StatusDetail => "System tray active (test)";
        public List<(string Title, string Body)> Notifications { get; } = [];
        public event Action? OpenRequested { add { } remove { } }
        public event Action? ReviewApprovalRequested;
        public event Action? PauseToggleRequested { add { } remove { } }
        public event Action? EmergencyStopRequested { add { } remove { } }
        public event Action? ExitRequested { add { } remove { } }
        public bool Initialize() => true;
        public void UpdateState(ExecutionLifecycleState state, bool isPaused, bool hasPending, string summary) { }
        public void ShowGenericNotification(string title, string body) => Notifications.Add((title, body));
        public void TriggerReviewApproval() => ReviewApprovalRequested?.Invoke();
        public void Dispose() { }
    }

    private sealed class FakeSessionLifecycleSource : ISessionLifecycleSource
    {
        public event Action? SessionLocked;
        public event Action? SessionUnlocked;
        public event Action? PowerSuspending;
        public event Action? PowerResumed;
        public event Action? DisplayChanged;
        public event Action? SessionEnding { add { } remove { } }
        public void RaiseLock() => SessionLocked?.Invoke();
        public void RaiseUnlock() => SessionUnlocked?.Invoke();
        public void RaiseSuspend() => PowerSuspending?.Invoke();
        public void RaiseResume() => PowerResumed?.Invoke();
        public void RaiseDisplayChanged() => DisplayChanged?.Invoke();
        public void Dispose() { }
    }

    private static Task OnDesktop(Func<Task> test, int timeoutSeconds = 20)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
            ui.BeginInvoke(new Action(async () =>
            {
                try { await test(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { ui.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
    }

    private static async Task WaitForReviewAsync(WorkspaceViewModel vm)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (vm.Pending == null) await Task.Delay(10, limit.Token);
    }

    private static WorkspaceViewModel ConfigureUnifiedVm(
        CapturingAgentConnection provider,
        LocalStore? store = null,
        BackgroundServices? services = null,
        bool visionConfirmed = false)
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, store, backgroundServices: services);
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.Protocol = ApiProtocol.ChatCompletions;
        vm.Form.DisplayName = "Unified offline fixture";
        vm.Form.Model = "unified-model";
        vm.Form.Tools = true;
        vm.Form.Vision = visionConfirmed;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
        return vm;
    }

    [Fact]
    public Task OrdinaryChatComposesAuthorizedNonVisionScopesWithoutManualFlagsAndExcludesUngrantedScopes() => OnDesktop(async () =>
    {
        using var workspaceDir = KYNOVELT.Tools.Workspace.Create();
        var fixtureExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe"));
        var fixtureSha = CommandCatalog.PinExecutable(fixtureExe).Sha256;
        var commands = new CommandCatalog([
            .. CommandCatalog.CreateDefault().Entries,
            new CommandCatalogEntry("fixture-echo", "Fixture Echo", fixtureExe, "Echo", true, null, 10, 20, ["--echo"], true)
        ]);
        var apps = new ApplicationCatalog([
            new ApprovedApplicationEntry("fixture-app", "Fixture App", fixtureExe, fixtureSha, ApprovedByUser: true, "Test", Available: true, AllowArguments: true)
        ]);

        var provider = new CapturingAgentConnection((req, _) =>
        {
            if (req.Exchanges.Count == 0)
            {
                return Task.FromResult(new AgentReply("Run authorized tools", [
                    new ToolRequest("c-create", "file.create", """{"fileName":"unified.txt","content":"Unified content."}"""),
                    new ToolRequest("c-term", "terminal.run", """{"commandId":"fixture-echo","arguments":["hello"]}""")
                ]));
            }
            if (req.Exchanges.Count == 1)
            {
                return Task.FromResult(new AgentReply("Copy created file under FullAccess", [
                    new ToolRequest("c-copy", "file.copy", """{"path":"unified.txt","destination":"unified-copy.txt"}""")
                ]));
            }
            return Task.FromResult(new AgentReply("Unified chat task completed.", []));
        });

        await using var vm = ConfigureUnifiedVm(provider, visionConfirmed: true);
        vm.UseTerminalCatalogs(commands, apps);
        vm.ComputerUseEnabled = true;

        Assert.True(vm.GrantWorkspace(workspaceDir.Root, writable: true));
        vm.AllowTerminalExecution = true;
        vm.ShareTerminalOutput = true;
        vm.AllowApplicationControl = true;

        Assert.Contains("Workspace:", vm.ActiveScopeSummary);
        Assert.Contains("Terminal & Apps", vm.ActiveScopeSummary);
        Assert.Contains("Computer Use: On (No target)", vm.ActiveScopeSummary);

        // FullAccess: Routine (file.create) and Sensitive (file.copy) run without review, while HighImpact (terminal.run) STILL requires approval.
        Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
        vm.Input = "Create unified.txt, run echo, and copy unified.txt";
        var run = vm.SubmitAsync();
        await WaitForReviewAsync(vm);

        var pending = Assert.IsType<ApprovalRequest>(vm.Pending);
        Assert.Equal("terminal.run", pending.Action.Tool);
        Assert.Equal(Risk.HighImpact, pending.Action.Risk);
        Assert.True(vm.Decide(pending, true));
        await run;

        Assert.Equal("Verified", vm.Inspected!.State);
        Assert.Equal("Unified content.", await File.ReadAllTextAsync(Path.Combine(workspaceDir.Root, "unified.txt")));
        Assert.Equal("Unified content.", await File.ReadAllTextAsync(Path.Combine(workspaceDir.Root, "unified-copy.txt")));

        var offeredNames = provider.Requests[0].Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var offeredWireNames = provider.Requests[0].Tools.Select(t => t.WireName).ToArray();
        Assert.Equal(offeredWireNames.Length, offeredWireNames.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("file.create", offeredNames);
        Assert.Contains("file.copy", offeredNames);
        Assert.Contains("project.overview", offeredNames);
        Assert.Contains("terminal.run", offeredNames);
        Assert.Contains("application.launch", offeredNames);
        Assert.DoesNotContain("vision.authorize_image", offeredNames);
        Assert.All(provider.Requests, r => Assert.Null(r.Image));

        // Revoking workspace + disabling terminal/app scopes removes those tools on the next ordinary Chat objective.
        vm.RemoveWorkspace();
        vm.AllowTerminalExecution = false;
        vm.AllowApplicationControl = false;

        var checkProvider = new CapturingAgentConnection((_, _) => Task.FromResult(new AgentReply("Done.", [])));
        await using var vmMinimal = ConfigureUnifiedVm(checkProvider);
        vmMinimal.Input = "Minimal chat";
        await vmMinimal.SubmitAsync();
        var minimalTools = checkProvider.Requests[0].Tools.Select(t => t.Name).ToArray();
        Assert.Equal(["file.create"], minimalTools);
    });

    [Theory]
    [InlineData(PermissionMode.AskMe)]
    [InlineData(PermissionMode.ApproveForMe)]
    [InlineData(PermissionMode.FullAccess)]
    public async Task UnifiedCompositeRegistryEnforcesPermissionModesAcrossAllNonVisionToolsWithoutWireCollisions(PermissionMode mode)
    {
        using var workspaceDir = KYNOVELT.Tools.Workspace.Create();
        var recoveryDir = Directory.CreateTempSubdirectory("KYNOVELT-unified-rec-").FullName;
        var scope = AuthorizedWorkspace.Open(workspaceDir.Root, writable: true);
        var journal = new RecoveryJournal(recoveryDir);
        using var processes = new ProcessSessionRegistry();
        try
        {
        var fixtureExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe"));
        var fixtureSha = CommandCatalog.PinExecutable(fixtureExe).Sha256;
        var commands = new CommandCatalog([
            .. CommandCatalog.CreateDefault().Entries,
            new CommandCatalogEntry("fixture-echo", "Fixture Echo", fixtureExe, "Echo", true, null, 10, 20, ["--echo"], true)
        ]);
        var apps = new ApplicationCatalog([
            new ApprovedApplicationEntry("fixture-app", "Fixture App", fixtureExe, fixtureSha, ApprovedByUser: true, "Test", Available: true, AllowArguments: false)
        ]);
        var target = new FakeGraphicalTarget();
        var window = new UiWindow(0x1234, 9999, DateTime.UtcNow, fixtureExe, fixtureSha,
            "KYNOVELT — Graphical practice", "HwndWrapper[Aura]", 96, "0, 0 · 2 × 2", "DISPLAY1", Foreground: true);
        var worker = new GraphicalWorker();
        var session = new GraphicalSession(window, target, worker);

        var fsTools = FilesystemTool.Register(scope, journal, "https://unified.invalid/v1/responses", _ => false);
        var projectTools = ProjectTool.Register(scope, journal, processes, commands, "https://unified.invalid/v1/responses", _ => false);
        var termTools = TerminalTool.Register(processes, commands, apps, scope.Root, "applications://approved", scope.Root,
            true, "https://unified.invalid/v1/responses", _ => false, true, true);
        var uiTools = GraphicalTool.Register(session, _ => false);

        var composite = new TestCompositeRegistry(fsTools, projectTools, termTools, uiTools);
        Assert.Equal(composite.Declarations.Count, composite.Declarations.Select(d => d.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(composite.Declarations.Count, composite.Declarations.Select(d => d.WireName).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(composite.Declarations, d => d.Name.StartsWith("vision.", StringComparison.Ordinal));

        var authority = new UserAuthority(composite.Declarations.Select(d => new ScopeGrant(
            d.Name,
            d.Name.StartsWith("ui.", StringComparison.Ordinal) ? session.Scope :
            d.Name.StartsWith("application.", StringComparison.Ordinal) ? "applications://approved" :
            scope.Root)));
        authority.ChangeMode(mode);

        var approvals = new RecordingApprovalChannel(authority, _ => true);
        using var task = new ExecutionTask(composite, authority.Policy, approvals, ExecutionTask.AgentBudget);

        var treeObs = await session.InspectAsync(default);
        string textRef = treeObs.Single(o => o.Node.Id == "practice-text").Reference;

        var treeRes = await task.DispatchAsync(new ToolRequest("r-tree", "ui.tree", "{}"), default);
        Assert.Equal(ExecutionStatus.Verified, treeRes.Status);

        // Refresh reference since ui.tree replaced observation refs
        using var treeJson = JsonDocument.Parse(treeRes.ModelData!);
        textRef = treeJson.RootElement.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "practice-text").GetProperty("element").GetString()!;

        var uiSetRes = await task.DispatchAsync(new ToolRequest("r-ui", "ui.set_value",
            JsonSerializer.Serialize(new { element = textRef, text = "hello" })), default);
        Assert.Equal(ExecutionStatus.Verified, uiSetRes.Status);

        var fsCreateRes = await task.DispatchAsync(new ToolRequest("r-fs-create", "file.create",
            """{"fileName":"sample.txt","content":"abc"}"""), default);
        Assert.Equal(ExecutionStatus.Verified, fsCreateRes.Status);

        var fsCopyRes = await task.DispatchAsync(new ToolRequest("r-fs-copy", "file.copy",
            """{"path":"sample.txt","destination":"sample-copy.txt"}"""), default);
        Assert.Equal(ExecutionStatus.Verified, fsCopyRes.Status);

        var termRes = await task.DispatchAsync(new ToolRequest("r-term", "terminal.run",
            """{"commandId":"fixture-echo","arguments":["hi"]}"""), default);
        Assert.Equal(ExecutionStatus.Verified, termRes.Status);

        var reviewedTools = approvals.Requests.Select(r => r.Action.Tool).ToArray();
        switch (mode)
        {
            case PermissionMode.AskMe:
                Assert.Equal(["ui.tree", "ui.set_value", "file.create", "file.copy", "terminal.run"], reviewedTools);
                break;
            case PermissionMode.ApproveForMe:
                Assert.Equal(["ui.set_value", "file.copy", "terminal.run"], reviewedTools);
                break;
            case PermissionMode.FullAccess:
                Assert.Equal(["terminal.run"], reviewedTools);
                break;
        }
        }
        finally { if (Directory.Exists(recoveryDir)) Directory.Delete(recoveryDir, recursive: true); }
    }

    [Fact]
    public async Task GraphicalRevocationAndDisposedCalculatorRejectWithScopeOrPermissionWithoutMisleadingFailure()
    {
        using var workspaceDir = KYNOVELT.Tools.Workspace.Create();
        var recoveryDir = Directory.CreateTempSubdirectory("KYNOVELT-mixed-rec-").FullName;
        var scope = AuthorizedWorkspace.Open(workspaceDir.Root, writable: true);
        var journal = new RecoveryJournal(recoveryDir);
        try
        {
        var target = new FakeGraphicalTarget();
        var window = new UiWindow(0x2234, 9999, DateTime.UtcNow, "C:\\fixture\\KYNOVELT.Desktop.exe", new string('A', 64),
            "KYNOVELT — Graphical practice", "HwndWrapper[Aura]", 96, "0, 0 · 2 × 2", "DISPLAY1", Foreground: true);
        var worker = new GraphicalWorker();
        var session = new GraphicalSession(window, target, worker);

        var fsTools = FilesystemTool.Register(scope, journal, null, _ => false);
        var uiTools = GraphicalTool.Register(session, _ => false);
        var composite = new TestCompositeRegistry(fsTools, uiTools);

        var authority = new UserAuthority(composite.Declarations.Select(d =>
            new ScopeGrant(d.Name, d.Name.StartsWith("ui.", StringComparison.Ordinal) ? session.Scope : scope.Root)));
        authority.ChangeMode(PermissionMode.FullAccess);

        // Pre-inspect and pre-validate ui.invoke BEFORE revocation, then revoke right inside approval review.
        var initialTree = await session.InspectAsync(default);
        string pressRef = initialTree.Single(o => o.Node.Id == "practice-press").Reference;
        var invokeTool = uiTools.Resolve("ui.invoke");
        var details = invokeTool.Validate(JsonSerializer.Serialize(new { element = pressRef }), default);

        var approvalChannel = new RecordingApprovalChannel(authority, req =>
        {
            if (req.Action.Tool == "ui.invoke")
                session.Revoke(); // Simulate minimize/hide/lock/sleep/display/revoke after review starts
            return true;
        });

        // Under AskMe, approval review runs after Validate; revoking during review causes ExecuteAsync to reject cleanly.
        authority.ChangeMode(PermissionMode.AskMe);
        using var mixedTask = new ExecutionTask(composite, authority.Policy, approvalChannel, ExecutionTask.AgentBudget);

        var fsBefore = await mixedTask.DispatchAsync(new ToolRequest("m-fs-1", "file.create", """{"fileName":"before.txt","content":"ok"}"""), default);
        Assert.Equal(ExecutionStatus.Verified, fsBefore.Status);

        var uiAfterRevoke = await mixedTask.DispatchAsync(new ToolRequest("m-ui-1", "ui.invoke",
            JsonSerializer.Serialize(new { element = pressRef })), default);
        Assert.Equal(ExecutionStatus.Rejected, uiAfterRevoke.Status);
        Assert.Equal(FailureKind.ScopeOrPermission, uiAfterRevoke.Failure);
        Assert.Equal(0, target.ApplyCalls);

        // Direct ExecuteAsync on a revoked session also rejects with ScopeOrPermission (never ExecutionFailed).
        var directRevoked = await invokeTool.ExecuteAsync(details, new ActionExecutionContext(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1), default));
        Assert.Equal(ExecutionStatus.Rejected, directRevoked.Status);
        Assert.Equal(FailureKind.ScopeOrPermission, directRevoked.Failure);

        // Non-graphical filesystem tool in the same mixed task remains clean and operational after graphical revocation.
        var fsAfter = await mixedTask.DispatchAsync(new ToolRequest("m-fs-2", "file.create", """{"fileName":"after.txt","content":"still ok"}"""), default);
        Assert.Equal(ExecutionStatus.Verified, fsAfter.Status);

        // Subsequent ui.tree validation on revoked session rejects without touching target.Inspect.
        int inspectsBefore = target.InspectCalls;
        var subsequentUi = await mixedTask.DispatchAsync(new ToolRequest("m-ui-2", "ui.tree", "{}"), default);
        Assert.Equal(ExecutionStatus.Rejected, subsequentUi.Status);
        Assert.Equal(inspectsBefore, target.InspectCalls);

        // Disposed CalculatorWindows rejects CalculatorTool.Validate and CalculatorTool.ExecuteAsync with ScopeOrPermission.
        var disposedCalc = (CalculatorWindows)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CalculatorWindows));
        typeof(CalculatorWindows).GetField("disposed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(disposedCalc, 1);
        Assert.True(disposedCalc.IsDisposed);
        var calcTool = new CalculatorTool(disposedCalc, worker);
        Assert.Throws<RejectedRequest>(() => calcTool.Validate("""{"left":2,"operation":"add","right":3}""", default));
        var calcExec = await calcTool.ExecuteAsync(new ActionDetails("ui://calculator/test", "Windows Calculator display", "{}", "preview"),
            new ActionExecutionContext(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1), default));
        Assert.Equal(ExecutionStatus.Rejected, calcExec.Status);
        Assert.Equal(FailureKind.ScopeOrPermission, calcExec.Failure);
        }
        finally { if (Directory.Exists(recoveryDir)) Directory.Delete(recoveryDir, recursive: true); }
    }

    [Fact]
    public Task DesktopLifecycleRevocationBackgroundReadinessEmergencyStopAndIdleSafetyWork() => OnDesktop(async () =>
    {
        string storeRoot = Directory.CreateTempSubdirectory("KYNOVELT-unified-bg-").FullName;
        using var workspaceDir = KYNOVELT.Tools.Workspace.Create();
        try
        {
        var tray = new FakeTrayHost();
        var sessionSource = new FakeSessionLifecycleSource();
        var services = new BackgroundServices(
            () => tray,
            () => new NullGlobalShortcutHost(),
            new InMemoryStartupRegistration(),
            () => sessionSource);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CapturingAgentConnection(async (req, token) =>
        {
            if (req.Exchanges.Count == 0)
            {
                await gate.Task.WaitAsync(token);
                return new AgentReply("Create background file", [
                    new ToolRequest("bg-1", "file.create", """{"fileName":"bg-check.txt","content":"background ok"}""")
                ]);
            }
            return new AgentReply("Background task verified.", []);
        });

        using var store = new LocalStore(storeRoot);
        await using var vm = ConfigureUnifiedVm(provider, store, services);
        vm.CloseToTray = true;
        vm.ConfirmTrayHideExplained();
        vm.EnableApprovalNotifications = true;
        vm.ComputerUseEnabled = true;
        Assert.True(vm.GrantWorkspace(workspaceDir.Root, writable: true));

        bool visible = true;
        vm.HideRequested += () => { visible = false; vm.SetPresentationState(WindowPresentationState.HiddenInTray); };
        vm.RestoreRequested += () => { visible = true; vm.SetPresentationState(WindowPresentationState.Foreground); };

        // Idle instance performs zero inference calls.
        await Task.Delay(50);
        Assert.Equal(0, provider.Calls);

        // Background readiness when hidden in tray: non-graphical task proceeds to WaitingForApproval and notifies generically.
        vm.Input = "Run while hidden";
        var bgRun = vm.SubmitAsync();
        vm.RequestHideToTray();
        Assert.False(visible);
        Assert.Equal(WindowPresentationState.HiddenInTray, vm.PresentationState);
        Assert.Equal("Computer Use: On · Foreground required", vm.ComputerUseBadge);

        gate.SetResult();
        await WaitForReviewAsync(vm);
        Assert.Equal(ExecutionLifecycleState.WaitingForApproval, vm.ExecutionState);
        Assert.Single(tray.Notifications);

        // While hidden/minimized, foreground-only Decide must refuse until restored to foreground.
        Assert.False(vm.Decide(vm.Pending, true));
        tray.TriggerReviewApproval();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.True(visible);
        Assert.Equal(WindowPresentationState.Foreground, vm.PresentationState);
        Assert.True(vm.Decide(vm.Pending, true));
        await bgRun;
        Assert.Equal("Verified", vm.Inspected!.State);

        // Minimize, lock, suspend, and display change restrict/invalidate graphical availability cleanly.
        vm.SetPresentationState(WindowPresentationState.Minimized);
        Assert.Equal("Computer Use: On · Foreground required", vm.ComputerUseBadge);
        vm.SetPresentationState(WindowPresentationState.Foreground);
        Assert.Equal("Computer Use: On · No target", vm.ComputerUseBadge);

        sessionSource.RaiseLock();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Equal("Computer Use: On · Foreground required", vm.ComputerUseBadge);
        sessionSource.RaiseUnlock();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Equal("Computer Use: On · No target", vm.ComputerUseBadge);

        sessionSource.RaiseSuspend();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Equal("Computer Use: On · Foreground required", vm.ComputerUseBadge);
        sessionSource.RaiseDisplayChanged();
        await Dispatcher.Yield(DispatcherPriority.Background);

        // Emergency stop latches stopped and blocks further inference.
        int callsBeforeStop = provider.Calls;
        vm.EmergencyStop();
        Assert.Equal(ExecutionLifecycleState.Stopped, vm.ExecutionState);
        Assert.False(vm.CanSend);
        vm.Input = "Blocked after emergency stop";
        await vm.SubmitAsync();
        Assert.Equal(callsBeforeStop, provider.Calls);
        }
        finally
        {
            if (Directory.Exists(storeRoot)) Directory.Delete(storeRoot, recursive: true);
        }
    });
}
