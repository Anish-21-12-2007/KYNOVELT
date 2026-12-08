using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using KYNOVELT.Security;

namespace KYNOVELT.Tests;

public sealed class ToolchainAndBrowserTests
{
    private sealed class TempScope : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("KYNOVELT-toolchain-tests-").FullName;
        public string WorkspaceDir { get; }
        public string OutsideDir { get; }

        public TempScope()
        {
            WorkspaceDir = Directory.CreateDirectory(Path.Combine(Root, "workspace")).FullName;
            OutsideDir = Directory.CreateDirectory(Path.Combine(Root, "outside")).FullName;
        }

        public void Dispose()
        {
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    if (Directory.Exists(Root))
                        Directory.Delete(Root, recursive: true);
                    return;
                }
                catch (IOException) when (i < 7) { Thread.Sleep(40); }
                catch (UnauthorizedAccessException) when (i < 7) { Thread.Sleep(40); }
            }
        }
    }

    private sealed class StubApprovalChannel(UserAuthority authority) : IApprovalChannel
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            Requests.Add(request);
            return Task.FromResult(authority.Approve(request));
        }
    }

    private static readonly string[] BlockedCommands =
    [
        "cmd", "powershell", "pwsh", "wscript", "cscript", "python", "node", "git", "npm",
        "dotnet-build", "dotnet-test", "dotnet-run", "dotnet-new", "blender"
    ];

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void CommandCatalog_OnlyAdvertisesFixedInstallationDiagnostics(bool developer, bool build, bool blender)
    {
        using var scope = new TempScope();
        using var registry = new ProcessSessionRegistry();
        var catalog = CommandCatalog.Create(new CommandCatalogOptions(developer, build, blender));
        var policy = catalog.GetToolchainPolicyStatus();
        Assert.Equal(developer, policy.DeveloperToolchainAuthorized);
        Assert.Equal(blender, policy.BlenderAuthorized);
        Assert.False(policy.BuildAndTestAuthorized || policy.DotnetBuildAvailable || policy.DotnetTestAvailable);
        Assert.False(catalog.AllowBuildAndTest || catalog.IsBuildAndTestEnabled);
        Assert.False(catalog.GetBuildTestPolicyStatus().BuildEnabled || catalog.GetBuildTestPolicyStatus().TestEnabled);
        Assert.All(BlockedCommands, id =>
        {
            var entry = Assert.IsType<CommandCatalogEntry>(catalog.Find(id));
            Assert.False(entry.Enabled);
            Assert.NotEmpty(entry.DisabledReason!);
            Assert.Throws<RejectedRequest>(() => CommandCatalog.ValidateArguments(entry, []));
        });

        var expected = new Dictionary<string, string[]>
        {
            ["dotnet-version"] = ["--version"], ["dotnet-sdks"] = ["--list-sdks"], ["dotnet-runtimes"] = ["--list-runtimes"],
            ["dotnet-info"] = ["--info"], ["node-version"] = ["--version"], ["git-version"] = ["--version"], ["system-hostname"] = []
        };
        if (developer) expected.Add("python-version", ["-I", "-S", "--version"]);
        if (blender) expected.Add("blender-version", ["--version"]);
        var enabled = catalog.Entries.Where(entry => entry.Enabled).ToArray();
        Assert.Contains(enabled, entry => entry.Id == "system-hostname");
        var terminal = TerminalTool.Register(registry, catalog, new ApplicationCatalog([]), scope.WorkspaceDir,
            "applications://approved", scope.WorkspaceDir).Resolve("terminal.run");
        using var schema = JsonDocument.Parse(terminal.Schema.ParametersJson);
        var declared = schema.RootElement.GetProperty("properties").GetProperty("commandId").GetProperty("enum");
        Assert.Equal(enabled.Select(entry => entry.Id), declared.EnumerateArray().Select(item => item.GetString()));
        string[] roots = [Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
        foreach (var entry in enabled)
        {
            Assert.Contains(entry.Id, expected.Keys);
            Assert.Equal(expected[entry.Id], CommandCatalog.ValidateArguments(entry, []));
            Assert.False(entry.AllowExtraArguments);
            Assert.True(entry.UseInstallationDirectory);
            Assert.Contains(roots, directory => directory.Length > 0 && AuthorizedWorkspace.Within(entry.ExecutablePath, directory));
            Assert.Throws<RejectedRequest>(() => terminal.Validate(JsonSerializer.Serialize(new { commandId = entry.Id, arguments = new[] { "sample.py" } })));
            Assert.Throws<RejectedRequest>(() => terminal.Validate(JsonSerializer.Serialize(new { commandId = entry.Id, workingDirectory = scope.WorkspaceDir })));
        }
        Assert.Empty(registry.Snapshot());
    }

    [Theory]
    [InlineData(PermissionMode.AskMe)]
    [InlineData(PermissionMode.ApproveForMe)]
    [InlineData(PermissionMode.FullAccess)]
    public async Task TerminalTool_RejectsUnsupportedCommandsBeforeApprovalOrLaunch(PermissionMode mode)
    {
        using var scope = new TempScope();
        using var registry = new ProcessSessionRegistry();
        var catalog = CommandCatalog.Create(new CommandCatalogOptions(true, true, true));
        var tools = TerminalTool.Register(registry, catalog, new ApplicationCatalog([]), scope.WorkspaceDir,
            "applications://approved", scope.WorkspaceDir, includeApplicationTools: false);
        var authority = new UserAuthority([new ScopeGrant("terminal.run", scope.WorkspaceDir)]);
        authority.ChangeMode(mode);
        var approvals = new StubApprovalChannel(authority);
        foreach (string id in BlockedCommands.Append(Path.Combine(scope.WorkspaceDir, "tool.exe")))
        {
            using var task = new ExecutionTask(tools, authority.Policy, approvals, ExecutionBudget.Default);
            var request = new ToolRequest("blocked", "terminal.run", JsonSerializer.Serialize(new { commandId = id, workingDirectory = scope.WorkspaceDir }));
            var result = await task.DispatchAsync(request, CancellationToken.None);
            Assert.Equal(ExecutionStatus.Rejected, result.Status);
            Assert.Equal(FailureKind.Validation, result.Failure);
            Assert.Null(result.Evidence);
        }
        Assert.Empty(approvals.Requests);
        Assert.Empty(registry.Snapshot());
        Assert.Empty(Directory.GetFileSystemEntries(scope.WorkspaceDir));
    }

    [Fact]
    public async Task TerminalTool_RechecksDisabledCommandsAndReviewedArgumentsAtExecution()
    {
        using var scope = new TempScope();
        using var registry = new ProcessSessionRegistry();
        var tools = TerminalTool.Register(registry, CommandCatalog.Create(new CommandCatalogOptions(true, true, true)),
            new ApplicationCatalog([]), scope.WorkspaceDir, "applications://approved", scope.WorkspaceDir);
        var terminal = tools.Resolve("terminal.run");
        var reviewed = terminal.Validate("""{"commandId":"system-hostname"}""");
        var context = new ActionExecutionContext(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1), default);
        var payload = System.Text.Json.Nodes.JsonNode.Parse(reviewed.Payload)!.AsObject();
        payload["CommandOrAppId"] = "blender";
        var disabled = await terminal.ExecuteAsync(reviewed with { Payload = payload.ToJsonString() }, context);
        Assert.Equal(ExecutionStatus.ExecutionFailed, disabled.Status);
        Assert.Contains("Disabled by policy", disabled.Message);

        payload["CommandOrAppId"] = "system-hostname";
        payload["FullArguments"] = new System.Text.Json.Nodes.JsonArray("unreviewed");
        var changed = await terminal.ExecuteAsync(reviewed with { Payload = payload.ToJsonString() }, context);
        Assert.Equal(ExecutionStatus.ExecutionFailed, changed.Status);
        Assert.Contains("reviewed plan", changed.Message);
        Assert.Empty(registry.Snapshot());
    }

    [Theory]
    [InlineData(ApplicationKind.Desktop)]
    [InlineData(ApplicationKind.Console)]
    public async Task ApplicationApprovalCannotTurnALaunchOnlyEntryIntoACommandRunner(ApplicationKind kind)
    {
        using var scope = new TempScope();
        using var registry = new ProcessSessionRegistry();
        var pinned = CommandCatalog.PinExecutable(Path.Combine(Environment.SystemDirectory, "hostname.exe"));
        var apps = new ApplicationCatalog([new("fixture-app", "Launch-only fixture", pinned.Path, pinned.Sha256,
            ApprovedByUser: false, Source: "Synthetic catalog", Available: true, Kind: kind)]);
        Assert.Throws<RejectedRequest>(() => apps.SetApproval("fixture-app", true, allowArguments: true));
        Assert.False(apps.Find("fixture-app")!.ApprovedByUser);
        Assert.True(apps.SetApproval("fixture-app", true));
        Assert.False(apps.Find("fixture-app")!.AllowArguments);
        const string appScope = "applications://approved";
        var tools = TerminalTool.Register(registry, CommandCatalog.CreateDefault(), apps, scope.WorkspaceDir, appScope,
            scope.WorkspaceDir, includeTerminalTools: false);
        var authority = new UserAuthority([new ScopeGrant("application.launch", appScope)]);
        authority.ChangeMode(PermissionMode.FullAccess);
        var approvals = new StubApprovalChannel(authority);
        using var task = new ExecutionTask(tools, authority.Policy, approvals, ExecutionBudget.Default);
        var result = await task.DispatchAsync(new("app", "application.launch", """{"appId":"fixture-app","arguments":["sample.py"]}"""), default);
        Assert.Equal(ExecutionStatus.Rejected, result.Status);
        Assert.Equal(FailureKind.Validation, result.Failure);
        Assert.Empty(approvals.Requests);
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public async Task WorkspacePreviewServer_ServesStaticAssetsAndBlocksTraversalAndSecrets()
    {
        using var scope = new TempScope();
        File.WriteAllText(Path.Combine(scope.WorkspaceDir, "index.html"), "<!doctype html><title>Game</title>");
        Directory.CreateDirectory(Path.Combine(scope.WorkspaceDir, "sub"));
        File.WriteAllText(Path.Combine(scope.WorkspaceDir, "sub", "index.html"), "<h1>Sub</h1>");
        File.WriteAllText(Path.Combine(scope.WorkspaceDir, "app.js"), "console.log('hi');");
        File.WriteAllBytes(Path.Combine(scope.WorkspaceDir, "ship.glb"), [0x67, 0x6C, 0x54, 0x46]);
        File.WriteAllText(Path.Combine(scope.WorkspaceDir, ".env"), "SECRET=123");
        File.WriteAllText(Path.Combine(scope.WorkspaceDir, "secrets.json"), "{}");
        File.WriteAllText(Path.Combine(scope.OutsideDir, "outside.txt"), "OUTSIDE");

        var ws = AuthorizedWorkspace.Open(scope.WorkspaceDir, writable: true);
        using var server = new WorkspacePreviewServer(ws);
        var baseUri = server.Start();
        Assert.Equal("http", baseUri.Scheme);
        Assert.Equal("127.0.0.1", baseUri.Host);
        Assert.True(server.Port > 0);
        Assert.True(server.IsRunning);

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });

        var rootResp = await http.GetAsync(baseUri);
        Assert.Equal(HttpStatusCode.OK, rootResp.StatusCode);
        Assert.Equal("text/html", rootResp.Content.Headers.ContentType?.MediaType);
        Assert.Contains("nosniff", rootResp.Headers.GetValues("X-Content-Type-Options"));
        Assert.Contains("connect-src 'self'", rootResp.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-referrer", rootResp.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("<title>Game</title>", await rootResp.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(new Uri(baseUri, "/"))).StatusCode);
        using var wrongHost = new HttpRequestMessage(HttpMethod.Get, baseUri);
        wrongHost.Headers.Host = "untrusted.invalid";
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(wrongHost)).StatusCode);
        using var crossSite = new HttpRequestMessage(HttpMethod.Get, baseUri);
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(crossSite)).StatusCode);
        File.WriteAllText(Path.Combine(scope.WorkspaceDir, "settings.json"), "{\"password\":\"private-fixture-only\"}");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(new Uri(baseUri, "settings.json"))).StatusCode);
        File.WriteAllText(Path.Combine(scope.WorkspaceDir, "private.db"), "fixture");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(new Uri(baseUri, "private.db"))).StatusCode);
        var subResp = await http.GetAsync(new Uri(baseUri, "sub/"));
        Assert.Equal(HttpStatusCode.OK, subResp.StatusCode);
        Assert.Contains("<h1>Sub</h1>", await subResp.Content.ReadAsStringAsync());

        var jsResp = await http.GetAsync(new Uri(baseUri, "app.js?v=42"));
        Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
        Assert.Equal("application/javascript", jsResp.Content.Headers.ContentType?.MediaType);

        var glbResp = await http.GetAsync(new Uri(baseUri, "ship.glb"));
        Assert.Equal(HttpStatusCode.OK, glbResp.StatusCode);
        Assert.Equal("model/gltf-binary", glbResp.Content.Headers.ContentType?.MediaType);

        var missingResp = await http.GetAsync(new Uri(baseUri, "missing.html"));
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);

        using (var tcp = new TcpClient("127.0.0.1", server.Port))
        using (var stream = tcp.GetStream())
        {
            byte[] rawReq = Encoding.ASCII.GetBytes($"GET {baseUri.AbsolutePath}%2e%2e/outside/outside.txt HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(rawReq);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string statusLine = (await reader.ReadLineAsync()) ?? "";
            Assert.Contains("403 Forbidden", statusLine, StringComparison.Ordinal);
        }

        var dotEnvResp = await http.GetAsync(new Uri(baseUri, ".env"));
        Assert.Equal(HttpStatusCode.Forbidden, dotEnvResp.StatusCode);

        var secretsResp = await http.GetAsync(new Uri(baseUri, "secrets.json"));
        Assert.Equal(HttpStatusCode.Forbidden, secretsResp.StatusCode);

        var postResp = await http.PostAsync(baseUri, new StringContent("hi", Encoding.UTF8));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postResp.StatusCode);

        server.Stop();
        Assert.True(server.IsEmergencyStopped);
        Assert.False(server.IsRunning);
        Assert.Throws<RejectedRequest>(() => server.Start());
    }

    [Fact]
    public void BrowserAutomationService_EnforcesOriginLoopbackHttpsAndUrlGuards()
    {
        Assert.Equal("https://example.com/app", BrowserAutomationService.ValidateBrowserUri("https://example.com/app").AbsoluteUri);
        Assert.Equal("http://127.0.0.1:8080/a", BrowserAutomationService.ValidateBrowserUri("http://127.0.0.1:8080/a").AbsoluteUri);

        Assert.Throws<RejectedRequest>(() => BrowserAutomationService.ValidateBrowserUri("file:///C:/Windows/win.ini"));
        Assert.Throws<RejectedRequest>(() => BrowserAutomationService.ValidateBrowserUri("javascript:alert(1)"));
        Assert.Throws<RejectedRequest>(() => BrowserAutomationService.ValidateBrowserUri("http://example.com/"));
        Assert.Throws<RejectedRequest>(() => BrowserAutomationService.ValidateBrowserUri("http://user:pass@127.0.0.1:8080/"));
        Assert.Throws<RejectedRequest>(() => BrowserAutomationService.ValidateBrowserUri("http://169.254.169.254/latest/meta-data/"));

        var origin = new Uri("http://127.0.0.1:5155/");
        Assert.True(BrowserAutomationService.IsSameLoopbackOrigin(origin, new Uri("http://127.0.0.1:5155/about.html?level=1")));
        Assert.False(BrowserAutomationService.IsSameLoopbackOrigin(origin, new Uri("http://127.0.0.1:5156/about.html")));
        Assert.False(BrowserAutomationService.IsSameLoopbackOrigin(origin, new Uri("http://localhost:5155/about.html")));

        using var exactOnly = new BrowserAutomationService(approvedPage: origin, allowSameLoopbackOrigin: false);
        exactOnly.DemandApprovedPage(origin);
        Assert.Throws<RejectedRequest>(() => exactOnly.DemandApprovedPage(new Uri("http://127.0.0.1:5155/about.html")));

        using var originLoopback = new BrowserAutomationService(approvedPage: origin, allowSameLoopbackOrigin: true);
        originLoopback.DemandApprovedPage(new Uri("http://127.0.0.1:5155/about.html?level=2"));
        Assert.Throws<RejectedRequest>(() => originLoopback.DemandApprovedPage(new Uri("http://127.0.0.1:9999/")));
        Assert.Throws<RejectedRequest>(() => originLoopback.DemandApprovedPage(new Uri("https://example.com/")));

        using var httpsOrigins = new BrowserAutomationService(approvedOrigins: [new Uri("https://docs.example.invalid/guide")]);
        httpsOrigins.DemandApprovedPage(new Uri("https://docs.example.invalid/api/v1"));
        Assert.Throws<RejectedRequest>(() => httpsOrigins.DemandApprovedPage(new Uri("https://other.example.invalid/")));
        Assert.Throws<RejectedRequest>(() => httpsOrigins.DemandApprovedPage(new Uri("http://127.0.0.1:5155/")));

        using var httpsAll = new BrowserAutomationService(allowHttpsNavigation: true);
        httpsAll.DemandApprovedPage(new Uri("https://app.example.invalid/play"));
        Assert.Throws<RejectedRequest>(() => httpsAll.DemandApprovedPage(new Uri("http://example.invalid/")));
        Assert.Throws<RejectedRequest>(() => httpsAll.DemandApprovedPage(new Uri("http://169.254.169.254/")));
    }

    [Fact]
    public async Task BrowserAutomationTool_SupportsServeWorkspaceScrollKeyAndConsoleErrorInspection()
    {
        using var scope = new TempScope();
        File.WriteAllText(Path.Combine(scope.WorkspaceDir, "index.html"), "<!doctype html><title>Demo</title>");
        var ws = AuthorizedWorkspace.Open(scope.WorkspaceDir, writable: true);
        using var server = new WorkspacePreviewServer(ws);
        using var service = new BrowserAutomationService(previewServer: server, allowSameLoopbackOrigin: true);

        var tools = BrowserAutomationTool.Register(
            service,
            browserScope: "browser://session",
            reviewDestination: "https://provider.invalid/v1/responses",
            previewServer: server,
            allowScreenshotWhenScoped: true);

        foreach (string name in new[]
        {
            "browser.serve_workspace", "browser.navigate", "browser.inspect",
            "browser.act", "browser.scroll", "browser.key", "browser.screenshot", "browser.close"
        })
        {
            var tool = tools.Resolve(name);
            Assert.Equal(Risk.HighImpact, tool.Risk);
        }

        var authority = new UserAuthority(tools.Declarations.Select(d => new ScopeGrant(d.Name, "browser://session")));
        authority.ChangeMode(PermissionMode.FullAccess);
        var approvals = new StubApprovalChannel(authority);
        using var task = new ExecutionTask(tools, authority.Policy, approvals, ExecutionBudget.Default);

        var serveRes = await task.DispatchAsync(
            new ToolRequest("serve-1", "browser.serve_workspace", """{"entryPath":"index.html"}"""),
            CancellationToken.None);
        Assert.Equal(ExecutionStatus.Verified, serveRes.Status);
        using var serveJson = JsonDocument.Parse(serveRes.ModelData!);
        string servedUrl = serveJson.RootElement.GetProperty("url").GetString()!;
        Assert.StartsWith("http://127.0.0.1:", servedUrl, StringComparison.Ordinal);
        Assert.EndsWith("/index.html", servedUrl, StringComparison.Ordinal);

        var navDetails = tools.Resolve("browser.navigate").Validate("""{"url":"/index.html"}""");
        Assert.Contains("/index.html", navDetails.Target);

        var keyTool = tools.Resolve("browser.key");
        var keyDetails = keyTool.Validate("""{"key":"ArrowUp","modifiers":["Shift"],"holdMs":120}""");
        Assert.Contains("ArrowUp", keyDetails.Target);
        Assert.Throws<RejectedRequest>(() => keyTool.Validate("""{"key":"Win"}"""));
        Assert.Throws<RejectedRequest>(() => keyTool.Validate("""{"key":"Space","modifiers":["Super"]}"""));

        var scrollTool = tools.Resolve("browser.scroll");
        var scrollDetails = scrollTool.Validate("""{"deltaY":400}""");
        Assert.Contains("400", scrollDetails.Target);
        Assert.Throws<RejectedRequest>(() => scrollTool.Validate("""{"deltaY":5000}"""));

        string rawInspect = JsonSerializer.Serialize(new
        {
            url = servedUrl,
            title = "Demo",
            readyState = "complete",
            count = 3,
            text = "Canvas ready",
            elements = Array.Empty<object>(),
            consoleErrors = new[]
            {
                "Uncaught TypeError: Cannot read properties of undefined (line 12)",
                "Uncaught TypeError: Cannot read properties of undefined (line 12)",
                "console.error: token Bearer secret-token-1234567890"
            }
        });
        var parsed = BrowserAutomationService.ParseInspectPayload(rawInspect);
        Assert.True(parsed.OutputRedacted);
        Assert.NotNull(parsed.ConsoleErrors);
        Assert.Equal(2, parsed.ConsoleErrors!.Count);
        Assert.DoesNotContain("secret-token-1234567890", parsed.ConsoleErrors[1]);

        string modelData = BrowserAutomationTool.SerializeInspectModelData(parsed);
        using var inspectDoc = JsonDocument.Parse(modelData);
        Assert.Equal(2, inspectDoc.RootElement.GetProperty("consoleErrors").GetArrayLength());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodingRunner_DescribesOnlyAdmittedDiagnosticCommands(bool includeTerminal)
    {
        using var scope = new TempScope();
        var ws = AuthorizedWorkspace.Open(scope.WorkspaceDir, writable: true);
        using var server = new WorkspacePreviewServer(ws);
        using var browser = new BrowserAutomationService(previewServer: server, allowSameLoopbackOrigin: true);
        var browserTools = BrowserAutomationTool.Register(browser, "browser://session", previewServer: server);

        var catalog = CommandCatalog.Create(new CommandCatalogOptions(
            AllowDeveloperToolchain: true,
            AllowBuildAndTest: true,
            AllowBlender: true));

        string? capturedObjective = null;
        await using var runner = new CodexCodingTaskRunner((req, _) =>
        {
            capturedObjective = req.Objective;
            return Task.FromResult(new AgentReply("Done.", []));
        }, commandCatalog: catalog);

        var ctx = new ProjectContextSnapshot(
            scope.WorkspaceDir,
            "VOL:ID",
            Writable: true,
            "DotNet+Web",
            ["net10.0"],
            [new ProjectContextItem("Program.cs", 1, 5, 64, "Console.WriteLine(\"hi\");")],
            [],
            64,
            "https://provider.invalid/v1/responses");

        using var processes = new ProcessSessionRegistry();
        var terminal = TerminalTool.Register(processes, catalog, new ApplicationCatalog([]), ws.Root, "applications://approved",
            ws.Root, includeApplicationTools: false);
        IToolRegistry tools = includeTerminal ? new CompositeToolRegistry(browserTools, terminal) : browserTools;
        var auth = new UserAuthority(tools.Declarations.Select(tool => new ScopeGrant(tool.Name,
            tool.Name.StartsWith("browser.", StringComparison.Ordinal) ? "browser://session" : ws.Root)));
        var outcome = await runner.RunObjectiveAsync(
            new CodingTaskRequest("Build and test the app", ctx, [], TimeSpan.FromSeconds(5), AgentLimits.Default),
            tools,
            auth.Policy,
            new StubApprovalChannel(auth),
            CancellationToken.None);

        Assert.Equal(ExecutionStatus.ConversationalReply, outcome.Outcome.Status);
        Assert.NotNull(capturedObjective);
        Assert.Contains("DotNet+Web", capturedObjective);
        Assert.Contains("serve_workspace", capturedObjective);
        Assert.Contains("consoleErrors", capturedObjective);
        Assert.Equal(includeTerminal, capturedObjective!.Contains("fixed installation diagnostics only", StringComparison.Ordinal));
        Assert.DoesNotContain("Blender=headless", capturedObjective);
        Assert.DoesNotContain("BuildTest=", capturedObjective);
        Assert.False(outcome.BuildTestStatus.BuildEnabled || outcome.BuildTestStatus.TestEnabled);
        Assert.True(capturedObjective.Length < 2000);
    }
}
