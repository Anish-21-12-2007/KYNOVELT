using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using KYNOVELT.Security;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tests;

public sealed class TerminalProcessTests
{
    private sealed class ProcessTestScope : IDisposable
    {
        private readonly string container = Directory.CreateTempSubdirectory("KYNOVELT-terminal-tests-").FullName;

        public string WorkspaceRoot { get; }
        public string OutsideRoot { get; }
        public string CopiedFixtureDir { get; }
        public string FixtureExePath { get; }
        public ProcessSessionRegistry Registry { get; } = new();

        public ProcessTestScope()
        {
            WorkspaceRoot = Path.Combine(container, "workspace");
            OutsideRoot = Path.Combine(container, "outside");
            CopiedFixtureDir = Path.Combine(container, "copied-fixture");
            Directory.CreateDirectory(WorkspaceRoot);
            Directory.CreateDirectory(OutsideRoot);
            Directory.CreateDirectory(CopiedFixtureDir);

            FixtureExePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe"));
            if (!File.Exists(FixtureExePath))
                throw new FileNotFoundException($"Synthetic fixture executable not found at '{FixtureExePath}'.");
        }

        public CommandCatalog CreateCommandCatalog(string? exeOverride = null)
        {
            string exe = exeOverride ?? FixtureExePath;
            var entries = new List<CommandCatalogEntry>(CommandCatalog.CreateDefault().Entries)
            {
                new("fixture-echo", "Fixture Echo", exe, "Echo deterministic text", true, null, 10, 20, ["--echo"], true),
                new("fixture-stderr", "Fixture Stdout/Stderr", exe, "Write stdout/stderr and exit code", true, null, 10, 20, ["--stderr"], true),
                new("fixture-sleep", "Fixture Sleep", exe, "Sleep for bounded duration", true, null, 10, 20, ["--sleep"], true),
                new("fixture-spawn-child", "Fixture Spawn Child", exe, "Spawn child process and wait", true, null, 10, 20, ["--spawn-child"], true),
                new("fixture-large-output", "Fixture Large Output", exe, "Emit large byte stream", true, null, 10, 20, ["--large-output"], true),
                new("fixture-secret-output", "Fixture Secret Output", exe, "Emit synthetic secret patterns", true, null, 10, 20, ["--secret-output"], false),
                new("fixture-env-dump", "Fixture Env Dump", exe, "Print sanitized child environment", true, null, 10, 20, ["--env-dump"], false)
            };
            return new CommandCatalog(entries);
        }

        public ApplicationCatalog CreateApplicationCatalog(
            bool approved = true,
            bool allowArguments = true,
            string? exeOverride = null,
            string? shaOverride = null)
        {
            string exe = exeOverride ?? FixtureExePath;
            var pinned = CommandCatalog.PinExecutable(exe);
            return new ApplicationCatalog([
                new ApprovedApplicationEntry(
                    Id: "fixture-app",
                    DisplayName: "Fixture App",
                    ExecutablePath: pinned.Path,
                    Sha256: shaOverride ?? pinned.Sha256,
                    ApprovedByUser: approved,
                    Source: "Synthetic Test Fixture",
                    Available: true,
                    AllowArguments: allowArguments),
                new ApprovedApplicationEntry(
                    Id: "fixture-app-locked",
                    DisplayName: "Fixture App NoArgs",
                    ExecutablePath: pinned.Path,
                    Sha256: shaOverride ?? pinned.Sha256,
                    ApprovedByUser: true,
                    Source: "Synthetic Test Fixture",
                    Available: true,
                    AllowArguments: false)
            ]);
        }

        public string CopyFixtureToTempDir()
        {
            string srcDir = Path.GetDirectoryName(FixtureExePath)!;
            foreach (string file in Directory.EnumerateFiles(srcDir, "ProcessFixture.*"))
                File.Copy(file, Path.Combine(CopiedFixtureDir, Path.GetFileName(file)), overwrite: true);
            return Path.Combine(CopiedFixtureDir, "ProcessFixture.exe");
        }

        public RegisteredTools RegisterTools(
            CommandCatalog? commands = null,
            ApplicationCatalog? apps = null,
            string? workingDirectoryRoot = null,
            bool useNullWorkingRoot = false,
            bool shareOutputWithProvider = false,
            string? approvedOutputDestination = null,
            Func<string, bool>? knownCredential = null) =>
            TerminalTool.Register(
                Registry,
                commands ?? CreateCommandCatalog(),
                apps ?? CreateApplicationCatalog(),
                terminalScope: "terminal:session",
                applicationScope: "application:session",
                workingDirectoryRoot: useNullWorkingRoot ? null : (workingDirectoryRoot ?? WorkspaceRoot),
                shareOutputWithProvider: shareOutputWithProvider,
                approvedOutputDestination: approvedOutputDestination,
                knownCredential: knownCredential);

