using System.Diagnostics;
using System.IO;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

[Collection(nameof(DesktopWindowCollection))]
public sealed class LaunchReliabilityTests
{
    [Fact]
    public void ExplicitEditorExitAndSpokenChromeProfile()
    {
        Assert.Equal("Uppala Anish", ChromeProfiles.RequestedName("Open Chrome and select Uppala Anish"));
        Assert.True(DesktopWindowNavigation.ExplicitEditorExit("Please close VS Code", "Visual Studio Code"));
        Assert.False(DesktopWindowNavigation.ExplicitEditorExit("Do not close VS Code", "Code"));
        Assert.False(DesktopWindowNavigation.ExplicitEditorExit("Close VS Code tab", "Code"));
    }

    [Fact]
    public void ProcessTreeSnapshotDoesNotIncludeUnrelatedInstances()
    {
        using var self = Process.GetCurrentProcess();
        var fixture = new DesktopCandidate(0, self.Id, self.StartTime.ToUniversalTime(), self.MainModule!.FileName,
            "Fixture", "", "", false);
        using var tree = EditorProcessTree.Capture([fixture]);
        Assert.True(tree.Exited);
        Assert.False(self.HasExited);
    }

    [Fact]
    public void ExplorerDesktopExposesTheShellWithoutStartingChrome()
    {
        bool reached = false;
        ExplorerLaunch.WithDesktopShell(shell =>
        {
            Assert.False(string.IsNullOrWhiteSpace((string)((dynamic)shell).NameSpace(0).Title));
            reached = true;
        });
        Assert.True(reached);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChromeFixtureReceivesProfileAndUrlAsSeparateArguments(bool throughExplorer)
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-browser-");
        string exe = Path.Combine(root.FullName, "chrome.exe");
        var worker = new GraphicalWorker();
        var desktop = new DesktopOperations([], worker, "https://fixture.invalid/", _ => false, automaticTargets: true,
            allowRoutineFullAccess: true) { RequestedChromeProfile = "Tester", ChromeLocalState = Path.Combine(root.FullName, "Local State") };
        using var registry = new ProcessSessionRegistry();
        int? fixturePid = null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures"), "ProcessFixture.*"))
                File.Copy(file, file.EndsWith(".exe") ? exe : Path.Combine(root.FullName, Path.GetFileName(file)));
            File.WriteAllText(desktop.ChromeLocalState, """{"profile":{"info_cache":{"Profile 7":{"name":"Tester"}}}}""");
            File.WriteAllText(Path.Combine(root.FullName, "test-navigation.fixture"), "");
            var pinned = CommandCatalog.PinExecutable(exe);
            var app = new ApprovedApplicationEntry("chrome", "Google Chrome", exe, pinned.Sha256, false, "fixture", true);
            var catalog = new ApplicationCatalog([app]);
            var host = new DesktopWindowNavigation(desktop, worker, catalog, _ => false,
                userInstruction: "Open Chrome and select Tester account and search C# tips");
            var tool = TerminalTool.Register(registry, CommandCatalog.CreateDefault(), catalog, "cli", "apps", null,
                windowHandoff: host).Resolve("application.launch");
            Assert.Throws<RejectedRequest>(() => tool.Validate("""{"appId":"chrome","arguments":["https://other.invalid"]}"""));
            var details = tool.Validate("""{"appId":"chrome"}""");
            const string url = "https://www.google.com/search?q=C%23%20tips";
            Assert.Contains(url, details.ReviewPreview);
            Assert.Contains("--profile-directory=Profile 7", details.ReviewPreview);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            if (throughExplorer)
            {
                ExplorerLaunch.Open(pinned, ["--hide-crash-restore-bubble", "--no-first-run", "--disable-session-crashed-bubble", "--profile-directory=Profile 7", url], deadline.Token);
                while (fixturePid == null)
                {
                    fixturePid = DesktopTarget.LaunchSurfaces(app, false, deadline.Token).FirstOrDefault()?.Pid;
                    await Task.Delay(80, deadline.Token);
                }
            }
            else
            {
                var result = await tool.ExecuteAsync(details, new(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1), deadline.Token));
                Assert.True(result.Status == ExecutionStatus.Verified, result.Message);
                var evidence = Assert.IsType<ApplicationLaunchEvidence>(result.Evidence);
                fixturePid = evidence.ProcessId;
                Assert.NotNull(evidence.WindowHandle);
                using var feedback = JsonDocument.Parse(result.ModelData!);
                Assert.True(feedback.RootElement.GetProperty("navigationRequested").GetBoolean());
            }
            Assert.Equal("--hide-crash-restore-bubble\n--no-first-run\n--disable-session-crashed-bubble\n--profile-directory=Profile 7\n" + url, File.ReadAllText(Path.Combine(root.FullName, "received.fixture")));
        }
        finally
        {
            desktop.Revoke();
            if (fixturePid is int pid)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (process.MainModule?.FileName.Equals(exe, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        process.CloseMainWindow();
                        if (!process.WaitForExit(2000)) { process.Kill(); process.WaitForExit(); }
                    }
                }
                catch (ArgumentException) { }
            }
            for (int i = 0; ; i++)
            {
                try { root.Delete(true); break; }
                catch (Exception ex) when (i < 20 && ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(50);
                }
            }
        }
    }

    [Theory]
    [InlineData("go to github", "https://github.com/")]
    [InlineData("open github.com in Chrome", "https://github.com/")]
    [InlineData("open chrome and search github", "https://www.google.com/search?q=github")]
    [InlineData("Open Chrome and select Uppala Anish account and search for C# & WPF", "https://www.google.com/search?q=C%23%20%26%20WPF")]
    [InlineData("visit https://github.com/dotnet/runtime", "https://github.com/dotnet/runtime")]
    public void DirectChromeNavigationBindsTwoStructuredArguments(string text, string expected)
    {
        var destination = ChromeProfiles.Destination(text);
        Assert.Equal(expected, destination?.AbsoluteUri);
        var app = new ApprovedApplicationEntry("chrome", "Chrome", @"C:\Program Files\Chrome\chrome.exe", "", false, "fixture", true)
            { ChromeDestination = destination };
        var bound = ChromeProfiles.BindArgument(app, "Profile 7");
        var args = ChromeProfiles.Arguments(bound, ["--profile-directory=Profile 7"]);
        Assert.Equal(["--hide-crash-restore-bubble", "--no-first-run", "--disable-session-crashed-bubble", "--profile-directory=Profile 7", expected], args);
        Assert.Equal("--hide-crash-restore-bubble --no-first-run --disable-session-crashed-bubble \"--profile-directory=Profile 7\" " + expected, WindowsProcessNative.BuildArguments(args));
        Assert.Throws<RejectedRequest>(() => ChromeProfiles.Arguments(bound, ["--profile-directory=Default"]));
        Assert.Throws<RejectedRequest>(() => ApplicationCatalog.ValidateApplicationArguments(app, [expected]));
        Assert.True(ExplorerLaunch.Required(app, false, true));
        Assert.False(ExplorerLaunch.Required(app, true, true));
        Assert.False(ExplorerLaunch.Required(app, false, false));
    }

    [Theory]
    [InlineData("go to file:///C:/Windows/test.exe")]
    [InlineData("go to https://name@example.com/")]
    [InlineData("go to javascript:alert(1)")]
    [InlineData("open Chrome and select Uppala Anish account")]
    [InlineData("do not search github")]
    public void NoImplicitDestination(string text) => Assert.Null(ChromeProfiles.Destination(text));

    [Fact]
    public void ShortcutIsResolvedBeforeRunAsAndScriptsStayOut()
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-link-");
        try
        {
            string exe = Path.Combine(root.FullName, "Editor.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), exe);
            string work = Directory.CreateDirectory(Path.Combine(root.FullName, "work")).FullName;
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            foreach (var (name, target) in new[] { ("Editor", exe), ("Wrapper", Path.Combine(root.FullName, "code.cmd")) })
            {
                dynamic link = shell.CreateShortcut(Path.Combine(root.FullName, name + ".lnk"));
                link.TargetPath = target;
                link.WorkingDirectory = work;
                link.Save();
            }
            var resolved = new List<(string Target, string? Directory)>();
            WindowsAppDiscovery.ReadShortcuts((_, path, directory) => resolved.Add((path, directory)), default, root.FullName);
            var item = Assert.Single(resolved);
            var pinned = CommandCatalog.PinExecutable(item.Target);
            var entry = new ApprovedApplicationEntry("editor", "Editor", pinned.Path, pinned.Sha256, false, "fixture", true)
                { ShortcutDirectory = item.Directory };
            var start = WindowsElevation.StartInfo(pinned, [], ProcessExecutionService.ApplicationDirectory(entry, null));
            Assert.True(start.UseShellExecute);
            Assert.Equal("runas", start.Verb);
            Assert.Equal(exe, start.FileName, ignoreCase: true);
            Assert.Equal(work, start.WorkingDirectory, ignoreCase: true);
            Assert.Throws<RejectedRequest>(() => ProcessExecutionService.ApplicationDirectory(entry, Environment.SystemDirectory));
            foreach (string path in new[] { "code.cmd", "Editor.lnk" })
                Assert.Throws<RejectedRequest>(() => WindowsElevation.StartInfo(
                    pinned with { Path = Path.Combine(root.FullName, path) }, [], item.Directory!));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void InstalledEditorDiscoveryReturnsRealLocalProgramsWhenPresent()
    {
        var catalog = WindowsAppDiscovery.Discover(default);
        foreach (var (folder, file, query) in new[] {
            ("Microsoft VS Code", "Code.exe", "VS Code"), ("Antigravity", "Antigravity.exe", "Antigravity") })
        {
            string[] locations = [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", folder, file),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), folder, file)
            ];
            var installed = locations.Where(File.Exists).ToArray();
            if (installed.Length == 0) continue;
            var matches = catalog.ResolveMatches(query);
            Assert.NotEmpty(matches);
            Assert.All(matches, entry => Assert.Equal(file, Path.GetFileName(entry.ExecutablePath), ignoreCase: true));
            Assert.Contains(matches, entry => installed.Contains(entry.ExecutablePath, StringComparer.OrdinalIgnoreCase));
            if (installed.Length == 1)
                Assert.Equal(installed[0], Assert.Single(matches).ExecutablePath, ignoreCase: true);
        }
    }

    [Fact]
    public void CodeAndAntigravityPreferNativeProgramsAndRejectCommandWrappers()
    {
        var code = new ApprovedApplicationEntry("code-native", "Microsoft Visual Studio Code", @"C:\Programs\Microsoft VS Code\Code.exe", "", false, "fixture", true);
        var other = code with { Id = "editor", DisplayName = "VS Code", ExecutablePath = @"C:\Programs\launcher.exe" };
        var gravity = code with { Id = "gravity", DisplayName = "Google Antigravity", ExecutablePath = @"C:\Programs\Antigravity\Antigravity.exe" };
        var catalog = new ApplicationCatalog([other, code, gravity]);
        foreach (var name in new[] { "code.cmd", "code", "Code.exe", "VS Code", "Visual Studio Code" })
            Assert.Same(code, catalog.Find(name));
        Assert.Same(gravity, catalog.Find("Antigravity"));
        Assert.True(WindowsElevation.RequestedFor("open VS Code as administrator", code));
        Assert.Throws<RejectedRequest>(() => new ApplicationCatalog([code with { ExecutablePath = @"C:\Programs\bin\code.cmd" }]));
    }

    [Fact]
    public async Task VisibleScratchWindowIsRequiredAndCannotProveAdministratorLaunch()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe");
        var app = new ApprovedApplicationEntry("scratch", "Editor", exe, "", false, "fixture", true);
        using var process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { "--checkbox-window" } })!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!DesktopTarget.LaunchSurfaces(app, false, timeout.Token).Any(w => w.Pid == process.Id))
                await Task.Delay(80, timeout.Token);
            Assert.Equal(WindowsElevation.IsAdministrator,
                DesktopTarget.LaunchSurfaces(app, true, timeout.Token).Any(w => w.Pid == process.Id));
            Assert.Equal(FailureKind.DesktopElevationMismatch, DesktopWindowNavigation.FocusBlocked().Failure);
        }
        finally
        {
            if (!process.HasExited) { process.CloseMainWindow(); if (!process.WaitForExit(2000)) process.Kill(); }
        }
        Assert.DoesNotContain(DesktopTarget.LaunchSurfaces(app, false, default), w => w.Pid == process.Id);
    }
}
