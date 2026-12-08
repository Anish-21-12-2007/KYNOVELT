using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using System.Xml.Linq;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public sealed class ComputerUseCapabilitiesTests
{
    private static Task OnDesktop(Func<Task> test, int timeoutSeconds = 20)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
            ui.BeginInvoke(new Action(async () =>
            {
                try { await test(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { ui.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
    }

    [Fact]
    public void DesktopOperationsCapabilityGatingEnforcesViewOnlyAndGranularToggles()
    {
        var worker = new GraphicalWorker();

        // 1. Default full capabilities without enrolled windows registers the 4 safe base tools.
        var fullOps = new DesktopOperations([], worker, "https://api.openai.com/v1/responses", _ => false);
        Assert.Equal(["window.list", "window.observe", "window.focus", "window.set_state"],
            fullOps.Register().Declarations.Select(d => d.Name).ToArray());

        // 2. ViewOnly=true registers ONLY window.list and window.observe and rejects mutating tools.
        var viewOnlyCaps = new ComputerUseCapabilities(TakeControl: true, AllowClick: true, AllowType: true, AllowScroll: true, ViewOnly: true);
        var viewOnlyOps = new DesktopOperations([], worker, "https://api.openai.com/v1/responses", _ => false, capabilities: viewOnlyCaps);
        var viewOnlyRegistry = viewOnlyOps.Register();
        Assert.Equal(["window.list", "window.observe"], viewOnlyRegistry.Declarations.Select(d => d.Name).ToArray());
        Assert.False(viewOnlyOps.IsToolAllowed("window.focus"));
        Assert.False(viewOnlyOps.IsToolAllowed("window.invoke"));
        Assert.False(viewOnlyOps.IsToolAllowed("window.enter_text"));
        Assert.False(viewOnlyOps.IsToolAllowed("window.set_state"));
        Assert.False(viewOnlyOps.IsToolAllowed("window.click"));
        Assert.False(viewOnlyOps.IsToolAllowed("window.drag_select"));
        Assert.False(viewOnlyOps.IsToolAllowed("window.navigate_text"));
        Assert.Throws<RejectedRequest>(() => viewOnlyRegistry.Resolve("window.set_state"));
        Assert.Throws<RejectedRequest>(() => viewOnlyRegistry.Resolve("window.focus"));

        // 3. TakeControl=false registers ONLY window.list and window.observe.
        var noControlCaps = new ComputerUseCapabilities(TakeControl: false, AllowClick: true, AllowType: true, AllowScroll: true, ViewOnly: false);
        var noControlOps = new DesktopOperations([], worker, "https://api.openai.com/v1/responses", _ => false, capabilities: noControlCaps);
        Assert.Equal(["window.list", "window.observe"],
            noControlOps.Register().Declarations.Select(d => d.Name).ToArray());
        Assert.False(noControlOps.IsToolAllowed("window.invoke"));
        Assert.False(noControlOps.IsToolAllowed("window.enter_text"));
        Assert.False(noControlOps.IsToolAllowed("window.set_state"));

        // 4. Granular capability checks: AllowClick=false, AllowType=false, AllowScroll=false.
        var noClickOps = new DesktopOperations([], worker, "https://api.openai.com/v1/responses", _ => false,
            capabilities: new ComputerUseCapabilities(AllowClick: false));
        Assert.False(noClickOps.IsToolAllowed("window.click"));
        Assert.True(noClickOps.IsToolAllowed("window.set_state"));

        var noTypeOps = new DesktopOperations([], worker, "https://api.openai.com/v1/responses", _ => false,
            capabilities: new ComputerUseCapabilities(AllowType: false));
        Assert.False(noTypeOps.IsToolAllowed("window.enter_text"));
        Assert.False(noTypeOps.IsToolAllowed("window.navigate_text"));

        var noScrollOps = new DesktopOperations([], worker, "https://api.openai.com/v1/responses", _ => false,
            capabilities: new ComputerUseCapabilities(AllowScroll: false));
        Assert.False(noScrollOps.Capabilities.CanScroll);
        Assert.True(noScrollOps.IsToolAllowed("window.set_state"));
    }

    [Fact]
    public void DesktopCoordinateToolsCapabilityGatingFiltersDeclarationsAndPointerOperations()
    {
        // No windows -> empty declarations even with full capabilities.
        Assert.Empty(DesktopCoordinateTools.BuildDeclarations(0, ComputerUseCapabilities.Full));

        // Full capabilities -> screen.observe, pointer.act, keyboard.act.
        Assert.Equal(["screen.observe", "pointer.act", "keyboard.act"],
            DesktopCoordinateTools.BuildDeclarations(1, ComputerUseCapabilities.Full).Select(d => d.Name).ToArray());

        // ViewOnly or TakeControl=false -> ONLY screen.observe.
        Assert.Equal(["screen.observe"],
            DesktopCoordinateTools.BuildDeclarations(1, new ComputerUseCapabilities(ViewOnly: true)).Select(d => d.Name).ToArray());
        Assert.Equal(["screen.observe"],
            DesktopCoordinateTools.BuildDeclarations(1, new ComputerUseCapabilities(TakeControl: false)).Select(d => d.Name).ToArray());

        // AllowClick=false with AllowScroll=true -> pointer.act stays for scroll, but click/doubleClick/drag are blocked.
        var noClickCaps = new ComputerUseCapabilities(AllowClick: false, AllowScroll: true, AllowType: true);
        Assert.Equal(["screen.observe", "pointer.act", "keyboard.act"],
            DesktopCoordinateTools.BuildDeclarations(1, noClickCaps).Select(d => d.Name).ToArray());
        Assert.False(DesktopCoordinateTools.IsPointerOpAllowed("click", noClickCaps));
        Assert.False(DesktopCoordinateTools.IsPointerOpAllowed("doubleClick", noClickCaps));
        Assert.False(DesktopCoordinateTools.IsPointerOpAllowed("drag", noClickCaps));
        Assert.True(DesktopCoordinateTools.IsPointerOpAllowed("scroll", noClickCaps));

        // AllowScroll=false with AllowClick=true -> pointer.act stays for clicks/drags, but scroll is blocked.
        var noScrollCaps = new ComputerUseCapabilities(AllowClick: true, AllowScroll: false, AllowType: true);
        Assert.True(DesktopCoordinateTools.IsPointerOpAllowed("click", noScrollCaps));
        Assert.True(DesktopCoordinateTools.IsPointerOpAllowed("doubleClick", noScrollCaps));
        Assert.True(DesktopCoordinateTools.IsPointerOpAllowed("drag", noScrollCaps));
        Assert.False(DesktopCoordinateTools.IsPointerOpAllowed("scroll", noScrollCaps));

        // AllowClick=false AND AllowScroll=false -> pointer.act is omitted entirely.
        var noPointerCaps = new ComputerUseCapabilities(AllowClick: false, AllowScroll: false, AllowType: true);
        Assert.Equal(["screen.observe", "keyboard.act"],
            DesktopCoordinateTools.BuildDeclarations(1, noPointerCaps).Select(d => d.Name).ToArray());

        // AllowType=false -> keyboard.act is omitted entirely.
        var noTypeCaps = new ComputerUseCapabilities(AllowClick: true, AllowScroll: true, AllowType: false);
        Assert.Equal(["screen.observe", "pointer.act"],
            DesktopCoordinateTools.BuildDeclarations(1, noTypeCaps).Select(d => d.Name).ToArray());
    }

    [Fact]
    public void RangeValuePatternHelpersFormatParseAndMatchWithinTolerance()
    {
        Assert.Equal("50 (0..100)", DesktopTarget.FormatRangeState(50, 0, 100));
        Assert.Equal("-2.5 (-10..10)", DesktopTarget.FormatRangeState(-2.5, -10, 10));

        Assert.True(DesktopTarget.TryParseRangeState("50 (0..100)", out double val, out double min, out double max));
        Assert.Equal(50, val);
        Assert.Equal(0, min);
        Assert.Equal(100, max);

        Assert.True(DesktopTarget.TryParseRangeState("-2.5 (-10..10)", out val, out min, out max));
        Assert.Equal(-2.5, val);
        Assert.Equal(-10, min);
        Assert.Equal(10, max);

        Assert.False(DesktopTarget.TryParseRangeState("On", out _, out _, out _));
        Assert.False(DesktopTarget.TryParseRangeState("50", out _, out _, out _));
        Assert.False(DesktopTarget.TryParseRangeState("10 (10..10)", out _, out _, out _));
        Assert.False(DesktopTarget.TryParseRangeState("", out _, out _, out _));

        Assert.True(DesktopTarget.TryParseRangeInput("0", out _));
        Assert.True(DesktopTarget.TryParseRangeInput("-12.75", out _));
        Assert.False(DesktopTarget.TryParseRangeInput("", out _));
        Assert.False(DesktopTarget.TryParseRangeInput(" 50", out _));
        Assert.False(DesktopTarget.TryParseRangeInput("NaN", out _));
        Assert.False(DesktopTarget.TryParseRangeInput("Infinity", out _));
        Assert.False(DesktopTarget.TryParseRangeInput("abc", out _));
        Assert.False(DesktopTarget.TryParseRangeInput(new string('1', 25), out _));

        Assert.True(DesktopTarget.RangeValuesMatch(50.0, 50.0 + 1e-8));
        Assert.False(DesktopTarget.RangeValuesMatch(50.0, 51.0));

        var desk = new DesktopOperations([], new GraphicalWorker(), "https://api.openai.com/v1/responses", _ => false);
        var setStateSchema = desk.Register().Declarations.Single(d => d.Name == "window.set_state");
        Assert.Contains("numeric range value", setStateSchema.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void AutomationIdSanitizationIncludesUsefulInteractiveIdsAndDropsSecretsOrNoise()
    {
        static bool SecretFilter(string s) => s.Contains("secret-token", StringComparison.OrdinalIgnoreCase);

        var unlabeledButton = new DesktopTarget.Node("1.2", "1", "Button", "", "", "0,0,40,20", "invoke", true, AutomationId: "btnSubmit");
        Assert.Equal("btnSubmit", DesktopOperations.SanitizeControlAutomationId(unlabeledButton, SecretFilter));

        var noisySlider = new DesktopTarget.Node("1.3", "1", "Slider", "Volume", "50 (0..100)", "0,0,100,20", "range", true,
            AutomationId: "  Zoom\u200B\nSlider  ");
        Assert.Equal("ZoomSlider", DesktopOperations.SanitizeControlAutomationId(noisySlider, SecretFilter));

        var longIdNode = new DesktopTarget.Node("1.4", "1", "Edit", "", "Empty", "0,0,100,20", "text", true,
            AutomationId: new string('x', 80));
        Assert.Equal(64, DesktopOperations.SanitizeControlAutomationId(longIdNode, SecretFilter)!.Length);

        var secretIdNode = new DesktopTarget.Node("1.5", "1", "Button", "", "", "0,0,40,20", "invoke", true,
            AutomationId: "my-secret-token-id");
        Assert.Null(DesktopOperations.SanitizeControlAutomationId(secretIdNode, SecretFilter));

        var apiKeyIdNode = new DesktopTarget.Node("1.6", "1", "Button", "", "", "0,0,40,20", "invoke", true,
            AutomationId: "sk-proj-1234567890abcdef1234567890");
        Assert.Null(DesktopOperations.SanitizeControlAutomationId(apiKeyIdNode, SecretFilter));

        var redundantLabelNode = new DesktopTarget.Node("1.7", "1", "Button", "Save", "", "0,0,40,20", "invoke", true,
            AutomationId: "Save");
        Assert.Null(DesktopOperations.SanitizeControlAutomationId(redundantLabelNode, SecretFilter));

        var nonInteractiveText = new DesktopTarget.Node("1.8", "1", "Text", "Status", "", "0,0,40,20", "", true,
            AutomationId: "StatusTextBlock");
        Assert.Null(DesktopOperations.SanitizeControlAutomationId(nonInteractiveText, SecretFilter));
    }

    [Fact]
    public Task WorkspaceViewModelTracksCapabilitiesAndUpdatesLocalScreenPreviewWithoutUploading() => OnDesktop(async () =>
    {
        using var local = new LocalStoreTests.Fixture();
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: local.Open());

        Assert.True(vm.CurrentComputerUseCapabilities.CanMutate);
        Assert.True(vm.CurrentComputerUseCapabilities.CanClick);
        Assert.True(vm.CurrentComputerUseCapabilities.CanType);
        Assert.True(vm.CurrentComputerUseCapabilities.CanScroll);

        vm.AllowPointerClick = false;
        vm.AllowScroll = false;
        Assert.False(vm.CurrentComputerUseCapabilities.CanClick);
        Assert.False(vm.CurrentComputerUseCapabilities.CanScroll);
        Assert.True(vm.CurrentComputerUseCapabilities.CanType);

        vm.ViewOnlyMode = true;
        Assert.False(vm.AllowTakeControl);
        Assert.False(vm.CurrentComputerUseCapabilities.CanMutate);
        Assert.True(vm.CurrentComputerUseCapabilities.ViewOnly);
        Assert.Equal("View Only", vm.CapabilityBadgeLabel);

        var uiWindow = new UiWindow(100, 200, DateTime.UtcNow, @"C:\Windows\System32\notepad.exe", "HASH", "Notepad", "Notepad", 96, "0,0,100,100", "DISPLAY1", true);
        var geom = new UiCaptureGeometry(uiWindow, 0, 0, 8, 8, 99, 0, 0, 1920, 1080);
        byte[] bgra = new byte[8 * 8 * 4];
        Array.Fill(bgra, (byte)255);
        var (png, _, _) = VisionImageEncoder.EncodeMaskedPixelsOnly(new UiPixels(8, 8, 96, bgra, geom), 1, default);

        vm.UpdateLocalScreenPreview(png, "Notepad · 8×8 (client 8×8 @ 96 DPI)");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Assert.NotNull(vm.DesktopPreview);
        Assert.NotNull(vm.MiniPreviewImage);
        Assert.True(vm.HasMiniPreview);
        Assert.Equal("Notepad · 8×8 (client 8×8 @ 96 DPI)", vm.ActiveTargetPointerText);
        Assert.Contains("Local frame", vm.WindowNotice, StringComparison.Ordinal);

        vm.RevokeDesktopAccess();
        Assert.Null(vm.DesktopPreview);
        Assert.Equal("No target lock", vm.ActiveTargetPointerText);
    });

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "KYNOVELT.slnx")))
            dir = Directory.GetParent(dir)?.FullName;
        return dir ?? throw new DirectoryNotFoundException("Could not locate repository root containing KYNOVELT.slnx.");
    }

    [Fact]
    public void GraphicalViewXamlPreservesAutomationNamesAndBindsCapabilityPills()
    {
        string xamlPath = Path.Combine(FindRepoRoot(), "src", "KYNOVELT.Desktop", "GraphicalView.xaml");
        var doc = XDocument.Load(xamlPath);
        string raw = File.ReadAllText(xamlPath);

        string[] requiredAutomationNames =
        [
            "Eligible desktop windows",
            "Graphical access status",
            "Practice window identity",
            "Local masked window preview",
            "Authorized accessibility tree",
            "Local practice window preview",
            "Vision provider and destination",
            "Vision status",
            "Visual response",
            "Computer Use command composer",
            "Take Control capability pill",
            "Click capability pill",
            "Type capability pill",
            "Scroll capability pill",
            "View Only capability pill"
        ];

        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var names = doc.Descendants()
            .Select(e => (string?)e.Attribute("AutomationProperties.Name"))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToHashSet(StringComparer.Ordinal);

        foreach (string required in requiredAutomationNames)
            Assert.Contains(required, names);

        Assert.Contains(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == "GraphicalScroll" &&
            (string?)e.Attribute("HorizontalScrollBarVisibility") == "Disabled");
        Assert.Contains(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == "GraphicalTree");

        // Dynamic capability bindings across checkboxes, badge, and Action Capability Bar pills
        Assert.Contains("Binding AllowTakeControl", raw, StringComparison.Ordinal);
        Assert.Contains("Binding AllowPointerClick", raw, StringComparison.Ordinal);
        Assert.Contains("Binding AllowKeyboardType", raw, StringComparison.Ordinal);
        Assert.Contains("Binding AllowScroll", raw, StringComparison.Ordinal);
        Assert.Contains("Binding ViewOnlyMode", raw, StringComparison.Ordinal);
        Assert.Contains("Binding CapabilityBadgeLabel", raw, StringComparison.Ordinal);
        Assert.Contains("Binding ActiveTargetPointerText", raw, StringComparison.Ordinal);
    }
}
