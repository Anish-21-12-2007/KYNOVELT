using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using System.Xml.Linq;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Theory]
    [InlineData("Windows Security", true)]
    [InlineData("Online banking", true)]
    [InlineData("Two-factor authentication", true)]
    [InlineData("Delete account", true)]
    [InlineData("Run as administrator", true)]
    [InlineData("Search or enter web address", false)]
    [InlineData("Perplexity", false)]
    public void FullAccessPermissionDistinguishesOrdinaryAndProtectedControls(string label, bool needsReview)
    {
        const string tool = "pointer.act";
        const string scope = "window://test";
        var authority = new UserAuthority([new ScopeGrant(tool, scope)]);
        authority.ChangeMode(PermissionMode.FullAccess);
        Assert.Equal(needsReview, InteractiveActionSafety.IsImpactfulControl(label));
        var binding = new ActionBinding(Guid.NewGuid(), Guid.NewGuid(), tool,
            needsReview ? Risk.HighImpact : Risk.Sensitive, new ActionDetails(scope, label, "{}"));
        var request = authority.Policy.Evaluate(binding, TimeSpan.FromMinutes(1));
        Assert.Equal(needsReview ? PolicyDecision.Review : PolicyDecision.Permit, request.Decision);
        Assert.Equal(!needsReview, authority.Policy.Consume(request, binding, null));
    }

    [Fact]
    public void FullAccessPermissionStillRequiresWorkspaceBoundariesAndRecoveryReview()
    {
        var root = Directory.CreateTempSubdirectory("Kynovelt-Permission-");
        try
        {
            var scope = AuthorizedWorkspace.Open(root.FullName, writable: true);
            var tools = FilesystemTool.Register(scope, approvedReadDestination: "https://example.test/v1/responses",
                allowRoutineContentSharing: true);
            var read = tools.Resolve("file.read");
            Assert.Equal(Risk.Sensitive, read.Risk);
            Assert.Throws<RejectedRequest>(() => read.Validate("""{"path":"..\\System32\\config\\SAM"}"""));
            Assert.Throws<RejectedRequest>(() => tools.Resolve("directory.trash"));
            var authority = new UserAuthority([new ScopeGrant("directory.trash", scope.Root)]);
            authority.ChangeMode(PermissionMode.FullAccess);
            var removal = new ActionBinding(Guid.NewGuid(), Guid.NewGuid(), "directory.trash", Risk.HighImpact,
                new ActionDetails(scope.Root, root.FullName, "{}"));
            Assert.Equal(PolicyDecision.Review, authority.Policy.Evaluate(removal, TimeSpan.FromMinutes(1)).Decision);
        }
        finally { root.Delete(); }
    }

    private static readonly string[] BlockedShellClasses =
    [
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "NotifyIconOverflowWindow"
    ];

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "KYNOVELT.slnx")))
            dir = Directory.GetParent(dir)?.FullName;
        return dir ?? throw new DirectoryNotFoundException("Could not locate repository root containing KYNOVELT.slnx.");
    }

    private static string WindowRunSummary(WorkspaceViewModel vm) =>
        vm.Inspected == null ? vm.Feedback : $"{vm.Inspected.State} {vm.Inspected.Detail} " +
            string.Join(" | ",vm.Inspected.Steps.Select(s => $"{s.Name} {s.State} {s.Detail}"));

    [Fact]
    public void DesktopManifestAndProjectDeclarePerMonitorV2DpiAwareness()
    {
        string root = FindRepoRoot();
        string manifestPath = Path.Combine(root, "src", "KYNOVELT.Desktop", "app.manifest");
        string csprojPath = Path.Combine(root, "src", "KYNOVELT.Desktop", "KYNOVELT.Desktop.csproj");
        Assert.True(File.Exists(manifestPath));
        Assert.True(File.Exists(csprojPath));

        var manifest = XDocument.Load(manifestPath);
        XNamespace smi2016 = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";
        XNamespace smi2005 = "http://schemas.microsoft.com/SMI/2005/WindowsSettings";
        Assert.Equal("PerMonitorV2", manifest.Descendants(smi2016 + "dpiAwareness").Single().Value.Trim());
        Assert.Equal("true/pm", manifest.Descendants(smi2005 + "dpiAware").Single().Value.Trim());

        var csproj = XDocument.Load(csprojPath);
        Assert.Equal("app.manifest", csproj.Descendants("ApplicationManifest").Single().Value.Trim());
    }

    [Theory]
    [InlineData(96u, 1200, 675, 1920, 1080, 100, 200)]
    [InlineData(144u, 1200, 675, 2880, 1620, -1920, -360)]
    [InlineData(192u, 1200, 800, 3840, 2160, -2560, -400)]
    public void FrameTransformRoundTripsWithinOnePixelAcrossDpiAndNegativeMonitorCoordinates(
        uint dpi, int imageWidth, int imageHeight, int clientWidth, int clientHeight, int clientScreenX, int clientScreenY)
    {
        var transform = new FrameTransform(
            imageWidth, imageHeight,
            clientWidth, clientHeight,
            clientScreenX, clientScreenY,
            dpi,
            MonitorHandle: 12345,
            MonitorLeft: Math.Min(0, clientScreenX),
            MonitorTop: Math.Min(0, clientScreenY),
            MonitorRight: Math.Max(1920, clientScreenX + clientWidth),
            MonitorBottom: Math.Max(1080, clientScreenY + clientHeight),
            Generation: 3);

        foreach (var (ix, iy) in new[] { (0, 0), (imageWidth / 2, imageHeight / 2), (imageWidth - 1, imageHeight - 1), (173, 419) })
        {
            Assert.True(transform.ContainsImagePoint(ix, iy));
            var (sx, sy) = transform.ImageToScreen(ix, iy);
            Assert.InRange(sx, clientScreenX, clientScreenX + clientWidth - 1);
            Assert.InRange(sy, clientScreenY, clientScreenY + clientHeight - 1);

            var (rx, ry) = transform.ScreenToImage(sx, sy);
            Assert.InRange(Math.Abs(rx - ix), 0, 1);
            Assert.InRange(Math.Abs(ry - iy), 0, 1);
        }

        Assert.False(transform.ContainsImagePoint(-1, 0));
        Assert.False(transform.ContainsImagePoint(imageWidth, 0));
        Assert.False(transform.ContainsImagePoint(0, imageHeight));
        Assert.Throws<RejectedRequest>(() => transform.ImageToScreen(-1, 10));
        Assert.Throws<RejectedRequest>(() => transform.ImageToClient(imageWidth, 10));
        Assert.Throws<RejectedRequest>(() => transform.ScreenToImage(clientScreenX - 1, clientScreenY));
        Assert.Throws<RejectedRequest>(() => transform.ScreenToImage(clientScreenX + clientWidth, clientScreenY));
    }

    [Theory]
    [InlineData(1920, 1080, 144)]
    [InlineData(3840, 2160, 192)]
    public void VisionImageEncoderScalesLargeRawFramesIntoBoundedAgentPngWithTransform(int rawWidth, int rawHeight, int dpi)
    {
        byte[] bgra = new byte[rawWidth * rawHeight * 4];
        for (int y = 0; y < rawHeight; y++)
        {
            int row = y * rawWidth * 4;
            for (int x = 0; x < rawWidth; x++)
            {
                int idx = row + x * 4;
                bgra[idx] = (byte)(x & 0xFF);
                bgra[idx + 1] = (byte)(y & 0xFF);
                bgra[idx + 2] = (byte)((x + y) & 0xFF);
                bgra[idx + 3] = 255;
            }
        }

        var uiWindow = new UiWindow(100, 200, DateTime.UtcNow, @"C:\Windows\System32\notepad.exe", "HASH", "Notepad", "Notepad", dpi, "0,0,100,100", "DISPLAY1", true);
        var geom = new UiCaptureGeometry(uiWindow, -1920, -240, rawWidth, rawHeight, 99, -1920, -400, 1920, 1760);
        var pixels = new UiPixels(rawWidth, rawHeight, dpi, bgra, geom);

        var (png, transform, hash) = VisionImageEncoder.EncodeMaskedPixelsOnly(pixels, generation: 9, default);
        Assert.NotEmpty(hash);
        Assert.InRange(png.Width, 1, VisionImageEncoder.MaxAgentImageWidth);
        Assert.InRange(png.Height, 1, VisionImageEncoder.MaxAgentImageHeight);
        Assert.InRange(png.ByteCount, 1, AgentPng.MaxBytes);

        // Aspect ratio preserved (within integer rounding of 1 px).
        double rawAspect = (double)rawWidth / rawHeight;
        double scaledAspect = (double)png.Width / png.Height;
        Assert.True(Math.Abs(rawAspect - scaledAspect) < 0.02, $"raw={rawAspect:F3}, scaled={scaledAspect:F3}");

        Assert.Equal(rawWidth, transform.ClientWidth);
        Assert.Equal(rawHeight, transform.ClientHeight);
        Assert.Equal(-1920, transform.ClientScreenX);
        Assert.Equal(-240, transform.ClientScreenY);
        Assert.Equal(9, transform.Generation);

        var (rx, ry) = transform.ScreenToImage(transform.ImageToScreen(png.Width / 2, png.Height / 2).ScreenX,
            transform.ImageToScreen(png.Width / 2, png.Height / 2).ScreenY);
        Assert.InRange(Math.Abs(rx - png.Width / 2), 0, 1);
        Assert.InRange(Math.Abs(ry - png.Height / 2), 0, 1);

        // Oversized > 3840x2160 still rejects cleanly.
        var tooWideGeom = geom with { Width = 3841, Height = 100 };
        var tooWidePixels = new UiPixels(3841, 100, dpi, new byte[3841 * 100 * 4], tooWideGeom);
        Assert.Throws<RejectedRequest>(() => VisionImageEncoder.EncodeMaskedPixelsOnly(tooWidePixels, 1, default));
    }

    [Fact]
    public void WorkWindowClampBoundsHandlesMultiMonitorAndNegativeCoordinates()
    {
        // Secondary monitor to the left of primary (-1920..-1 x -200..880)
        var clampedNeg = WorkWindow.ClampBounds(-2500, -500, 550, 260, -1920, -200, 0, 880);
        Assert.Equal((-1920, -200, 550, 260), clampedNeg);

        // Right/bottom overflow clamped inside negative monitor
        var clampedRight = WorkWindow.ClampBounds(200, 900, 550, 260, -1920, -200, 0, 880);
        Assert.Equal((-550, 620, 550, 260), clampedRight);

        // Oversized bar clamped to available monitor work area
        var clampedSize = WorkWindow.ClampBounds(100, 50, 1200, 900, 0, 0, 800, 600);
        Assert.Equal((0, 0, 800, 600), clampedSize);
    }

    [Theory]
    [InlineData(new[] { "Win" }, "R", false)]
    [InlineData(new[] { "LWin" }, "E", false)]
    [InlineData(new[] { "RWin" }, "D", false)]
    [InlineData(new[] { "Windows" }, "X", false)]
    [InlineData(new[] { "Meta" }, "Space", false)]
    [InlineData(new[] { "Super" }, "L", false)]
    [InlineData(new[] { "Alt" }, "F4", false)]
    [InlineData(new[] { "Menu" }, "Tab", false)]
    [InlineData(new[] { "Ctrl", "Alt" }, "Delete", false)]
    [InlineData(new[] { "Ctrl", "Shift" }, "Escape", false)]
    [InlineData(new[] { "Ctrl" }, "V", false)]
    [InlineData(new[] { "Ctrl" }, "C", false)]
    [InlineData(new[] { "Ctrl" }, "X", false)]
    [InlineData(new[] { "Ctrl" }, "Insert", false)]
    [InlineData(new[] { "Shift" }, "Insert", false)]
    [InlineData(new[] { "Ctrl" }, "S", false)]
    [InlineData(new[] { "Ctrl", "Shift" }, "V", false)]
    [InlineData(new[] { "Shift" }, "Delete", false)]
    [InlineData(new[] { "Ctrl" }, "O", false)]
    [InlineData(new[] { "Ctrl" }, "A", true)]
    [InlineData(new[] { "Ctrl", "Shift" }, "S", true)]
    [InlineData(new[] { "Ctrl", "Shift" }, "Z", true)]
    public void DesktopCoordinateInputBlocksDangerousSystemAndClipboardChords(string[] modifiers, string key, bool expected)
    {
        bool resolved = DesktopCoordinateInput.TryResolveShortcut(modifiers, key, out var modVks, out var keyVk, out _);
        Assert.Equal(expected, resolved);
        if (expected)
        {
            Assert.NotEmpty(modVks);
            Assert.NotEqual(0, keyVk);
        }
    }

    [Theory]
    [InlineData(true, "Calculator", "Button", "invoke", "num2Button", false, Risk.Sensitive)]
    [InlineData(false, "Calculator", "Button", "invoke", "num2Button", false, Risk.HighImpact)]
    [InlineData(true, "Paint", "Button", "invoke", "num2Button", false, Risk.HighImpact)]
    [InlineData(true, "Calculator", "Button", "invoke", "num2Button", true, Risk.HighImpact)]
    [InlineData(true, "Calculator", "Hyperlink", "invoke", "num2Button", false, Risk.HighImpact)]
    [InlineData(true, "Calculator", "Button", "invoke", "", false, Risk.HighImpact)]
    public void InvokeApprovalDependsOnEnrolledApplicationAndControlIdentity(bool builtIn, string app, string role,
        string pattern, string id, bool dialog, Risk expected)
    {
        var node = new DesktopTarget.Node("1", "0", role, "Continue", "", "", pattern, true, dialog, AutomationId: id);
        Assert.Equal(expected, DesktopOperations.InvokeRisk(builtIn, app, node));
    }

    [Fact]
    public void DesktopCoordinateInputNormalizesNegativeVirtualDesktopAndBlocksSinks()
    {
        // Virtual desktop spanning [-1920, -400] with size 3840 x 1480
        var topLeft = DesktopCoordinateInput.NormalizeVirtualDesktopPoint(-1920, -400, -1920, -400, 3840, 1480);
        Assert.InRange(topLeft.Dx, 0, 20);
        Assert.InRange(topLeft.Dy, 0, 50);

        var bottomRight = DesktopCoordinateInput.NormalizeVirtualDesktopPoint(1919, 1079, -1920, -400, 3840, 1480);
        Assert.InRange(bottomRight.Dx, 65500, 65535);
        Assert.InRange(bottomRight.Dy, 65450, 65535);

        Assert.Throws<RejectedRequest>(() => DesktopCoordinateInput.NormalizeVirtualDesktopPoint(-1921, 0, -1920, -400, 3840, 1480));
        Assert.Throws<RejectedRequest>(() => DesktopCoordinateInput.NormalizeVirtualDesktopPoint(1920, 0, -1920, -400, 3840, 1480));

        Assert.True(DesktopCoordinateInput.IsSimpleNavigationKey("Tab"));
        Assert.True(DesktopCoordinateInput.IsSimpleNavigationKey("Left"));
        Assert.False(DesktopCoordinateInput.IsSimpleNavigationKey("Enter"));
        Assert.False(DesktopCoordinateInput.IsSimpleNavigationKey("Delete"));

        var passwordNode = new DesktopTarget.Node("1.1", "1", "Edit", "Enter password", "Empty", "0,0,10,10", "text", true);
        var terminalNode = new DesktopTarget.Node("1.2", "1", "Pane", "Windows PowerShell", "", "0,0,10,10", "", true);
        var normalNode = new DesktopTarget.Node("1.3", "1", "Edit", "Search for", "Empty", "0,0,10,10", "text", true);
        Assert.True(DesktopCoordinateInput.IsBlockedSinkNode(passwordNode, _ => false));
        Assert.True(DesktopCoordinateInput.IsBlockedSinkNode(terminalNode, _ => false));
        Assert.False(DesktopCoordinateInput.IsBlockedSinkNode(normalNode, _ => false));
        Assert.True(DesktopCoordinateInput.IsBlockedSinkNode(normalNode, s => s.Contains("Search", StringComparison.Ordinal)));
    }

    private static NativeInputOwner CreateInputOwner(string application) => new(application);

    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint NativeForegroundTestWindowThread(nint window, out uint processId);

    private static async Task ConfirmTestForegroundAsync(NativeInputOwner owner, DesktopTarget target, CancellationToken token)
    {
        var reviewed = target.Require();
        if (target.IsCurrentForeground(reviewed))
        {
            await WaitForInputHandoffAsync(target, token);
            return;
        }

        nint ownerHandle = owner.Show();
        bool requestAccepted = RequestFixtureForeground(ownerHandle);
        bool transferRequested = false;
        var wait = Stopwatch.StartNew();
        do
        {
            token.ThrowIfCancellationRequested();
            if (!GraphicalWindows.NormalDesktop())
                Assert.Fail("The native input test requires an unlocked Windows Default desktop.");
            if (target.IsCurrentForeground(target.Require()))
            {
                owner.Close();
                await WaitForInputHandoffAsync(target, token);
                return;
            }
            if (!transferRequested && GetForegroundWindow() == ownerHandle)
            {
                transferRequested = true;
                try { await Task.Run(() => target.Focus([target], token), token); }
                catch (DesktopForegroundRequired) { }
            }

            await Task.Delay(100, token);
        } while (wait.Elapsed < TimeSpan.FromSeconds(20));

        var actual = GetForegroundWindow();
        uint foregroundPid = 0;
        if (actual != 0) NativeForegroundTestWindowThread(actual, out foregroundPid);
        Assert.Fail($"Could not activate the scratch {target.Identity.Application} window before observing it. " +
            $"Windows Default desktop: {GraphicalWindows.NormalDesktop()}. " +
            $"Prompt activation accepted: {requestAccepted}. Target transfer requested: {transferRequested}. Foreground PID: {foregroundPid}. " +
            $"Test PID: {Environment.ProcessId}. Target PID: {target.Identity.Pid}. " +
            "Bring the scratch window forward or click the KYNOVELT native input test prompt while the test is waiting.");
    }

    [Fact]
    public Task ReviewedImageCoordinateClickChangesARealWindowsFixtureCheckbox() => OnDesktop(async () =>
    {
        var inputOwner = CreateInputOwner("checkbox fixture");
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe");
        var start = new ProcessStartInfo(path) { UseShellExecute = false, ArgumentList = { "--checkbox-window" } };
        using var app = Process.Start(start)!;
        try
        {
            var candidate = await FindWindow(w => w.Pid == app.Id);
            using var target = DesktopTarget.Enroll(candidate, []);
            await InitialWindowSample(target);
            await WaitForSettledGeometry(target);
            using var focusDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(23));
            await ConfirmTestForegroundAsync(inputOwner, target, focusDeadline.Token);

            var worker = new GraphicalWorker();
            var desk = new DesktopOperations([target], worker, "synthetic provider", _ => false);
            var coordinates = new DesktopCoordinateTools([target], worker, desk, _ => false);
            var registry = new CompositeToolRegistry([desk.Register(), coordinates]);
            var authority = new UserAuthority(registry.Declarations.Select(d => new ScopeGrant(d.Name, desk.Scope)));
            using var task = new ExecutionTask(registry, authority.Policy, new ControlTestReview(authority, desk.Scope), ExecutionBudget.Default);
            Task<ToolResult> Dispatch(string id, string tool, object args) =>
                task.DispatchAsync(new ToolRequest(id, tool, JsonSerializer.Serialize(args)), default);

            var focused = await Dispatch("focus", "window.focus", new { target = target.Id });
            Assert.True(focused.Status == ExecutionStatus.Verified, focused.Message);
            var root = AutomationElement.FromHandle(candidate.Handle);
            var condition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox);
            var control = root.FindFirst(TreeScope.Descendants, condition);
            var toggle = (TogglePattern)control.GetCurrentPattern(TogglePattern.Pattern);
            ToggleState before = toggle.Current.ToggleState;
            var bounds = control.Current.BoundingRectangle;
            int x = (int)Math.Floor(bounds.Left + bounds.Width / 2);
            int y = (int)Math.Floor(bounds.Top + bounds.Height / 2);

            var screen = await Dispatch("image", "screen.observe", new { target = target.Id });
            for (int retry = 1; retry <= 2 && screen.Status != ExecutionStatus.Verified &&
                screen.Message == "Windows could not confirm this control is safe to capture."; retry++)
            {
                await Task.Delay(140, focusDeadline.Token);
                screen = await Dispatch($"refresh-{retry}", "screen.observe", new { target = target.Id });
            }
            Assert.True(screen.Status == ExecutionStatus.Verified, screen.Message);
            using var metadata = JsonDocument.Parse(screen.ModelData!);
            var observed = metadata.RootElement;
            var origin = observed.GetProperty("clientOrigin");
            var source = observed.GetProperty("originalSize");
            var scaled = observed.GetProperty("size");
            int frameX = (x - origin.GetProperty("x").GetInt32()) * scaled.GetProperty("width").GetInt32() / source.GetProperty("width").GetInt32();
            int frameY = (y - origin.GetProperty("y").GetInt32()) * scaled.GetProperty("height").GetInt32() / source.GetProperty("height").GetInt32();
            var click = await Dispatch("click", "pointer.act", new
            {
                target = target.Id,
                obs = observed.GetProperty("obs").GetGuid(),
                op = "click",
                at = new { x = frameX, y = frameY },
                space = "image"
            });
            try
            {
                Assert.True(click.Status == ExecutionStatus.Verified, click.Message);
                var after = (TogglePattern)root.FindFirst(TreeScope.Descendants, condition).GetCurrentPattern(TogglePattern.Pattern);
                Assert.Equal(before == ToggleState.On ? ToggleState.Off : ToggleState.On, after.Current.ToggleState);
            }
            finally { RestoreCheckbox(app, before == ToggleState.On); }
        }
        finally
        {
            inputOwner.Close();
            if (!app.HasExited) { app.CloseMainWindow(); if (!app.WaitForExit(2000)) app.Kill(); }
        }
    }, 45);

    [Fact]
    public Task ScreenObservePointerActAndKeyboardActValidateBoundsStalenessOcclusionAndRevokeOnRealWindow() => OnDesktop(async () =>
    {
        using var app = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        using var scope = KYNOVELT.Tools.Workspace.Create();
        try
        {
            var candidate = await FindWindow(w => w.Pid == app.Id);
            using var target = DesktopTarget.Enroll(candidate, []);
            await InitialWindowSample(target);
            await WaitForSettledGeometry(target);

            var worker = new GraphicalWorker();
            var desk = new DesktopOperations([target], worker, "https://api.openai.com/v1/responses",
                s => s.Contains("sk-secret-value", StringComparison.Ordinal), AuthorizedWorkspace.Open(scope.Root, true));
            var coordTools = new DesktopCoordinateTools([target], worker, desk, s => s.Contains("sk-secret-value", StringComparison.Ordinal),
                AuthorizedWorkspace.Open(scope.Root, true));
            var registry = new CompositeToolRegistry([desk.Register(), coordTools]);
            var authority = new UserAuthority(registry.Declarations.Select(d => new ScopeGrant(d.Name, desk.Scope)));
            using var task = new ExecutionTask(registry, authority.Policy, new ControlTestReview(authority, desk.Scope), ExecutionBudget.Default);

            // 1. screen.observe returns local metadata only (zero pixel upload).
            var screenResult = await task.DispatchAsync(new ToolRequest("scr-1", "screen.observe",
                JsonSerializer.Serialize(new { target = target.Id })), default);
            Assert.Equal(ExecutionStatus.Verified, screenResult.Status);
            Assert.DoesNotContain("iVBORw0KGgo", screenResult.ModelData!, StringComparison.Ordinal);
            using var scrDoc = JsonDocument.Parse(screenResult.ModelData!);
            var scrRoot = scrDoc.RootElement;
            string obsId = scrRoot.GetProperty("obs").GetString()!;
            Assert.True(Guid.TryParse(obsId, out _));
            Assert.NotEmpty(scrRoot.GetProperty("frame").GetString()!);
            Assert.True(scrRoot.GetProperty("generation").GetInt64() >= 1);
            int imgW = scrRoot.GetProperty("size").GetProperty("width").GetInt32();
            int imgH = scrRoot.GetProperty("size").GetProperty("height").GetInt32();
            Assert.InRange(imgW, 1, VisionImageEncoder.MaxAgentImageWidth);
            Assert.InRange(imgH, 1, VisionImageEncoder.MaxAgentImageHeight);
            Assert.True(scrRoot.GetProperty("dpi").GetInt32() >= 96);

            var pointerTool = coordTools.Resolve("pointer.act");
            var keyboardTool = coordTools.Resolve("keyboard.act");

            // 2. pointer.act strict argument validation (to/delta/bounds/obs).
            Assert.Throws<RejectedRequest>(() => pointerTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "click", at = new { x = 10, y = 10 }, to = new { x = 20, y = 20 }
            })));
            Assert.Throws<RejectedRequest>(() => pointerTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "drag", at = new { x = 10, y = 10 }
            })));
            Assert.Throws<RejectedRequest>(() => pointerTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "click", at = new { x = 10, y = 10 }, delta = 120
            })));
            Assert.Throws<RejectedRequest>(() => pointerTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "scroll", at = new { x = 10, y = 10 }, delta = 0
            })));
            Assert.Throws<RejectedRequest>(() => pointerTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "click", at = new { x = imgW + 5, y = 10 }
            })));
            Assert.Throws<RejectedRequest>(() => pointerTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = Guid.NewGuid().ToString("D"), op = "click", at = new { x = 10, y = 10 }
            })));

            // Valid pointer.act prepares preview; Risk is HighImpact.
            Assert.Equal(Risk.HighImpact, pointerTool.Risk);
            var validPtr = pointerTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "click", at = new { x = Math.Max(1, imgW / 2), y = Math.Max(1, imgH / 2) }
            }));
            Assert.Contains(obsId, validPtr.ReviewPreview);

            // 3. keyboard.act validation & Risk classification.
            keyboardTool.Validate(JsonSerializer.Serialize(new { target = target.Id, obs = obsId, op = "key", key = "Tab" }));
            Assert.Equal(Risk.Sensitive, keyboardTool.Risk);
            keyboardTool.Validate(JsonSerializer.Serialize(new { target = target.Id, obs = obsId, op = "key", key = "Enter" }));
            Assert.Equal(Risk.HighImpact, keyboardTool.Risk);
            keyboardTool.Validate(JsonSerializer.Serialize(new { target = target.Id, obs = obsId, op = "type", text = "hello" }));
            Assert.Equal(Risk.HighImpact, keyboardTool.Risk);
            Assert.Throws<RejectedRequest>(() => keyboardTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "type", text = "sk-secret-value"
            })));
            keyboardTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "shortcut", modifiers = new[] { "Ctrl" }, key = "V"
            }));
            Assert.Throws<RejectedRequest>(() => keyboardTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "shortcut", modifiers = new[] { "Ctrl" }, key = "O"
            })));
            Assert.Throws<RejectedRequest>(() => keyboardTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "shortcut", modifiers = new[] { "Alt" }, key = "F4"
            })));
            Assert.Throws<RejectedRequest>(() => keyboardTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "shortcut", modifiers = new[] { "Win" }, key = "R"
            })));

            var geomBeforeMove = target.Require();
            var clientBounds = target.GetClientBounds(geomBeforeMove);
            int centerScreenX = clientBounds.X + clientBounds.Width / 2;
            int centerScreenY = clientBounds.Y + clientBounds.Height / 2;
            using (await CoverFixturePointAsync(candidate.Handle, centerScreenX, centerScreenY, 120))
            {
                Assert.False(DesktopCoordinateInput.IsOwnedUnoccludedPoint(target, geomBeforeMove, centerScreenX, centerScreenY));
            }

            // 5. Moving the target window invalidates prior obs / generation.
            using (new ThreadDpiScope())
                Assert.True(SetWindowPos(candidate.Handle, 0, geomBeforeMove.Left + 10, geomBeforeMove.Top + 10, 0, 0, 0x0015));
            await WaitForSettledGeometry(target);
            Assert.Throws<RejectedRequest>(() => pointerTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "click", at = new { x = 10, y = 10 }
            })));
            Assert.Throws<RejectedRequest>(() => keyboardTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "key", key = "Tab"
            })));

            // 6. DesktopOperations.Revoke() fails closed on screen.observe, pointer.act, and keyboard.act.
            desk.Revoke();
            var revokedScreen = await task.DispatchAsync(new ToolRequest("scr-revoked", "screen.observe",
                JsonSerializer.Serialize(new { target = target.Id })), default);
            Assert.Equal(ExecutionStatus.Rejected, revokedScreen.Status);
            Assert.Equal(FailureKind.ScopeOrPermission, revokedScreen.Failure);
            Assert.Throws<RejectedRequest>(() => pointerTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "click", at = new { x = 10, y = 10 }
            })));
            Assert.Throws<RejectedRequest>(() => keyboardTool.Validate(JsonSerializer.Serialize(new
            {
                target = target.Id, obs = obsId, op = "key", key = "Tab"
            })));
        }
        finally
        {
            if (!app.HasExited) { app.CloseMainWindow(); if (!app.WaitForExit(2000)) app.Kill(); }
        }
    }, 35);

    [Theory]
    [InlineData(true, false, PermissionMode.FullAccess)]
    [InlineData(false, false, PermissionMode.FullAccess)]
    [InlineData(false, true, PermissionMode.FullAccess)]
    [InlineData(false, false, PermissionMode.ApproveForMe)]
    public Task ChatGptTextOnlyKeepsCaptureLocalAndByokVisionFollowsPermission(bool work, bool emptyFinalReply, PermissionMode mode) => OnDesktop(async () =>
    {
        // Use a real, stable window without Character Map's hover tooltips or per-user font state.
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe");
        using var app = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false, ArgumentList = { "--checkbox-window" } })!;
        using var storeFixture = new LocalStoreTests.Fixture();
        try
        {
            var candidate = await FindWindow(w => w.Pid == app.Id);
            await WaitForStableTargetWindowAsync(candidate.Handle, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
            // Part A: ChatGPT plan in Work mode admits screen.observe (local metadata only) + UIA tools, zero vision.authorize_image / paid fallback.
            Seed(storeFixture, FixtureAccount());
            var fallback = new Offline();
            int chatGptTurn = 0;
            bool sawScreenObserveTool = false;
            string chatGptObsId = "";
            var plan = new ChatGptPlanClient(new ChatGptTransport(async (request, ct) =>
            {
                if (request.Method == HttpMethod.Get)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"models":[{"slug":"fixture-model","display_name":"Fixture text model","visibility":"list","input_modalities":["text"]}]}""")
                    };
                string wireBody = await request.Content!.ReadAsStringAsync(ct);
                Assert.DoesNotContain("data:image/", wireBody, StringComparison.Ordinal);
                chatGptTurn++;
                if (chatGptTurn == 1)
                    return ChatGptEvent(Greeting); // CheckAsync
                if (chatGptTurn == 2)
                {
                    Assert.Contains("screen_observe", wireBody, StringComparison.Ordinal);
                    sawScreenObserveTool = true;
                    return ChatGptEvent(JsonSerializer.Serialize(new
                    {
                        type = "response.completed",
                        response = new
                        {
                            status = "completed",
                            output = new[]
                            {
                                new { type = "function_call", status = "completed", @namespace = "kynovelt", name = "window_list", call_id = "cg-1", arguments = "{}" }
                            }
                        }
                    }));
                }
                if (chatGptTurn == 3)
                {
                    using var reqDoc = JsonDocument.Parse(wireBody);
                    string outputJson = reqDoc.RootElement.GetProperty("input").EnumerateArray()
                        .Last(x => x.TryGetProperty("type",out var itemType) && itemType.GetString() == "function_call_output")
                        .GetProperty("output").GetString()!;
                    using var fbDoc = JsonDocument.Parse(outputJson);
                    using var dataDoc = JsonDocument.Parse(fbDoc.RootElement.GetProperty("data").GetString()!);
                    string targetId = dataDoc.RootElement[0].GetProperty("target").GetString()!;
                    return ChatGptEvent(JsonSerializer.Serialize(new
                    {
                        type = "response.completed",
                        response = new
                        {
                            status = "completed",
                            output = new[]
                            {
                                new { type = "function_call", status = "completed", @namespace = "kynovelt", name = "screen_observe", call_id = "cg-2",
                                      arguments = JsonSerializer.Serialize(new { target = targetId }) }
                            }
                        }
                    }));
                }
                using (var reqDoc = JsonDocument.Parse(wireBody))
                {
                    string outputJson = reqDoc.RootElement.GetProperty("input").EnumerateArray()
                        .Last(x => x.TryGetProperty("type",out var itemType) && itemType.GetString() == "function_call_output")
                        .GetProperty("output").GetString()!;
                    using var fbDoc = JsonDocument.Parse(outputJson);
                    using var dataDoc = JsonDocument.Parse(fbDoc.RootElement.GetProperty("data").GetString()!);
                    chatGptObsId = dataDoc.RootElement.GetProperty("obs").GetString()!;
                }
                return ChatGptEvent("""{"type":"response.completed","response":{"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ChatGPT local metadata observed without image upload."}]}]}}""");
            }));

            await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => fallback, storeFixture.Open(), chatGptPlan: plan))
            {
                await vm.RefreshChatGptModelsAsync();
                Assert.Null(vm.ChatGptSelectedModel);
                vm.ChatGptSelectedModel = Assert.Single(vm.ChatGptModels);
                await vm.TestChatGptAsync();
                vm.EnableChatGptTools = true;
                vm.UseChatGpt();
                Assert.True(vm.UsingChatGpt);
                vm.ComputerUseEnabled = true;
                await EnrollRealWindowAsync(vm, app.Id);
                Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
                vm.Work.Execute(null);
                vm.Input = "Inspect the enrolled scratch window locally on ChatGPT plan.";
                await vm.SubmitComposerAsync();

                Assert.True(sawScreenObserveTool, WindowRunSummary(vm));
                Assert.True(Guid.TryParse(chatGptObsId, out _), WindowRunSummary(vm));
                Assert.Equal(0, fallback.Requests);
                Assert.Contains(vm.Inspected!.Steps, step => step.Name == "screen.observe" && step.State == "Verified");
                Assert.Equal(ObjectiveState.PartiallyCompleted, vm.Inspected.ObjectiveStatus);
                Assert.DoesNotContain(vm.Inspected.Steps, s => s.Name == VisionShareTool.Definition.Name);
            }

            // Vision continuation uses a bound automatic permit or a separate review according to the mode.
            using var byokStore = new LocalStoreTests.Fixture();
            bool sawContinuationImage = false;
            var byokProvider = new AgentFixture((request, _) =>
            {
                if (request.Exchanges.Count == 0)
                    return Task.FromResult(ActionReply("window.list", new { }, 0));
                if (request.Exchanges.Count == 1)
                {
                    using var dataDoc = JsonDocument.Parse(request.Exchanges[0].Results[0].Data!);
                    string targetId = dataDoc.RootElement[0].GetProperty("target").GetString()!;
                    return Task.FromResult(ActionReply("screen.observe", new { target = targetId }, 1));
                }
                Assert.NotNull(request.Image);
                Assert.True(request.Image!.AllowContinuationTurn);
                sawContinuationImage = true;
                return Task.FromResult(new AgentReply(emptyFinalReply ? "" : "BYOK vision turn received reviewed screenshot.", []));
            });

            await using var byokVm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => byokProvider, byokStore.Open());
            FillProfile(byokVm, ProviderKind.OpenAI, "BYOK Vision fixture");
            byokVm.Form.Tools = true;
            byokVm.Form.Vision = true;
            Assert.True(byokVm.Configure(Guid.NewGuid().ToString("N")), byokVm.Feedback);
            byokVm.ComputerUseEnabled = true;
            Assert.True(byokVm.SelectMode(mode, () => true));
            await EnrollRealWindowAsync(byokVm, app.Id);

            if (work) byokVm.Work.Execute(null);
            else byokVm.Chat.Execute(null);
            byokVm.Input = "Capture screenshot and verify reviewed BYOK vision continuation.";
            var byokRun = byokVm.SubmitComposerAsync();
            try
            {
                if (mode == PermissionMode.ApproveForMe)
                {
                    await WaitForReview(byokVm);
                    var imageReview = Assert.IsType<ApprovalRequest>(byokVm.Pending);
                    Assert.Equal(VisionShareTool.Definition.Name, imageReview.Action.Tool);
                    Assert.Equal(Risk.HighImpact, imageReview.Action.Risk);
                    Assert.True(byokVm.IsReviewingVisionImage);
                    Assert.NotNull(byokVm.VisionImagePreview);
                    Assert.True(byokVm.Decide(imageReview, true));
                }
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (!byokRun.IsCompleted)
                {
                    Assert.Null(byokVm.Pending);
                    await Task.Delay(15, deadline.Token);
                }
                await byokRun;
            }
            finally { if (!byokRun.IsCompleted) { byokVm.CancelCurrent(); await byokRun; } }

            Assert.True(sawContinuationImage, WindowRunSummary(byokVm));
            var assistant = Assert.Single(byokVm.SelectedThread.Messages, message => message.IsAssistant);
            Assert.False(string.IsNullOrWhiteSpace(assistant.Text));
            Assert.Equal(emptyFinalReply, assistant.IsAssistantSummary);
            if (emptyFinalReply) Assert.Equal("I didn't receive a final reply.", assistant.Text);
            Assert.Contains(byokVm.Inspected!.Steps, step => step.Name == VisionShareTool.Definition.Name && step.State == "Verified");
            Assert.Equal(ObjectiveState.PartiallyCompleted, byokVm.Inspected.ObjectiveStatus);
            Assert.Null(byokVm.VisionImagePreview);
            using var archive = System.IO.Compression.ZipFile.OpenRead(byokStore.Snapshot);
            Assert.DoesNotContain(archive.Entries, e => e.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (!app.HasExited) { app.CloseMainWindow(); if (!app.WaitForExit(2000)) app.Kill(); }
        }
    }, 45);

    [Fact]
    public Task FileExplorerCabinetWClassIsDiscoveredWhileTaskbarAndDesktopShellsAreBlocked() => OnDesktop(async () =>
    {
        var tempDir = Directory.CreateTempSubdirectory("KYNOVELT-explorer-");
        File.WriteAllText(Path.Combine(tempDir.FullName, "sample-item.txt"), "explorer item");
        var beforeHandles = DesktopTarget.Discover([], default)
            .Where(w => w.Application == "Explorer")
            .Select(w => w.Handle)
            .ToHashSet();

        Process? explorerLaunch = null;
        DesktopCandidate? explorerCandidate = null;
        try
        {
            explorerLaunch = Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                tempDir.FullName) { UseShellExecute = false });

            string dirLeaf = Path.GetFileName(tempDir.FullName);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (explorerCandidate == null)
            {
                var discovered = DesktopTarget.Discover([], deadline.Token);
                Assert.DoesNotContain(discovered, w => BlockedShellClasses.Contains(w.WindowClass, StringComparer.OrdinalIgnoreCase));
                explorerCandidate = discovered.FirstOrDefault(w =>
                    w.Application == "Explorer" &&
                    w.WindowClass == "CabinetWClass" &&
                    !beforeHandles.Contains(w.Handle) && w.Title.Contains(dirLeaf, StringComparison.OrdinalIgnoreCase));
                if (explorerCandidate == null) await Task.Delay(80, deadline.Token);
            }

            await using var vm = AgentDesktop(new AgentFixture((request, _) =>
            {
                int turn = request.Exchanges.Count;
                if (turn == 0) return Task.FromResult(ActionReply("window.list", new { }, turn));
                if (turn == 1)
                {
                    using var listDoc = JsonDocument.Parse(request.Exchanges[0].Results[0].Data!);
                    string targetId = listDoc.RootElement[0].GetProperty("target").GetString()!;
                    return Task.FromResult(ActionReply("window.observe", new { target = targetId, role = "ListItem" }, turn));
                }
                if (turn == 2)
                {
                    using var obsDoc = JsonDocument.Parse(request.Exchanges[1].Results[0].Data!);
                    string targetId = obsDoc.RootElement.GetProperty("target").GetString()!;
                    return Task.FromResult(ActionReply("screen.observe", new { target = targetId }, turn));
                }
                if (turn == 3)
                {
                    using var view = JsonDocument.Parse(request.Exchanges[1].Results.Single().Data!);
                    var item = view.RootElement.GetProperty("controls").EnumerateArray().First(c =>
                        c.GetProperty("label").GetString() is "sample-item.txt" or "sample-item");
                    return Task.FromResult(ActionReply("objective.verify", new { checks = new[] { new {
                        kind = "controlState", path = item.GetProperty("element").GetString(), expected = "name=" + item.GetProperty("label").GetString()
                    } } }, turn));
                }
                return Task.FromResult(new AgentReply("Observed the synthetic file in its enrolled Explorer window.", []));
            }));

            vm.ComputerUseEnabled = true;
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            await vm.RefreshDesktopWindowsAsync();
            Assert.DoesNotContain(vm.WindowChoices, w => BlockedShellClasses.Contains(w.WindowClass, StringComparer.OrdinalIgnoreCase));
            vm.WindowChoice = Assert.Single(vm.WindowChoices, w => w.Handle == explorerCandidate.Handle);
            vm.EnrollDesktopWindow();
            Assert.True(vm.HasEnrolledWindows, vm.WindowNotice);

            vm.Work.Execute(null);
            vm.Input = "Inspect the open File Explorer window.";
            var run = vm.SubmitComposerAsync();
            try
            {
                while (!run.IsCompleted)
                {
                    if (vm.Pending is { } p) Assert.True(vm.Decide(p, true));
                    await Task.Delay(15, deadline.Token);
                }
                await run;
            }
            finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }

            Assert.True(vm.Inspected!.ObjectiveStatus == ObjectiveState.Completed, WindowRunSummary(vm));
            Assert.Contains(vm.Inspected.Steps, s => s.Name == "window.observe" && s.State == "Verified");
            Assert.True(vm.Inspected.Steps.Any(s => s.Name == "screen.observe" && s.State == "Verified"), WindowRunSummary(vm));
        }
        finally
        {
            if (explorerCandidate != null) PostMessageW(explorerCandidate.Handle, 0x0010, 0, 0);
            explorerLaunch?.Dispose();
            if (Directory.Exists(tempDir.FullName)) tempDir.Delete(true);
        }
    }, 35);

    [Fact]
    public Task CalculatorResolvesViaApplicationFrameHostAndExecutesGeneralPurposeWindowInvokeReadback() => OnDesktop(async () =>
    {
        var beforeHandles = DesktopTarget.Discover([], default)
            .Where(w => w.Application == "Calculator")
            .Select(w => w.Handle)
            .ToHashSet();

        Process? calcLaunch = null;
        DesktopCandidate? calcCandidate = null;
        var workspace = Directory.CreateTempSubdirectory("KYNOVELT-calculator-verification-");
        try
        {
            calcLaunch = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "calc.exe")) { UseShellExecute = false });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (calcCandidate == null)
            {
                calcCandidate = DesktopTarget.Discover([], deadline.Token)
                    .FirstOrDefault(w => w.Application == "Calculator" && !beforeHandles.Contains(w.Handle));
                if (calcCandidate == null) await Task.Delay(80, deadline.Token);
            }

            Assert.True(calcCandidate.BuiltIn);
            Assert.NotEqual(0, calcCandidate.HostPid);
            Assert.NotEqual(0, calcCandidate.ContentHandle);
            Assert.Equal("ApplicationFrameWindow", calcCandidate.WindowClass);
            var displayCondition = new PropertyCondition(AutomationElement.AutomationIdProperty, "CalculatorResults");
            using (var readiness = DesktopTarget.Enroll(calcCandidate, []))
            {
                var worker = new GraphicalWorker();
                DesktopTarget.Sample? before = null;
                while (true)
                {
                    var current = await worker.RunAsync(ct => readiness.Inspect(_ => false, ct), deadline.Token);
                    if (before != null && before.Geometry == current.Geometry && before.Nodes.SequenceEqual(current.Nodes) &&
                        current.Nodes.Any(n => n.AutomationId == "num2Button")) break;
                    before = current;
                    await Task.Delay(120, deadline.Token);
                }
            }
            var calcRoot = AutomationElement.FromHandle(calcCandidate.Handle);
            while (calcRoot.FindFirst(TreeScope.Descendants, displayCondition) == null)
                await Task.Delay(80, deadline.Token);

            await using var vm = AgentDesktop(new AgentFixture(Reply));
            vm.ComputerUseEnabled = true;
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            Assert.True(vm.GrantWorkspace(workspace.FullName, writable: false));
            await vm.RefreshDesktopWindowsAsync();
            vm.WindowChoice = Assert.Single(vm.WindowChoices, w => w.Handle == calcCandidate.Handle);
            vm.EnrollDesktopWindow();
            Assert.True(vm.HasEnrolledWindows, vm.WindowNotice);

            vm.Work.Execute(null);
            vm.Input = "Use general-purpose window actions on Calculator to clear the scratch Calculator, compute 7 + 6 and verify the displayed result.";
            var run = vm.SubmitComposerAsync();
            try
            {
                while (!run.IsCompleted)
                {
                    if (vm.Pending is { } p) Assert.True(vm.Decide(p, true));
                    await Task.Delay(15, deadline.Token);
                }
                await run;
            }
            finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }

            string actualDisplay = calcRoot.FindFirst(TreeScope.Descendants, displayCondition).Current.Name.Trim();
            Assert.True(vm.Inspected!.ObjectiveStatus == ObjectiveState.Completed, WindowRunSummary(vm) + " Independent Calculator readback: " + actualDisplay);
            Assert.Contains(vm.Inspected.Steps, s => s.Name == "window.invoke" && s.State == "Verified");
            Assert.Contains(vm.Inspected.Steps, s => s.Name == "objective.verify" && s.State == "Verified");

            Assert.Equal("Display is 13", actualDisplay, ignoreCase: true);

            Task<AgentReply> Reply(AgentRequest request, CancellationToken _)
            {
                int turn = request.Exchanges.Count;
                string LastData() => request.Exchanges[^1].Results.Single().Data!;
                if (turn == 0) return Task.FromResult(ActionReply("window.list", new { }, turn));
                string TargetId() { using var list = JsonDocument.Parse(request.Exchanges[0].Results[0].Data!); return list.RootElement[0].GetProperty("target").GetString()!; }
                if (turn == 1 || turn == 7)
                    return Task.FromResult(ActionReply("window.observe", new { target = TargetId(), role = turn == 1 ? "Button" : "Text" }, turn));
                if (turn > 8) return Task.FromResult(new AgentReply("Checked the Calculator display.", []));

                using var obsDoc = JsonDocument.Parse(LastData());
                var controls = obsDoc.RootElement.GetProperty("controls").EnumerateArray().ToArray();
                string FindButton(string label) => controls.First(c =>
                    c.GetProperty("pattern").GetString() == "invoke" &&
                    string.Equals(c.GetProperty("label").GetString(), label, StringComparison.OrdinalIgnoreCase))
                    .GetProperty("element").GetString()!;

                return turn switch
                {
                    2 => Task.FromResult(ActionReply("window.invoke", new { element = FindButton("Clear") }, turn)),
                    3 => Task.FromResult(ActionReply("window.invoke", new { element = FindButton("Seven") }, turn)),
                    4 => Task.FromResult(ActionReply("window.invoke", new { element = FindButton("Plus") }, turn)),
                    5 => Task.FromResult(ActionReply("window.invoke", new { element = FindButton("Six") }, turn)),
                    6 => Task.FromResult(ActionReply("window.invoke", new { element = FindButton("Equals") }, turn)),
                    8 => Task.FromResult(ActionReply("objective.verify", new
                    {
                        checks = new[]
                        {
                            new
                            {
                                kind = "controlState",
                                path = controls.Single(c => c.GetProperty("label").GetString() == "Display is 13").GetProperty("element").GetString()!,
                                expected = "name=Display is 13"
                            }
                        }
                    }, turn)),
                    _ => Task.FromResult(new AgentReply("Calculator displayed 5 via general-purpose window.invoke.", []))
                };
            }
        }
        finally
        {
            if (calcCandidate != null) PostMessageW(calcCandidate.Handle, 0x0010, 0, 0);
            calcLaunch?.Dispose();
            workspace.Delete();
        }
    }, 45);

    [Fact]
    public Task NotepadCreationAndSaveDialogEnforceWorkspaceContainmentAndVerifyFileOnDisk() => OnDesktop(async () =>
    {
        var scratch = Directory.CreateTempSubdirectory("KYNOVELT-notepad-save-");
        var tempRoot = scratch.CreateSubdirectory("workspace");
        string initial = Path.Combine(tempRoot.FullName, $"note-{Guid.NewGuid():N}.txt");
        string expectedFile = Path.Combine(tempRoot.FullName, "contained-note.txt");
        Process? notepadProc = null;
        DesktopCandidate? notepadCandidate = null;
        var inputOwner = CreateInputOwner($"Notepad ({Path.GetFileName(initial)})");
        try
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "notepad.exe");
            if (!File.Exists(exe)) exe = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            var beforeHandles = DesktopTarget.Discover([], default)
                .Where(w => w.Application.Equals("Notepad", StringComparison.OrdinalIgnoreCase))
                .Select(w => w.Handle)
                .ToHashSet();
            File.WriteAllText(initial, "");
            notepadProc = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { initial } });

            using var startupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (notepadCandidate == null)
            {
                notepadCandidate = DesktopTarget.Discover([], startupDeadline.Token)
                    .FirstOrDefault(w => w.Application.Equals("Notepad", StringComparison.OrdinalIgnoreCase) &&
                        !beforeHandles.Contains(w.Handle) && w.Title.Contains(Path.GetFileNameWithoutExtension(initial), StringComparison.OrdinalIgnoreCase));
                if (notepadCandidate == null) await Task.Delay(80, startupDeadline.Token);
            }

            using (var readinessTarget = DesktopTarget.Enroll(notepadCandidate, []))
            {
                await WaitForSettledGeometry(readinessTarget);
                using var focusDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(23));
                await ConfirmTestForegroundAsync(inputOwner, readinessTarget, focusDeadline.Token);
                await WaitForReadyNotepadEditor(readinessTarget, focusDeadline.Token);
            }

            string targetId = "";
            string obsId = "";
            string expectedContent = "Saved through contained KYNOVELT Notepad workflow.";

            await using var vm = AgentDesktop(new AgentFixture(Reply));
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(tempRoot.FullName, writable: true));
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            await vm.RefreshDesktopWindowsAsync();
            vm.WindowChoice = Assert.Single(vm.WindowChoices, w => w.Handle == notepadCandidate.Handle);
            vm.EnrollDesktopWindow();
            Assert.True(vm.HasEnrolledWindows, vm.WindowNotice);

            var reviewedTools = new List<string>();
            vm.Work.Execute(null);
            vm.Input = "Write a short note in Notepad, try an invalid outside save path, then save contained-note.txt inside the workspace.";
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var run = vm.SubmitComposerAsync();
            try
            {
                while (!run.IsCompleted)
                {
                    if (vm.Pending is { } p)
                    {
                        reviewedTools.Add(p.Action.Tool);
                        Assert.True(vm.Decide(p, true));
                    }
                    await Task.Delay(15, deadline.Token);
                }
                await run;
            }
            finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }

            Assert.True(File.Exists(expectedFile), "Expected contained-note.txt. " + WindowRunSummary(vm));
            Assert.Equal(expectedContent, File.ReadAllText(expectedFile));
            Assert.False(File.Exists(Path.Combine(scratch.FullName, "outside-escape.txt")));
            Assert.True(vm.Inspected!.ObjectiveStatus == ObjectiveState.Completed, WindowRunSummary(vm));
            Assert.Contains("window.enter_text", reviewedTools);
            Assert.Contains("keyboard.act", reviewedTools);
            Assert.Contains(vm.Inspected.Steps, step => step.Name == "keyboard.act" && step.State == "Verified");

            Task<AgentReply> Reply(AgentRequest request, CancellationToken _)
            {
                int turn = request.Exchanges.Count;
                string LastData() => request.Exchanges[^1].Results.Single().Data!;
                if (turn == 0) return Task.FromResult(ActionReply("window.list", new { }, turn));
                if (turn == 1)
                {
                    using var listDoc = JsonDocument.Parse(LastData());
                    targetId = listDoc.RootElement[0].GetProperty("target").GetString()!;
                    return Task.FromResult(ActionReply("window.focus", new { target = targetId }, turn));
                }
                if (turn == 2)
                {
                    Assert.True(request.Exchanges[^1].Results.Single().Verified);
                    return Task.FromResult(ActionReply("window.observe", new { target = targetId }, turn));
                }
                if (turn == 3)
                {
                    using var obsDoc = JsonDocument.Parse(LastData());
                    obsId = obsDoc.RootElement.GetProperty("obs").GetString()!;
                    var editor = Assert.Single(obsDoc.RootElement.GetProperty("controls").EnumerateArray(),
                        control => control.GetProperty("role").GetString() is "Edit" or "Document" &&
                            control.GetProperty("pattern").GetString() == "text" && control.GetProperty("state").GetString() == "Empty" &&
                            control.GetProperty("enabled").GetBoolean() && !control.GetProperty("dialog").GetBoolean());
                    return Task.FromResult(ActionReply("window.enter_text", new
                    {
                        element = editor.GetProperty("element").GetString()!,
                        text = expectedContent,
                        replace = true
                    }, turn));
                }
                if (turn == 4)
                {
                    using var postDoc = JsonDocument.Parse(LastData());
                    obsId = postDoc.RootElement.GetProperty("obs").GetString()!;
                    return Task.FromResult(ActionReply("keyboard.act", new
                    {
                        target = targetId,
                        obs = obsId,
                        op = "shortcut",
                        modifiers = new[] { "Ctrl", "Shift" },
                        key = "S"
                    }, turn));
                }
                if (turn == 5)
                {
                    return Task.FromResult(ActionReply("window.observe", new { target = targetId }, turn));
                }
                if (turn == 6)
                {
                    using var dlgDoc = JsonDocument.Parse(LastData());
                    Assert.True(dlgDoc.RootElement.GetProperty("dialogActive").GetBoolean());
                    var fileBox = dlgDoc.RootElement.GetProperty("controls").EnumerateArray()
                        .First(c => c.GetProperty("fileNameField").GetBoolean() &&
                                     c.GetProperty("pattern").GetString() == "text" &&
                                     c.GetProperty("enabled").GetBoolean());
                    // Attempt path traversal first -> rejected before execution.
                    return Task.FromResult(ActionReply("window.enter_text", new
                    {
                        element = fileBox.GetProperty("element").GetString()!,
                        text = @"..\outside-escape.txt"
                    }, turn));
                }
                if (turn == 7)
                {
                    Assert.False(request.Exchanges[^1].Results.Single().Verified);
                    using var dlgDoc = JsonDocument.Parse(request.Exchanges[5].Results.Single().Data!);
                    var fileBox = dlgDoc.RootElement.GetProperty("controls").EnumerateArray()
                        .First(c => c.GetProperty("fileNameField").GetBoolean() &&
                                     c.GetProperty("pattern").GetString() == "text" &&
                                     c.GetProperty("enabled").GetBoolean());
                    return Task.FromResult(ActionReply("window.enter_text", new
                    {
                        element = fileBox.GetProperty("element").GetString()!,
                        text = "contained-note.txt"
                    }, turn));
                }
                if (turn == 8) return Task.FromResult(ActionReply("window.observe", new { target = targetId, role = "Button" }, turn));
                if (turn == 9)
                {
                    using var postDoc = JsonDocument.Parse(LastData());
                    var saveBtn = postDoc.RootElement.GetProperty("controls").EnumerateArray()
                        .First(c => c.GetProperty("dialog").GetBoolean() &&
                                     c.GetProperty("pattern").GetString() == "invoke" &&
                                     c.GetProperty("label").GetString()!.Equals("Save", StringComparison.OrdinalIgnoreCase));
                    return Task.FromResult(ActionReply("window.invoke", new { element = saveBtn.GetProperty("element").GetString()! }, turn));
                }
                if (turn == 10)
                {
                    return Task.FromResult(ActionReply("objective.verify", new
                    {
                        checks = new[] { new { kind = "text", path = "contained-note.txt", expected = expectedContent } }
                    }, turn));
                }
                return Task.FromResult(new AgentReply("Saved and verified contained-note.txt inside authorized workspace.", []));
            }
        }
        finally
        {
            if (notepadCandidate != null)
                CloseScratchNotepad(notepadCandidate, initial, expectedFile);
            inputOwner.Close();
            notepadProc?.Dispose();
            scratch.Delete(true);
        }
    }, 62);

    private static async Task WaitForReadyNotepadEditor(DesktopTarget target, CancellationToken token)
    {
        DesktopTarget.Sample? previous = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var sample = target.Inspect(_ => false, token);
                if (sample.Geometry.ActivePopupHandle == 0 && target.IsCurrentForeground(sample.Geometry) &&
                    sample.Nodes.Count(node => node.Enabled && node.Role is "Edit" or "Document" && node.Pattern == "text" && node.State == "Empty") == 1)
                {
                    if (previous?.Geometry == sample.Geometry && previous.Nodes.SequenceEqual(sample.Nodes)) return;
                    previous = sample;
                }
                else previous = null;
            }
            catch (RejectedRequest error) when (error.Message.Contains("during observation", StringComparison.Ordinal)) { previous = null; }
            await Task.Delay(100, token);
        }
    }

    private static void CloseScratchNotepad(DesktopCandidate admitted, string initial, string saved)
    {
        try
        {
            // Notepad can share a process with the user's documents. Only close the new HWND
            // bound to this synthetic document, after confirming its process is still the same.
            var current = DesktopTarget.Discover([], default).SingleOrDefault(candidate =>
                candidate.Handle == admitted.Handle && candidate.Pid == admitted.Pid && candidate.Started == admitted.Started);
            if (current != null && (IsScratchDocument(current.Title, initial) || IsScratchDocument(current.Title, saved)))
                PostMessageW(current.Handle, 0x0010, 0, 0);
        }
        catch (RejectedRequest)
        {
            // The desktop may have become unavailable. Never guess a replacement HWND.
        }

        static bool IsScratchDocument(string title, string file) =>
            title.Contains(Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public Task MultiAppWorkflowCoordinatesTwoEnrolledWindowsAndCatalogBlocksUnsafeProgramFilesApps() => OnDesktop(async () =>
    {
        // Verify Program Files catalog filtering blocks terminal/browser/credential names even if explicitly marked approved.
        string cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        string psPath = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var blockedCatalog = new[]
        {
            new ApprovedApplicationEntry("blocked-cmd", "Command Prompt", cmdPath, "00", true, "Test", true),
            new ApprovedApplicationEntry("blocked-ps", "PowerShell", psPath, "00", true, "Test", true)
        };
        var discoveredFromBlocked = DesktopTarget.Discover(blockedCatalog, default);
        Assert.DoesNotContain(discoveredFromBlocked, d =>
            d.Image.Equals(cmdPath, StringComparison.OrdinalIgnoreCase) ||
            d.Image.Equals(psPath, StringComparison.OrdinalIgnoreCase));

        // Multi-app coordination across enrolled Character Map + Paint windows via WorkspaceViewModel Work mode.
        var tempDir = Directory.CreateTempSubdirectory("KYNOVELT-multiapp-");
        string bmpTitle = "multiapp-" + Guid.NewGuid().ToString("N");
        string bmpPath = Path.Combine(tempDir.FullName, bmpTitle + ".bmp");
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(4, 4, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, new byte[64], 16);
        var enc = new System.Windows.Media.Imaging.BmpBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using (var fs = File.Create(bmpPath)) enc.Save(fs);

        using var charmap = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        string paintExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "mspaint.exe");
        if (!File.Exists(paintExe)) paintExe = Path.Combine(Environment.SystemDirectory, "mspaint.exe");
        using var paintLaunch = Process.Start(new ProcessStartInfo(paintExe) { UseShellExecute = false, ArgumentList = { bmpPath } });
        DesktopCandidate? paintCandidate = null;
        bool? priorToggle = null;
        try
        {
            var charmapCandidate = await FindWindow(w => w.Pid == charmap.Id);
            paintCandidate = await FindWindow(w => w.Application.Equals("Paint", StringComparison.OrdinalIgnoreCase) &&
                w.Title.Contains(bmpTitle, StringComparison.Ordinal));

            string charTarget = "";
            string paintTarget = "";
            string expectedToggle = "";

            await using var vm = AgentDesktop(new AgentFixture(Reply));
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(tempDir.FullName, writable: true));
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));

            await vm.RefreshDesktopWindowsAsync();
            vm.WindowChoice = Assert.Single(vm.WindowChoices, w => w.Handle == charmapCandidate.Handle);
            vm.EnrollDesktopWindow();
            vm.WindowChoice = Assert.Single(vm.WindowChoices, w => w.Handle == paintCandidate.Handle);
            vm.EnrollDesktopWindow();
            Assert.True(vm.HasEnrolledWindows);

            vm.Work.Execute(null);
            vm.Input = "Coordinate observations across both Character Map and Paint, toggle Character Map's checkbox, and verify.";
            var run = vm.SubmitComposerAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                while (!run.IsCompleted)
                {
                    if (vm.Pending is { } p) Assert.True(vm.Decide(p, true));
                    await Task.Delay(15, deadline.Token);
                }
                await run;
            }
            finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }

            Assert.True(vm.Inspected!.ObjectiveStatus == ObjectiveState.Completed, WindowRunSummary(vm));
            Assert.Contains(vm.Inspected.Steps, s => s.Name == "window.set_state" && s.State == "Verified");
            Assert.Contains(vm.Inspected.Steps, s => s.Name == "objective.verify" && s.State == "Verified");

            Task<AgentReply> Reply(AgentRequest request, CancellationToken _)
            {
                int turn = request.Exchanges.Count;
                string LastData() => request.Exchanges[^1].Results.Single().Data!;
                if (turn == 0) return Task.FromResult(ActionReply("window.list", new { }, turn));
                if (turn == 1)
                {
                    using var doc = JsonDocument.Parse(LastData());
                    var items = doc.RootElement.EnumerateArray().ToArray();
                    Assert.Equal(2, items.Length);
                    charTarget = items.First(i => i.GetProperty("application").GetString() == "charmap").GetProperty("target").GetString()!;
                    paintTarget = items.First(i => i.GetProperty("application").GetString()!.Equals("Paint", StringComparison.OrdinalIgnoreCase)).GetProperty("target").GetString()!;
                    return Task.FromResult(ActionReply("window.observe", new { target = paintTarget }, turn));
                }
                if (turn == 2) return Task.FromResult(ActionReply("window.observe", new { target = charTarget }, turn));
                if (turn == 3)
                {
                    using var doc = JsonDocument.Parse(LastData());
                    var toggle = doc.RootElement.GetProperty("controls").EnumerateArray().First(c => c.GetProperty("pattern").GetString() == "toggle");
                    priorToggle = toggle.GetProperty("state").GetString() == "On";
                    expectedToggle = priorToggle.Value ? "Off" : "On";
                    return Task.FromResult(ActionReply("window.set_state", new { element = toggle.GetProperty("element").GetString()!, state = expectedToggle }, turn));
                }
                if (turn == 4)
                {
                    using var doc = JsonDocument.Parse(LastData());
                    var toggle = doc.RootElement.GetProperty("controls").EnumerateArray().First(c => c.GetProperty("pattern").GetString() == "toggle");
                    return Task.FromResult(ActionReply("objective.verify", new
                    {
                        checks = new[] { new { kind = "controlState", path = toggle.GetProperty("element").GetString()!, expected = expectedToggle } }
                    }, turn));
                }
                return Task.FromResult(new AgentReply("Completed multi-app coordination across Paint and Character Map.", []));
            }
        }
        finally
        {
            if (paintCandidate != null) PostMessageW(paintCandidate.Handle, 0x0010, 0, 0);
            RestoreCheckbox(charmap, priorToggle);
            if (!charmap.HasExited) { charmap.CloseMainWindow(); if (!charmap.WaitForExit(2000)) charmap.Kill(); }
            if (Directory.Exists(tempDir.FullName)) tempDir.Delete(true);
        }
    }, 45);
}
