using System.Diagnostics;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Tests;

public sealed class UnifiedToolsTests : IDisposable, IApprovalChannel
{
    private readonly DirectoryInfo fixture = Directory.CreateTempSubdirectory("KYNOVELT-unified-");
    private readonly CliSession session = new();
    private readonly ExecutionTask task;
    private readonly UserAuthority authority;
    private readonly string home;
    private int reviews;

    public UnifiedToolsTests()
    {
        home = fixture.CreateSubdirectory("home").FullName;
        Directory.CreateDirectory(Path.Combine(home, "Redirected Desktop"));
        var paths = new DeveloperPaths(null, true, AuthorizedWorkspace.Open(home, true),
            name => Path.Combine(home, name == "Desktop" ? "Redirected Desktop" : name));
        var journal = new RecoveryJournal(fixture.CreateSubdirectory("data").FullName);
        var registry = new CompositeToolRegistry(UnifiedFiles.Register(paths, _ => false, journal),
            CliTool.Register(paths, _ => false, session, journal),
            new RegisteredTools((new ToolSchema("desktop.click", "desktop_click", "GUI sentinel", """{"type":"object"}"""),
                () => throw new InvalidOperationException("File plan attempted to click Explorer."))));
        authority = new UserAuthority(registry.Declarations.Select(d => new ScopeGrant(d.Name, paths.Scope)));
        authority.ChangeMode(PermissionMode.FullAccess);
        task = new ExecutionTask(registry, authority.Policy, this, new(80, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10)));
    }

    public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken cancellation)
    {
        reviews++;
        return Task.FromResult(authority.Approve(request));
    }
    private Task<ToolResult> Call(string name, object args, CancellationToken ct = default) =>
        task.DispatchAsync(new(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(args)), ct);
    private async Task<ToolResult> Verified(string name, object args)
    {
        var result = await Call(name, args);
        Assert.True(result.Status == ExecutionStatus.Verified, $"{name} {result.Status} {result.Message} {result.ModelData}");
        return result;
    }

    private sealed class DuplicatePlan : IAgentProvider
    {
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation)
        {
            Assert.DoesNotContain(request.Tools, t => t.Name.StartsWith("desktop.") || t.Name == "application.launch");
            return Task.FromResult(request.Exchanges.Count switch
            {
                0 => new AgentReply("", [new("list", "fs.glob", """{"path":"Downloads","pattern":"*.zip"}""")]),
                1 => new AgentReply("", [new("remove", "fs.delete", """{"path":"Downloads/copy.zip"}""")]),
                _ => new AgentReply("Removed the duplicate.", [])
            });
        }
    }

    [Fact]
    public async Task DownloadsDuplicateRemovalUsesNativeTools()
    {
        var folder = Directory.CreateDirectory(Path.Combine(home, "Downloads"));
        foreach (string name in new[] { "original.zip", "copy.zip" })
            File.WriteAllText(Path.Combine(folder.FullName, name), "same fixture");
        var outcome = await task.RunAgentAsync(new("Delete duplicate ZIP files in Downloads", InteractionChannel.Text),
            new DuplicatePlan(), [], true, TimeSpan.FromSeconds(5), AgentLimits.Default, default);
        Assert.Equal(["fs.glob", "fs.delete"], outcome.Actions.Select(a => a.Name));
        Assert.All(outcome.Actions, a => Assert.Equal(ExecutionStatus.Verified, a.Result.Status));
        Assert.True(File.Exists(Path.Combine(folder.FullName, "original.zip")));
        Assert.False(File.Exists(Path.Combine(folder.FullName, "copy.zip")));
        Assert.Equal(1, reviews);
    }

    [Fact]
    public async Task NativeShellReportsBothStreamsExitAndWorkingDirectory()
    {
        var result = await Call("cli.run", new { command = "Write-Output hello; Write-Error diagnostic; exit 7", cwd = "Desktop" });
        var evidence = Assert.IsType<CliEvidence>(result.Evidence);
        Assert.Equal(ExecutionStatus.ExecutionFailed, result.Status);
        Assert.Equal(7, evidence.ExitCode);
        Assert.Contains("hello", evidence.Stdout);
        Assert.Contains("diagnostic", evidence.Stderr);
        Assert.Contains("diagnostic", ToolFeedback.From(result, DeveloperTool.Declare("cli.run", "", "command")).Data);
        var pwd = await Verified("cli.run", new { command = "pwd", cwd = "~/Desktop" });
        Assert.Contains("Redirected Desktop", Assert.IsType<CliEvidence>(pwd.Evidence).Stdout);
        await Verified("cli.run", new { command = "mkdir Desktop/AI" });
        Assert.True(Directory.Exists(Path.Combine(home, "Redirected Desktop", "AI")));
        Assert.Equal(0, reviews);
    }

    [Fact]
    public async Task NativeDeveloperCommandReturnsCompilerFailureAndAcceptsReleaseConfiguration()
    {
        var result = await Call("cli.run", new { command = "dotnet build Missing.csproj -c Release --no-restore" });
        Assert.Equal(ExecutionStatus.ExecutionFailed, result.Status);
        var evidence = Assert.IsType<CliEvidence>(result.Evidence);
        Assert.NotEqual(0, evidence.ExitCode);
        Assert.Contains("MSB1009", evidence.Stdout + evidence.Stderr);
        Assert.Equal(0, reviews);
    }

    [Fact]
    public async Task TimeoutAndCancellationStopNativeJobs()
    {
        var timeout = await Call("cli.run", new { command = "Start-Sleep 30", timeoutSeconds = 1 });
        Assert.True(Assert.IsType<CliEvidence>(timeout.Evidence).TimedOut);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
        var clock = Stopwatch.StartNew();
        var result = await Call("cli.run", new { command = "Start-Sleep 30" }, cancel.Token);
        Assert.NotEqual(ExecutionStatus.Verified, result.Status);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8));
    }

    private void InstallFixture()
    {
        foreach (var source in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures"), "ProcessFixture.*"))
            File.Copy(source, Path.Combine(home, Path.GetFileName(source)));
    }

    [Fact]
    public async Task CancellationTerminatesRealDescendant()
    {
        InstallFixture();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = Call("cli.run", new { command = "dotnet ProcessFixture.dll --spawn-child 60000 --signal" }, cancel.Token);
        string path = Path.Combine(home, "child.pid");
        while (!File.Exists(path) || new FileInfo(path).Length == 0) await Task.Delay(40, cancel.Token);
        using var child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(path, cancel.Token)));
        Assert.False(child.HasExited);
        cancel.Cancel();
        Assert.NotEqual(ExecutionStatus.Verified, (await run).Status);
        Assert.True(child.WaitForExit(3000));
    }

    [Fact]
    public async Task LargeLogsAreDrainedAndBounded()
    {
        InstallFixture();
        var result = await Verified("cli.run", new { command = "dotnet ProcessFixture.dll --large-output 800000" });
        var log = Assert.IsType<CliEvidence>(result.Evidence);
        Assert.Contains("[truncated]", log.Stdout);
        Assert.InRange(log.Stdout.Length, 1, 3600);
    }

    [Fact]
    public async Task BackgroundOutputAndOwnedTreeStop()
    {
        var start = await Verified("cli.background_start", new { command = "echo ready; Start-Sleep 45" });
        var job = Assert.IsType<CliEvidence>(start.Evidence);
        using var process = Process.GetProcessById(job.Pid);
        var args = new { jobId = job.Handle };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        string output;
        do
        {
            await Task.Delay(80, timeout.Token);
            var logs = await Verified("cli.background_logs", args);
            output = Assert.IsType<CliEvidence>(logs.Evidence).Stdout;
        } while (!output.Contains("ready", StringComparison.Ordinal));
        await Verified("cli.background_stop", args);
        Assert.True(process.WaitForExit(3000));
        Assert.Equal(ExecutionStatus.Rejected, (await Call("cli.background_logs", args)).Status);
        Assert.Equal(0, reviews);
    }

    [Fact]
    public async Task CreateReadPatchGrepGlobMoveCopyAndRecoverableRemoval()
    {
        await Verified("fs.mkdir", new { path = "~/Desktop/AI" });
        const string file = "Desktop/AI/src/index.html";
        await Verified("fs.write", new { path = file, content = "one\r\ntwo\r\n" });
        await Verified("fs.patch", new { path = file, oldText = "two", newText = "three" });
        var read = await Verified("fs.read", new { path = file, startLine = 2, endLine = 2 });
        Assert.Contains("2: three", read.ModelData);
        await Verified("fs.patch", new { path = file, diff = "@@ -1,2 +1,2 @@\n one\n-three\n+four\n" });
        string folder = Path.Combine(home, "Redirected Desktop", "AI");
        Assert.Equal("one\r\nfour\r\n", File.ReadAllText(Path.Combine(folder, "src", "index.html")));
        await Verified("fs.write", new { path = "Desktop/AI/bin/generated.html", content = "four" });
        File.WriteAllText(Path.Combine(folder, ".gitignore"), "private/\n*.tmp\n");
        await Verified("fs.write", new { path = "Desktop/AI/private/ignored.html", content = "four" });
        var glob = await Verified("fs.glob", new { path = "Desktop/AI", pattern = "**/*.html" });
        Assert.Contains("src/index.html", glob.ModelData);
        Assert.DoesNotContain("ignored", glob.ModelData);
        Assert.DoesNotContain("generated", glob.ModelData);
        var grep = await Verified("fs.grep", new { path = "Desktop/AI", pattern = "^f.ur", regex = true });
        Assert.Contains("src/index.html:2:four", grep.ModelData);
        await Verified("fs.copy", new { path = file, destination = "Desktop/AI/example.html" });
        await Verified("fs.move", new { path = "Desktop/AI/example.html", destination = "Desktop/AI/moved.html" });
        await Verified("fs.write", new { path = "Desktop/AI/moved.html", content = "replaced" });
        Assert.Equal("replaced", File.ReadAllText(Path.Combine(folder, "moved.html")));
        await Verified("fs.delete", new { path = "Desktop/AI/moved.html" });
        Assert.False(File.Exists(Path.Combine(folder, "moved.html")));
        Assert.Equal(1, reviews);
    }

    [Theory]
    [InlineData(@"C:\Windows\system32\unsafe.txt")]
    [InlineData(@"Desktop\..\..\.ssh\key")]
    [InlineData(@"AI_REFFERENCES\sample.txt")]
    [InlineData(@"Desktop\AI_REFERENCES\owner.txt")]
    [InlineData(@"AppData\Local\Browser\Login Data")]
    public async Task FilesDenyProtectedPaths(string path) =>
        Assert.NotEqual(ExecutionStatus.Verified, (await Call("fs.write", new { path, content = "test" })).Status);

    [Theory]
    [InlineData(@"format C:")]
    [InlineData(@"reg add HKLM\Software")]
    [InlineData(@"Get-Content ~/.ssh/id_rsa")]
    [InlineData(@"Remove-Item -Recurse C:\Windows")]
    [InlineData(@"echo ok | powershell")]
    [InlineData("python -m http.server")]
    [InlineData("python -m http.server --bind 0.0.0.0")]
    [InlineData("node --eval=example")]
    [InlineData("echo unsafe’")]
    public async Task DeniesSystemAndCredentialCommands(string command) =>
        Assert.NotEqual(ExecutionStatus.Verified, (await Call("cli.run", new { command })).Status);

    public void Dispose()
    {
        task.Dispose();
        session.Dispose();
        fixture.Delete(true);
    }
}
