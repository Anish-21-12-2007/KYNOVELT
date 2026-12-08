using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Tests;

public sealed class ExecutionEngineUpgradeTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class AutoAllowChannel(UserAuthority owner) : IApprovalChannel
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            Requests.Add(request);
            return Task.FromResult<ApprovalResponse?>(owner.Approve(request));
        }
    }

    private sealed class StreamingStubProvider(
        Func<AgentRequest, Action<ProviderTextDelta>, CancellationToken, Task<AgentReply>> streamHandler) : IStreamingAgentProvider
    {
        public List<AgentRequest> CapturedRequests { get; } = [];

        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation)
        {
            CapturedRequests.Add(request);
            return streamHandler(request, _ => { }, cancellation);
        }

        public Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken cancellation)
        {
            CapturedRequests.Add(request);
            return streamHandler(request, onDelta, cancellation);
        }
    }

    private sealed class SyncProgress(Action<AgentProgress> onReport) : IProgress<AgentProgress>
    {
        public void Report(AgentProgress value) => onReport(value);
    }

    private static ChatGptTokens MakeTokens(string secret = "tok-secret-fixture-value") =>
        new("id-" + secret, "acc-" + secret, "ref-" + secret, DateTimeOffset.UtcNow.AddHours(1),
            ["openid", "resource.invoke", ChatGptOAuth.PlanScope]);

    [Fact]
    public async Task ChatGptModelsAsyncParsesEffortsAndModalitiesWithoutBreakingTwoArgConstruction()
    {
        var legacyModel = new ChatGptModel("gpt-5", "GPT-5");
        Assert.Equal("gpt-5", legacyModel.Slug);
        Assert.Equal("GPT-5", legacyModel.DisplayName);
        Assert.Null(legacyModel.SupportedEfforts);
        Assert.Null(legacyModel.DefaultEffort);
        Assert.Null(legacyModel.InputModalities);

        var tokens = MakeTokens();
        using var client = new ChatGptPlanClient(new StubHttpHandler((_, _) =>
        {
            string json = JsonSerializer.Serialize(new
            {
                models = new object[]
                {
                    new
                    {
                        slug = "gpt-5.3-codex",
                        display_name = "GPT-5.3 Codex",
                        visibility = "list",
                        supported_reasoning_levels = new object[]
                        {
                            new { effort = "low", description = "Fast" },
                            new { effort = "medium", description = "Balanced" },
                            new { effort = "high", description = "Deep" },
                            new { effort = tokens.AccessToken } // Secret must be filtered out
                        },
                        default_reasoning_level = "medium",
                        input_modalities = new[] { "text", "image", "text" }
                    },
                    new
                    {
                        slug = "gpt-5.4-mini",
                        display_name = "GPT-5.4 Mini",
                        visibility = "list",
                        supported_reasoning_levels = new[] { "minimal", "low", "high" },
                        default_reasoning_level = "invalid_not_in_list",
                        input_modalities = new[] { "text" }
                    }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }));

        var models = await client.ModelsAsync(tokens, default);
        Assert.Equal(2, models.Count);

        Assert.Equal("gpt-5.3-codex", models[0].Slug);
        Assert.Equal(["low", "medium", "high"], models[0].SupportedEfforts);
        Assert.Equal("medium", models[0].DefaultEffort);
        Assert.Equal(["text", "image"], models[0].InputModalities);

        Assert.Equal("gpt-5.4-mini", models[1].Slug);
        Assert.Equal(["minimal", "low", "high"], models[1].SupportedEfforts);
        Assert.Null(models[1].DefaultEffort);
        Assert.Equal(["text"], models[1].InputModalities);
    }

    [Fact]
    public async Task ResponsesBuildPayloadAndChatGptStreamingHandleReasoningEffortAndDeltas()
    {
        var reqWithoutEffort = new AgentRequest("Hello", [], [], [], 64 * 1024, 32 * 1024);
        Assert.Null(reqWithoutEffort.ReasoningEffort);
        var payloadWithout = ResponsesProvider.BuildPayload("gpt-5", reqWithoutEffort, legacy: false, plan: false);
        Assert.False(payloadWithout.ContainsKey("reasoning"));

        var reqWithEffort = reqWithoutEffort with { ReasoningEffort = " high " };
        var payloadWith = ResponsesProvider.BuildPayload("gpt-5", reqWithEffort, legacy: false, plan: true);
        Assert.True(payloadWith.TryGetValue("reasoning", out var reasoningObj));
        var reasoningJson = JsonSerializer.Serialize(reasoningObj);
        Assert.Contains("\"effort\":\"high\"", reasoningJson);

        var tokens = MakeTokens();
        string? capturedBody = null;
        string sse =
            "event: response.reasoning_summary_text.delta\n" +
            "data: " + JsonSerializer.Serialize(new { type = "response.reasoning_summary_text.delta", delta = "Thinking... " }) + "\n\n" +
            "event: response.output_text.delta\n" +
            "data: " + JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = "Hello " }) + "\n\n" +
            "event: response.output_text.delta\n" +
            "data: " + JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = "world!" }) + "\n\n" +
            "event: response.completed\n" +
            "data: " + JsonSerializer.Serialize(new
            {
                type = "response.completed",
                response = new
                {
                    status = "completed",
                    output = new[]
                    {
                        new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Hello world!" } } }
                    }
                }
            }) + "\n\n";

        using var client = new ChatGptPlanClient(new StubHttpHandler(async (req, _) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            var content = new StringContent(sse, Encoding.UTF8);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));

        var deltas = new List<ProviderTextDelta>();
        var reply = await client.ContinueStreamingAsync(tokens, new ChatGptModel("gpt-5.3-codex", "Codex", ["low", "high"]),
            reqWithEffort, deltas.Add, default);

        Assert.Equal("Hello world!", reply.Text);
        Assert.NotNull(capturedBody);
        using var bodyDoc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("high", bodyDoc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal(3, deltas.Count);
        Assert.True(deltas[0].IsReasoning);
        Assert.Equal("Thinking... ", deltas[0].TextDelta);
        Assert.False(deltas[1].IsReasoning);
        Assert.Equal("Hello ", deltas[1].TextDelta);
        Assert.Equal("world!", deltas[2].TextDelta);
        await client.ContinueAsync(tokens, new ChatGptModel("gpt-5.3-codex", "Codex"), reqWithEffort, default);
        using var unspecified = JsonDocument.Parse(capturedBody!);
        Assert.False(unspecified.RootElement.TryGetProperty("reasoning", out _));
    }

    [Fact]
    public async Task AgentExecutionForwardsDeltasAcrossTurnsAndObjectiveHubTracksLiveToolRoles()
    {
        using var workspace = Workspace.Create();
        var auth = new UserAuthority([new ScopeGrant(FileCreationSchema.Definition.Name, workspace.Root)]);
        var tools = new RegisteredTools((FileCreationSchema.Definition, () => new FileCreate(workspace, new FileVerifier())));
        var approval = new AutoAllowChannel(auth);
        using var task = new ExecutionTask(tools, auth.Policy, approval, ExecutionBudget.Default);

        int turnIndex = 0;
        var provider = new StreamingStubProvider((req, onDelta, _) =>
        {
            turnIndex++;
            Assert.Equal("medium", req.ReasoningEffort);
            if (turnIndex == 1)
            {
                onDelta(new ProviderTextDelta("Planning file creation...", IsReasoning: true));
                var native = JsonSerializer.SerializeToElement(new object[]
                {
                    new { type = "function_call", id = "fc_1", call_id = "c1", name = "file_create", arguments = """{"fileName":"hello.txt","content":"hi"}""" }
                });
                return Task.FromResult(new AgentReply(
                    "Planning file creation...",
                    [new ToolRequest("c1", FileCreationSchema.Definition.Name, """{"fileName":"hello.txt","content":"hi"}""")],
                    native));
            }
            onDelta(new ProviderTextDelta("Created "));
            onDelta(new ProviderTextDelta("hello.txt."));
            return Task.FromResult(new AgentReply("Created hello.txt.", []));
        });

        using var hub = new ObjectiveHub();
        var roleSnapshots = new List<AgentStatusSnapshot>();
        hub.RoleActivityChanged += snap => roleSnapshots.Add(snap);

        var observer = hub.CreateProgressObserver(task.Id, "Create hello file", AgentRoleKind.Orchestrator, maxTurns: 4);
        var streamDeltas = new List<ProviderTextDelta>();
        var progressEvents = new List<AgentProgress>();

        var combinedProgress = new SyncProgress(p =>
        {
            progressEvents.Add(p);
            observer.Report(p);
        });

        var outcome = await task.RunAgentAsync(
            new UserInstruction("Create hello.txt"),
            provider,
            [],
            nativeFunctions: true,
            TimeSpan.FromSeconds(5),
            new AgentLimits(MaxTurns: 4, MaxActions: 4),
            default,
            combinedProgress,
            onStreamDelta: streamDeltas.Add,
            reasoningEffort: "medium");

        hub.ReportTaskCompleted(task.Id, "Create hello file", outcome, AgentRoleKind.Orchestrator, maxTurns: 4);

        Assert.Equal(ExecutionStatus.Verified, outcome.Status);
        Assert.Equal(3, streamDeltas.Count);
        Assert.Equal(1, streamDeltas[0].Turn);
        Assert.True(streamDeltas[0].IsReasoning);
        Assert.Equal(2, streamDeltas[1].Turn);
        Assert.Equal("Created ", streamDeltas[1].TextDelta);
        Assert.Equal(2, streamDeltas[2].Turn);
        Assert.Equal("hello.txt.", streamDeltas[2].TextDelta);

        Assert.Contains(progressEvents, p => p.ActiveTool == FileCreationSchema.Definition.Name && p.Turn == 1);
        Assert.Contains(progressEvents, p => p.StreamDelta == "Created " && p.Turn == 2);

        Assert.Equal(AgentRoleKind.Code, ObjectiveHub.ClassifyToolRole("project.patch"));
        Assert.Equal(AgentRoleKind.Code, ObjectiveHub.ClassifyToolRole("file.create"));
        Assert.Equal(AgentRoleKind.Browser, ObjectiveHub.ClassifyToolRole("browser.inspect"));
        Assert.Equal(AgentRoleKind.System, ObjectiveHub.ClassifyToolRole("ui.act"));
        Assert.Equal(AgentRoleKind.System, ObjectiveHub.ClassifyToolRole("terminal.run"));
        Assert.Equal(AgentRoleKind.Orchestrator, ObjectiveHub.ClassifyToolRole("work.ask_user"));

        Assert.Contains(roleSnapshots, s => s.Role == AgentRoleKind.Code && s.CurrentTool == FileCreationSchema.Definition.Name && s.Status == AgentRunStatus.Running);
        Assert.Contains(roleSnapshots, s => s.Role == AgentRoleKind.Code && s.Status == AgentRunStatus.PartiallyCompleted && s.FinishedAtUtc != null && s.VerifiedActions == 1);
        Assert.Contains(roleSnapshots, s => s.Role == AgentRoleKind.Orchestrator && s.Status == AgentRunStatus.PartiallyCompleted && s.FinishedAtUtc != null);
        Assert.Empty(hub.GetSnapshots());
    }

    [Fact]
    public async Task CodexCodingTaskRunnerStreamsDeltasAndAppliesReasoningEffort()
    {
        using var workspace = Workspace.Create();
        var auth = new UserAuthority([new ScopeGrant(FileCreationSchema.Definition.Name, workspace.Root)]);
        var tools = new RegisteredTools((FileCreationSchema.Definition, () => new FileCreate(workspace, new FileVerifier())));
        var approval = new AutoAllowChannel(auth);

        string? observedEffort = null;
        await using var runner = new CodexCodingTaskRunner((req, onDelta, _) =>
        {
            observedEffort = req.ReasoningEffort;
            onDelta(new ProviderTextDelta("Analyzing "));
            onDelta(new ProviderTextDelta("complete."));
            return Task.FromResult(new AgentReply("Analyzing complete.", []));
        }, commandCatalog: CommandCatalog.CreateDefault(), reasoningEffort: "low");

        var eventDeltas = new List<ProviderTextDelta>();
        runner.StreamDelta += eventDeltas.Add;
        var callDeltas = new List<ProviderTextDelta>();
        var progressItems = new List<AgentProgress>();

        var request = new CodingTaskRequest("Inspect project", null, [], TimeSpan.FromSeconds(5), AgentLimits.Default);
        var outcome = await runner.RunObjectiveAsync(
            request,
            tools,
            auth.Policy,
            approval,
            onStreamDelta: callDeltas.Add,
            reasoningEffort: "high",
            cancellation: default,
            progress: new SyncProgress(progressItems.Add));

        Assert.Equal("high", observedEffort);
        Assert.Equal(ExecutionStatus.ConversationalReply, outcome.Outcome.Status);
        Assert.False(outcome.BuildTestStatus.BuildEnabled);
        Assert.Equal(2, callDeltas.Count);
        Assert.Equal(2, eventDeltas.Count);
        Assert.Contains(progressItems, p => p.StreamDelta == "Analyzing ");
        Assert.Contains(progressItems, p => p.StreamDelta == "complete.");
    }

    [Fact]
    public void BrowserInspectParsesInteractiveElementsRedactsSecretsAndValidatesActions()
    {
        string rawInspect = JsonSerializer.Serialize(new
        {
            url = "https://example.invalid/login",
            title = "Sign In Bearer secret-token-1234567890",
            readyState = "complete",
            count = 14,
            text = "Welcome sk-secretkey1234567890abcdef123456",
            elements = new object[]
            {
                new
                {
                    tag = "input",
                    role = "textbox",
                    id = "email",
                    name = "user_email",
                    text = "",
                    href = "",
                    valuePreview = "alice@example.invalid",
                    selector = "#email",
                    disabled = false,
                    inputType = "email"
                },
                new
                {
                    tag = "select",
                    role = "combobox",
                    id = "country",
                    name = "country",
                    text = "United States Canada",
                    href = "",
                    valuePreview = "United States",
                    selector = "#country",
                    disabled = false,
                    inputType = (string?)null
                },
                new
                {
                    tag = "a",
                    role = "link",
                    id = "",
                    name = "Docs",
                    text = "Documentation",
                    href = "https://example.invalid/docs",
                    valuePreview = "",
                    selector = "nav > a:nth-of-type(1)",
                    disabled = false,
                    inputType = (string?)null
                }
            }
        });

        var parsed = BrowserAutomationService.ParseInspectPayload(rawInspect);
        Assert.True(parsed.OutputRedacted);
        Assert.DoesNotContain("secret-token-1234567890", parsed.Title);
        Assert.DoesNotContain("sk-secretkey1234567890abcdef123456", parsed.SummaryText);
        Assert.NotNull(parsed.InteractiveElements);
        Assert.Equal(3, parsed.InteractiveElements!.Count);
        Assert.Equal("#email", parsed.InteractiveElements[0].Selector);
        Assert.Equal("email", parsed.InteractiveElements[0].InputType);
        Assert.Equal("combobox", parsed.InteractiveElements[1].Role);
        Assert.Equal("https://example.invalid/docs", parsed.InteractiveElements[2].Href);

        string modelData = BrowserAutomationTool.SerializeInspectModelData(parsed, 16384);
        Assert.True(Encoding.UTF8.GetByteCount(modelData) <= 16384);
        using var doc = JsonDocument.Parse(modelData);
        Assert.Equal(3, doc.RootElement.GetProperty("elements").GetArrayLength());

        using var service = new BrowserAutomationService();
        var tools = BrowserAutomationTool.Register(service, "browser://session", s => s.Contains("SESSION_SECRET", StringComparison.Ordinal));
        var actTool = tools.Resolve("browser.act");

        var enterNoSel = actTool.Validate("""{"action":"press_enter"}""");
        Assert.Equal("press_enter", enterNoSel.Target);

        var enterWithSel = actTool.Validate("""{"action":"press_enter","selector":"#search"}""");
        Assert.Equal("#search", enterWithSel.Target);

        var selectByVal = actTool.Validate("""{"action":"select","selector":"#country","value":"CA"}""");
        Assert.Equal("#country", selectByVal.Target);

        var selectByText = actTool.Validate("""{"action":"select","selector":"#country","text":"Canada"}""");
        Assert.Equal("#country", selectByText.Target);

        Assert.Throws<RejectedRequest>(() => actTool.Validate("""{"action":"select","selector":"#country"}"""));
        Assert.Throws<RejectedRequest>(() => actTool.Validate("""{"action":"select","value":"CA"}"""));
        Assert.Throws<RejectedRequest>(() => actTool.Validate("""{"action":"eval","text":"alert(1)"}"""));
        Assert.Throws<RejectedRequest>(() => actTool.Validate("""{"action":"type","selector":"#email","text":"SESSION_SECRET"}"""));

        string selectScript = BrowserAutomationService.BuildActionScript("select", "#country", "Canada", 0);
        Assert.Contains("OPTION_MISSING", selectScript);
        Assert.Contains("NOT_SELECT", selectScript);
        string enterScript = BrowserAutomationService.BuildActionScript("press_enter", "#search", null, 0);
        Assert.Contains("KeyboardEvent", enterScript);
    }

    [Theory]
    [InlineData("system-hostname")]
    [InlineData("dotnet-version")]
    public async Task CommandCatalogOptionsKeepRealDiagnosticsLocalAndBuildsDisabled(string commandId)
    {
        var catalog = CommandCatalog.Create(allowDeveloperToolchain: true, allowBlender: true, allowBuildAndTest: true);
        Assert.False(catalog.AllowBuildAndTest);
        using var registry = new ProcessSessionRegistry();
        const string scope = "terminal:session";
        var tools = TerminalTool.Register(registry, catalog, new ApplicationCatalog([]), scope, "applications://approved", null);
        var authority = new UserAuthority([new ScopeGrant("terminal.run", scope)]);
        var approvals = new AutoAllowChannel(authority);
        using var task = new ExecutionTask(tools, authority.Policy, approvals, ExecutionBudget.Default);
        var result = await task.DispatchAsync(new("diagnostic", "terminal.run", JsonSerializer.Serialize(new { commandId })), CancellationToken.None);

        Assert.Equal(ExecutionStatus.Verified, result.Status);
        var evidence = Assert.IsType<ProcessExecutionEvidence>(result.Evidence);
        Assert.Equal(0, evidence.ExitCode);
        var observed = Assert.Single(registry.Snapshot());
        Assert.Equal(evidence.ProcessId, observed.ProcessId);
        var entry = Assert.IsType<CommandCatalogEntry>(catalog.Find(commandId));
        Assert.Equal(Path.GetDirectoryName(entry.ExecutablePath), observed.WorkingDirectory, StringComparer.OrdinalIgnoreCase);
        if (commandId == "system-hostname")
            Assert.Equal(Dns.GetHostName(), observed.Stdout.Trim(), StringComparer.OrdinalIgnoreCase);
        else
            Assert.Contains(Directory.EnumerateDirectories(Path.Combine(observed.WorkingDirectory, "sdk")),
                directory => Path.GetFileName(directory) == observed.Stdout.Trim());
        Assert.Contains("lifecycle", Assert.Single(approvals.Requests).Action.Details.ReviewPreview);
        using var data = JsonDocument.Parse(result.ModelData!);
        Assert.True(data.RootElement.GetProperty("outputHeldLocally").GetBoolean());
        Assert.False(data.RootElement.TryGetProperty("stdout", out _));
    }

    [Fact]
    public async Task LiveBrowserLoopbackInspectAndActWorkEndToEndWhenEdgeIsInstalled()
    {
        if (BrowserAutomationService.DiscoverEdgeExecutable() == null)
            return;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                try
                {
                    using var tcp = await listener.AcceptTcpClientAsync(serverCts.Token);
                    using var stream = tcp.GetStream();
                    var buf = new byte[4096];
                    _ = await stream.ReadAsync(buf, serverCts.Token);
                    const string html = """
                        <!DOCTYPE html>
                        <html>
                        <head><title>KYNOVELT Test Page</title></head>
                        <body>
                          <form id="f" onsubmit="event.preventDefault(); document.getElementById('status').textContent = 'submitted:' + document.getElementById('q').value + ':' + document.getElementById('mode').value;">
                            <input id="q" name="query" type="text" placeholder="Search" />
                            <select id="mode" name="mode">
                              <option value="fast">Fast Mode</option>
                              <option value="deep">Deep Mode</option>
                            </select>
                            <button id="go" type="submit">Go</button>
                          </form>
                          <div id="status">idle</div>
                        </body>
                        </html>
                        """;
                    string response =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: text/html; charset=utf-8\r\n" +
                        $"Content-Length: {Encoding.UTF8.GetByteCount(html)}\r\n" +
                        "Connection: close\r\n\r\n" +
                        html;
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(response), serverCts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }, serverCts.Token);

        var page = new Uri($"http://127.0.0.1:{port}/");
        using var service = new BrowserAutomationService(approvedPage: page);
        try
        {
            var tools = BrowserAutomationTool.Register(service, "browser://local-fixture", reviewDestination: "https://fixture.invalid/");
            var actionContext = new ActionExecutionContext(new(Guid.NewGuid(), Guid.NewGuid()),
                DateTimeOffset.UtcNow.AddSeconds(40), CancellationToken.None);
            async Task<ToolResult> Execute(string name, object args)
            {
                var tool = tools.Resolve(name);
                Assert.Equal(Risk.HighImpact, tool.Risk);
                var details = tool.Validate(JsonSerializer.Serialize(args));
                Assert.Contains(page.AbsoluteUri, details.ReviewPreview);
                var result = await tool.ExecuteAsync(details, actionContext);
                Assert.True(result.Status == ExecutionStatus.Verified, result.Message);
                return result;
            }
            async Task<string> ObserveId()
            {
                var inspected = await Execute("browser.inspect", new { });
                using var result = JsonDocument.Parse(inspected.ModelData!);
                return result.RootElement.GetProperty("observation").GetString()!;
            }
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            actionContext = actionContext with { Cancellation = startup.Token };
            await Assert.ThrowsAsync<RejectedRequest>(() => service.NavigateAsync(new Uri(page, "/unapproved").AbsoluteUri));
            await Execute("browser.navigate", new { });
            Assert.Equal("KYNOVELT Test Page", service.CurrentTitle);

            var initialInspect = await service.InspectAsync();
            Assert.NotNull(initialInspect.InteractiveElements);
            Assert.Contains(initialInspect.InteractiveElements!, e => e.Id == "q" && e.Selector == "#q");
            Assert.Contains(initialInspect.InteractiveElements!, e => e.Id == "mode" && e.Tag == "select");

            string observation = await ObserveId();
            var typeArgs = new { action = "type", selector = "#q", text = "alpha", observation };
            await Execute("browser.act", typeArgs);
            Assert.Throws<RejectedRequest>(() => tools.Resolve("browser.act").Validate(JsonSerializer.Serialize(typeArgs)));
            await Execute("browser.act", new { action = "select", selector = "#mode", text = "Deep Mode", observation = await ObserveId() });
            await Execute("browser.act", new { action = "press_enter", selector = "#q", expectedText = "submitted:alpha:deep", observation = await ObserveId() });

            var afterInspect = await service.InspectAsync();
            Assert.Contains("submitted:alpha:deep", afterInspect.SummaryText);
        }
        finally
        {
            await service.CloseAsync();
            await serverCts.CancelAsync();
            listener.Stop();
            await serverTask;
        }
    }
}