        public void Dispose()
        {
            Registry.Dispose();
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (Directory.Exists(container))
                        Directory.Delete(container, recursive: true);
                    return;
                }
                catch (IOException) when (attempt < 9) { Thread.Sleep(50); }
                catch (UnauthorizedAccessException) when (attempt < 9) { Thread.Sleep(50); }
            }
        }
    }

    private sealed class ApprovalStub(Func<ApprovalRequest, CancellationToken, Task<ApprovalResponse?>> handler) : IApprovalChannel
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
        {
            Requests.Add(request);
            return handler(request, cancellation);
        }

        public static ApprovalStub AlwaysApprove(UserAuthority authority) =>
            new((req, _) => Task.FromResult(authority.Approve(req)));

        public static ApprovalStub AlwaysDeny() =>
            new((_, _) => Task.FromResult<ApprovalResponse?>(null));
    }

    private sealed class CombinedRegistry(params IToolRegistry[] inner) : IToolRegistry
    {
        public IReadOnlyList<ToolSchema> Declarations { get; } =
            inner.SelectMany(r => r.Declarations).ToArray();

        public ITool Resolve(string name)
        {
            foreach (var registry in inner)
            {
                if (registry.Declarations.Any(d => d.Name == name))
                    return registry.Resolve(name);
            }
            throw new RejectedRequest("Unsupported tool.");
        }
    }

    private sealed class ScriptedAgent(Func<AgentRequest, CancellationToken, Task<AgentReply>> next) : IAgentProvider
    {
        public int Calls { get; private set; }

        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation)
        {
            Calls++;
            return next(request, cancellation);
        }
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, Task<string>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new(HttpStatusCode.OK) { Content = new StringContent(await respond(request)) };
    }

    private static readonly SemaphoreSlim EnvLock = new(1, 1);

    private static ExecutionTask CreateTask(
        IToolRegistry tools,
        out UserAuthority authority,
        PermissionMode mode = PermissionMode.AskMe,
        IApprovalChannel? approval = null,
        ExecutionBudget? budget = null,
        string terminalScope = "terminal:session",
        string applicationScope = "application:session",
        string? workspaceScope = null)
    {
        var grants = new List<ScopeGrant>();
        foreach (var decl in tools.Declarations)
        {
            string scope = decl.Name.StartsWith("application.", StringComparison.Ordinal)
                ? applicationScope
                : decl.Name.StartsWith("terminal.", StringComparison.Ordinal) || decl.Name.StartsWith("process.", StringComparison.Ordinal)
                    ? terminalScope
                    : workspaceScope ?? throw new InvalidOperationException($"Missing workspace scope for {decl.Name}");
            grants.Add(new ScopeGrant(decl.Name, scope));
        }

        authority = new UserAuthority(grants);
        authority.ChangeMode(mode);
        return new ExecutionTask(
            tools,
            authority.Policy,
            approval ?? ApprovalStub.AlwaysApprove(authority),
            budget ?? ExecutionBudget.Default);
    }

    private static async Task<ToolResult> DispatchAsync(
        RegisteredTools tools,
        string toolName,
        object args,
        PermissionMode mode = PermissionMode.AskMe,
        bool approve = true,
        Action<ApprovalRequest>? onReview = null,
        CancellationToken cancellation = default)
    {
        UserAuthority? auth = null;
        var stub = new ApprovalStub((req, _) =>
        {
            onReview?.Invoke(req);
            return Task.FromResult(approve ? auth!.Approve(req) : null);
        });
        using var task = CreateTask(tools, out auth, mode, stub);
        return await task.DispatchAsync(new(Guid.NewGuid().ToString("N"), toolName, JsonSerializer.Serialize(args)), cancellation);
    }

    private static T VerifiedEvidence<T>(ToolResult result) where T : VerificationEvidence
    {
        Assert.True(result.Status == ExecutionStatus.Verified, $"Expected Verified, got {result.Status}: {result.Message}");
        return Assert.IsType<T>(result.Evidence);
    }

    [Fact]
    public async Task FullAccessStillReviewsInlineCommandOutputSharing()
    {
        using var scope = new ProcessTestScope();
        const string destination = "https://provider-fixture.invalid/v1/chat/completions";
        var tools = scope.RegisterTools(shareOutputWithProvider: true, approvedOutputDestination: destination);
        var denied = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-echo", arguments = new[] { "ordinary fixture output" } },
            mode: PermissionMode.FullAccess, approve: false, onReview: review =>
            {
                Assert.Equal(Risk.HighImpact, review.Action.Risk);
                Assert.Contains(destination, review.Action.Details.ReviewPreview);
            });
        Assert.Equal(ExecutionStatus.Denied, denied.Status);
        Assert.Empty(scope.Registry.Snapshot());
    }

    [Fact]
    public void BuiltInDiagnosticsRejectWorkspaceDependencySearch()
    {
        var command = Assert.IsType<CommandCatalogEntry>(CommandCatalog.CreateDefault().Find("dotnet-version"));
        Assert.True(command.UseInstallationDirectory);
        Assert.Equal(Path.GetDirectoryName(command.ExecutablePath), ProcessExecutionService.ResolveCommandDirectory(command, null, null));
        Assert.Throws<RejectedRequest>(() => ProcessExecutionService.ResolveCommandDirectory(command, Path.GetTempPath(), Path.GetTempPath()));
    }

    [Fact]
    public async Task CommandCatalog_EnforcesAllowlistAndRejectsDisabledShellsAndBuildTools()
    {
        using var scope = new ProcessTestScope();
        var defaultCatalog = CommandCatalog.CreateDefault();

        string[] disabledIds = ["cmd", "powershell", "pwsh", "python", "node", "npm", "dotnet-build", "dotnet-run", "dotnet-test", "wscript", "cscript"];
        foreach (string id in disabledIds)
        {
            var entry = defaultCatalog.Find(id);
            Assert.NotNull(entry);
            Assert.False(entry.Enabled);
            Assert.False(string.IsNullOrWhiteSpace(entry.DisabledReason));
        }

        var tools = scope.RegisterTools(defaultCatalog);
        foreach (string id in new[] { "cmd", "powershell", "pwsh", "python", "node", "npm", "dotnet-build", "dotnet-test", "unknown-tool" })
        {
            var res = await DispatchAsync(tools, "terminal.run", new { commandId = id });
            Assert.Equal(ExecutionStatus.Rejected, res.Status);
            Assert.Equal(FailureKind.Validation, res.Failure);
        }

        var enabledDefault = defaultCatalog.Entries.FirstOrDefault(e => e.Enabled);
        if (enabledDefault != null)
        {
            Assert.False(enabledDefault.AllowExtraArguments);
            var extraRes = await DispatchAsync(tools, "terminal.run", new { commandId = enabledDefault.Id, arguments = new[] { "--help" } });
            Assert.Equal(ExecutionStatus.Rejected, extraRes.Status);
        }

        Assert.Empty(scope.Registry.Snapshot());
    }

    [Fact]
    public async Task ExecutableIdentityChangeDetection_RejectsModifiedOrSwappedBinaryBeforeLaunch()
    {
        using var scope = new ProcessTestScope();
        string copiedExe = scope.CopyFixtureToTempDir();

        // 1. Direct PinnedExecutable check fails when binary changes on disk.
        var pinned = CommandCatalog.PinExecutable(copiedExe);
        File.AppendAllBytes(copiedExe, [0x00, 0x01, 0x02, 0x03]);
        Assert.Throws<RejectedRequest>(() => CommandCatalog.VerifyPinned(pinned));

        // Reset clean copy for tool-level Validate -> ExecuteAsync tampering checks.
        copiedExe = scope.CopyFixtureToTempDir();
        string hostnameExe = Path.Combine(Environment.SystemDirectory, "hostname.exe");
        var commands = scope.CreateCommandCatalog(copiedExe);
        var apps = scope.CreateApplicationCatalog(approved: true, allowArguments: true, exeOverride: copiedExe);
        var tools = scope.RegisterTools(commands, apps);

        // 2. Application launch pins SHA-256 at approval and rejects if binary is swapped between Validate and ExecuteAsync.
        var swapOnReview = await DispatchAsync(
            tools,
            "application.launch",
            new { appId = "fixture-app", arguments = new[] { "--window", "ShouldNotLaunch" } },
            onReview: _ => File.Copy(hostnameExe, copiedExe, overwrite: true));
        Assert.Equal(ExecutionStatus.ExecutionFailed, swapOnReview.Status);
        Assert.Contains("Executable identity changed", swapOnReview.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scope.Registry.Snapshot());

        // 3. Terminal run rejects a valid-PE binary swap between Validate and ExecuteAsync before launch.
        copiedExe = scope.CopyFixtureToTempDir();
        tools = scope.RegisterTools(scope.CreateCommandCatalog(copiedExe), scope.CreateApplicationCatalog(exeOverride: copiedExe));
        var swapTerminalOnReview = await DispatchAsync(
            tools,
            "terminal.run",
            new { commandId = "fixture-echo", arguments = new[] { "swapped" } },
            onReview: _ => File.Copy(hostnameExe, copiedExe, overwrite: true));
        Assert.Equal(ExecutionStatus.ExecutionFailed, swapTerminalOnReview.Status);
        Assert.Empty(scope.Registry.Snapshot());

        // 4. Terminal run rejects modified/appended executable bytes between Validate and ExecuteAsync before launch.
        copiedExe = scope.CopyFixtureToTempDir();
        tools = scope.RegisterTools(scope.CreateCommandCatalog(copiedExe), scope.CreateApplicationCatalog(exeOverride: copiedExe));
        var modifyTerminalOnReview = await DispatchAsync(
            tools,
            "terminal.run",
            new { commandId = "fixture-echo", arguments = new[] { "modified" } },
            onReview: _ => File.AppendAllBytes(copiedExe, [0x00, 0x01, 0x02, 0x03]));
        Assert.Equal(ExecutionStatus.ExecutionFailed, modifyTerminalOnReview.Status);
        Assert.Empty(scope.Registry.Snapshot());
    }

    [Theory]
    [InlineData("bad&calc")]
    [InlineData("bad|dir")]
    [InlineData("bad;echo")]
    [InlineData("bad>out.txt")]
    [InlineData("bad<in.txt")]
    [InlineData("bad`whoami`")]
    [InlineData("bad$env")]
    [InlineData("bad%PATH%")]
    [InlineData("line1\nline2")]
    [InlineData("line1\rline2")]
    [InlineData("tab\tcontrol")]
    public async Task ArgumentValidation_RejectsShellMetacharactersAndControlCharacters(string badArg)
    {
        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools();
        var res = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-echo", arguments = new[] { badArg } });
        Assert.Equal(ExecutionStatus.Rejected, res.Status);
        Assert.Equal(FailureKind.Validation, res.Failure);
        Assert.Empty(scope.Registry.Snapshot());
    }

    [Fact]
    public async Task ArgumentValidation_RejectsOversizedTooManyUnknownAndSecretArguments()
    {
        using var scope = new ProcessTestScope();
        const string sessionMarker = "secret-marker-xyz-987654";
        var tools = scope.RegisterTools(knownCredential: text => text.Contains(sessionMarker, StringComparison.Ordinal));

        var tooLong = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-echo", arguments = new[] { new string('x', 1025) } });
        Assert.Equal(ExecutionStatus.Rejected, tooLong.Status);

        var tooMany = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-echo", arguments = Enumerable.Range(0, 17).Select(i => $"a{i}").ToArray() });
        Assert.Equal(ExecutionStatus.Rejected, tooMany.Status);

        var unknownProp = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-echo", unexpectedField = "bad" });
        Assert.Equal(ExecutionStatus.Rejected, unknownProp.Status);

        var disallowedExtra = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-secret-output", arguments = new[] { "extra" } });
        Assert.Equal(ExecutionStatus.Rejected, disallowedExtra.Status);

        var credentialEcho = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-echo", arguments = new[] { sessionMarker } });
        Assert.Equal(ExecutionStatus.Rejected, credentialEcho.Status);

        Assert.Empty(scope.Registry.Snapshot());
    }

    [Fact]
    public async Task WorkingDirectoryValidation_RejectsUnauthorizedProtectedTraversalAndMissingDirectories()
    {
        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools();
        string recoveryPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KYNOVELT",
            "recovery");

        string[] invalidDirs =
        [
            scope.OutsideRoot,
            recoveryPath,
            @"..\outside",
            "missing-subdir"
        ];

        foreach (string dir in invalidDirs)
        {
            var res = await DispatchAsync(tools, "terminal.run", new
            {
                commandId = "fixture-echo",
                arguments = new[] { "hello" },
                workingDirectory = dir
            });
            Assert.Equal(ExecutionStatus.Rejected, res.Status);
        }

        var noRootTools = scope.RegisterTools(useNullWorkingRoot: true);
        var noRootRes = await DispatchAsync(noRootTools, "terminal.run", new
        {
            commandId = "fixture-echo",
            arguments = new[] { "hello" },
            workingDirectory = scope.WorkspaceRoot
        });
        Assert.Equal(ExecutionStatus.Rejected, noRootRes.Status);

        // Valid subdirectory inside granted workspace root succeeds.
        string sub = Path.Combine(scope.WorkspaceRoot, "sub");
        Directory.CreateDirectory(sub);
        var validRes = await DispatchAsync(tools, "terminal.run", new
        {
            commandId = "fixture-echo",
            arguments = new[] { "inside-sub" },
            workingDirectory = "sub"
        });
        VerifiedEvidence<ProcessExecutionEvidence>(validRes);
    }

    [Fact]
    public async Task SensitiveEnvironmentVariables_AreStrippedFromChildProcessEnvironment()
    {
        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools();

        (string Name, string Value)[] injected =
        [
            ("OPENAI_API_KEY", "sk-parent-leak-test-1234567890"),
            ("ANTHROPIC_API_KEY", "sk-ant-parent-leak-1234567890"),
            ("GEMINI_API_KEY", "AIzaParentLeakTest1234567890"),
            ("KYNOVELT_TEST_SECRET", "kynovelt-secret-value-do-not-inherit")
        ];

        await EnvLock.WaitAsync();
        try
        {
            var originals = injected.ToDictionary(x => x.Name, x => Environment.GetEnvironmentVariable(x.Name));
            try
            {
                foreach (var (name, value) in injected)
                    Environment.SetEnvironmentVariable(name, value);

                var res = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-env-dump" });
                var evidence = VerifiedEvidence<ProcessExecutionEvidence>(res);
                Assert.Equal(0, evidence.ExitCode);
                Assert.True(evidence.InJobObject);

                var snapshot = Assert.Single(scope.Registry.Snapshot());
                foreach (var (name, value) in injected)
                {
                    Assert.DoesNotContain($"ENV:{name}=", snapshot.Stdout, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(value, snapshot.Stdout, StringComparison.Ordinal);
                }

                Assert.Contains("ENV:DOTNET_CLI_TELEMETRY_OPTOUT=1", snapshot.Stdout, StringComparison.Ordinal);
                Assert.Contains("ENV:NO_COLOR=1", snapshot.Stdout, StringComparison.Ordinal);
                Assert.Contains("ENV:SYSTEMROOT=", snapshot.Stdout, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                foreach (var pair in originals)
                    Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }
        finally
        {
            EnvLock.Release();
        }
    }

    [Fact]
    public async Task TerminalRun_CapturesStdoutStderrExitCodeAndTruncatesLargeOutputAt64KiB()
    {
        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools(approvedOutputDestination: "https://api.openai.com/v1");

        var echoRes = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-echo", arguments = new[] { "hello-aura" } });
        var echoEv = VerifiedEvidence<ProcessExecutionEvidence>(echoRes);
        Assert.Equal(0, echoEv.ExitCode);
        Assert.True(echoEv.InJobObject);
        Assert.False(echoEv.StdoutTruncated);
        var echoSnap = scope.Registry.Snapshot().Single(s => s.ProcessId == echoEv.ProcessId);
        Assert.Contains("hello-aura", echoSnap.Stdout, StringComparison.Ordinal);

        var errRes = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-stderr", arguments = new[] { "dual-msg", "--exit", "7" } });
        var errEv = VerifiedEvidence<ProcessExecutionEvidence>(errRes);
        Assert.Equal(7, errEv.ExitCode);
        Assert.True(errEv.StderrBytes > 0);
        var errSnap = scope.Registry.Snapshot().Single(s => s.ProcessId == errEv.ProcessId);
        Assert.Contains("stdout:dual-msg", errSnap.Stdout, StringComparison.Ordinal);
        Assert.Contains("stderr:dual-msg", errSnap.Stderr, StringComparison.Ordinal);

        var exitedStatusRes = await DispatchAsync(tools, "process.status", new { auraProcessId = errSnap.AuraProcessId.ToString("D") });
        var exitedStatusEv = VerifiedEvidence<ProcessStatusEvidence>(exitedStatusRes);
        Assert.Equal("Exited", exitedStatusEv.LifecycleState);
        Assert.Equal(7, exitedStatusEv.ExitCode);
        Assert.True(exitedStatusEv.StderrBytes > 0);

        var largeRes = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-large-output", arguments = new[] { "75000" } });
        var largeEv = VerifiedEvidence<ProcessExecutionEvidence>(largeRes);
        Assert.Equal(0, largeEv.ExitCode);
        Assert.Equal(75000, largeEv.StdoutBytes);
        Assert.True(largeEv.StdoutTruncated);

        var largeSnap = scope.Registry.Snapshot().Single(s => s.ProcessId == largeEv.ProcessId);
        Assert.Equal(ProcessSessionRegistry.MaxCapturedStreamBytes, Encoding.UTF8.GetByteCount(largeSnap.Stdout));

        var pageRes = await DispatchAsync(tools, "process.output", new
        {
            auraProcessId = largeSnap.AuraProcessId.ToString("D"),
            stream = "stdout",
            startLine = 1,
            lineCount = 5
        });
        var pageEv = VerifiedEvidence<ProcessOutputEvidence>(pageRes);
        Assert.True(pageEv.Truncated);
        Assert.Equal(5, pageEv.LineCount);
        Assert.False(string.IsNullOrWhiteSpace(pageRes.ModelData));
    }

    [Fact]
    public async Task TimeoutCancellationAndSpawnChildJobObject_TerminateParentAndChildProcesses()
    {
        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools();

        // 1. Timeout kills long-running command.
        var timeoutRes = await DispatchAsync(tools, "terminal.run", new
        {
            commandId = "fixture-sleep",
            arguments = new[] { "15000" },
            timeoutSeconds = 1
        });
        Assert.Equal(ExecutionStatus.ExecutionFailed, timeoutRes.Status);
        var timedSnap = Assert.Single(scope.Registry.Snapshot());
        Assert.Equal("TimedOut", timedSnap.LifecycleState);
        Assert.True(timedSnap.InJobObject);
        AssertProcessExited(timedSnap.ProcessId);

        // 2. Cancellation before launch never creates a process.
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var preCancelRes = await DispatchAsync(tools, "terminal.run", new
        {
            commandId = "fixture-echo",
            arguments = new[] { "never" }
        }, cancellation: preCancelled.Token);
        Assert.Equal(ExecutionStatus.Cancelled, preCancelRes.Status);
        Assert.Single(scope.Registry.Snapshot());

        // 3. Cancellation during execution interrupts and terminates process.
        using var midCancel = new CancellationTokenSource();
        var runningTask = DispatchAsync(tools, "terminal.run", new
        {
            commandId = "fixture-sleep",
            arguments = new[] { "15000" },
            timeoutSeconds = 15
        }, cancellation: midCancel.Token);

        TrackedProcessSnapshot? activeSleep = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            activeSleep = scope.Registry.Snapshot().FirstOrDefault(s => s.CommandOrAppId == "fixture-sleep" && s.LifecycleState == "Running");
            if (activeSleep != null) break;
            await Task.Delay(25);
        }
        Assert.NotNull(activeSleep);
        midCancel.Cancel();

        var cancelRes = await runningTask;
        Assert.Equal(ExecutionStatus.Unverified, cancelRes.Status);
        var stoppedSleep = scope.Registry.Find(activeSleep!.AuraProcessId)!;
        Assert.Equal("Stopped", stoppedSleep.LifecycleState);
        AssertProcessExited(stoppedSleep.ProcessId);

        // 4. --spawn-child verifies child process inside Job Object is killed when EmergencyStop terminates the Job Object.
        var spawnCts = new CancellationTokenSource();
        var spawnRun = DispatchAsync(tools, "terminal.run", new
        {
            commandId = "fixture-spawn-child",
            arguments = new[] { "30000" },
            timeoutSeconds = 20
        }, cancellation: spawnCts.Token);

        TrackedProcessSnapshot? parentSnap = null;
        int? childPid = null;
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            parentSnap = scope.Registry.Snapshot().FirstOrDefault(s => s.CommandOrAppId == "fixture-spawn-child");
            if (parentSnap != null)
            {
                childPid = FindChildProcessId(parentSnap.ProcessId);
                if (childPid != null) break;
            }
            await Task.Delay(50);
        }

        Assert.NotNull(parentSnap);
        Assert.NotNull(childPid);
        Assert.True(parentSnap!.InJobObject);

        scope.Registry.EmergencyStop();
        spawnCts.Cancel();
        await spawnRun;

        Assert.True(scope.Registry.IsEmergencyStopped);
        AssertProcessExited(parentSnap.ProcessId);
        AssertProcessExited(childPid!.Value);
    }

    [Fact]
    public async Task EmergencyStopApprovalDenialAndTamperedApprovals_BlockExecution()
    {
        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools();

        // 1. Approval denial.
        var denied = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-echo", arguments = new[] { "nope" } }, approve: false);
        Assert.Equal(ExecutionStatus.Denied, denied.Status);

        // 2. Stale / expired approval window.
        UserAuthority? staleAuth = null;
        var staleChannel = new ApprovalStub(async (req, _) =>
        {
            await Task.Delay(150);
            return staleAuth!.Approve(req);
        });
        using (var staleTask = CreateTask(tools, out staleAuth, PermissionMode.AskMe, staleChannel,
            ExecutionBudget.Default with { ApprovalWindow = TimeSpan.FromMilliseconds(50) }))
        {
            var staleRes = await staleTask.DispatchAsync(
                new("stale-1", "terminal.run", JsonSerializer.Serialize(new { commandId = "fixture-echo", arguments = new[] { "late" } })),
                default);
            Assert.Equal(ExecutionStatus.ApprovalTimedOut, staleRes.Status);
        }

        // 3. Forged receipt.
        var forgedChannel = new ApprovalStub((_, _) => Task.FromResult<ApprovalResponse?>(new ApprovalResponse(Guid.NewGuid())));
        using (var forgedTask = CreateTask(tools, out _, PermissionMode.AskMe, forgedChannel))
        {
            var forgedRes = await forgedTask.DispatchAsync(
                new("forged-1", "terminal.run", JsonSerializer.Serialize(new { commandId = "fixture-echo", arguments = new[] { "forged" } })),
                default);
            Assert.Equal(ExecutionStatus.Denied, forgedRes.Status);
            Assert.Equal(FailureKind.ScopeOrPermission, forgedRes.Failure);
        }

        // 4. Altered ActionBinding after evaluation.
        var directAuth = new UserAuthority([new ScopeGrant("terminal.run", "terminal:session")]);
        var originalBinding = new ActionBinding(Guid.NewGuid(), Guid.NewGuid(), "terminal.run", Risk.Sensitive,
            new ActionDetails("terminal:session", "fixture-echo", """{"arg":"safe"}"""));
        var evaluated = directAuth.Policy.Evaluate(originalBinding, TimeSpan.FromMinutes(1));
        var receipt = directAuth.Approve(evaluated);
        Assert.NotNull(receipt);
        var alteredBinding = originalBinding with
        {
            Details = originalBinding.Details with { Payload = """{"arg":"tampered"}""" }
        };
        Assert.False(directAuth.Policy.Consume(evaluated, alteredBinding, receipt));

        Assert.Empty(scope.Registry.Snapshot());

        // 5. ExecutionTask.Stop() + Registry.EmergencyStop() blocks further launches until reset.
        scope.Registry.EmergencyStop();
        var blockedAfterStop = await DispatchAsync(tools, "terminal.run", new { commandId = "fixture-echo", arguments = new[] { "blocked" } });
        Assert.Equal(ExecutionStatus.ExecutionFailed, blockedAfterStop.Status);
        Assert.Contains("Emergency stop", blockedAfterStop.Message, StringComparison.OrdinalIgnoreCase);

        scope.Registry.ResetEmergencyStop();
        using var stoppedTask = CreateTask(tools, out _);
        stoppedTask.Stop();
        var taskStoppedRes = await stoppedTask.DispatchAsync(
            new("stopped-task", "terminal.run", JsonSerializer.Serialize(new { commandId = "fixture-echo", arguments = new[] { "blocked" } })),
            default);
        Assert.Equal(ExecutionStatus.Cancelled, taskStoppedRes.Status);
    }

    [Fact]
    public async Task ApplicationCatalogAndLaunch_EnforceApprovalGuardsProtocolsDisguisedExesAndWindowDiscovery()
    {
        using var scope = new ProcessTestScope();

        // Built-in discovery starts unapproved and without extra arguments.
        var defaultApps = ApplicationCatalog.DiscoverDefault();
        Assert.NotEmpty(defaultApps.Entries);
        Assert.All(defaultApps.Entries, e =>
        {
            Assert.False(e.ApprovedByUser);
            Assert.False(e.AllowArguments);
        });

        // Disguised executables and unsafe protocols rejected by ApplicationCatalog.
        foreach (string badPath in new[]
        {
            @"C:\temp\evil.bat",
            @"C:\temp\evil.cmd",
            @"C:\temp\evil.lnk",
            @"C:\temp\evil.ps1",
            @"ms-msdt:id",
            @"http://example.invalid/app.exe",
            @"file:///C:/Windows/notepad.exe"
        })
        {
            Assert.Throws<RejectedRequest>(() => new ApplicationCatalog([
                new ApprovedApplicationEntry("bad", "Bad App", badPath, "", true, "Test", true)
            ]));
        }

        // Disguised script/shortcut/protocol arguments rejected even when AllowArguments == true.
        var argCapableApp = new ApprovedApplicationEntry(
            "arg-app", "Arg App", scope.FixtureExePath, CommandCatalog.PinExecutable(scope.FixtureExePath).Sha256,
            ApprovedByUser: true, Source: "Test", Available: true, AllowArguments: true);
        foreach (string badArg in new[]
        {
            "payload.bat", "payload.cmd", "payload.lnk", "payload.ps1",
            "ms-msdt:id", "http://example.invalid", "file:///C:/test.txt"
        })
        {
            Assert.Throws<RejectedRequest>(() => ApplicationCatalog.ValidateApplicationArguments(argCapableApp, [badArg]));
        }

        // Unapproved app rejected; AllowArguments == false rejects arguments.
        var unapprovedTools = scope.RegisterTools(apps: scope.CreateApplicationCatalog(approved: false, allowArguments: true));
        var listRes = await DispatchAsync(unapprovedTools, "application.list", new { });
        var listEv = VerifiedEvidence<ApplicationListEvidence>(listRes);
        Assert.Equal(1, listEv.ApprovedCount);
        Assert.Equal(2, listEv.DiscoveredCount);

        var unapprovedLaunch = await DispatchAsync(unapprovedTools, "application.launch", new { appId = "fixture-app" });
        Assert.Equal(ExecutionStatus.Rejected, unapprovedLaunch.Status);

        var unexpectedArgs = await DispatchAsync(unapprovedTools, "application.launch", new { appId = "fixture-app-locked", arguments = new[] { "--echo", "hi" } });
        Assert.Equal(ExecutionStatus.Rejected, unexpectedArgs.Status);

        // Authorized app launch creates native Win32 window, discovers title, focuses, and closes cleanly.
        var approvedTools = scope.RegisterTools(apps: scope.CreateApplicationCatalog(approved: true, allowArguments: true));
        var launchRes = await DispatchAsync(approvedTools, "application.launch", new
        {
            appId = "fixture-app",
            arguments = new[] { "--window", "KYNOVELT Test Window" }
        });
        var launchEv = VerifiedEvidence<ApplicationLaunchEvidence>(launchRes);
        Assert.NotNull(launchEv.AuraProcessId);
        Assert.NotNull(launchEv.ProcessId);
        Assert.True(launchEv.InJobObject);
        Assert.Equal("KYNOVELT Test Window", launchEv.WindowTitle);

        string auraId = launchEv.AuraProcessId!.Value.ToString("D");

        var statusRes = await DispatchAsync(approvedTools, "process.status", new { auraProcessId = auraId });
        var statusEv = VerifiedEvidence<ProcessStatusEvidence>(statusRes);
        Assert.Equal("Running", statusEv.LifecycleState);
        Assert.Equal("KYNOVELT Test Window", statusEv.WindowTitle);

        var focusRes = await DispatchAsync(approvedTools, "application.focus", new { auraProcessId = auraId });
        var focusEv = VerifiedEvidence<ApplicationWindowEvidence>(focusRes);
        Assert.NotEqual(0, focusEv.WindowHandle);
        Assert.Equal("KYNOVELT Test Window", focusEv.WindowTitle);

        var closeRes = await DispatchAsync(approvedTools, "application.close", new { auraProcessId = auraId });
        var closeEv = VerifiedEvidence<ApplicationCloseEvidence>(closeRes);
        Assert.True(closeEv.Exited);
        AssertProcessExited(launchEv.ProcessId!.Value);
    }

    [Fact]
    public async Task CatalogRejectsAmbiguousNamesAndVerifiesAnApprovedConsoleLaunch()
    {
        using var scope = new ProcessTestScope();
        var fixture = scope.CreateApplicationCatalog().Entries[0];
        var console = fixture with { Id = "fixture-console", DisplayName = "Development Console", Kind = ApplicationKind.Console };
        var another = console with { Id = "another-console", ApprovedByUser = false };
        var ambiguous = new ApplicationCatalog([console, another]);
        Assert.Throws<RejectedRequest>(() => ambiguous.Find("Development Console"));
        Assert.Equal(console, ambiguous.Find("fixture-console"));
        Assert.Equal(2, ambiguous.Search("development console").Count);
        var tools = scope.RegisterTools(apps: new ApplicationCatalog([console]));
        var launch = await DispatchAsync(tools, "application.launch", new
        {
            appId = "development console",
            arguments = new[] { "--window", "KYNOVELT Console Fixture" }
        });
        var evidence = VerifiedEvidence<ApplicationLaunchEvidence>(launch);
        Assert.True(evidence.InJobObject);
        Assert.Equal("KYNOVELT Console Fixture", evidence.WindowTitle);
        var close = await DispatchAsync(tools, "application.close", new { auraProcessId = evidence.AuraProcessId });
        Assert.True(VerifiedEvidence<ApplicationCloseEvidence>(close).Exited);
    }

    [Fact]
    public async Task InstalledApplicationDiscoveryReturnsOnlyDistinctUnapprovedTargets()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var catalog = await Task.Run(() => ApplicationCatalog.DiscoverInstalled(deadline.Token));
        var entries = catalog.Entries;
        Assert.NotEmpty(entries);
        Assert.Equal(entries.Count, entries.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(entries, app =>
        {
            Assert.False(app.ApprovedByUser);
            Assert.False(app.AllowArguments);
            if (!app.Available) return;
            if (app.Kind == ApplicationKind.Packaged)
                Assert.True(WindowsAppDiscovery.IsPackageIdentity(app.AppUserModelId));
            else
            {
                Assert.True(Path.IsPathFullyQualified(app.ExecutablePath));
                Assert.False(ApplicationCatalog.ContainsUnsafeProtocol(app.ExecutablePath));
                Assert.Equal(64, app.Sha256.Length);
            }
        });
    }

    [Fact]
    public async Task ProcessIdentityVerification_AndPidReuseChecks_RejectMismatches()
    {
        var expectedTime = new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);
        const string expectedPath = @"C:\KYNOVELT\Fixtures\ProcessFixture.exe";

        Assert.True(WindowsProcessNative.VerifyIdentityValues(expectedTime, expectedTime, expectedPath.ToLowerInvariant(), expectedPath));
        Assert.False(WindowsProcessNative.VerifyIdentityValues(expectedTime.AddSeconds(1), expectedTime, expectedPath, expectedPath));
        Assert.False(WindowsProcessNative.VerifyIdentityValues(expectedTime, expectedTime, @"C:\Windows\System32\notepad.exe", expectedPath));
        Assert.False(WindowsProcessNative.VerifyIdentityValues(null, expectedTime, expectedPath, expectedPath));
        Assert.False(WindowsProcessNative.VerifyIdentityValues(expectedTime, expectedTime, "", expectedPath));
        Assert.True(WindowsProcessNative.VerifyIdentityValues(expectedTime, expectedTime, null, expectedPath, allowMissingImagePathWhenExited: true));
        Assert.False(WindowsProcessNative.VerifyIdentityValues(expectedTime, expectedTime, @"C:\Windows\System32\notepad.exe", expectedPath, allowMissingImagePathWhenExited: true));

        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools(apps: scope.CreateApplicationCatalog(approved: true, allowArguments: true));
        var launch = await DispatchAsync(tools, "application.launch", new
        {
            appId = "fixture-app",
            arguments = new[] { "--window", "KYNOVELT Identity Window" }
        });
        var ev = VerifiedEvidence<ApplicationLaunchEvidence>(launch);
        string auraId = ev.AuraProcessId!.Value.ToString("D");

        try
        {
            using var proc = Process.GetProcessById(ev.ProcessId!.Value);
            SafeProcessHandle handle = proc.SafeHandle;
            DateTime actualCreated = WindowsProcessNative.GetProcessCreationTimeUtc(handle);
            string actualImage = WindowsProcessNative.QueryFullProcessImageName(handle);

            Assert.True(WindowsProcessNative.VerifyProcessIdentity(handle, actualCreated, actualImage));
            Assert.False(WindowsProcessNative.VerifyProcessIdentity(handle, actualCreated.AddMilliseconds(500), actualImage));
            Assert.False(WindowsProcessNative.VerifyProcessIdentity(handle, actualCreated, @"C:\Windows\System32\notepad.exe"));
        }
        finally
        {
            await DispatchAsync(tools, "application.close", new { auraProcessId = auraId });
        }

        var closedStatus = await DispatchAsync(tools, "process.status", new { auraProcessId = auraId });
        var closedEv = VerifiedEvidence<ProcessStatusEvidence>(closedStatus);
        Assert.Equal("Closed", closedEv.LifecycleState);
        Assert.Equal(0, closedEv.ExitCode);
    }

    [Fact]
    public async Task ProcessStatus_OnExitedEchoProcess_ReturnsVerifiedExitCodeDurationBytesAndRejectsMismatchedCreationTime()
    {
        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools();

        var echoRun = await DispatchAsync(tools, "terminal.run", new
        {
            commandId = "fixture-echo",
            arguments = new[] { "exited-status-ok" }
        });
        var echoEv = VerifiedEvidence<ProcessExecutionEvidence>(echoRun);
        Assert.Equal(0, echoEv.ExitCode);

        var snap = Assert.Single(scope.Registry.Snapshot());
        Assert.Equal("Exited", snap.LifecycleState);

        var statusRes = await DispatchAsync(tools, "process.status", new
        {
            auraProcessId = snap.AuraProcessId.ToString("D")
        });
        var statusEv = VerifiedEvidence<ProcessStatusEvidence>(statusRes);
        Assert.Equal(snap.AuraProcessId, statusEv.AuraProcessId);
        Assert.Equal(echoEv.ProcessId, statusEv.ProcessId);
        Assert.Equal("Exited", statusEv.LifecycleState);
        Assert.Equal(0, statusEv.ExitCode);
        Assert.True(statusEv.DurationMs >= 0);
        Assert.True(statusEv.StdoutBytes > 0);
        Assert.Equal(echoEv.StdoutBytes, statusEv.StdoutBytes);
        Assert.Equal(echoEv.StderrBytes, statusEv.StderrBytes);

        // Verify exited-handle identity validation accepts matching creation time and rejects mismatched creation time.
        using var exitedProc = Process.Start(new ProcessStartInfo(scope.FixtureExePath, "--echo exited-handle")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        Assert.True(exitedProc.WaitForExit(5000));
        SafeProcessHandle exitedHandle = exitedProc.SafeHandle;
        DateTime actualCreated = WindowsProcessNative.GetProcessCreationTimeUtc(exitedHandle);
        Assert.True(WindowsProcessNative.TryGetExitCode(exitedHandle, out int exitCode));
        Assert.Equal(0, exitCode);
        Assert.True(WindowsProcessNative.VerifyProcessIdentity(exitedHandle, actualCreated, scope.FixtureExePath));
        Assert.False(WindowsProcessNative.VerifyProcessIdentity(exitedHandle, actualCreated.AddSeconds(1), scope.FixtureExePath));
    }

    [Fact]
    public async Task GracefulCloseVsHighImpactProcessStop_AndProtectedTargetSafeguards()
    {
        // Protected target safeguards reject self PID, system PIDs, security processes, and KYNOVELT hosts.
        Assert.True(WindowsProcessNative.IsProtectedTarget(0));
        Assert.True(WindowsProcessNative.IsProtectedTarget(4));
        Assert.True(WindowsProcessNative.IsProtectedTarget(Environment.ProcessId));
        Assert.True(WindowsProcessNative.IsProtectedTarget(999999, @"C:\Windows\System32\csrss.exe"));
        Assert.True(WindowsProcessNative.IsProtectedTarget(999999, @"C:\ProgramData\Microsoft\Windows Defender\MsMpEng.exe"));
        Assert.True(WindowsProcessNative.IsProtectedTarget(999999, @"C:\Windows\System32\lsass.exe"));
        Assert.True(WindowsProcessNative.IsProtectedTarget(999999, @"C:\KYNOVELT\KYNOVELT.Desktop.exe"));
        Assert.True(WindowsProcessNative.IsProtectedTarget(999999, @"C:\KYNOVELT\ExecutionProof.exe"));

        using var scope = new ProcessTestScope();
        Assert.False(WindowsProcessNative.IsProtectedTarget(999999, scope.FixtureExePath));

        var tools = scope.RegisterTools(apps: scope.CreateApplicationCatalog(approved: true, allowArguments: true));

        // 1. Launch window with --ignore-close.
        var launch = await DispatchAsync(tools, "application.launch", new
        {
            appId = "fixture-app",
            arguments = new[] { "--window", "KYNOVELT Stubborn Window", "--ignore-close" }
        }, mode: PermissionMode.FullAccess);
        var launchEv = VerifiedEvidence<ApplicationLaunchEvidence>(launch);
        string auraId = launchEv.AuraProcessId!.Value.ToString("D");

        // 2. Graceful close delivers WM_CLOSE and truthfully reports still running without silent force-kill.
        var closeRes = await DispatchAsync(tools, "application.close", new { auraProcessId = auraId }, mode: PermissionMode.FullAccess);
        var closeEv = VerifiedEvidence<ApplicationCloseEvidence>(closeRes);
        Assert.False(closeEv.Exited);

        var statusAfterClose = await DispatchAsync(tools, "process.status", new { auraProcessId = auraId }, mode: PermissionMode.FullAccess);
        Assert.Equal("Running", VerifiedEvidence<ProcessStatusEvidence>(statusAfterClose).LifecycleState);

        // 3. process.stop is HighImpact: even in FullAccess it requires explicit approval (denial keeps it alive).
        bool stopReviewed = false;
        var deniedStop = await DispatchAsync(
            tools,
            "process.stop",
            new { auraProcessId = auraId },
            mode: PermissionMode.FullAccess,
            approve: false,
            onReview: req =>
            {
                stopReviewed = true;
                Assert.Equal(PolicyDecision.Review, req.Decision);
                Assert.Equal(Risk.HighImpact, req.Action.Risk);
            });
        Assert.True(stopReviewed);
        Assert.Equal(ExecutionStatus.Denied, deniedStop.Status);

        // 4. Approved process.stop terminates and verifies OS exit.
        var stopRes = await DispatchAsync(tools, "process.stop", new { auraProcessId = auraId }, mode: PermissionMode.FullAccess);
        var stopEv = VerifiedEvidence<ProcessStopEvidence>(stopRes);
        Assert.True(stopEv.Terminated);
        Assert.Equal("Stopped", scope.Registry.Find(launchEv.AuraProcessId!.Value)!.LifecycleState);
        AssertProcessExited(launchEv.ProcessId!.Value);
    }

    [Fact]
    public async Task SecretScrubbingAndOutputSharingOptIn_RedactSecretsAndRequireHighImpactApproval()
    {
        using var scope = new ProcessTestScope();

        // 1. Without approvedOutputDestination, process.output is omitted from declarations and held locally.
        var localOnlyTools = scope.RegisterTools(shareOutputWithProvider: false, approvedOutputDestination: null);
        Assert.DoesNotContain(localOnlyTools.Declarations, d => d.Name == "process.output");
        Assert.Throws<RejectedRequest>(() => localOnlyTools.Resolve("process.output"));

        var secretRun = await DispatchAsync(localOnlyTools, "terminal.run", new { commandId = "fixture-secret-output" });
        var secretEv = VerifiedEvidence<ProcessExecutionEvidence>(secretRun);
        Assert.True(secretEv.OutputRedacted);

        using (var modelDoc = JsonDocument.Parse(secretRun.ModelData!))
        {
            Assert.True(modelDoc.RootElement.GetProperty("outputHeldLocally").GetBoolean());
            Assert.False(modelDoc.RootElement.TryGetProperty("stdout", out _));
        }

        var localSnap = scope.Registry.Snapshot().Single(s => s.ProcessId == secretEv.ProcessId);
        Assert.Contains("safe-prefix-line", localSnap.Stdout, StringComparison.Ordinal);
        Assert.Contains("safe-suffix-line", localSnap.Stdout, StringComparison.Ordinal);
        Assert.Contains("Bearer [REDACTED]", localSnap.Stdout, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_TOKEN]", localSnap.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic_bearer_token_1234567890abcdef", localSnap.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-synthetic_openai_key_1234567890abcdef", localSnap.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic_key_value_123456", localSnap.Stdout, StringComparison.Ordinal);

        // 2. With approvedOutputDestination, process.output is HighImpact even in FullAccess and includes destination in preview.
        const string destination = "https://api.openai.com/v1";
        var optInTools = scope.RegisterTools(shareOutputWithProvider: false, approvedOutputDestination: destination);
        Assert.Contains(optInTools.Declarations, d => d.Name == "process.output");

        var runForPage = await DispatchAsync(optInTools, "terminal.run", new { commandId = "fixture-secret-output" }, mode: PermissionMode.FullAccess);
        string auraId = scope.Registry.Snapshot().Last().AuraProcessId.ToString("D");

        var deniedPage = await DispatchAsync(optInTools, "process.output", new { auraProcessId = auraId }, mode: PermissionMode.FullAccess, approve: false);
        Assert.Equal(ExecutionStatus.Denied, deniedPage.Status);
        Assert.Null(deniedPage.ModelData);

        var approvedPage = await DispatchAsync(
            optInTools,
            "process.output",
            new { auraProcessId = auraId, stream = "stdout", startLine = 1, lineCount = 10 },
            mode: PermissionMode.FullAccess,
            onReview: req =>
            {
                Assert.Equal(Risk.HighImpact, req.Action.Risk);
                Assert.Contains(destination, req.Action.Details.ReviewPreview);
            });
        var pageEv = VerifiedEvidence<ProcessOutputEvidence>(approvedPage);
        Assert.True(pageEv.Redacted);
        Assert.Contains("safe-prefix-line", approvedPage.ModelData!, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic_bearer_token_1234567890abcdef", approvedPage.ModelData!, StringComparison.Ordinal);

        // 3. shareOutputWithProvider: true shares safe output but withholds known session credentials.
        const string sessionSecret = "known-session-secret-token-42";
        var shareTools = scope.RegisterTools(
            shareOutputWithProvider: true,
            approvedOutputDestination: destination,
            knownCredential: text => text.Contains(sessionSecret, StringComparison.Ordinal));
        var safeShared = await DispatchAsync(shareTools, "terminal.run", new { commandId = "fixture-echo", arguments = new[] { "clean-text" } });
        VerifiedEvidence<ProcessExecutionEvidence>(safeShared);
        Assert.Contains("clean-text", safeShared.ModelData!, StringComparison.Ordinal);

        var (withheldText, wasRedacted) = ProcessExecutionService.ScrubOutput(
            $"line1\n{sessionSecret}\nline3",
            text => text.Contains(sessionSecret, StringComparison.Ordinal));
        Assert.True(wasRedacted);
        Assert.DoesNotContain(sessionSecret, withheldText, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_SESSION_CREDENTIAL]", withheldText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentMultiStepWorkflow_ExecutesPermittedProcessAndFilesystemActionsAndVerifiesResults()
    {
        using var scope = new ProcessTestScope();
        var workspace = AuthorizedWorkspace.Open(scope.WorkspaceRoot, writable: true);
        var journalDir = Path.Combine(scope.OutsideRoot, "recovery-journal");
        Directory.CreateDirectory(journalDir);
        var journal = new RecoveryJournal(journalDir);

        var combined = new CombinedRegistry(
            scope.RegisterTools(shareOutputWithProvider: true, approvedOutputDestination: "https://api.openai.com/v1"),
            FilesystemTool.Register(workspace, journal, "https://api.openai.com/v1"));

        UserAuthority? auth = null;
        var approval = new ApprovalStub((req, _) => Task.FromResult(auth!.Approve(req)));
        using var task = CreateTask(combined, out auth, PermissionMode.AskMe, approval, ExecutionTask.AgentBudget, workspaceScope: workspace.Root);

        Guid? launchedAuraId = null;
        var agent = new ScriptedAgent((req, _) =>
        {
            if (req.Exchanges.Count == 0)
            {
                return Task.FromResult(new AgentReply(
                    "Running echo command.",
                    [new ToolRequest("call-1", "terminal.run", JsonSerializer.Serialize(new { commandId = "fixture-echo", arguments = new[] { "agent-step-ok" } }))]));
            }

            if (req.Exchanges.Count == 1)
            {
                var fb = Assert.Single(req.Exchanges[0].Results);
                Assert.True(fb.Verified);
                Assert.Contains("agent-step-ok", fb.Data!, StringComparison.Ordinal);
                using var doc = JsonDocument.Parse(fb.Data!);
                launchedAuraId = doc.RootElement.GetProperty("auraProcessId").GetGuid();

                return Task.FromResult(new AgentReply(
                    "Writing report file.",
                    [new ToolRequest("call-2", "file.create", JsonSerializer.Serialize(new { fileName = "report.txt", content = "echo=agent-step-ok" }))]));
            }

            if (req.Exchanges.Count == 2)
            {
                Assert.True(Assert.Single(req.Exchanges[1].Results).Verified);
                return Task.FromResult(new AgentReply(
                    "Verifying process output page and file readback.",
                    [
                        new ToolRequest("call-3", "process.output", JsonSerializer.Serialize(new { auraProcessId = launchedAuraId!.Value.ToString("D"), stream = "stdout", startLine = 1, lineCount = 5 })),
                        new ToolRequest("call-4", "file.read", JsonSerializer.Serialize(new { path = "report.txt" }))
                    ]));
            }

            Assert.All(req.Exchanges[2].Results, r => Assert.True(r.Verified));
            Assert.Contains("agent-step-ok", req.Exchanges[2].Results[0].Data!, StringComparison.Ordinal);
            Assert.Equal("echo=agent-step-ok", req.Exchanges[2].Results[1].Data);
            return Task.FromResult(new AgentReply("All steps verified.", []));
        });

        var outcome = await task.RunAgentAsync(
            new UserInstruction("Run fixture echo, save report.txt, and verify both."),
            agent,
            [],
            nativeFunctions: true,
            TimeSpan.FromSeconds(10),
            AgentLimits.Default,
            default);

        Assert.True(outcome.Status == ExecutionStatus.Verified,
            $"{outcome.Status}: {outcome.Summary} | Actions: {string.Join("; ", outcome.Actions.Select(a => $"{a.Name}={a.Result.Status}:{a.Result.Message}"))}");
        Assert.Equal(4, outcome.Actions.Count);
        Assert.IsType<ProcessExecutionEvidence>(outcome.Actions[0].Result.Evidence);
        Assert.IsType<FilesystemEvidence>(outcome.Actions[1].Result.Evidence);
        Assert.IsType<ProcessOutputEvidence>(outcome.Actions[2].Result.Evidence);
        Assert.IsType<FilesystemEvidence>(outcome.Actions[3].Result.Evidence);
        Assert.Equal("echo=agent-step-ok", File.ReadAllText(Path.Combine(scope.WorkspaceRoot, "report.txt")));
    }

    [Fact]
    public async Task AgentMultiStepWorkflow_DenialAndEmergencyStop_PreventOrTerminateExecution()
    {
        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools();

        // 1. Denial demo.
        UserAuthority? denyAuth = null;
        var denyChannel = ApprovalStub.AlwaysDeny();
        using (var denyTask = CreateTask(tools, out denyAuth, PermissionMode.AskMe, denyChannel))
        {
            var denyAgent = new ScriptedAgent((_, _) => Task.FromResult(new AgentReply(
                "Proposing command.",
                [new ToolRequest("deny-1", "terminal.run", JsonSerializer.Serialize(new { commandId = "fixture-echo", arguments = new[] { "denied" } }))])));

            var denyOutcome = await denyTask.RunAgentAsync(
                new UserInstruction("Run denied command."),
                denyAgent,
                [],
                nativeFunctions: true,
                TimeSpan.FromSeconds(5),
                AgentLimits.Default,
                default);

            Assert.Equal(ExecutionStatus.Denied, denyOutcome.Status);
            Assert.Equal(1, denyAgent.Calls);
            Assert.Empty(scope.Registry.Snapshot());
        }

        // 2. Emergency-stop demo during active process step.
        UserAuthority? stopAuth = null;
        var stopChannel = new ApprovalStub((req, _) => Task.FromResult(stopAuth!.Approve(req)));
        using var stopTask = CreateTask(tools, out stopAuth, PermissionMode.AskMe, stopChannel, ExecutionTask.AgentBudget);

        var stopAgent = new ScriptedAgent((_, _) => Task.FromResult(new AgentReply(
            "Starting sleep.",
            [new ToolRequest("stop-1", "terminal.run", JsonSerializer.Serialize(new { commandId = "fixture-sleep", arguments = new[] { "15000" }, timeoutSeconds = 15 }))])));

        var pending = stopTask.RunAgentAsync(
            new UserInstruction("Run sleep and stop."),
            stopAgent,
            [],
            nativeFunctions: true,
            TimeSpan.FromSeconds(10),
            AgentLimits.Default,
            default);

        TrackedProcessSnapshot? active = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            active = scope.Registry.Snapshot().FirstOrDefault(s => s.CommandOrAppId == "fixture-sleep" && s.LifecycleState == "Running");
            if (active != null) break;
            await Task.Delay(25);
        }

        Assert.NotNull(active);
        stopTask.Stop();
        scope.Registry.EmergencyStop();

        var stopOutcome = await pending;
        Assert.Equal(ExecutionStatus.Unverified, stopOutcome.Status);
        Assert.True(scope.Registry.IsEmergencyStopped);
        AssertProcessExited(active!.ProcessId);
    }

    [Theory]
    [InlineData(ApiProtocol.ChatCompletions)]
    [InlineData(ApiProtocol.Responses)]
    [InlineData(ApiProtocol.Gemini)]
    [InlineData(ApiProtocol.AnthropicMessages)]
    public async Task Task08Tools_TranslateAcrossAllProviderProtocolsWithoutSecretLeak(ApiProtocol protocol)
    {
        using var scope = new ProcessTestScope();
        var tools = scope.RegisterTools(approvedOutputDestination: "https://api.openai.com/v1");
        Assert.Equal(8, tools.Declarations.Count);

        const string secret = "fixture-api-key-never-leak-999";
        var config = ProviderConfiguration.From("Fixture", "https://provider.invalid/v1", "fixture-model", 10, protocol);
        using var credential = new SessionCredential(config, secret);

        var bodies = new List<string>();
        using var provider = new ProviderConnection(config, credential, new MockHttpHandler(async req =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
            bodies.Add(body);
            return bodies.Count == 1 ? ProviderToolCallReply(protocol) : ProviderFinalReply(protocol);
        }));

        var request = new AgentRequest(
            "List approved apps.",
            [],
            tools.Declarations,
            [],
            AgentLimits.Default.MaxContextBytes,
            AgentLimits.Default.MaxOutputBytes);

        var first = await provider.ContinueAsync(request, default);
        var call = Assert.Single(first.Calls);
        Assert.Equal("application.list", call.Name);

        var feedback = new ToolFeedback("Verified", "None", "The application independently verified the result.", true, null, """{"approvedCount":1}""");
        var second = await provider.ContinueAsync(request with { Exchanges = [new(first, [feedback])] }, default);
        Assert.Equal("done", second.Text);

        foreach (string wireName in tools.Declarations.Select(d => d.WireName))
            Assert.Contains(wireName, bodies[0], StringComparison.Ordinal);
    }

    private static string ProviderToolCallReply(ApiProtocol protocol) => protocol switch
    {
        ApiProtocol.ChatCompletions => """{"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":"","tool_calls":[{"id":"call_1","type":"function","function":{"name":"application_list","arguments":"{}"}}]}}]}""",
        ApiProtocol.Responses => """{"status":"completed","output":[{"type":"function_call","status":"completed","call_id":"call_1","name":"application_list","arguments":"{}"}]}""",
        ApiProtocol.Gemini => """{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"functionCall":{"id":"call_1","name":"application_list","args":{}}}]}}]}""",
        ApiProtocol.AnthropicMessages => """{"type":"message","role":"assistant","stop_reason":"tool_use","content":[{"type":"tool_use","id":"call_1","name":"application_list","input":{}}]}""",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol))
    };

    private static string ProviderFinalReply(ApiProtocol protocol) => protocol switch
    {
        ApiProtocol.ChatCompletions => """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"done"}}]}""",
        ApiProtocol.Responses => """{"status":"completed","output":[{"type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}""",
        ApiProtocol.Gemini => """{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"text":"done"}]}}]}""",
        ApiProtocol.AnthropicMessages => """{"type":"message","role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"done"}]}""",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol))
    };

    private static void AssertProcessExited(int pid)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited) return;
                Thread.Sleep(25);
            }
            catch (ArgumentException)
            {
                return;
            }
        }

        try
        {
            using var finalCheck = Process.GetProcessById(pid);
            Assert.True(finalCheck.HasExited, $"Process {pid} did not exit within timeout.");
        }
        catch (ArgumentException)
        {
        }
    }

    private static int? FindChildProcessId(int parentPid)
    {
        foreach (var proc in Process.GetProcessesByName("ProcessFixture"))
        {
            using (proc)
            {
                if (proc.Id == parentPid) continue;
                try
                {
                    if (!proc.HasExited)
                        return proc.Id;
                }
                catch { }
            }
        }
        return null;
    }
}
