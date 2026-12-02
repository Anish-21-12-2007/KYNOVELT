using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KYNOVELT.Security;

namespace KYNOVELT.Tests;

public sealed class CodexAppServerTests
{
    private static readonly string FixtureExecutable = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe");

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly string Root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"kynovelt-codex-test-{Guid.NewGuid():N}")).FullName;
        internal CodexOwnedProcess Process { get; }
        internal CodexRpc Rpc { get; }
        internal CodexAppServer Server { get; }

        internal Fixture(string? scenario = null)
        {
            Process = CodexOwnedProcess.Start(CommandCatalog.PinExecutable(FixtureExecutable), Root,
                scenario == null ? ["--codex-rpc"] : ["--codex-rpc", scenario], default);
            Rpc = new CodexRpc(Process.Input, Process.Output, Process.Abort);
            Server = new CodexAppServer(Rpc, Process.DisposeAsync);
        }

        internal Task InitializeAsync() => Server.InitializeAsync(Process.Home, default);

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            Directory.Delete(Root, true);
        }
    }

    [Fact]
    public void DiscoveryRejectsScriptsAndUnrecognizedExecutables()
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-codex-install-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "codex.ps1"), "fixture");
            Assert.Equal((null, null), CodexInstallation.Discover(root));
            var candidate = CodexInstallation.CandidatePaths(root).First();
            Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
            File.Copy(FixtureExecutable, candidate);
            var rejected = CodexInstallation.Discover(root);
            Assert.Null(rejected.Executable);
            Assert.Equal(candidate, rejected.RejectedPath);
            Assert.Empty(CodexInstallation.CandidatePaths("relative"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void OwnedProcessRejectsChangedExecutableBeforeStartup()
    {
        string root = Directory.CreateTempSubdirectory("KYNOVELT-codex-pin-").FullName;
        try
        {
            string executable = Path.Combine(root, "codex.exe");
            File.Copy(FixtureExecutable, executable);
            var pinned = CommandCatalog.PinExecutable(executable);
            using (var file = File.Open(executable, FileMode.Append)) file.WriteByte(0);
            Assert.Throws<RejectedRequest>(() => CodexOwnedProcess.Start(pinned, root, ["--codex-rpc"], default));
            Assert.Empty(Directory.EnumerateDirectories(root));
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            Assert.Throws<OperationCanceledException>(() => CodexOwnedProcess.Start(pinned, root, [], stop.Token));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("wrongHome")]
    [InlineData("managedFile")]
    [InlineData("fallback")]
    [InlineData("mcp")]
    public async Task InitializationFailsClosedOnUnsafeConfiguration(string scenario)
    {
        await using var fixture = new Fixture(scenario);
        await Assert.ThrowsAsync<CodexRpcException>(fixture.InitializeAsync);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("oversized")]
    [InlineData("partial")]
    [InlineData("duplicate")]
    [InlineData("duplicateNested")]
    [InlineData("crash")]
    public async Task InvalidFrameOrCrashClosesConnection(string scenario)
    {
        await using var fixture = new Fixture(scenario);
        await Assert.ThrowsAsync<CodexRpcException>(fixture.InitializeAsync);
        Assert.True(fixture.Rpc.Closed);
    }

    [Fact]
    public async Task TimeoutClosesProcessAndDoesNotSendAnotherRequest()
    {
        await using var fixture = new Fixture("silent");
        await Assert.ThrowsAsync<CodexRpcException>(() => fixture.Rpc.RequestAsync("fixture/hold", null, default, TimeSpan.FromMilliseconds(250)));
        await fixture.Rpc.Reader.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(fixture.Server.Closed);
    }

    [Fact]
    public async Task CancellationAfterSendClosesProcess()
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync();
        using var cancel = new CancellationTokenSource();
        var pending = fixture.Rpc.RequestAsync("fixture/hold", null, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.True(fixture.Rpc.Closed);
    }

    [Fact]
    public async Task CorrelatesOutOfOrderRepliesAndDeniesServerApprovalRequests()
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync();
        var denied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rpc.Notification += (name, _) => { if (name == "fixture/denialObserved") denied.TrySetResult(); };
        var first = fixture.Rpc.RequestAsync("fixture/hold", null, default);
        var second = fixture.Rpc.RequestAsync("fixture/second", null, default);
        Assert.Equal("fixture/second", (await second).GetProperty("value").GetString());
        Assert.Equal("fixture/hold", (await first).GetProperty("value").GetString());
        await fixture.Rpc.RequestAsync("fixture/serverRequest", null, default);
        await denied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var rejection = await Assert.ThrowsAsync<CodexRpcRejectedException>(() =>
            fixture.Rpc.RequestAsync("fixture/unknown", null, default));
        Assert.Equal("Codex rejected the request.", rejection.Message);
        Assert.False(fixture.Rpc.Closed);
    }

    [Fact]
    public async Task BoundsPendingRequestCount()
    {
        await using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var pending = Enumerable.Range(0, CodexRpc.MaxPending)
            .Select(_ => fixture.Rpc.RequestAsync("fixture/hold", null, cancellation.Token)).ToArray();
        await Assert.ThrowsAsync<CodexRpcException>(() => fixture.Rpc.RequestAsync("fixture/hold", null, default));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(pending));
    }

    [Fact]
    public async Task DeviceLoginCorrelatesChallengeAndReportsOfficialUsageFields()
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync();
        Assert.False((await fixture.Server.ReadAccountAsync(default)).Connected);
        var login = await fixture.Server.StartLoginAsync(default);
        Assert.Equal("FIXTURE-8123", login.UserCode);
        Assert.True(await fixture.Server.WaitForLoginAsync(login, default));
        Assert.Equal(new CodexAccount(true, "fixture"), await fixture.Server.ReadAccountAsync(default));
        Assert.Equal(new CodexUsage(false, true, 100, null), await fixture.Server.ReadUsageAsync(default));
        await Assert.ThrowsAsync<CodexRpcException>(() => fixture.Server.StartLoginAsync(default));
        await fixture.Server.LogoutAsync(default);
        Assert.False((await fixture.Server.ReadAccountAsync(default)).Connected);
        Assert.False(File.Exists(Path.Combine(fixture.Process.Home, "auth.json")));
    }

    [Fact]
    public async Task DeviceLoginCancellationAndInvalidDestinationStayDisconnected()
    {
        await using var waiting = new Fixture("waitLogin");
        await waiting.InitializeAsync();
        var login = await waiting.Server.StartLoginAsync(default);
        await waiting.Server.CancelLoginAsync(login, default);
        Assert.False(await waiting.Server.WaitForLoginAsync(login, default));
        Assert.False((await waiting.Server.ReadAccountAsync(default)).Connected);

        await using var invalid = new Fixture("invalidLogin");
        await invalid.InitializeAsync();
        await Assert.ThrowsAsync<CodexRpcException>(() => invalid.Server.StartLoginAsync(default));
    }

    [Fact]
    public async Task CatalogPaginationPreservesReturnedEffortsAndFiltersHiddenModels()
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync();
        var models = await fixture.Server.ListModelsAsync(default);
        Assert.Equal(["offline-coding", "offline-secondary"], models.Select(m => m.Id));
        Assert.All(models, m =>
        {
            Assert.Equal(["low", "high"], m.Efforts);
            Assert.Equal("high", m.DefaultEffort);
        });

        await using var cursor = new Fixture("repeatCursor");
        await cursor.InitializeAsync();
        await Assert.ThrowsAsync<CodexRpcException>(() => cursor.Server.ListModelsAsync(default));
    }

    [Fact]
    public async Task OwnedProcessUsesIsolatedWorkingDirectoryAndEnvironment()
    {
        const string name = "AURA_FIXTURE_PARENT_SENTINEL";
        string? previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, "offline fixture value");
        try
        {
            await using var fixture = new Fixture();
            var result = await fixture.Rpc.RequestAsync("fixture/env", null, default);
            Assert.Equal(fixture.Process.Home, result.GetProperty("home").GetString());
            Assert.Equal(Path.Combine(Path.GetDirectoryName(fixture.Process.Home)!, "cwd"), result.GetProperty("workingDirectory").GetString());
            Assert.False(result.GetProperty("inherited").GetBoolean());
        }
        finally { Environment.SetEnvironmentVariable(name, previous); }
    }

    [Fact]
    public async Task OfflineFixtureStreamsPatchAndUsesReviewedJournaledDispatcher()
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync();
        var model = (await fixture.Server.ListModelsAsync(default))[0];
        string project = Directory.CreateDirectory(Path.Combine(fixture.Root, "project")).FullName;
        string file = Path.Combine(project, "Calculator.cs");
        const string original = "public static class Calculator { public static int Sum() { return 1; } }\n";
        File.WriteAllText(file, original);
        var workspace = AuthorizedWorkspace.Open(project, writable: true);
        var context = new ProjectContextBuilder(workspace);
        var snapshot = await context.BuildBoundedContextAsync([("Calculator.cs", 1, 1)], 4096, "https://fixture.invalid", default);
        Assert.Equal(context.WorkspaceIdentity, snapshot.WorkspaceIdentity);
        Assert.Contains("return 1;", Assert.Single(snapshot.Items).Content);
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original)));

        var delta = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var patch = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rpc.Notification += (method, payload) =>
        {
            if (payload.GetProperty("threadId").GetString() != "offline-thread") return;
            if (method == "item/agentMessage/delta") delta.TrySetResult(payload.GetProperty("delta").GetString()!);
            if (method == "item/completed") patch.TrySetResult(payload.GetProperty("item").GetProperty("text").GetString()!);
            if (method == "turn/completed")
            {
                if (payload.GetProperty("turn").GetProperty("status").GetString() == "interrupted") interrupted.TrySetResult();
                else complete.TrySetResult();
            }
        };
        var thread = await fixture.Rpc.RequestAsync("thread/start", new { model = model.Id, ephemeral = true }, default);
        string threadId = thread.GetProperty("thread").GetProperty("id").GetString()!;
        var objective = new[] { new { type = "text", text = "Change the synthetic Calculator.cs return value to two." } };
        await fixture.Rpc.RequestAsync("turn/start", new { threadId, input = objective, model = model.Id, effort = model.DefaultEffort, sha256 = sha, hold = false }, default);
        Assert.StartsWith("Offline fixture", await delta.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
        string proposal = await patch.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var journal = new RecoveryJournal(Directory.CreateDirectory(Path.Combine(fixture.Root, "journal")).FullName);
        using var processRegistry = new ProcessSessionRegistry();
        var tools = ProjectTool.Register(workspace, journal, processRegistry, CommandCatalog.CreateDefault());
        var owner = new UserAuthority([new ScopeGrant("project.patch", workspace.Root)]);
        var review = new PatchReview(owner);
        using var task = new ExecutionTask(tools, owner.Policy, review, ExecutionBudget.Default);
        var rejected = await task.DispatchAsync(new("denied", "project.patch", proposal), default);
        Assert.Equal(ExecutionStatus.Denied, rejected.Status);
        Assert.Equal(original, File.ReadAllText(file));

        review.Allow = true;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var stopped = await task.DispatchAsync(new("cancelled", "project.patch", proposal), cancelled.Token);
        Assert.Equal(ExecutionStatus.Cancelled, stopped.Status);
        Assert.Equal(original, File.ReadAllText(file));

        var applied = await task.DispatchAsync(new("approved", "project.patch", proposal), default);
        Assert.Equal(ExecutionStatus.Verified, applied.Status);
        var evidence = Assert.IsType<ProjectPatchEvidence>(applied.Evidence);
        Assert.NotNull(evidence.RecoveryId);
        Assert.Equal(original.Replace("return 1;", "return 2;"), File.ReadAllText(file));
        var tracked = Assert.Single(ProjectChangeTracker.Collect(workspace, journal));
        Assert.Equal(VerificationStage.FilesystemVerified, tracked.Stage);
        Assert.Contains("return 1;", tracked.Diff!.UnifiedText);
        Assert.Contains("return 2;", tracked.Diff.UnifiedText);
        var stale = await task.DispatchAsync(new("stale", "project.patch", proposal), default);
        Assert.Equal(ExecutionStatus.Rejected, stale.Status);

        var turn = await fixture.Rpc.RequestAsync("turn/start", new { threadId, input = objective, sha256 = sha, hold = true }, default);
        string turnId = turn.GetProperty("turn").GetProperty("id").GetString()!;
        await fixture.Rpc.RequestAsync("turn/interrupt", new { threadId, turnId }, default);
        await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Rpc.RequestAsync("thread/unsubscribe", new { threadId }, default);
        Assert.Equal(evidence.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))), ignoreCase: true);

        var recoveryOwner = new UserAuthority([new ScopeGrant("filesystem.recover", workspace.Root)]);
        using var recovery = new ExecutionTask(FilesystemTool.Register(workspace, journal), recoveryOwner.Policy,
            new RecoveryReview(recoveryOwner), ExecutionBudget.Default);
        var restored = await recovery.DispatchAsync(new("restore", "filesystem.recover",
            JsonSerializer.Serialize(new { recoveryId = evidence.RecoveryId })), default);
        Assert.Equal(ExecutionStatus.Verified, restored.Status);
        Assert.Equal(original, File.ReadAllText(file));
    }

    private sealed class PatchReview(UserAuthority owner) : IApprovalChannel
    {
        internal bool Allow { get; set; }
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
        {
            Assert.Contains("return 2;", request.Action.Details.ReviewPreview);
            return Task.FromResult(Allow ? owner.Approve(request) : null);
        }
    }

    private sealed class RecoveryReview(UserAuthority owner) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
        {
            Assert.Equal(Risk.HighImpact, request.Action.Risk);
            return Task.FromResult(owner.Approve(request));
        }
    }
}
