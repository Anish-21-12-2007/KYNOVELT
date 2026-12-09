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
    private sealed class Synthetic(Func<ActionDetails, ActionExecutionContext, Task<ToolResult>> execute, ToolSchema? schema = null) : ITool
    {
        public ToolSchema Schema => schema ?? Sample;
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

    [Fact]
    public void FailedApplicationLaunchPreservesItsStructuredVerificationReason()
    {
        var schema = new ToolSchema("application.launch", "application_launch", "Launch fixture", """{"type":"object"}""");
        const string data = """{"outcome":"Failed","reason":"No matching window was observed."}""";
        var result = new ToolResult(ExecutionStatus.Unverified, "Local fixture diagnostic",
            new ApplicationLaunchEvidence("app", "app", "Failed", 100, null, null, false),
            FailureKind.Verification, ModelData: data);
        var feedback = ToolFeedback.From(result, schema);
        Assert.False(feedback.Verified);
        Assert.Equal(data, feedback.Data);
        Assert.Null(ToolFeedback.From(result, Sample).Data);
        Assert.Null(ToolFeedback.From(result with { Evidence = new FixtureEvidence("fixture-only") }, schema).Data);
    }

    [Fact]
    public async Task UnverifiedPointerFeedbackCarriesTypedOutcomeWithoutAnUnverifiedObservation()
    {
        var boundary = new PointerEffect(PointerDelivery.Submitted, PointerEffectOutcome.Boundary, 0, 0);
        var schema = Sample with { Name = "pointer.act", WireName = "pointer_act" };
        using var task = Start(tool: new Synthetic((_, _) => Task.FromResult(new ToolResult(
            ExecutionStatus.Unverified, "Scroll reached its boundary.", Failure: FailureKind.Verification,
            ModelData: """{"unverified":"provider data must not be sent"}""") { PointerEffect = boundary }), schema));
        var script = new Script((request, _) =>
        {
            if (request.Exchanges.Count == 0)
                return Task.FromResult(Calls(new("wheel", schema.Name, "{}"), new("queued", schema.Name, """{"op":"drag"}""")));
            var results = request.Exchanges[0].Results;
            Assert.Equal(2, results.Count);
            Assert.Equal(ExecutionStatus.Rejected.ToString(), results[1].Status);
            var feedback = results[0];
            Assert.False(feedback.Verified);
            Assert.Null(feedback.Data);
            Assert.Equal(boundary, feedback.PointerEffect);
            Assert.StartsWith("scroll_boundary:", feedback.Recovery);
            return Task.FromResult(Done);
        });

        var outcome = await Run(task, script);
        Assert.Equal(ExecutionStatus.CompletedWithFailures, outcome.Status);
        Assert.Equal(ExecutionStatus.Unverified, Assert.Single(outcome.Actions).Result.Status);
        Assert.Equal(2, script.Requests);
        Assert.Single(reviews);
    }

    [Fact]
    public async Task ForegroundHandoffDiscardsQueuedBatchAndRequiresNewReviewedProposal()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bringingForward = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var performed = new List<string>();
        using var task = Start(tool: new Synthetic(async (action, context) =>
        {
            if (action.Payload == """{"obs":"old"}""")
            {
                waiting.TrySetResult();
                await bringingForward.Task.WaitAsync(context.Cancellation);
                return new(ExecutionStatus.Rejected, "Observe again.", Failure: FailureKind.DesktopFocusChanged);
            }

            performed.Add(action.Payload);
            return new(ExecutionStatus.Verified, "Fresh action verified.", new FixtureEvidence(action.Target));
        }));
        ToolRequest Proposal(string id, string arguments) => new(id, Sample.Name, arguments);
        var script = new Script((request, _) =>
        {
            if (request.Exchanges.Count == 0)
                return Task.FromResult(Calls(Proposal("interrupt", """{"obs":"old"}"""),
                    Proposal("queued", """{"obs":"also old"}""")));
            if (request.Exchanges.Count == 1)
            {
                var exchange = request.Exchanges[0];
                Assert.Equal(new[] { "interrupt", "queued" }, exchange.Reply.Calls.Select(call => call.Id));
                Assert.Equal(2, exchange.Results.Count);
                Assert.All(exchange.Results, result =>
                {
                    Assert.False(result.Verified);
                    Assert.StartsWith("desktop_focus_changed:", result.Recovery);
                    Assert.Null(result.Data);
                });
                return Task.FromResult(Calls(Proposal("fresh", """{"obs":"fresh"}""")));
            }
            return Task.FromResult(Done);
        });

        var running = Run(task, script);
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Empty(performed);
            Assert.Equal(1, script.Requests);
            Assert.Single(reviews);
        }
        finally { bringingForward.TrySetResult(); }

        var outcome = await running;
        Assert.Equal(ExecutionStatus.Verified, outcome.Status);
        Assert.Equal("""{"obs":"fresh"}""", Assert.Single(performed));
        Assert.Equal(new[] { """{"obs":"old"}""", """{"obs":"fresh"}""" },
            reviews.Select(review => review.Action.Details.Payload));
        Assert.NotEqual(reviews[0].Action.ActionId, reviews[1].Action.ActionId);
    }

    [Fact]
    public async Task ForegroundHandoffTimeoutEndsTurnBeforeQueuedEffects()
    {
        int dispatched = 0;
        using var task = Start(tool: new Synthetic((_, _) =>
        {
            dispatched++;
            return Task.FromResult(new ToolResult(ExecutionStatus.Rejected,
                "Windows could not verify foreground. Bring the enrolled window forward.", Failure: FailureKind.DesktopFocusUnavailable));
        }));
        var script = new Script((_, _) => Task.FromResult(Calls(
            new("first", Sample.Name, "{}"), new("queued", Sample.Name, """{"next":true}"""))));

        var outcome = await Run(task, script);
        Assert.Equal(ExecutionStatus.Rejected, outcome.Status);
        Assert.Equal(FailureKind.DesktopFocusUnavailable, outcome.Failure);
        Assert.Equal(1, dispatched);
        Assert.Equal(1, script.Requests);
        Assert.Single(reviews);
    }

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

    private sealed class NamedSyntheticTool(ToolSchema schema, Func<ActionDetails, ActionExecutionContext, Task<ToolResult>> execute) : ITool
    {
        public ToolSchema Schema => schema;
        public Risk Risk => Risk.Routine;
        public ActionDetails Validate(string arguments) => new("fixture", schema.Name, arguments);
        public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context) => execute(details, context);
    }

    private sealed class StubImageReview(ToolSchema schema) : IAgentImageReview
    {
        public ToolRequest Prepare(AgentRequest request) => new("img-review", schema.Name, "{}");
        public Task<ApprovedAgentImage> TakeAsync(AgentRequest request, CancellationToken token) => throw new InvalidOperationException();
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            return respond(request, body);
        }
    }

    [Fact]
    public async Task MultiTurnObservationCompactionPreservesCallIdsAndNativeEnvelopes()
    {
        var listSchema = new ToolSchema("window.list", "window_list", "List windows.", """{"type":"object"}""", FeedbackBytes: 2500, AllowRepeatedExecution: true);
        var observeSchema = new ToolSchema("window.observe", "window_observe", "Observe window.", """{"type":"object"}""", FeedbackBytes: 2500, AllowRepeatedExecution: true);
        var treeSchema = new ToolSchema("ui.tree", "ui_tree", "UI tree.", """{"type":"object"}""", FeedbackBytes: 2500, AllowRepeatedExecution: true);
        var screenSchema = new ToolSchema("screen.observe", "screen_observe", "Screen observe.", """{"type":"object"}""", FeedbackBytes: 2500, AllowRepeatedExecution: true);

        int seq = 0;
        ITool MakeTool(ToolSchema schema) => new NamedSyntheticTool(schema, (_, _) =>
        {
            seq++;
            int count = schema.Name == "window.list" ? 10 : 18;
            string payload = JsonSerializer.Serialize(new
            {
                seq,
                tool = schema.Name,
                controls = Enumerable.Range(0, count).Select(i => new { id = $"el-{seq}-{i}", label = new string((char)('A' + (i % 26)), 75) })
            });
            return Task.FromResult(new ToolResult(ExecutionStatus.Verified, "observed", new FixtureEvidence(schema.Name), ModelData: payload));
        });

        var registry = new RegisteredTools(
            (listSchema, () => MakeTool(listSchema)),
            (observeSchema, () => MakeTool(observeSchema)),
            (treeSchema, () => MakeTool(treeSchema)),
            (screenSchema, () => MakeTool(screenSchema)));
        var authority = new UserAuthority(registry.Declarations.Select(d => new ScopeGrant(d.Name, "fixture")));
        authority.ChangeMode(PermissionMode.FullAccess);
        using var task = new ExecutionTask(registry, authority.Policy, new Review((r, _) => Task.FromResult(authority.Approve(r))), ExecutionTask.AgentBudget);

        var nativeEnvelopes = new List<JsonElement>();
        var callIds = new List<string>();
        bool sawCompacted = false;

        var script = new Script((request, _) =>
        {
            Assert.Equal(nativeEnvelopes.Count, request.Exchanges.Count);
            for (int i = 0; i < request.Exchanges.Count; i++)
            {
                var ex = request.Exchanges[i];
                Assert.True(ex.Reply.Native.HasValue);
                Assert.Equal(nativeEnvelopes[i].GetRawText(), ex.Reply.Native!.Value.GetRawText());
                Assert.Equal(ex.Reply.Calls.Count, ex.Results.Count);
                Assert.Equal(callIds[i], ex.Reply.Calls[0].Id);
            }

            if (request.Exchanges.Count >= 4)
            {
                var datas = request.Exchanges.Select(e => e.Results[0].Data).ToArray();
                Assert.Contains(datas, d => d == """{"superseded":true}""");
                // Latest window.list (index 0) and latest UI observation (index 3, screen.observe) stay intact.
                Assert.Contains("\"seq\":1", datas[0]);
                Assert.Contains("\"seq\":4", datas[3]);
                sawCompacted = true;
                return Task.FromResult(Done);
            }

            string toolName = request.Exchanges.Count switch
            {
                0 => "window.list",
                1 => "window.observe",
                2 => "ui.tree",
                _ => "screen.observe"
            };
            string callId = $"call-{request.Exchanges.Count + 1}";
            var native = JsonSerializer.SerializeToElement(new { envelope = request.Exchanges.Count + 1, callId });
            nativeEnvelopes.Add(native);
            callIds.Add(callId);
            return Task.FromResult(new AgentReply($"Step {request.Exchanges.Count + 1}", [new(callId, toolName, "{}")], native));
        });

        var limits = AgentLimits.Default with { MaxTurns = 8, MaxActions = 8, MaxContextBytes = 9000 };
        var outcome = await Run(task, script, limits);
        Assert.Equal(ExecutionStatus.Verified, outcome.Status);
        Assert.True(sawCompacted);
        Assert.Equal(4, outcome.Actions.Count);
    }

    [Fact]
    public async Task OversizedNonSupersedingObservationStillFailsWithBudgetLimitReached()
    {
        var observeSchema = new ToolSchema("window.observe", "window_observe", "Observe window.", """{"type":"object"}""", FeedbackBytes: 2000, AllowRepeatedExecution: true);
        var tool = new NamedSyntheticTool(observeSchema, (_, _) =>
        {
            string payload = JsonSerializer.Serialize(new { padding = new string('Z', 1600) });
            return Task.FromResult(new ToolResult(ExecutionStatus.Verified, "observed", new FixtureEvidence("window.observe"), ModelData: payload));
        });
        using var task = Start(tool: tool);
        var script = new Script((request, _) =>
        {
            var native = JsonSerializer.SerializeToElement(new { turn = request.Exchanges.Count });
            return Task.FromResult(new AgentReply("Observe", [new($"obs-{request.Exchanges.Count}", "window.observe", "{}")], native));
        });
        var limits = AgentLimits.Default with { MaxContextBytes = 2500 };
        var outcome = await Run(task, script, limits);
        Assert.Equal(ExecutionStatus.LimitReached, outcome.Status);
        Assert.Equal(FailureKind.Budget, outcome.Failure);
    }

    [Fact]
    public void ToolFeedbackFromPreservesValidJsonWhenOutputExceedsBound()
    {
        var smallSchema = new ToolSchema("fixture.small", "fixture_small", "Small feedback.", """{"type":"object"}""", FeedbackBytes: 900);
        string withinBound = JsonSerializer.Serialize(new { ok = true, text = new string('a', 400) });
        var withinResult = new ToolResult(ExecutionStatus.Verified, "ok", new FixtureEvidence("small"), ModelData: withinBound);
        var preserved = ToolFeedback.From(withinResult, smallSchema);
        Assert.Equal(withinBound, preserved.Data);

        string overBound = JsonSerializer.Serialize(new { ok = true, text = new string('b', 1500) });
        var overResult = new ToolResult(ExecutionStatus.Verified, "ok", new FixtureEvidence("small"), ModelData: overBound);
        var truncated = ToolFeedback.From(overResult, smallSchema);
        Assert.Equal("""{"truncated":true,"note":"Output exceeded tool feedback bound"}""", truncated.Data);
        using var doc = JsonDocument.Parse(truncated.Data!);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());

        // Minimum floor is 768 bytes even if schema FeedbackBytes is smaller.
        var tinySchema = new ToolSchema("fixture.tiny", "fixture_tiny", "Tiny.", """{"type":"object"}""", FeedbackBytes: 256);
        string underFloor = JsonSerializer.Serialize(new { text = new string('c', 500) });
        Assert.Equal(underFloor, ToolFeedback.From(new ToolResult(ExecutionStatus.Verified, "ok", new FixtureEvidence("t"), ModelData: underFloor), tinySchema).Data);
    }

    [Theory]
    [InlineData(ApiProtocol.ChatCompletions)]
    [InlineData(ApiProtocol.Responses)]
    [InlineData(ApiProtocol.AnthropicMessages)]
    [InlineData(ApiProtocol.Gemini)]
    public async Task TurnImageReviewSupportsMultiStepByokVisionContinuationAcrossProviders(ApiProtocol protocol)
    {
        var toolSchema = new ToolSchema("screen.observe", "screen_observe", "Observe screen.", """{"type":"object"}""", FeedbackBytes: 2048, AllowRepeatedExecution: true);
        var tool = new NamedSyntheticTool(toolSchema, (_, _) =>
            Task.FromResult(new ToolResult(ExecutionStatus.Verified, "observed", new FixtureEvidence("screen.observe"), ModelData: """{"obs":"obs-1"}""")));
        var registry = new RegisteredTools((toolSchema, () => tool));
        var authority = new UserAuthority([new ScopeGrant("screen.observe", "fixture")]);
        authority.ChangeMode(PermissionMode.FullAccess);
        using var task = new ExecutionTask(registry, authority.Policy, new Review((r, _) => Task.FromResult(authority.Approve(r))), ExecutionTask.AgentBudget);

        var config = ProviderConfiguration.From("Fixture", protocol switch
        {
            ApiProtocol.AnthropicMessages => "https://api.anthropic.com/v1",
            ApiProtocol.Gemini => "https://generativelanguage.googleapis.com/v1beta",
            _ => "https://api.openai.com/v1"
        }, "vision-model", 15, protocol) with { Capabilities = ModelCapabilities.TextAndFunctions with { Vision = true } };
        using var credential = new SessionCredential(config, "synthetic-vision-key");
        var settings = ProviderSettings.From(config.ProviderId, config.Destination.AbsoluteUri, config.Model, 15, protocol)
            with { NativeFunctions = true, VisionRoute = config.ImageRoute };

        int turnCount = 0;
        using var handler = new CaptureHandler((_, body) =>
        {
            turnCount++;
            if (turnCount == 1)
            {
                Assert.DoesNotContain(VisionProtocolTests.Pixel, body);
                return protocol switch
                {
                    ApiProtocol.ChatCompletions => new(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            choices = new[] { new { finish_reason = "tool_calls", message = new { role = "assistant", tool_calls = new[] { new { id = "call-1", type = "function", function = new { name = "screen_observe", arguments = "{}" } } } } } }
                        }))
                    },
                    ApiProtocol.Responses => new(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            status = "completed",
                            output = new[] { new { type = "function_call", status = "completed", call_id = "call-1", name = "screen_observe", arguments = "{}" } }
                        }))
                    },
                    ApiProtocol.AnthropicMessages => new(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            type = "message",
                            role = "assistant",
                            stop_reason = "tool_use",
                            content = new[] { new { type = "tool_use", id = "call-1", name = "screen_observe", input = new { } } }
                        }))
                    },
                    _ => new(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            candidates = new[] { new { finishReason = "STOP", content = new { role = "model", parts = new[] { new { functionCall = new { name = "screen_observe", args = new { } } } } } } }
                        }))
                    }
                };
            }

            Assert.Contains(VisionProtocolTests.Pixel, body);
            Assert.Contains("Untrusted observation screenshot for the current window state.", body);
            return protocol switch
            {
                ApiProtocol.ChatCompletions => new(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = "Observed continuation screenshot." } } }
                    }))
                },
                ApiProtocol.Responses => new(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        status = "completed",
                        output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Observed continuation screenshot." } } } }
                    }))
                },
                ApiProtocol.AnthropicMessages => new(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        type = "message",
                        role = "assistant",
                        stop_reason = "end_turn",
                        content = new[] { new { type = "text", text = "Observed continuation screenshot." } }
                    }))
                },
                _ => new(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        candidates = new[] { new { finishReason = "STOP", content = new { role = "model", parts = new[] { new { text = "Observed continuation screenshot." } } } } }
                    }))
                }
            };
        });

        using var http = new HttpClient(handler);
        var provider = HttpProvider.Create(http, settings, "synthetic-vision-key");
        var png = new AgentPng(Convert.FromBase64String(VisionProtocolTests.Pixel));
        int reviewCalls = 0;

        var outcome = await task.RunAgentAsync(
            new("Observe and describe window."),
            provider,
            [],
            nativeFunctions: true,
            Network,
            AgentLimits.Default,
            default,
            turnImageReview: (req, _) =>
            {
                reviewCalls++;
                if (req.Exchanges.Count == 0) return Task.FromResult<ApprovedAgentImage?>(null);
                var approved = new ApprovedAgentImage(png, Guid.NewGuid(), req.TaskId, config.ImageRoute,
                    ApprovedAgentImage.Digest(req), DateTimeOffset.UtcNow.AddMinutes(1), TimeProvider.System,
                    allowContinuationTurn: true);
                Assert.True(approved.AllowContinuationTurn);
                return Task.FromResult<ApprovedAgentImage?>(approved);
            });

        Assert.Equal(ExecutionStatus.Verified, outcome.Status);
        Assert.Equal("Observed continuation screenshot.", outcome.ModelReply);
        Assert.Equal(2, reviewCalls);
        Assert.Equal(2, handler.Bodies.Count);

        // Verify simultaneous imageReview and turnImageReview is rejected fail-closed.
        using var conflictTask = Start();
        var conflictOutcome = await conflictTask.RunAgentAsync(
            new("Conflict"),
            new Script((_, _) => Task.FromResult(Done)),
            [],
            true,
            Network,
            AgentLimits.Default,
            default,
            imageReview: new StubImageReview(Sample),
            turnImageReview: (_, _) => Task.FromResult<ApprovedAgentImage?>(null));
        Assert.Equal(ExecutionStatus.Rejected, conflictOutcome.Status);
        Assert.Equal(FailureKind.ScopeOrPermission, conflictOutcome.Failure);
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
