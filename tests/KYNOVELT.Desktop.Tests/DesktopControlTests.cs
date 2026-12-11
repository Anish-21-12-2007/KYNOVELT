using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using KYNOVELT.Core;
using KYNOVELT.Tools;
using KYNOVELT.Security;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)] private static extern bool SetWindowPos(nint h, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern nint GetForegroundWindow();

    private sealed class WindowTestReview(UserAuthority owner, string scope) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(scope, request.Action.Details.ResourceScope);
            Assert.StartsWith("window.", request.Action.Tool);
            Assert.False(string.IsNullOrWhiteSpace(request.Action.Details.ReviewPreview));
            return Task.FromResult(owner.Approve(request));
        }
    }

    [Fact]
    public Task EnrolledPaintAndCharacterMapYieldIndependentWindowEvidence() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-multi-window-");
        string title = "window-check-" + Guid.NewGuid().ToString("N");
        string picture = Path.Combine(root.FullName, title + ".bmp");
        var page = new System.Windows.Media.Imaging.BmpBitmapEncoder();
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(2, 2, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, new byte[16], 8);
        page.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using (var output = File.Create(picture)) page.Save(output);
        using var character = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        DesktopTarget? art = null;
        try
        {
            var exact = await FindWindow(w => w.Pid == character.Id);
            using var map = DesktopTarget.Enroll(exact, []);
            var first = await InitialWindowSample(map);
            string launcher = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "mspaint.exe");
            if (!File.Exists(launcher)) launcher = Path.Combine(Environment.SystemDirectory, "mspaint.exe");
            using var activation = Process.Start(new ProcessStartInfo(launcher) { UseShellExecute = false, ArgumentList = { picture } });
            var chosen = await FindWindow(w => w.Application.Equals("Paint", StringComparison.OrdinalIgnoreCase) && w.Title.Contains(title, StringComparison.Ordinal));
            art = DesktopTarget.Enroll(chosen, []);
            Assert.NotEqual(art.Id, map.Id);
            await WaitForSettledGeometry(art);
            var second = art.Inspect(_ => false, default);
            Assert.NotEmpty(second.Nodes);
            var desk = new DesktopOperations([map, art], new GraphicalWorker(), "synthetic fixture", _ => false);
            var registry = desk.Register();
            var owner = new KYNOVELT.Security.UserAuthority(registry.Declarations.Select(d => new ScopeGrant(d.Name, desk.Scope)));
            using var run = new ExecutionTask(registry, owner.Policy, new WindowTestReview(owner, desk.Scope), ExecutionBudget.Default);
            async Task<ToolResult> Dispatch(string name, object args) => await run.DispatchAsync(new ToolRequest(Guid.NewGuid().ToString("N"), name, System.Text.Json.JsonSerializer.Serialize(args)), default);
            var list = await Dispatch("window.list", new { });
            Assert.True(list.Status == ExecutionStatus.Verified, list.Message);
            Assert.Contains(art.Id, list.ModelData); Assert.Contains(map.Id, list.ModelData);
            foreach (var target in new[] { art, map })
            {
                var result = await Dispatch("window.observe", new { target = target.Id });
                if (result.Status == ExecutionStatus.Rejected &&
                    result.Message.StartsWith("The window changed after the disclosure preview (bounds)", StringComparison.Ordinal))
                {
                    // Paint can finish laying out after its top-level rectangle is stable.
                    // The old approval exposed nothing. Ask for a new observation and review.
                    Assert.Null(result.ModelData);
                    await Task.Delay(180);
                    await WaitForSettledGeometry(target);
                    result = await Dispatch("window.observe", new { target = target.Id });
                }
                Assert.True(result.Status == ExecutionStatus.Verified, result.Message);
                Assert.NotNull(result.ModelData);
            }
            Assert.Contains(first.Nodes, n => n.Pattern == "toggle");
            if (GetForegroundWindow() == art.Identity.Handle || GetForegroundWindow() == map.Identity.Handle)
            {
                var next = GetForegroundWindow() == art.Identity.Handle ? map : art;
                var focused = await Dispatch("window.focus", new { target = next.Id });
                Assert.True(focused.Status == ExecutionStatus.Verified, focused.Message);
                Assert.Equal(next.Identity.Handle, GetForegroundWindow());
                Console.WriteLine("Verified switching foreground between enrolled Paint and Character Map windows.");
            }
        }
        finally
        {
            // Only close the fresh window if it still shows the original synthetic document.
            if (art != null)
            {
                try
                {
                    art.Require();
                    if (DesktopTarget.Discover([], default).Any(w => w == art.Identity)) PostMessageW(art.Identity.Handle, 0x0010, 0, 0);
                }
                finally { art.Dispose(); }
            }
            if (!character.HasExited) { character.CloseMainWindow(); if (!character.WaitForExit(2000)) character.Kill(); }
            root.Delete(true);
        }
    }, 40);

    [DllImport("user32", ExactSpelling = true)] private static extern bool PostMessageW(nint h, uint message, nint w, nint l);


    [Fact]
    public Task EnrolledAccessoryCaptureRequiresCurrentWindowAndMasksEditableRegions() => OnDesktop(async () =>
    {
        using var app = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        try
        {
            var candidate = await FindWindow(w => w.Pid == app.Id);
            using var target = DesktopTarget.Enroll(candidate, []);
            await InitialWindowSample(target);
            var initialGeometry = target.Require();
            var geometry = target.VisualGeometry();
            var session = new GraphicalSession(geometry.Window, new DesktopVisualTarget(target, _ => false), new GraphicalWorker(), true);
            var capture = await session.CaptureVisualAsync(default);
            try
            {
                var image = VisionImageEncoder.EncodeReviewedWindow(capture, default);
                Assert.InRange(image.Png.ByteCount, 1, AgentPng.MaxBytes);
                Assert.Equal(geometry, capture.Pixels.Geometry);
                var native = AutomationElement.FromHandle(candidate.Handle);
                var editable = native.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit))
                    .Cast<AutomationElement>().First(e => !e.Current.IsOffscreen && !e.Current.BoundingRectangle.IsEmpty);
                var bounds = editable.Current.BoundingRectangle;
                int x = (int)(bounds.Left + bounds.Width / 2) - geometry.ClientX, y = (int)(bounds.Top + bounds.Height / 2) - geometry.ClientY;
                Assert.Equal(new byte[] { 78, 78, 78, 78 }, capture.Pixels.Bgr32.AsSpan((y * geometry.Width + x) * 4, 4).ToArray());
                Assert.Throws<RejectedRequest>(() => VisionImageEncoder.EncodeReviewedWindow(capture with { State = capture.State with { MaskedPixelHash = "wrong" } }, default));
                Assert.True(SetWindowPos(candidate.Handle, 0, target.Require().Left + 8, target.Require().Top + 8, 0, 0, 0x0015));
                await Assert.ThrowsAsync<RejectedRequest>(() => session.VerifyVisualAsync(capture.State, default));
            }
            finally
            {
                Array.Clear(capture.Pixels.Bgr32); session.Revoke();
                Assert.True(SetWindowPos(candidate.Handle, 0, initialGeometry.Left, initialGeometry.Top, 0, 0, 0x0015));
            }
        }
        finally { if (!app.HasExited) { app.CloseMainWindow(); if (!app.WaitForExit(2000)) app.Kill(); } }
    }, 25);

    private static async Task<DesktopCandidate> FindWindow(Func<DesktopCandidate, bool> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var item = DesktopTarget.Discover([], deadline.Token).SingleOrDefault(predicate);
            if (item != null) return item;
            await Task.Delay(60, deadline.Token);
        }
    }

    private static async Task<DesktopTarget.Sample> InitialWindowSample(DesktopTarget target)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        DesktopTarget.Sample? previous = null;
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try
            {
                var sample = target.Inspect(_ => false, deadline.Token);
                if (sample.Nodes.Any(n => n.Pattern == "toggle"))
                {
                    if (previous != null && previous.Geometry == sample.Geometry && previous.Nodes.SequenceEqual(sample.Nodes))
                        return sample;
                    previous = sample;
                }
                else
                {
                    previous = null;
                }
            }
            catch (RejectedRequest e) when (e.Message.Contains("during observation", StringComparison.Ordinal))
            {
                previous = null;
            }
            await Task.Delay(50, deadline.Token);
        }
    }

    private static async Task WaitForSettledGeometry(DesktopTarget target)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        DesktopTarget.Geometry? previous = null;
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            var current = target.Require();
            if (previous != null && previous == current) return;
            previous = current;
            await Task.Delay(45, deadline.Token);
        }
    }

    [Fact]
    public Task NewGeometryRevocationAndClosedWindowRejectPriorInput() => OnDesktop(async () =>
    {
        using var app = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        try
        {
            var c = await FindWindow(w => w.Pid == app.Id);
            using var t = DesktopTarget.Enroll(c, []);
            var view = await InitialWindowSample(t);
            var check = Assert.Single(view.Nodes, n => n.Pattern == "toggle");
            bool attempted = false;
            Assert.True(SetWindowPos(c.Handle, 0, view.Geometry.Left + 12, view.Geometry.Top + 8, 0, 0, 0x0015));
            var expected = check.State == "Off" ? "On" : "Off";
            Assert.Throws<RejectedRequest>(() => t.Change(view.Geometry, check, expected, _ => false, () => attempted = true, default));
            Assert.False(attempted);
            await WaitForSettledGeometry(t);
            var latest = t.Inspect(_ => false, default);
            var stable = Assert.Single(latest.Nodes, n => n.Pattern == "toggle");
            using var stopped = new CancellationTokenSource(); stopped.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => t.Change(latest.Geometry, stable, expected, _ => false, () => attempted = true, stopped.Token));
            Assert.False(attempted);
            Assert.True(SetWindowPos(c.Handle, 0, view.Geometry.Left, view.Geometry.Top, 0, 0, 0x0015));
            await WaitForSettledGeometry(t);
            using var another = DesktopTarget.Enroll(c, []);
            t.Dispose();
            Assert.Throws<RejectedRequest>(() => t.Require());
            another.Require();
            Assert.True(app.CloseMainWindow()); Assert.True(app.WaitForExit(3000));
            Assert.Throws<RejectedRequest>(() => another.Require());
        }
        finally { if (!app.HasExited) { app.CloseMainWindow(); if (!app.WaitForExit(2000)) app.Kill(); } }
    }, 25);

    [Fact]
    public Task TaskTextRequiresFreshEmptyNativeControlAndExactReadback() => OnDesktop(async () =>
    {
        using var app = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        bool? prior = null;
        try
        {
            var c = await FindWindow(w => w.Pid == app.Id);
            using var target = DesktopTarget.Enroll(c, []);
            var view = await InitialWindowSample(target);
            var box = Assert.Single(view.Nodes, n => n.Pattern == "toggle");
            prior = box.State == "On";
            if (!prior.Value) Assert.True(target.Change(view.Geometry, box, "On", _ => false, () => { }, default));
            view = target.Inspect(_ => false, default);
            // Use a native search edit in the independently launched application.
            var edit = view.Nodes.First(n => n.Pattern == "text" && n.State == "Empty" && n.Enabled && n.Role == "Edit" &&
                DesktopTarget.Class((nint)(uint)Find(n).Current.NativeWindowHandle) == "Edit");
            const string sample = "Arctic fern";
            Assert.True(target.EnterText(view.Geometry, edit, sample, _ => false, () => { }, default));
            var observed = target.Inspect(_ => false, default);
            var filled = Assert.Single(observed.Nodes, n => DesktopTarget.SameControl(n, edit));
            Assert.Equal("Occupied", filled.State);
            Assert.True(target.TextMatches(observed.Geometry, filled, sample, _ => false, default));
            Assert.False(target.TextMatches(observed.Geometry, filled, "different", _ => false, default));
            var uia = Find(filled);
            var value = (ValuePattern)uia.GetCurrentPattern(ValuePattern.Pattern);
            Assert.Equal(sample, value.Current.Value);
            Assert.Throws<RejectedRequest>(() => target.EnterText(view.Geometry, edit, "replace", _ => false, () => throw new Exception("dispatched"), default));
            // Input is delivered only to the fixture's foreground HWND.
            if (GetForegroundWindow() == c.Handle)
            {
                uia.SetFocus();
                Assert.True(target.DragSelection(observed.Geometry, filled, sample, 0, 4, _ => false, () => { }, default));
                Assert.True(target.NavigateText(observed.Geometry, filled, sample, "End", _ => false, () => { }, default));
                Assert.True(target.NavigateText(observed.Geometry, filled, sample, "Left", _ => false, () => { }, default));
                Console.WriteLine("Native drag and navigation independently verified via selection readback.");
            }
            else
            {
                Assert.Throws<RejectedRequest>(() => target.DragSelection(observed.Geometry, filled, sample, 0, 4, _ => false, () => throw new Exception("dispatched"), default));
                Console.WriteLine("A different foreground window prevented drag dispatch.");
            }
            value.SetValue("");

            AutomationElement Find(DesktopTarget.Node node)
            {
                var root = AutomationElement.FromHandle(c.Handle);
                return root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit))
                    .Cast<AutomationElement>().Single(e => string.Join(".", e.GetRuntimeId()) == node.Runtime);
            }
        }
        finally
        {
            RestoreCheckbox(app, prior);
            if (!app.HasExited) { app.CloseMainWindow(); if (!app.WaitForExit(2000)) app.Kill(); }
        }
    }, 35);

    [Fact]
    public Task WindowObserveEnterTextReplaceInvokeAndRevokeWorkEndToEndOnRealWindow() => OnDesktop(async () =>
    {
        using var app = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        using var scope = KYNOVELT.Tools.Workspace.Create();
        bool? prior = null;
        try
        {
            var candidate = await FindWindow(w => w.Pid == app.Id);
            using var target = DesktopTarget.Enroll(candidate, []);
            var initial = await InitialWindowSample(target);
            var box = Assert.Single(initial.Nodes, n => n.Pattern == "toggle");
            prior = box.State == "On";
            if (!prior.Value) Assert.True(target.Change(initial.Geometry, box, "On", _ => false, () => { }, default));
            await WaitForSettledGeometry(target);

            var worker = new GraphicalWorker();
            var desk = new DesktopOperations([target], worker, "https://api.openai.com/v1/responses", _ => false);
            var auth = AuthorizedWorkspace.Open(scope.Root, writable: false);
            var verifier = new FilesystemTool.ObjectiveVerifier(auth, "Verify real control text and name", _ => false, desk);
            var tools = new CompositeToolRegistry([desk.Register(), new RegisteredTools((verifier.Schema, () => verifier))]);

            Assert.Contains(tools.Declarations, d => d.Name == "window.invoke");
            Assert.Contains(tools.Declarations, d => d.Name == "window.enter_text");

            var grants = tools.Declarations.Select(d => new ScopeGrant(d.Name, d.Name == verifier.Schema.Name ? auth.Root : desk.Scope));
            var authority = new UserAuthority(grants);
            using var task = new ExecutionTask(tools, authority.Policy, new ControlTestReview(authority, desk.Scope, auth.Root), ExecutionBudget.Default);

            // window.observe returns obs, generation, clientRect, and structured bounds.
            var obsRes = await task.DispatchAsync(new ToolRequest("obs-1", "window.observe",
                JsonSerializer.Serialize(new { target = target.Id })), default);
            Assert.Equal(ExecutionStatus.Verified, obsRes.Status);
            using var obsDoc = JsonDocument.Parse(obsRes.ModelData!);
            var obsRoot = obsDoc.RootElement;
            Assert.True(Guid.TryParse(obsRoot.GetProperty("obs").GetString(), out var obs1));
            Assert.True(obsRoot.GetProperty("generation").GetInt64() >= 1);
            Assert.False(obsRoot.GetProperty("dialogActive").GetBoolean());
            Assert.True(obsRoot.GetProperty("clientRect").GetProperty("dpi").GetInt32() >= 96);

            var controls = obsRoot.GetProperty("controls").EnumerateArray().ToArray();
            var editControl = controls.First(c =>
                c.GetProperty("role").GetString() == "Edit" &&
                c.GetProperty("pattern").GetString() == "text" &&
                c.GetProperty("state").GetString() == "Empty" &&
                c.GetProperty("enabled").GetBoolean());
            var editBounds = editControl.GetProperty("bounds");
            Assert.True(editBounds.GetProperty("width").GetInt32() > 0);
            Assert.True(editBounds.GetProperty("height").GetInt32() > 0);
            string editToken = editControl.GetProperty("element").GetString()!;

            // Verify 512-byte limit on non-enter_text vs 4096-byte limit on window.enter_text.
            Assert.Throws<RejectedRequest>(() => desk.Register().Resolve("window.observe").Validate(
                JsonSerializer.Serialize(new { target = target.Id }) + new string(' ', 500)));

            string paddedEnterArgs = JsonSerializer.Serialize(new { element = editToken, text = "Arctic fern" }) + new string(' ', 650);
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(paddedEnterArgs), 513, 4096);
            var enterRes = await task.DispatchAsync(new ToolRequest("enter-1", "window.enter_text", paddedEnterArgs), default);
            Assert.Equal(ExecutionStatus.Verified, enterRes.Status);

            using var enterDoc = JsonDocument.Parse(enterRes.ModelData!);
            Assert.True(Guid.TryParse(enterDoc.RootElement.GetProperty("obs").GetString(), out var obs2));
            Assert.NotEqual(obs1, obs2);
            var updatedEdit = enterDoc.RootElement.GetProperty("controls").EnumerateArray()
                .First(c => c.GetProperty("role").GetString() == "Edit" && c.GetProperty("state").GetString() == "Occupied");
            string updatedEditToken = updatedEdit.GetProperty("element").GetString()!;

            // Non-dialog occupied field rejects without replace=true, succeeds with replace=true.
            var rejectOccupied = await task.DispatchAsync(new ToolRequest("enter-dup", "window.enter_text",
                JsonSerializer.Serialize(new { element = updatedEditToken, text = "Boreal moss" })), default);
            Assert.Equal(ExecutionStatus.Rejected, rejectOccupied.Status);

            var replaceRes = await task.DispatchAsync(new ToolRequest("enter-replace", "window.enter_text",
                JsonSerializer.Serialize(new { element = updatedEditToken, text = "Boreal moss", replace = true })), default);
            Assert.Equal(ExecutionStatus.Verified, replaceRes.Status);

            using var replaceDoc = JsonDocument.Parse(replaceRes.ModelData!);
            var finalControls = replaceDoc.RootElement.GetProperty("controls").EnumerateArray().ToArray();
            var replacedEdit = finalControls.First(c => c.GetProperty("role").GetString() == "Edit" && c.GetProperty("state").GetString() == "Occupied");
            string replacedToken = replacedEdit.GetProperty("element").GetString()!;

            // ObjectiveVerifier controlState text= and contains= readback against the real window.
            var verifyRes = await task.DispatchAsync(new ToolRequest("verify-text", "objective.verify",
                JsonSerializer.Serialize(new
                {
                    checks = new object[]
                    {
                        new { kind = "controlState", path = replacedToken, expected = "text=Boreal moss" },
                        new { kind = "controlState", path = replacedToken, expected = "contains=moss" },
                        new { kind = "controlState", path = replacedToken, expected = "text=Wrong text" }
                    }
                })), default);
            Assert.Equal(ExecutionStatus.Verified, verifyRes.Status);
            var evidence = Assert.IsType<ObjectiveEvidence>(verifyRes.Evidence);
            Assert.Equal(RequirementState.Verified, evidence.Requirements[0].State);
            Assert.Equal(RequirementState.Verified, evidence.Requirements[1].State);
            Assert.Equal(RequirementState.Failed, evidence.Requirements[2].State);

            // Invoke the named in-app control. The raw tree also contains caption buttons.
            string[] actionNames = ["Select", "Copy", "Search"];
            var invokeButton = finalControls.FirstOrDefault(c =>
                c.GetProperty("pattern").GetString() == "invoke" &&
                c.GetProperty("role").GetString() == "Button" &&
                c.GetProperty("enabled").GetBoolean() &&
                actionNames.Contains(c.GetProperty("label").GetString(), StringComparer.OrdinalIgnoreCase));
            Assert.True(invokeButton.ValueKind == JsonValueKind.Object,
                "Named Character Map actions: " + string.Join(", ", finalControls.Where(c => c.GetProperty("role").GetString() == "Button")
                    .Select(c => c.GetProperty("label").GetString())));
            string buttonToken = invokeButton.GetProperty("element").GetString()!;
            var invokeRes = await task.DispatchAsync(new ToolRequest("invoke-1", "window.invoke",
                JsonSerializer.Serialize(new { element = buttonToken })), default);
            Assert.Equal(ExecutionStatus.Verified, invokeRes.Status);
            using var invokeDoc = JsonDocument.Parse(invokeRes.ModelData!);
            Assert.Equal("Invoked and observed", invokeDoc.RootElement.GetProperty("observedState").GetString());
            Assert.True(Guid.TryParse(invokeDoc.RootElement.GetProperty("obs").GetString(), out _));

            // DesktopOperations.Revoke() fails closed on window.list and window.observe.
            desk.Revoke();
            var revokedList = await task.DispatchAsync(new ToolRequest("list-after-revoke", "window.list", "{}"), default);
            Assert.Equal(ExecutionStatus.Rejected, revokedList.Status);
            Assert.Equal(FailureKind.ScopeOrPermission, revokedList.Failure);

            var revokedObs = await task.DispatchAsync(new ToolRequest("obs-after-revoke", "window.observe",
                JsonSerializer.Serialize(new { target = target.Id })), default);
            Assert.Equal(ExecutionStatus.Rejected, revokedObs.Status);
            Assert.Equal(FailureKind.ScopeOrPermission, revokedObs.Failure);
        }
        finally
        {
            RestoreCheckbox(app, prior);
            if (!app.HasExited) { app.CloseMainWindow(); if (!app.WaitForExit(2000)) app.Kill(); }
        }
    }, 45);

    private sealed class ControlTestReview(UserAuthority owner, string scope, string? verifierScope = null) : IApprovalChannel
    {
        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.True(request.Action.Details.ResourceScope == scope ||
                (verifierScope != null && request.Action.Details.ResourceScope == verifierScope));
            Assert.False(string.IsNullOrWhiteSpace(request.Action.Details.ReviewPreview));
            return Task.FromResult(owner.Approve(request));
        }
    }
}
