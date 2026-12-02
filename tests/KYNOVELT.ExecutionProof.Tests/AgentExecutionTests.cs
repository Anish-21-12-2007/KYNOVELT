using System.Text.Json;
using KYNOVELT.Security;

namespace KYNOVELT.Tests;

public sealed class AgentExecutionTests : IDisposable
{
    private static readonly TimeSpan Network = TimeSpan.FromSeconds(3);
    private static readonly ToolSchema Sample = new("fixture.check", "fixture_check", "Check a synthetic value.", """{"type":"object"}""");
    private readonly Workspace workspace = Workspace.Create();
    private readonly List<ApprovalRequest> reviews = [];
    private sealed class Script(Func<AgentRequest, CancellationToken, Task<AgentReply>> run) : IAgentProvider
    {
        public int Requests { get; private set; }
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation)
        {
            Requests++;
            return run(request, cancellation);
        }
    }
    private sealed class Review(Func<ApprovalRequest, CancellationToken, Task<ApprovalResponse?>> reply) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation) => reply(request, cancellation);
    }
    private sealed record FixtureEvidence(string Path) : VerificationEvidence("Synthetic verification", Path);
    private sealed class Synthetic(Func<ActionDetails, ActionExecutionContext, Task<ToolResult>> execute) : ITool
    {
        public ToolSchema Schema => Sample;
        public Risk Risk => Risk.HighImpact;
        public ActionDetails Validate(string arguments) => new("fixture", "synthetic target", arguments);
        public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context) => execute(details, context);
    }

    private ExecutionTask Start(string decision = "approve", ExecutionBudget? budget = null, ITool? tool = null)
    {
        tool ??= new FileCreate(workspace, new FileVerifier());
        var grant = tool is FileCreate ? workspace.Root : "fixture";
        var host = new UserAuthority(new[] { new ScopeGrant(tool.Schema.Name, decision == "scope" ? "outside" : grant) });
        host.ChangeMode(tool is Synthetic || decision == "scope" ? PermissionMode.FullAccess : PermissionMode.AskMe);
        return new(new RegisteredTools((tool.Schema, () => tool)), host.Policy, new Review(async (r, token) =>
        {
            reviews.Add(r);
            if (decision == "wait") await Task.Delay(Timeout.Infinite, token);
            return decision == "deny" && reviews.Count == 2 ? null : host.Approve(r);
        }), budget ?? ExecutionTask.AgentBudget);
    }

    private static AgentReply Calls(params ToolRequest[] calls) => new("Working on the objective.", calls);
    private static AgentReply Done => new("Provider final reply.", []);
    private static ToolRequest Create(string id, string file, string text) =>
        new(id, "file.create", JsonSerializer.Serialize(new { fileName = file, content = text }));
    private static Task<AgentOutcome> Run(ExecutionTask task, Script script, AgentLimits? limits = null,
        CancellationToken token = default, IProgress<AgentProgress>? progress = null) =>
        task.RunAgentAsync(new("Prepare the requested text files."), script, [], true, Network,
            limits ?? AgentLimits.Default, token, progress);

    [Theory]
    [InlineData("approve", ExecutionStatus.Verified)]
    [InlineData("deny", ExecutionStatus.Denied)]
    [InlineData("stop", ExecutionStatus.Cancelled)]
    public async Task NativeBatchAndLaterReasoningTurnUseSameWorkspaceAndFreshApprovals(string decision, ExecutionStatus status)
    {
        using var task = Start(decision);
        var script = new Script((request, _) =>
        {
            Assert.Equal(FileCreationSchema.Definition, Assert.Single(request.Tools));
            if (request.Exchanges.Count == 0)
                return Task.FromResult(Calls(Create("a", "first.txt", "first"), Create("b", "second.txt", "second")));
            Assert.Equal(2, request.Exchanges[0].Results.Count);
            Assert.All(request.Exchanges[0].Results, result => Assert.True(result.Verified));
            Assert.DoesNotContain(workspace.Root, JsonSerializer.Serialize(request.Exchanges[0].Results));
            return Task.FromResult(request.Exchanges.Count == 1
                ? Calls(Create("c", "third.txt", "third"))
                : Done);
        });
        var outcome = await Run(task, script, progress: new InlineProgress(p =>
        {
            if (decision == "stop" && p.Action?.Result.Status == ExecutionStatus.Verified) task.Stop();
        }));
        Assert.Equal(status, outcome.Status);
        Assert.Equal(decision == "approve" ? 3 : 1, script.Requests);
        Assert.Equal(decision == "approve" ? 3 : decision == "deny" ? 2 : 1, reviews.Count);
        Assert.Equal(reviews.Count, reviews.Select(r => r.Challenge).Distinct().Count());
        Assert.Equal("first", File.ReadAllText(Path.Combine(workspace.Root, "first.txt")));
        if (decision == "approve")
        {
            Assert.Equal("second", File.ReadAllText(Path.Combine(workspace.Root, "second.txt")));
            Assert.Equal("third", File.ReadAllText(Path.Combine(workspace.Root, "third.txt")));
            Assert.Equal(3, outcome.Actions.Count);
            Assert.All(outcome.Actions, a => Assert.IsType<FileReadbackEvidence>(a.Result.Evidence));
        }
        else
        {
            Assert.False(File.Exists(Path.Combine(workspace.Root, "second.txt")));
            Assert.False(File.Exists(Path.Combine(workspace.Root, "third.txt")));
            Assert.Equal(ExecutionStatus.Verified, outcome.Actions[0].Result.Status);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedProposalFeedsSanitizedFailureThenCanRecover(bool unknown)
    {
        using var task = Start();
        var script = new Script((r, _) =>
        {
            if (r.Exchanges.Count == 0) return Task.FromResult(unknown
                ? Calls(new ToolRequest("one", "unknown.tool", """{"payload":"do not echo"}"""))
                : Calls(new ToolRequest("one", "file.create", """{"fileName":42}""")));
            var rejected = Assert.Single(r.Exchanges[0].Results);
            Assert.Equal("Rejected", rejected.Status);
            Assert.False(rejected.Verified);
            Assert.DoesNotContain("do not echo", rejected.Summary);
            return Task.FromResult(r.Exchanges.Count == 1 ? Calls(Create("two", "ok.txt", "verified")) : Done);
        });
        var result = await Run(task, script);
        Assert.Equal(ExecutionStatus.CompletedWithFailures, result.Status);
        Assert.Single(reviews);
        Assert.Equal("verified", File.ReadAllText(Path.Combine(workspace.Root, "ok.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplayByIdOrByValidatedEffectStopsFurtherScheduling(bool sameId)
    {
        int writes = 0;
        var synthetic = new Synthetic((d, _) =>
        {
            writes++;
            return Task.FromResult(new ToolResult(ExecutionStatus.Verified, "verified", new FixtureEvidence(d.Target)));
        });
        using var task = Start(tool: synthetic);
        var script = new Script((r, _) => Task.FromResult(Calls(new ToolRequest(
            r.Exchanges.Count == 0 || sameId ? "one" : "two", Sample.Name, "{}"))));
        var outcome = await Run(task, script);
        Assert.Equal(ExecutionStatus.Duplicate, outcome.Status);
        Assert.Equal(1, writes);
        Assert.Single(reviews); // A high-impact operation still required a real receipt in Full Access.
    }

    [Fact]
    public async Task PolicyDenialEndsTaskBeforeAlternateProposal()
    {
        using var task = Start("scope");
        var script = new Script((_, _) => Task.FromResult(Calls(Create("a", "one.txt", "one"), Create("b", "two.txt", "two"))));
        var outcome = await Run(task, script);
        Assert.Equal(FailureKind.ScopeOrPermission, outcome.Failure);
        Assert.Equal(1, script.Requests);
        Assert.Single(outcome.Actions);
        Assert.Empty(reviews);
        Assert.Empty(Directory.EnumerateFiles(workspace.Root));
    }

    [Theory]
    [InlineData("turn")]
    [InlineData("action")]
    [InlineData("output")]
    [InlineData("context")]
    public async Task PreflightLimitsStopBeforeAnyEffect(string limit)
    {
        using var task = Start();
        var settings = limit switch
        {
            "turn" => AgentLimits.Default with { MaxTurns = 1 },
            "action" => AgentLimits.Default with { MaxActions = 1 },
            "output" => AgentLimits.Default with { MaxOutputBytes = 128 },
            _ => AgentLimits.Default with { MaxContextBytes = 256 }
        };
        var script = new Script((_, _) => Task.FromResult(Calls(Create("a", "one.txt", "one"), Create("b", "two.txt", "two"))));
        Assert.Equal(ExecutionStatus.LimitReached, (await Run(task, script, settings)).Status);
        Assert.Empty(reviews);
        Assert.Empty(Directory.EnumerateFiles(workspace.Root));
    }

    [Fact]
    public async Task RepeatedFailuresStopBeforeThirdRequest()
    {
        using var task = Start();
        var script = new Script((r, _) => Task.FromResult(Calls(new ToolRequest($"bad-{r.Exchanges.Count}", "file.create", "broken"))));
        var result = await Run(task, script);
        Assert.Equal(ExecutionStatus.LimitReached, result.Status);
        Assert.Equal(2, script.Requests);
        Assert.Empty(reviews);
    }

    [Fact]
    public async Task ConversationDropsWholeOldPairsWithinBoundWithoutTools()
    {
        using var task = Start();
        var script = new Script((r, _) =>
        {
            Assert.Empty(r.Tools);
            Assert.Equal(new[] { "recent", "answer" }, r.History.Select(m => m.Text));
            Assert.Equal("hello", r.Objective);
            return Task.FromResult(Done);
        });
        var result = await task.RunAgentAsync(new("hello"), script,
            [new(ConversationRole.User, new string('x', 2000)), new(ConversationRole.Assistant, "old"),
             new(ConversationRole.User, "recent"), new(ConversationRole.Assistant, "answer")],
            false, Network, AgentLimits.Default with { MaxContextBytes = 512 }, default);
        Assert.Equal(ExecutionStatus.ConversationalReply, result.Status);
        Assert.Empty(reviews);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NetworkAndApprovalWaitsCanCancel(bool awaitingApproval)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        using var task = Start("wait");
        var script = new Script(async (_, token) =>
        {
            entered.TrySetResult();
            if (!awaitingApproval) await Task.Delay(Timeout.Infinite, token);
            return Calls(Create("wait", "wait.txt", "value"));
        });
        var pending = Run(task, script, token: cancel.Token);
        await entered.Task.WaitAsync(Network);
        using var bound = new CancellationTokenSource(Network);
        if (awaitingApproval)
            while (!task.Events.Any(e => e.State == ActionState.AwaitingApproval)) await Task.Delay(5, bound.Token);
        cancel.Cancel();
        Assert.Equal(ExecutionStatus.Cancelled, (await pending.WaitAsync(Network)).Status);
        Assert.Empty(Directory.EnumerateFiles(workspace.Root));
    }

    [Fact]
    public async Task ApprovalExpiryStopsTheBatch()
    {
        using var task = Start("wait", ExecutionTask.AgentBudget with { ApprovalWindow = TimeSpan.FromMilliseconds(100) });
        var script = new Script((_, _) => Task.FromResult(Calls(Create("wait", "wait.txt", "value"))));
        var result = await Run(task, script);
        Assert.Equal(ExecutionStatus.ApprovalTimedOut, result.Status);
        Assert.Equal(1, script.Requests);
        Assert.Empty(Directory.EnumerateFiles(workspace.Root));
    }

    [Fact]
    public async Task CancellationAfterDispatchIsUncertainAndNeverRetried()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new Synthetic(async (_, ctx) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ctx.Cancellation);
            throw new InvalidOperationException();
        });
        using var task = Start(tool: tool);
        var script = new Script((_, _) => Task.FromResult(Calls(new ToolRequest("call", Sample.Name, "{}"))));
        var pending = Run(task, script);
        await entered.Task.WaitAsync(Network);
        task.Stop();
        var result = await pending.WaitAsync(Network);
        Assert.Equal(ExecutionStatus.Unverified, result.Status);
        Assert.Equal(1, script.Requests);
        Assert.Null(Assert.Single(result.Actions).Result.Evidence);
    }

    [Fact]
    public async Task ProviderErrorAfterVerifiedActionPreservesEvidenceWithoutRetry()
    {
        using var task = Start();
        var script = new Script((r, _) => r.Exchanges.Count == 0
            ? Task.FromResult(Calls(Create("verified", "retained.txt", "retained")))
            : throw new ProviderFailure("HTTP 401. Authentication was not accepted."));
        var result = await Run(task, script);
        Assert.Equal(ExecutionStatus.ProviderFailed, result.Status);
        Assert.Equal(2, script.Requests);
        Assert.IsType<FileReadbackEvidence>(Assert.Single(result.Actions).Result.Evidence);
        Assert.Equal("retained", File.ReadAllText(Path.Combine(workspace.Root, "retained.txt")));
    }

    [Fact]
    public async Task DefiniteToolFailureCanBeReportedButTheDispatchedEffectCannotRepeat()
    {
        int attempts = 0;
        var tool = new Synthetic((_, _) =>
        {
            attempts++;
            return Task.FromResult(new ToolResult(ExecutionStatus.FileFailed, "Synthetic definite failure."));
        });
        using var task = Start(tool: tool);
        var script = new Script((r, _) =>
        {
            if (r.Exchanges.Count != 0)
            {
                var feedback = Assert.Single(r.Exchanges[0].Results);
                Assert.Equal("FileFailed", feedback.Status);
                Assert.False(feedback.Verified);
            }
            return Task.FromResult(Calls(new ToolRequest($"id-{r.Exchanges.Count}", Sample.Name, "{}")));
        });
        var result = await Run(task, script);
        Assert.Equal(ExecutionStatus.Duplicate, result.Status);
        Assert.Equal(1, attempts);
        Assert.Single(reviews);
        Assert.Equal(2, script.Requests);
    }

    private sealed class InlineProgress(Action<AgentProgress> report) : IProgress<AgentProgress>
    {
        public void Report(AgentProgress value) => report(value);
    }

    public void Dispose()
    {
        workspace.Dispose();
        foreach (var file in Directory.EnumerateFiles(workspace.Root)) File.Delete(file);
        Directory.Delete(workspace.Root);
    }
}
