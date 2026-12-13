using System.IO;
using System.Windows.Automation;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DesktopMonitorVisionTests_ExplicitRequestSavesFullSizePngAndSharesScaledFrame(bool modelCallsCapture) => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        int turn = 0;
        ApprovedAgentImage? image = null;
        var provider = new AgentFixture((request, _) =>
        {
            if (++turn == 1 && modelCallsCapture) return Task.FromResult(ActionReply("desktop.capture_screen", new { }, turn));
            image = request.Image;
            return Task.FromResult(new AgentReply("The desktop is visible. I haven't saved the screenshot to disk.", []));
        });
        await using var vm = ObjectiveFixtureWorkspace(new ApplicationCatalog([]), provider, true, fixture.WorkspaceRoot);
        vm.Input = "Take a screenshot and tell me exactly what apps are visible on my screen right now";
        Assert.Empty(await RunObjectiveFixture(vm));
        var file = Assert.Single(Directory.GetFiles(Path.Combine(fixture.WorkspaceRoot, "KYNOVELT Screenshots")));
        Assert.Matches(@"^KYNOVELT-\d{8}-\d{6}\.png$", Path.GetFileName(file));
        using var stream = File.OpenRead(file);
        var bitmap = new System.Windows.Media.Imaging.PngBitmapDecoder(stream,
            System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
        var full = new System.Windows.Media.Imaging.FormatConvertedBitmap(bitmap, System.Windows.Media.PixelFormats.Bgr32, null, 0);
        using var dpi = new ThreadDpiScope();
        var bounds = DesktopDisplayGeometry.ReadActiveMonitor().Bounds;
        Assert.Equal(bounds.Width, full.PixelWidth);
        Assert.Equal(bounds.Height, full.PixelHeight);
        byte[] pixels = new byte[full.PixelWidth * full.PixelHeight * 4];
        full.CopyPixels(pixels, full.PixelWidth * 4, 0);
        var preview = VisionImageEncoder.EncodeMaskedMonitor(new(full.PixelWidth, full.PixelHeight, (int)Math.Round(bitmap.DpiX), pixels), default);
        Assert.NotNull(image);
        Assert.Equal(image.Sha256, preview.Sha256);
        string reply = Assert.Single(vm.SelectedThread.Messages, m => m.IsAssistant).DisplayText;
        Assert.Contains(file, reply);
        Assert.Contains("desktop is visible", reply);
        Assert.DoesNotContain("haven't saved", reply);
    });

    [Theory]
    [InlineData("AI")]
    [InlineData("Desktop/AI")]
    [InlineData("~/Desktop/AI")]
    public Task DesktopObjectiveVisionTests_RealKnownFolderInsteadOfScratch(string path) => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        string desktop = Directory.CreateDirectory(Path.Combine(fixture.WorkspaceRoot, "Redirected Desktop")).FullName;
        int turn = 0;
        var provider = new AgentFixture((request, _) => Task.FromResult(++turn switch
        {
            1 => ActionReply("directory.create", new { path }, turn),
            2 => ActionReply("objective.verify", new { checks = new[] { new { kind = "directory", path } } }, turn),
            _ => new AgentReply("Created AI on your Desktop.", [])
        }));
        await using var vm = ObjectiveFixtureWorkspace(new ApplicationCatalog([]), provider, false, desktop);
        vm.Input = "create a folder in desktop name it AI";
        Assert.Empty(await RunObjectiveFixture(vm));
        Assert.True(Directory.Exists(Path.Combine(desktop, "AI")), WindowRunSummary(vm));
        Assert.False(Directory.Exists(Path.Combine(desktop, "Desktop")));
        Assert.Null(vm.ActiveWorkspace);
        Assert.Equal(ObjectiveState.Completed, vm.Inspected!.ObjectiveStatus);
        Assert.DoesNotContain("activity timeline", Assert.Single(vm.SelectedThread.Messages, m => m.IsAssistant).DisplayText);
    });

    [Theory]
    [InlineData("Desktop")]
    [InlineData("Downloads")]
    [InlineData("Pictures")]
    [InlineData("Documents")]
    public void DesktopObjectiveVisionTests_OnlyNamedRootIsGranted(string alias)
    {
        using var fixture = new TerminalFixtureScope();
        var root = UserFolderScope.FromInstruction("List files in " + alias, name =>
        {
            Assert.Equal(alias, name);
            return fixture.WorkspaceRoot;
        })!;
        Assert.Equal(root.Root, root.Resolve(alias, true));
        Assert.Throws<RejectedRequest>(() => root.Resolve(alias + "/../escape"));
        Assert.Throws<RejectedRequest>(() => root.Resolve(alias + "/.ssh/id_rsa"));
        Assert.Throws<RejectedRequest>(() => root.Resolve(@"C:\Windows\system32"));
        Assert.Throws<RejectedRequest>(() => root.Resolve(@"C:\Program Files\file.txt"));
    }

    [Fact]
    public void GeneralApplicationLaunchTests_ChromeProfileUsesOnlyAnUnambiguousSafeDirectory()
    {
        using var fixture = new TerminalFixtureScope();
        string path = Path.Combine(fixture.WorkspaceRoot, "Local State");
        Assert.Equal("perplexity", ChromeProfiles.RequestedName("open chrome and then select perplexity account and then search gemini"));
        File.WriteAllText(path, """{"profile":{"last_used":"Default","last_active_profiles":["Profile 3"],"info_cache":{"Profile 3":{"name":"Perplexity"}}}}""");
        var profile = ChromeProfiles.Read("perplexity", path);
        Assert.Equal("Profile 3", profile.Directory);
        Assert.True(profile.Active);
        File.WriteAllText(path, """{"profile":{"last_used":"Default","info_cache":{"Default":{"name":"Perplexity"},"Profile 3":{"name":"Perplexity"}}}}""");
        Assert.Null(ChromeProfiles.Read("Perplexity", path).Directory);
        File.WriteAllText(path, """{"profile":{"info_cache":{"../Profile 7":{"name":"Perplexity"}}}}""");
        Assert.Null(ChromeProfiles.Read("Perplexity", path).Directory);
        Assert.False(ChromeProfiles.ValidDirectory("Default --other"));
        Assert.False(profile.MatchesCard("Other Perplexity profile"));
    }

    [Fact]
    public Task DesktopObjectiveVisionTests_PerplexityPickerThenGeminiVerifiesWithoutProfileInTitle() => OnDesktop(async () =>
    {
        using var fixture = new TerminalFixtureScope();
        var app = InstallObjectiveFixture(fixture, "chrome-fixture", "Google Chrome fixture", "desktop-chrome");
        string chrome = Path.Combine(Path.GetDirectoryName(app.ExecutablePath)!, "chrome.exe");
        File.Copy(app.ExecutablePath, chrome);
        app = app with { ExecutablePath = chrome };
        string target = "";
        int turn = 0;
        Exception? error = null;
        nint hwnd = 0;
        AgentReply ObservePicker(AgentRequest request)
        {
            var launch = LastData(request);
            target = launch.GetProperty("target").GetString()!;
            hwnd = new nint(launch.GetProperty("windowHandle").GetInt64());
            Assert.True(TopmostFixture(hwnd, -1, 0, 0, 0, 0, 0x13));
            return ActionReply("desktop.capture_screen", new { }, turn);
        }

        AgentReply ClickProfile(AgentRequest request)
        {
            var image = Assert.IsType<ApprovedAgentImage>(request.Image);
            var data = LastData(request);
            int imageWidth = data.GetProperty("imageWidth").GetInt32();
            int imageHeight = data.GetProperty("imageHeight").GetInt32();
            var button = AutomationElement.FromHandle(hwnd).FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, "Perplexity profile"));
            var rect = button.Current.BoundingRectangle;
            var monitor = data.GetProperty("monitor");
            int left = monitor.GetProperty("left").GetInt32(), top = monitor.GetProperty("top").GetInt32();
            int imageX = (int)((rect.Left + rect.Width / 2 - left) * imageWidth / (monitor.GetProperty("right").GetInt32() - left));
            int imageY = (int)((rect.Top + rect.Height / 2 - top) * imageHeight / (monitor.GetProperty("bottom").GetInt32() - top));
            return ActionReply("desktop.click", new { obs = image.ObservationId, imageWidth, imageHeight, imageX, imageY }, turn);
        }
        var provider = new AgentFixture((request, _) => FixtureReply(() => ++turn switch
        {
            1 => ActionReply("application.launch", new { appId = app.Id }, turn),
            2 => ObservePicker(request),
            3 => ClickProfile(request),
            4 => ActionReply("window.observe", new { target }, turn),
            5 => ActionReply("window.invoke", new { element = Control(LastData(request), "Search gemini", "Button") }, turn),
            6 => ActionReply("window.observe", new { target }, turn),
            7 => ActionReply("desktop.verify", new { checks = new object[] {
                new { kind = "chromeProfile", reference = target, expected = "Perplexity" },
                new { kind = "controlState", reference = Control(LastData(request), "Search results for Gemini"), expected = "name=Search results for Gemini" }
            } }, turn),
            _ => new AgentReply("Opened Gemini. I couldn't independently confirm the active Chrome profile after it opened.", [])
        }, ex => error = ex));
        await using var vm = ObjectiveFixtureWorkspace(new ApplicationCatalog([app]), provider, true, fixture.WorkspaceRoot);
        vm.Input = "open chrome and then select perplexity account and then search gemini";
        await RunObjectiveFixture(vm);
        Assert.True(error == null, error + "\n" + WindowRunSummary(vm));
        Assert.True(vm.Inspected!.ObjectiveStatus == ObjectiveState.Completed, WindowRunSummary(vm));
        Assert.Equal("Opened Gemini.", Assert.Single(vm.SelectedThread.Messages, m => m.IsAssistant).DisplayText);
        // Wait for the fixture image to be unmapped before deleting its private directory.
        Assert.NotEqual(0u, NativeForegroundTestWindowThread(hwnd, out uint pid));
        using var process = System.Diagnostics.Process.GetProcessById((int)pid);
        Assert.Equal(chrome, process.MainModule?.FileName, ignoreCase: true);
        Assert.True(process.CloseMainWindow());
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }, timeoutSeconds: 55);
}
