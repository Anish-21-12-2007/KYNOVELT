using System.Security.Cryptography;
using System.Text.Json;
using KYNOVELT.Security;
using Xunit.Abstractions;

namespace KYNOVELT.Tests;

public sealed class RealWorldCapabilityE2ETests(ITestOutputHelper output)
{
    private sealed class E2ETempScope : IDisposable
    {
        public string Root { get; }
        public string WorkspaceDir { get; }
        public string RecoveryDir { get; }

        public E2ETempScope(string label)
        {
            Root = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), $"kynovelt-e2e-{label}-{Guid.NewGuid():N}")).FullName;
            WorkspaceDir = Directory.CreateDirectory(Path.Combine(Root, "workspace")).FullName;
            RecoveryDir = Directory.CreateDirectory(Path.Combine(Root, "recovery")).FullName;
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
                catch (IOException) when (i < 7) { Thread.Sleep(50); }
                catch (UnauthorizedAccessException) when (i < 7) { Thread.Sleep(50); }
            }
        }
    }

    private sealed class RecordingApprovalChannel(UserAuthority authority) : IApprovalChannel
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            Requests.Add(request);
            return Task.FromResult(authority.Approve(request));
        }
    }

    private sealed class ScriptedAgentProvider(Func<AgentRequest, int, AgentReply> script) : IAgentProvider
    {
        private int turn;
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation)
        {
            turn++;
            return Task.FromResult(script(request, turn));
        }
    }

    private static (int Width, int Height) ReadPngDimensions(byte[] png)
    {
        Assert.True(png.Length >= 24, $"PNG too small ({png.Length} bytes).");
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.Equal(sig, png[..8]);
        int width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        int height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        return (width, height);
    }

    [Theory]
    [InlineData("python", "sample.py", "value = 42")]
    [InlineData("node", "sample.mjs", "export const value = 42;")]
    [InlineData("dotnet-build", "Sample.csproj", "<Project />")]
    [InlineData("blender", "scene.py", "value = 42")]
    public async Task AuthoredProjectFileIsVerifiedButItsExecutionIsRejected(string commandId, string fileName, string content)
    {
        using var scope = new E2ETempScope("author-only");
        var workspace = AuthorizedWorkspace.Open(scope.WorkspaceDir, writable: true);
        using var processes = new ProcessSessionRegistry();
        var files = FilesystemTool.Register(workspace, new RecoveryJournal(scope.RecoveryDir));
        var terminal = TerminalTool.Register(processes, CommandCatalog.Create(new CommandCatalogOptions(true, true, true)),
            new ApplicationCatalog([]), workspace.Root, "applications://approved", workspace.Root, includeApplicationTools: false);
        var tools = new CompositeToolRegistry(files, terminal);
        var authority = new UserAuthority(tools.Declarations.Select(tool => new ScopeGrant(tool.Name, workspace.Root)));
        authority.ChangeMode(PermissionMode.FullAccess);
        var approvals = new RecordingApprovalChannel(authority);
        string[] arguments = commandId == "blender" ? ["--background", "--python", fileName] : [fileName];
        var provider = new ScriptedAgentProvider((_, turn) => turn switch
        {
            1 => new AgentReply("Author the fixture.", [new("author", "file.create", JsonSerializer.Serialize(new { fileName, content }))]),
            2 => new AgentReply("Request execution.", [new("run", "terminal.run", JsonSerializer.Serialize(new { commandId, arguments }))]),
            _ => throw new InvalidOperationException("The rejected run should end this fixture task.")
        });
        using var task = new ExecutionTask(tools, authority.Policy, approvals, ExecutionTask.AgentBudget);
        var outcome = await task.RunAgentAsync(new UserInstruction("Write and run the fixture.", InteractionChannel.Text),
            provider, [], true, TimeSpan.FromSeconds(10), new AgentLimits(MaxTurns: 3, MaxActions: 3, MaxFailures: 1), CancellationToken.None);

        var saved = Assert.Single(outcome.Actions, action => action.Name == "file.create").Result;
        Assert.Equal(ExecutionStatus.Verified, saved.Status);
        Assert.IsType<FilesystemEvidence>(saved.Evidence);
        string onlyFile = Assert.Single(Directory.GetFileSystemEntries(workspace.Root));
        Assert.Equal(Path.Combine(workspace.Root, fileName), onlyFile);
        Assert.Equal(content, await File.ReadAllTextAsync(onlyFile));
        var denied = Assert.Single(outcome.Actions, action => action.Name == "terminal.run").Result;
        Assert.Equal(ExecutionStatus.Rejected, denied.Status);
        Assert.Equal(FailureKind.Validation, denied.Failure);
        Assert.Null(denied.Evidence);
        Assert.DoesNotContain(approvals.Requests, request => request.Action.Tool == "terminal.run");
        Assert.Empty(processes.Snapshot());
    }

    [Fact]
    public async Task AutonomousWebGame_ServePreviewNavigateInspectActKeyScreenshot_EndToEnd()
    {
        using var scope = new E2ETempScope("webgame");
        var ws = AuthorizedWorkspace.Open(scope.WorkspaceDir, writable: true);
        var recovery = new RecoveryJournal(scope.RecoveryDir);
        using var procRegistry = new ProcessSessionRegistry();
        using var previewServer = new WorkspacePreviewServer(ws);
        using var browserService = new BrowserAutomationService(procRegistry, previewServer: previewServer, allowSameLoopbackOrigin: true);

        Assert.NotNull(browserService.EdgeExecutablePath);

        const string destination = "https://provider.invalid/v1/responses";
        var fsTools = FilesystemTool.Register(ws, recovery);
        var browserTools = BrowserAutomationTool.Register(
            browserService,
            browserScope: "browser://session",
            reviewDestination: destination,
            previewServer: previewServer,
            allowScreenshotWhenScoped: true);
        var registry = new CompositeToolRegistry(fsTools, browserTools);

        var grants = fsTools.Declarations.Select(d => new ScopeGrant(d.Name, ws.Root))
            .Concat(browserTools.Declarations.Select(d => new ScopeGrant(d.Name, "browser://session")))
            .ToArray();

        var authority = new UserAuthority(grants);
        authority.ChangeMode(PermissionMode.ApproveForMe);
        var approvals = new RecordingApprovalChannel(authority);

        string indexHtml = """
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <link rel="icon" href="data:," />
              <title>KYNOVELT Star Dodge</title>
              <link rel="stylesheet" href="style.css" />
            </head>
            <body>
              <main class="hud">
                <h1>KYNOVELT STAR DODGE</h1>
                <div class="bar">
                  <span id="status">STATUS: READY</span>
                  <span id="score">SCORE: 0</span>
                  <button id="start-btn" type="button">Start Mission</button>
                </div>
                <canvas id="game-canvas" width="480" height="240"></canvas>
              </main>
              <script src="game.js"></script>
            </body>
            </html>
            """;

        string styleCss = """
            body { margin: 0; background: #050c12; color: #e6f7ff; font-family: 'Segoe UI', sans-serif; display: grid; place-items: center; min-height: 100vh; }
            .hud { border: 1px solid #00e5ff; border-radius: 10px; padding: 16px; background: #091521; }
            .bar { display: flex; gap: 16px; align-items: center; margin-bottom: 12px; }
            button { background: #00e5ff; color: #050c12; border: 0; padding: 8px 14px; font-weight: 700; border-radius: 6px; cursor: pointer; }
            canvas { display: block; border: 1px solid #1e4258; background: #03070b; }
            """;

        string gameJs = """
            (() => {
              const canvas = document.getElementById('game-canvas');
              const ctx = canvas.getContext('2d');
              const statusEl = document.getElementById('status');
              const scoreEl = document.getElementById('score');
              const startBtn = document.getElementById('start-btn');
              let running = false;
              let playerX = 220;
              let score = 0;

              function draw() {
                ctx.fillStyle = '#03070b';
                ctx.fillRect(0, 0, canvas.width, canvas.height);
                ctx.fillStyle = '#00e5ff';
                ctx.fillRect(playerX, 190, 40, 20);
                ctx.fillStyle = '#5ee0c4';
                ctx.fillText('SCORE ' + score, 14, 24);
              }

              startBtn.addEventListener('click', () => {
                running = true;
                statusEl.textContent = 'STATUS: RUNNING';
                draw();
              });

              window.addEventListener('keydown', (ev) => {
                if (!running) return;
                if (ev.key === 'ArrowRight') { playerX = Math.min(430, playerX + 20); score += 10; }
                if (ev.key === ' ' || ev.code === 'Space') { score += 5; }
                scoreEl.textContent = 'SCORE: ' + score;
                draw();
              });

              draw();
            })();
            """;

        int callSeq = 0;
        string NextId() => $"web-{++callSeq}";
        string? latestObservationId = null;
        string? inspectBeforeErrorCount = null;
        string? inspectAfterText = null;

        var provider = new ScriptedAgentProvider((req, turn) =>
        {
            if (turn == 1)
            {
                return new AgentReply("Creating game HTML, CSS, and JS files.",
                [
                    new ToolRequest(NextId(), "file.create", JsonSerializer.Serialize(new { fileName = "index.html", content = indexHtml })),
                    new ToolRequest(NextId(), "file.create", JsonSerializer.Serialize(new { fileName = "style.css", content = styleCss })),
                    new ToolRequest(NextId(), "file.create", JsonSerializer.Serialize(new { fileName = "game.js", content = gameJs }))
                ]);
            }
            if (turn == 2)
            {
                return new AgentReply("Starting loopback workspace preview server.",
                [
                    new ToolRequest(NextId(), "browser.serve_workspace", """{"entryPath":"index.html"}""")
                ]);
            }
            if (turn == 3)
            {
                return new AgentReply("Navigating Edge CDP to preview server.",
                [
                    new ToolRequest(NextId(), "browser.navigate", """{"url":"/index.html","headless":true}""")
                ]);
            }
            if (turn == 4)
            {
                return new AgentReply("Inspecting initial DOM and console errors.",
                [
                    new ToolRequest(NextId(), "browser.inspect", """{"maxChars":4000}""")
                ]);
            }
            if (turn == 5)
            {
                string inspectData = req.Exchanges[^1].Results[0].Data!;
                using var doc = JsonDocument.Parse(inspectData);
                latestObservationId = doc.RootElement.GetProperty("observation").GetString();
                var page = doc.RootElement.GetProperty("page");
                var elements = page.GetProperty("elements").EnumerateArray().ToList();
                Assert.Contains(elements, e => e.GetProperty("selector").GetString() == "#start-btn");
                int errCount = page.TryGetProperty("consoleErrors", out var ce) ? ce.GetArrayLength() : 0;
                inspectBeforeErrorCount = errCount.ToString();
                return new AgentReply("Clicking Start Mission button.",
                [
                    new ToolRequest(NextId(), "browser.act", JsonSerializer.Serialize(new
                    {
                        action = "click",
                        selector = "#start-btn",
                        observation = latestObservationId,
                        expectedText = "STATUS: RUNNING"
                    }))
                ]);
            }
            if (turn == 6)
            {
                return new AgentReply("Sending ArrowRight and Space keys to test canvas game loop.",
                [
                    new ToolRequest(NextId(), "browser.key", """{"key":"ArrowRight"}"""),
                    new ToolRequest(NextId(), "browser.key", """{"key":"Space"}""")
                ]);
            }
            if (turn == 7)
            {
                return new AgentReply("Re-inspecting DOM after key input and capturing screenshot.",
                [
                    new ToolRequest(NextId(), "browser.inspect", """{"maxChars":4000}"""),
                    new ToolRequest(NextId(), "browser.screenshot", """{"fullPage":false}""")
                ]);
            }
            if (turn == 8)
            {
                string inspectData = req.Exchanges[^1].Results[0].Data!;
                using var doc = JsonDocument.Parse(inspectData);
                var page = doc.RootElement.GetProperty("page");
                inspectAfterText = page.GetProperty("text").GetString();
                var errs = page.TryGetProperty("consoleErrors", out var ce)
                    ? ce.EnumerateArray().Select(x => x.GetString()).ToArray()
                    : [];
                Assert.True(errs.Length == 0, $"Console errors: {string.Join(" | ", errs)}");
                return new AgentReply("Closing Edge CDP session.",
                [
                    new ToolRequest(NextId(), "browser.close", "{}")
                ]);
            }
            return new AgentReply("Interactive HTML5 Canvas game served, verified with zero console errors, acted upon, and screenshotted.", []);
        });

        using var task = new ExecutionTask(registry, authority.Policy, approvals, new ExecutionBudget(24, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1)));
        var outcome = await task.RunAgentAsync(
            new UserInstruction("Create an interactive HTML5 canvas game, preview it, test controls, and screenshot it.", InteractionChannel.Text),
            provider,
            [],
            nativeFunctions: true,
            TimeSpan.FromSeconds(45),
            new AgentLimits(MaxTurns: 12, MaxActions: 16, MaxFailures: 2),
            CancellationToken.None);

        Assert.Equal(ExecutionStatus.Verified, outcome.Status);
        Assert.Equal(12, outcome.Actions.Count);
        Assert.All(outcome.Actions, a => Assert.Equal(ExecutionStatus.Verified, a.Result.Status));

        Assert.Equal("0", inspectBeforeErrorCount);
        Assert.NotNull(inspectAfterText);
        Assert.Contains("STATUS: RUNNING", inspectAfterText, StringComparison.Ordinal);
        Assert.Contains("SCORE: 15", inspectAfterText, StringComparison.Ordinal);

        byte[]? png = browserService.LatestScreenshotPng;
        Assert.NotNull(png);
        var (width, height) = ReadPngDimensions(png!);
        Assert.True(width >= 400 && height >= 300, $"Unexpected screenshot dimensions {width}x{height}");
        Assert.Empty(browserService.ConsoleErrors);

        output.WriteLine($"WebGame E2E OK: Preview={previewServer.Port}, Screenshot={width}x{height} ({png!.Length} bytes, sha256={Convert.ToHexString(SHA256.HashData(png))}), ConsoleErrors=0, Text='{inspectAfterText}'");
    }

    [Fact]
    public async Task BackgroundScheduler_FiresDueOneShotAndTracksHistoryWithoutIdleTokens()
    {
        var profiles = new PerformanceProfileController(PerformanceProfileKind.Balanced);
        using var scheduler = new BackgroundScheduler(profiles);
        Assert.Equal(0, scheduler.AiTokenCallsDuringIdle);

        var dueFired = new TaskCompletionSource<ScheduledTaskState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedFired = new TaskCompletionSource<ScheduledTaskState>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.TaskDue += s => dueFired.TrySetResult(s);
        scheduler.TaskCompleted += s => completedFired.TrySetResult(s);

        Guid jobId = scheduler.ScheduleOnce(
            "E2E-HealthSweep",
            TimeSpan.FromMilliseconds(25),
            _ => Task.FromResult<string?>("E2E_SWEEP_OK"),
            objectivePrompt: "Verify background sweep");

        scheduler.Start();
        var dueState = await dueFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var doneState = await completedFired.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(jobId, dueState.Definition.Id);
        Assert.Equal(jobId, doneState.Definition.Id);
        Assert.Equal(ScheduledTaskStatus.Completed, doneState.Status);
        Assert.Equal("E2E_SWEEP_OK", doneState.LastOutput);
        Assert.Equal(0, scheduler.AiTokenCallsDuringIdle);
        Assert.Single(scheduler.GetRunHistory(jobId));
        output.WriteLine($"Scheduler E2E OK: jobId={jobId}, status={doneState.Status}, output={doneState.LastOutput}");
    }
}
