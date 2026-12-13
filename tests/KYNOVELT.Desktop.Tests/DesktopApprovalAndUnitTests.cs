using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Tools;
using KYNOVELT.Voice;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 0, true)]
    [InlineData(2, 0, true)]
    [InlineData(1, 3, false)]
    [InlineData(2, 3, false)]
    [InlineData(3, 3, true)]
    [InlineData(4, 0, false)]
    public void ForegroundMatchingRequiresTheExactOwnedModalWhenOneIsActive(int foreground, int popup, bool expected) =>
        Assert.Equal(expected, DesktopTarget.MatchesSurface(foreground, 1, 2, popup));

    [Fact]
    public async Task ForegroundHandoffRequiresTwoMatchingFreshSamples()
    {
        var first = new DesktopTarget.Geometry(0, 0, 100, 80, 96, 1, "test");
        var moved = first with { Left = 8 };
        var observations = new Queue<DesktopTarget.Geometry?>([first, null, first, moved, moved]);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var ready = await DesktopForegroundHandoff.WaitAsync(_ => Task.FromResult(observations.Dequeue()),
            () => false, TimeProvider.System, guard.Token);

        Assert.True(ready);
        Assert.Empty(observations);
    }

    [Fact]
    public async Task ForegroundHandoffHonorsCancellationBeforeAValidSampleCanResumeIt()
    {
        using var cancellation = new CancellationTokenSource();
        var window = new DesktopTarget.Geometry(0, 0, 100, 80, 96, 1, "test");
        int samples = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DesktopForegroundHandoff.WaitAsync(_ =>
        {
            samples++;
            if (samples == 2) cancellation.Cancel();
            return Task.FromResult<DesktopTarget.Geometry?>(window);
        }, () => false, TimeProvider.System, cancellation.Token));
        Assert.Equal(2, samples);
    }

    [Fact]
    public Task MinimizedWorkspaceApprovalShowsSummaryAndPreservesWorkModeAcrossRestore() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-approval-flow-");
        try
        {
            var provider = new AgentFixture((request, _) =>
                Task.FromResult(request.Exchanges.Count == 0
                    ? ActionReply("file.create", new { fileName = "approved.txt", content = "exact" }, 0)
                    : new AgentReply("Created approved.txt.", [])));
            await using var vm = AgentDesktop(provider);
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            vm.Settings.Execute(null);
            Assert.True(vm.InSettings);

            bool restored = false;
            vm.RestoreRequested += () =>
            {
                restored = true;
                vm.SetPresentationState(WindowPresentationState.Foreground);
            };
            vm.SetPresentationState(WindowPresentationState.Minimized);

            vm.BarInput = "Create approved.txt";
            var running = vm.SubmitBarAsync();
            await WaitForReview(vm);

            Assert.True(vm.CanReview);
            Assert.Contains("file.create", vm.PendingReviewSummary);
            Assert.Contains("approved.txt", vm.PendingReviewSummary);
            // Minimized workspace cannot decide before foreground restore.
            Assert.False(vm.Decide(vm.Pending, true));
            Assert.False(File.Exists(Path.Combine(root.FullName, "approved.txt")));

            vm.OpenFullWorkspace.Execute(null);
            Assert.True(restored);
            Assert.Equal(WindowPresentationState.Foreground, vm.PresentationState);
            Assert.True(vm.InWorkMode);
            Assert.True(vm.ShowInspector);

            Assert.True(vm.Decide(vm.Pending, true));
            await running;

            Assert.False(vm.CanReview);
            Assert.Empty(vm.PendingReviewSummary);
            Assert.Equal("exact", File.ReadAllText(Path.Combine(root.FullName, "approved.txt")));
        }
        finally
        {
            root.Delete(true);
        }
    });

    [Theory]
    [InlineData("approve", true)]
    [InlineData("deny", false)]
    public Task SpokenAskReviewUsesThePendingReceipt(string phrase, bool approved) => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-voice-approval-");
        try
        {
            var provider = new AgentFixture((request, _) => Task.FromResult(request.Exchanges.Count == 0
                ? ActionReply("file.create", new { fileName = "voice.txt", content = "reviewed" }, 0)
                : new AgentReply("Finished.", [])));
            await using var vm = AgentDesktop(provider);
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            vm.Work.Execute(null);
            var audio = new RealWorldDesktopAndVisualE2ETests.CompanionAudioFixture(phrase);
            VoiceSessionCoordinator? voice = null;
            vm.CompanionVoiceFactory = (config, _) => voice = new(audio, audio, audio, audio,
                new EnergyVoiceActivityDetector(silenceTimeoutMs: 50, minSpeechMs: 50), config: config);
            vm.VoiceModeActive = true;
            await vm.StartCompanionVoiceAsync();
            vm.Input = "Create voice.txt";
            var running = vm.SubmitComposerAsync();
            await WaitForReview(vm);
            for (int i = 0; i < 100 && voice?.ListeningForApproval != true; i++) await Task.Delay(20);
            Assert.Contains("Permission needed", audio.Spoken);
            Assert.Contains("approve", audio.Spoken);
            Assert.True(voice?.ListeningForApproval);
            audio.Emit(.25f);
            audio.Emit(0);
            await running.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.CanReview);
            Assert.Equal(approved, File.Exists(Path.Combine(root.FullName, "voice.txt")));
        }
        finally { root.Delete(true); }
    });

    [Fact]
    public Task ApprovalCancellationAndTimeoutClearPendingReviewWithoutExecuting() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-approval-timeout-");
        try
        {
            var provider = new AgentFixture((request, _) =>
                Task.FromResult(ActionReply("file.create", new { fileName = "never.txt", content = "blocked" }, 0)));
            await using var vm = AgentDesktop(provider);
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            vm.Work.Execute(null);
            vm.Input = "Try creating never.txt";
            var running = vm.SubmitComposerAsync();
            await WaitForReview(vm);

            var request = Assert.IsType<ApprovalRequest>(vm.Pending);
            Assert.NotEmpty(vm.PendingReviewSummary);
            vm.CancelCurrent();
            await running;

            Assert.Null(vm.Pending);
            Assert.False(vm.CanReview);
            Assert.Empty(vm.PendingReviewSummary);
            Assert.False(vm.Decide(request, true));
            Assert.False(File.Exists(Path.Combine(root.FullName, "never.txt")));

            // Verify ReviewAsync also clears pending state when the caller's review token cancels (as on timeout).
            using var shortToken = new CancellationTokenSource();
            var reviewTask = ((IApprovalChannel)vm).ReviewAsync(request, shortToken.Token);
            shortToken.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reviewTask);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Null(vm.Pending);
            Assert.False(vm.CanReview);
        }
        finally
        {
            root.Delete(true);
        }
    });

    [Theory]
    [InlineData("", false)]
    [InlineData("Hello ordinary text", true)]
    [InlineData("Unicode αβγ 123", true)]
    [InlineData("Line1\nLine2", false)]
    [InlineData("Tab\tText", false)]
    [InlineData("Zero\u200BWidth", false)]
    public void DesktopTargetOrdinaryTextValidatesBoundsAndControlCharacters(string text, bool expected)
    {
        Assert.Equal(expected, DesktopTarget.OrdinaryText(text));
    }

    [Fact]
    public void DesktopTargetOrdinaryTextRejectsOversizedAndSurrogateText()
    {
        Assert.True(DesktopTarget.OrdinaryText(new string('a', 256)));
        Assert.False(DesktopTarget.OrdinaryText(new string('a', 257)));
        Assert.False(DesktopTarget.OrdinaryText("Emoji \uD83D\uDE00"));
    }

    [Fact]
    public void DesktopTargetSameControlRequiresMatchingIdentityFieldsAndIgnoresBoundsAndState()
    {
        var a = new DesktopTarget.Node("42.1", "42", "CheckBox", "Advanced view", "Off", "10,20,100,40", "toggle", true);
        var movedAndToggled = a with { State = "On", Bounds = "20,30,110,50", Enabled = false };
        var differentRuntime = a with { Runtime = "42.2" };
        var differentPattern = a with { Pattern = "select" };
        Assert.True(DesktopTarget.SameControl(a, movedAndToggled));
        Assert.False(DesktopTarget.SameControl(a, differentRuntime));
        Assert.False(DesktopTarget.SameControl(a, differentPattern));
    }

    [Fact]
    public async Task DesktopOperationsValidatesInputsSecretsAndMissingTargetsWithoutUiInteraction()
    {
        const string secret = "sk-fixture-secret-marker";
        var desk = new DesktopOperations([], new GraphicalWorker(), "https://api.openai.com/v1/responses",
            s => s.Contains(secret, StringComparison.Ordinal));
        var registry = desk.Register();

        // When no BuiltIn window is enrolled, only the 4 safe discovery/state tools are registered.
        Assert.Equal(["window.list", "window.observe", "window.focus", "window.set_state"],
            registry.Declarations.Select(d => d.Name).ToArray());

        var listTool = registry.Resolve("window.list");
        var listDetails = listTool.Validate("{}");
        Assert.Throws<RejectedRequest>(() => listTool.Validate("""{"extra":"nope"}"""));

        var authority = new UserAuthority(registry.Declarations.Select(d => new ScopeGrant(d.Name, desk.Scope)));
        using var task = new ExecutionTask(registry, authority.Policy, new AutoApproveChannel(authority), ExecutionBudget.Default);
        var listResult = await task.DispatchAsync(new ToolRequest("call-list", "window.list", "{}"), default);
        Assert.Equal(ExecutionStatus.Verified, listResult.Status);
        Assert.Equal("[]", listResult.ModelData);

        var observeTool = registry.Resolve("window.observe");
        Assert.Throws<RejectedRequest>(() => observeTool.Validate("""{"target":"missing-id"}"""));
        Assert.Throws<RejectedRequest>(() => observeTool.Validate(new string('a', 513)));

        var setStateTool = registry.Resolve("window.set_state");
        Assert.Throws<RejectedRequest>(() => setStateTool.Validate("""{"element":"expired-token","state":"On"}"""));
        Assert.Throws<RejectedRequest>(() => setStateTool.Validate(JsonSerializer.Serialize(new { element = secret, state = "On" })));
    }

    [Fact]
    public async Task ObjectiveVerifierControlStateReportsObserverOutcomesAndHandlesFailures()
    {
        using var scope = KYNOVELT.Tools.Workspace.Create();
        var auth = AuthorizedWorkspace.Open(scope.Root, writable: false);
        var observer = new StubControlObserver();
        var verifier = new FilesystemTool.ObjectiveVerifier(auth, "Check control state", _ => false, observer);
        var registry = new RegisteredTools((verifier.Schema, () => verifier));
        var authority = new UserAuthority([new ScopeGrant(verifier.Schema.Name, auth.Root)]);
        using var task = new ExecutionTask(registry, authority.Policy, new AutoApproveChannel(authority), ExecutionBudget.Default);

        var ok = await task.DispatchAsync(new ToolRequest("c1", "objective.verify",
            """{"checks":[{"kind":"controlState","path":"el-ok","expected":"On"},{"kind":"controlState","path":"el-fail","expected":"On"},{"kind":"controlState","path":"el-throw","expected":"On"}]}"""), default);
        Assert.Equal(ExecutionStatus.Verified, ok.Status);
        var evidence = Assert.IsType<ObjectiveEvidence>(ok.Evidence);
        Assert.Equal(RequirementState.Verified, evidence.Requirements[0].State);
        Assert.Equal(RequirementState.Failed, evidence.Requirements[1].State);
        Assert.Equal(RequirementState.Unverifiable, evidence.Requirements[2].State);
    }

    [Fact]
    public async Task GraphicalWorkerRejectsConcurrentCallsAndRespectsCancellation()
    {
        var worker = new GraphicalWorker();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = worker.RunAsync(_ => { entered.SetResult(); release.Task.Wait(); return 42; }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<RejectedRequest>(() => worker.RunAsync(_ => 1, default));
        release.SetResult();
        Assert.Equal(42, await first);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.RunAsync(_ => 1, cts.Token));
    }

    [Fact]
    public Task ReviewAsyncPreservesConversationPageAndRestoresWorkModeFromSettings() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-review-page-");
        try
        {
            var provider = new AgentFixture((request, _) =>
            {
                string file = request.Objective.Contains("work2.txt", StringComparison.Ordinal) ? "work2.txt" : "stay.txt";
                return Task.FromResult(request.Exchanges.Count == 0
                    ? ActionReply("file.create", new { fileName = file, content = "ok" }, 0)
                    : new AgentReply("Done.", []));
            });
            await using var vm = AgentDesktop(provider);
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));

            // Staying on Conversation (e.g. a non-Work Conversation objective) must NOT be switched to Work.
            vm.Chat.Execute(null);
            Assert.Equal("Conversation", vm.Page);
            vm.Input = "Create stay.txt";
            var chatRun = vm.SubmitAsync();
            await WaitForReview(vm);
            Assert.Equal("Conversation", vm.Page);
            Assert.True(vm.Decide(vm.Pending, true));
            await chatRun;

            // Returning from Settings when Work mode was preferred restores Work.
            vm.Work.Execute(null);
            Assert.Equal("Work", vm.Page);
            vm.Settings.Execute(null);
            Assert.True(vm.InSettings);
            vm.BarInput = "Create work2.txt";
            var workRun = vm.SubmitBarAsync();
            await WaitForReview(vm);
            Assert.Equal("Work", vm.Page);
            Assert.True(vm.Decide(vm.Pending, true));
            await workRun;
        }
        finally
        {
            root.Delete(true);
        }
    });

    [Fact]
    public Task PendingReviewSummaryRedactsSecretsAndPreservesLongPathHeadAndTail() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-summary-redact-");
        try
        {
            const string secret = "sk-summary-secret-value-1234";
            string nestedDir = Path.Combine("alpha-folder-segment", "beta-folder-segment", "gamma-folder-segment", "delta-folder-segment");
            Directory.CreateDirectory(Path.Combine(root.FullName, nestedDir));
            string longLeaf = Path.Combine(nestedDir, "very-long-target-filename-for-prefix-and-tail-verification.txt");

            var provider = new AgentFixture((request, _) =>
                Task.FromResult(request.Exchanges.Count == 0
                    ? ActionReply("file.create", new { fileName = longLeaf, content = "x" }, 0)
                    : new AgentReply("Done.", [])));
            await using var vm = AgentDesktop(provider, key: secret);
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            vm.Work.Execute(null);
            vm.Input = "Long target";
            var running = vm.SubmitComposerAsync();
            await WaitForReview(vm);

            string summary = vm.PendingReviewSummary;
            Assert.Contains("file.create", summary);
            Assert.Contains("…", summary);
            Assert.EndsWith("verification.txt", summary);
            Assert.True(summary.Length <= 110);
            vm.CancelCurrent();
            await running;

            // Secret-like pattern in target path must be redacted to (protected target).
            const string lookalikeSecret = "sk-fixturesecret0123456789abcdef";
            var secretProvider = new AgentFixture((request, _) =>
                Task.FromResult(request.Exchanges.Count == 0
                    ? ActionReply("file.create", new { fileName = lookalikeSecret + ".txt", content = "x" }, 0)
                    : new AgentReply("Done.", [])));
            await using var secretVm = AgentDesktop(secretProvider);
            secretVm.ComputerUseEnabled = true;
            Assert.True(secretVm.GrantWorkspace(root.FullName, true));
            secretVm.Work.Execute(null);
            secretVm.Input = "Secret path test";
            var secretRun = secretVm.SubmitComposerAsync();
            await WaitForReview(secretVm);
            Assert.DoesNotContain(lookalikeSecret, secretVm.PendingReviewSummary, StringComparison.Ordinal);
            Assert.Contains("(protected target)", secretVm.PendingReviewSummary);
            secretVm.CancelCurrent();
            await secretRun;
        }
        finally
        {
            root.Delete(true);
        }
    });

    private sealed class AutoApproveChannel(UserAuthority authority) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
            => Task.FromResult(authority.Approve(request));
    }

    private sealed class RevokeOnReviewChannel(UserAuthority authority, Action onReview) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
        {
            var response = authority.Approve(request);
            onReview();
            return Task.FromResult(response);
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("Line 1\nLine 2\r\n\tIndented", true)]
    [InlineData("Null\0Byte", false)]
    [InlineData("Zero\u200BWidth", false)]
    [InlineData("Emoji \uD83D\uDE00", false)]
    public void DesktopTargetMultilineOrdinaryTextValidatesBoundsAndControlCharacters(string text, bool expected)
    {
        Assert.Equal(expected, DesktopTarget.MultilineOrdinaryText(text));
    }

    [Fact]
    public void DesktopTargetMultilineOrdinaryTextAllowsUpTo2048CharactersAndNodePreservesOptionalBounds()
    {
        Assert.True(DesktopTarget.MultilineOrdinaryText(new string('m', 2048)));
        Assert.False(DesktopTarget.MultilineOrdinaryText(new string('m', 2049)));

        var rect = new DesktopTarget.DesktopRect(12, 34, 180, 42);
        var node = new DesktopTarget.Node("1.2", "1", "Button", "Save", "", "12,34,180,42", "invoke", true, IsDialogControl: true, PixelBounds: rect);
        Assert.True(node.IsDialogControl);
        Assert.Equal(rect, node.PixelBounds);
    }

    [Fact]
    public async Task DesktopOperationsRevokeFailsClosedOnWindowListAndAllWindowTools()
    {
        var desk = new DesktopOperations([], new GraphicalWorker(), "https://api.openai.com/v1/responses", _ => false);
        var registry = desk.Register();
        var listTool = registry.Resolve("window.list");
        var validated = listTool.Validate("{}");

        desk.Revoke();
        Assert.True(desk.IsRevoked);

        // ExecuteAsync after pre-revocation fails closed with Rejected + ScopeOrPermission.
        var postRevokeExec = await listTool.ExecuteAsync(validated, new ActionExecutionContext(new ActionIdentity(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1), default));
        Assert.Equal(ExecutionStatus.Rejected, postRevokeExec.Status);
        Assert.Equal(FailureKind.ScopeOrPermission, postRevokeExec.Failure);

        // Validate after revocation also rejects all window.* tools.
        foreach (var decl in registry.Declarations)
        {
            var tool = registry.Resolve(decl.Name);
            Assert.Throws<RejectedRequest>(() => tool.Validate("{}"));
        }

        // Dispatch through ExecutionTask after pre-revocation fails closed with Rejected.
        var authority = new UserAuthority(registry.Declarations.Select(d => new ScopeGrant(d.Name, desk.Scope)));
        using var task = new ExecutionTask(registry, authority.Policy, new AutoApproveChannel(authority), ExecutionBudget.Default);
        var dispatchResult = await task.DispatchAsync(new ToolRequest("revoked-list", "window.list", "{}"), default);
        Assert.Equal(ExecutionStatus.Rejected, dispatchResult.Status);

        // Revoking mid-dispatch (between Validate and ExecuteAsync during review) fails closed with ScopeOrPermission.
        var midDesk = new DesktopOperations([], new GraphicalWorker(), "https://api.openai.com/v1/responses", _ => false);
        var midRegistry = midDesk.Register();
        var midAuthority = new UserAuthority(midRegistry.Declarations.Select(d => new ScopeGrant(d.Name, midDesk.Scope)));
        using var midTask = new ExecutionTask(midRegistry, midAuthority.Policy,
            new RevokeOnReviewChannel(midAuthority, midDesk.Revoke), ExecutionBudget.Default);
        var midResult = await midTask.DispatchAsync(new ToolRequest("mid-revoked-list", "window.list", "{}"), default);
        Assert.Equal(ExecutionStatus.Rejected, midResult.Status);
        Assert.Equal(FailureKind.ScopeOrPermission, midResult.Failure);
    }

    [Fact]
    public async Task ObjectiveVerifierControlStateSupportsTextContainsAndNameReadback()
    {
        using var scope = KYNOVELT.Tools.Workspace.Create();
        var auth = AuthorizedWorkspace.Open(scope.Root, writable: false);
        var observer = new PrefixControlObserver();
        var verifier = new FilesystemTool.ObjectiveVerifier(auth, "Verify text, contains, and name control states", _ => false, observer);
        Assert.Contains("text=<exact>, contains=<substring>, name=<exact>", verifier.Schema.Description, StringComparison.Ordinal);

        var registry = new RegisteredTools((verifier.Schema, () => verifier));
        var authority = new UserAuthority([new ScopeGrant(verifier.Schema.Name, auth.Root)]);
        using var task = new ExecutionTask(registry, authority.Policy, new AutoApproveChannel(authority), ExecutionBudget.Default);

        var result = await task.DispatchAsync(new ToolRequest("verify-prefixes", "objective.verify",
            """{"checks":[{"kind":"controlState","path":"el-text","expected":"text=Exact body"},{"kind":"controlState","path":"el-contains","expected":"contains=partial"},{"kind":"controlState","path":"el-name","expected":"name=Save"},{"kind":"controlState","path":"el-mismatch","expected":"text=Nope"},{"kind":"controlState","path":"el-stale","expected":"name=Missing"}]}"""), default);
        Assert.Equal(ExecutionStatus.Verified, result.Status);
        var evidence = Assert.IsType<ObjectiveEvidence>(result.Evidence);
        Assert.Equal(RequirementState.Verified, evidence.Requirements[0].State);
        Assert.Equal(RequirementState.Verified, evidence.Requirements[1].State);
        Assert.Equal(RequirementState.Verified, evidence.Requirements[2].State);
        Assert.Equal(RequirementState.Failed, evidence.Requirements[3].State);
        Assert.Equal(RequirementState.Unverifiable, evidence.Requirements[4].State);
    }

    private sealed class StubControlObserver : IObjectiveControlObserver
    {
        public string Describe(string reference) => "stub · " + reference;
        public RequirementState Check(string reference, string expected, CancellationToken token) => reference switch
        {
            "el-ok" => RequirementState.Verified,
            "el-fail" => RequirementState.Failed,
            _ => throw new RejectedRequest("Stale control")
        };
    }

    private sealed class PrefixControlObserver : IObjectiveControlObserver
    {
        public string Describe(string reference) => "prefix · " + reference;
        public RequirementState Check(string reference, string expected, CancellationToken token) => (reference, expected) switch
        {
            ("el-text", "text=Exact body") => RequirementState.Verified,
            ("el-contains", "contains=partial") => RequirementState.Verified,
            ("el-name", "name=Save") => RequirementState.Verified,
            ("el-mismatch", _) => RequirementState.Failed,
            _ => throw new RejectedRequest("Stale control")
        };
    }
}
