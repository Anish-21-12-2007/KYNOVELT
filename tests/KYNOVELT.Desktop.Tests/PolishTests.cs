using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Tools;
using Xunit.Abstractions;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public Task PolishTestsOwnerPreferenceAndNamesPersistWithoutRestoringFullAccess() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        await using (var vm = new WorkspaceViewModel(ui, store: fixture.Open()))
        {
            Assert.False(vm.SetOwnerOverride(true, () => false));
            Assert.False(vm.OwnerOverride);
            Assert.True(vm.SetOwnerOverride(true, () => true));
            Assert.Equal("Full · Owner", vm.ComposerPermissionLabel);
            vm.VoiceVocabulary = "Alecks -> Alex";
        }
        await using var restored = new WorkspaceViewModel(ui, store: fixture.Open());
        Assert.True(restored.OwnerOverride);
        Assert.Equal("Ask", restored.ComposerPermissionLabel);
        Assert.Equal("Alecks -> Alex", restored.VoiceVocabulary);
    });
}

public sealed class PolishTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("desktop.close_window")]
    [InlineData("window.invoke")]
    [InlineData("fs.delete")]
    [InlineData("cli.run")]
    [InlineData("application.launch")]
    public void OwnerIsScopedToFullAndExistingGrants(string tool)
    {
        var owner = new UserAuthority([new ScopeGrant(tool, "fixture")]);
        var binding = new ActionBinding(Guid.NewGuid(), Guid.NewGuid(), tool, Risk.HighImpact, new("fixture", "test", "{}"));
        PolicyDecision Check(ActionBinding b) => owner.Policy.Evaluate(b, TimeSpan.FromMinutes(1)).Decision;
        owner.ChangeMode(PermissionMode.FullAccess);
        Assert.Equal(PolicyDecision.Review, Check(binding));
        owner.ChangeMode(PermissionMode.FullAccess, true);
        Assert.Equal(PolicyDecision.Permit, Check(binding));
        Assert.Equal(PolicyDecision.Deny, Check(binding with { Details = new("outside", "test", "{}") }));
        owner.ChangeMode(PermissionMode.AskMe, true);
        Assert.Equal(PolicyDecision.Review, Check(binding));
    }

    [Fact]
    public void DiscoverDesktopAndPackages()
    {
        var dir = Directory.CreateTempSubdirectory("KYNOVELT-shortcuts-");
        try
        {
            string exe = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic shortcut = shell.CreateShortcut(Path.Combine(dir.FullName, "LegionSpace.lnk"));
            shortcut.TargetPath = exe;
            shortcut.Save();
            File.WriteAllText(Path.Combine(dir.FullName, "Fixture.url"), "[InternetShortcut]\nURL=" + new Uri(exe).AbsoluteUri);
            var found = new Dictionary<string, string>();
            WindowsAppDiscovery.ReadShortcuts(found.Add, default, dir.FullName);
            Assert.Equal(exe, found["LegionSpace"], ignoreCase: true);
            Assert.Equal(exe, found["Fixture"], ignoreCase: true);
            var catalog = WindowsAppDiscovery.Discover(default, (add, _) => add("Fixture Legion Space", "Test.Fixture_123456789abcd!App"));
            Assert.Equal("Test.Fixture_123456789abcd!App", catalog.Find("fixturelegionspace")!.AppUserModelId);
        }
        finally { dir.Delete(true); }
    }

    private sealed class LaunchHost(string? directory, bool admin = false) : IApplicationWindowHandoff
    {
        public bool FullLaunchAccess => true;
        public bool ElevationRequested => admin;
        public bool Picker { get; private set; }
        public string? ChromeProfileDirectory(ApprovedApplicationEntry app) => directory;
        public void UseProfilePicker() => Picker = true;
        public void RequireLaunchAccess() { }
        public Task<ToolResult> LaunchAsync(ActionDetails details, ApprovedApplicationEntry app,
            Func<CancellationToken, Task<ApplicationActivation>> activate, CancellationToken cancellation) =>
            Task.FromResult(directory != null && !Picker
                ? new ToolResult(ExecutionStatus.Unverified, "Simulated launch failure")
                : new ToolResult(ExecutionStatus.Verified, "Picker") { RefreshMonitor = true });
    }

    [Fact]
    public async Task ChromeNameAndDirectArgumentThenPickerFallback()
    {
        var dir = Directory.CreateTempSubdirectory("KYNOVELT-profile-");
        try
        {
            string state = Path.Combine(dir.FullName, "Local State");
            File.WriteAllText(state, """{"profile":{"info_cache":{"Profile 7":{"name":"Personal","gaia_name":"Uppala Anish"}}}}""");
            Assert.Equal("Uppala Anish", ChromeProfiles.RequestedName("Open Chrome and select Uppala Anish account"));
            Assert.Equal("Profile 7", ChromeProfiles.Read("uppala", state).Directory);
            Assert.Null(ChromeProfiles.Read("missing", state).Directory);
            string exe = Path.Combine(dir.FullName, "chrome.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), exe);
            var pinned = CommandCatalog.PinExecutable(exe);
            var app = new ApprovedApplicationEntry("chrome", "Google Chrome", exe, pinned.Sha256, false, "Fixture", true);
            const string arg = "--profile-directory=Profile 7";
            var bound = ChromeProfiles.BindArgument(app, "Profile 7");
            Assert.Equal(arg, Assert.Single(ApplicationCatalog.ValidateApplicationArguments(bound, [arg])));
            Assert.Throws<RejectedRequest>(() => ApplicationCatalog.ValidateApplicationArguments(bound, ["--profile-directory=Default"]));
            using var registry = new ProcessSessionRegistry();
            foreach (var name in new[] { "Uppala Anish", "missing" })
            {
                var host = new LaunchHost(ChromeProfiles.Read(name, state).Directory);
                var tool = TerminalTool.Register(registry, CommandCatalog.CreateDefault(), new([app]), "cli", "apps", null,
                    windowHandoff: host).Resolve("application.launch");
                var details = tool.Validate("""{"appId":"chrome"}""");
                Assert.Equal(name != "missing", details.Payload.Contains(arg));
                if (name != "missing")
                {
                    details = tool.Validate(JsonSerializer.Serialize(new { appId = "chrome", arguments = new[] { "--profile-directory=\"Profile 7\"" } }));
                    Assert.Contains(arg, details.Payload);
                }
                var result = await tool.ExecuteAsync(details, new(new(Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1), default));
                Assert.Equal(name != "missing", host.Picker);
                Assert.True(result.RefreshMonitor);
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void AdministratorLaunchUsesWindowsConsentWithoutLaunchingDuringTest()
    {
        string exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var pinned = CommandCatalog.PinExecutable(exe);
        var info = WindowsElevation.StartInfo(pinned, [], Path.GetDirectoryName(exe)!);
        Assert.True(info.UseShellExecute);
        Assert.False(DesktopTarget.AllowsIntegrity(0x3000, false));
        Assert.True(DesktopTarget.AllowsIntegrity(0x3000, true));
        Assert.False(DesktopTarget.AllowsIntegrity(0x4000, true));
        Assert.Equal("runas", info.Verb);
        var app = new ApprovedApplicationEntry("ps", "Windows PowerShell", exe, pinned.Sha256, false, "Windows System32", true, Kind: ApplicationKind.Console);
        using var registry = new ProcessSessionRegistry();
        var tool = TerminalTool.Register(registry, CommandCatalog.CreateDefault(), new([app]), "cli", "apps", null,
            windowHandoff: new LaunchHost(null, true)).Resolve("application.launch");
        Assert.True(WindowsElevation.RequestedFor("Open PowerShell as Administrator and launch Chrome", app));
        Assert.False(WindowsElevation.RequestedFor("Open PowerShell and launch Chrome as Administrator", app));
        Assert.Contains("administrator", tool.Validate("""{"appId":"PowerShell","elevated":true}""").ReviewPreview);
    }

    [Fact]
    public void EightCapturesKeepOneApprovedFrameAndPruneOldBytes()
    {
        const int width = 1280, height = 720;
        byte[] pixels = new byte[width * height * 3];
        var random = new Random(12);
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)((i / (width * 3) % 180) + (i % 10 == 0 ? random.Next(8) : 0));
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, width * 3);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var bytes = new MemoryStream();
        encoder.Save(bytes);
        var png = new AgentPng(bytes.ToArray());
        var route = new ImageRoute(Guid.NewGuid(), "openai", "gpt-6-luna", "https://example.invalid");
        var schema = new ToolSchema("desktop.capture_screen", "desktop_capture_screen", "capture", "{}");
        var exchanges = Enumerable.Range(1, 8).Select(i =>
        {
            var reply = new AgentReply("", [new(i.ToString(), schema.Name, "{}")], JsonSerializer.SerializeToElement(Array.Empty<object>()));
            var result = new ToolResult(ExecutionStatus.Verified, "image", ModelData: "data:image/png;base64," + png.Encode());
            return new AgentExchange(reply, [ToolFeedback.From(result, schema)]);
        }).ToArray();
        var request = new AgentRequest("check", [], [], exchanges, 512000, 4096) { TaskId = Guid.NewGuid() };
        var image = new ApprovedAgentImage(png, Guid.NewGuid(), request.TaskId, route, ApprovedAgentImage.Digest(request),
            DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System, true) { TransportEncoder = VisionImageEncoder.EncodeForTransport };
        request = request with { Image = image };
        string jpeg = image.ConsumeForTransport(route, request);
        var body = JsonSerializer.SerializeToElement(ResponsesProvider.BuildPayload("gpt-6-luna", request, false, true, jpeg));
        HttpProvider.VerifyImageAttachment(body, ApiProtocol.Responses, jpeg);
        Assert.Single(body.GetRawText().Split("data:image/jpeg;base64,").Skip(1));
        Assert.DoesNotContain("iVBOR", body.GetRawText());
        Assert.Contains("Earlier screen capture omitted", body.GetRawText());
        output.WriteLine($"Synthetic 1280x720 source PNG {png.ByteCount}, JPEG {Convert.FromBase64String(jpeg).Length}, base64 {png.Encode().Length} to {jpeg.Length}, wire body {body.GetRawText().Length} bytes");
    }
}
