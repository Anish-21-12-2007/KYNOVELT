using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using KYNOVELT.Core;
using KYNOVELT.Tools;
using KYNOVELT.Security;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    // An ordinary installed Win32 application. The prompt and test driver know the
    // intended outcome; the production implementation has no workflow for it.
    private static void RestoreCheckbox(Process process, bool? prior)
    {
        if (prior == null || process.HasExited) return;
        process.Refresh();
        if (process.MainWindowHandle == 0) return;
        var root = AutomationElement.FromHandle(process.MainWindowHandle);
        var item = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
        if (item == null) return; // The caller closes its scratch process even when the control is no longer visible.
        var pattern = (TogglePattern)item.GetCurrentPattern(TogglePattern.Pattern);
        if ((pattern.Current.ToggleState == ToggleState.On) != prior.Value) pattern.Toggle();
        Assert.Equal(prior.Value, pattern.Current.ToggleState == ToggleState.On);
    }

    // Opt-in only. The normal suite uses a fixture. This run opens official interactive
    // authentication, then displays the production inspector for every review.
    private static Task LiveWindowAcceptance() => OnDesktop(async () =>
    {
        using var store = new LocalStoreTests.Fixture();
        var vm = new WorkspaceViewModel(System.Windows.Threading.Dispatcher.CurrentDispatcher, store: store.Open());
        var app = new App(false);
        app.InitializeComponent();
        using var window = new SettingsCaptureWindow(new MainWindow(vm) { Title = "KYNOVELT — live window verification" });
        window.Window.Show();
        bool? priorToggle = null;
        var workspace = Directory.CreateTempSubdirectory("KYNOVELT-live-window-");
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        try
        {
            await vm.SignInChatGptAsync(false, true, WorkspaceViewModel.OpenChatGptBrowser, () => { });
            Assert.True(vm.CanRefreshChatGpt, vm.ChatGptNotice);
            await vm.RefreshChatGptModelsAsync();
            Assert.Equal("gpt-6-luna", vm.ChatGptSelectedModel?.Slug);
            vm.EnableChatGptTools = true;
            vm.UseChatGpt();
            Assert.True(vm.UsingChatGpt && vm.WorkProviderReady, vm.ChatGptNotice);
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(workspace.FullName, true));
            await vm.RefreshDesktopWindowsAsync();
            vm.WindowChoice = Assert.Single(vm.WindowChoices, w => w.Pid == process.Id);
            nint handle = vm.WindowChoice.Handle;
            vm.EnrollDesktopWindow();
            Assert.True(vm.HasEnrolledWindows, vm.WindowNotice);
            var win = AutomationElement.FromHandle(handle);
            var condition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox);
            string Read() => ((TogglePattern)win.FindFirst(TreeScope.Descendants, condition).GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState.ToString();
            await WaitForStableTargetWindowAsync(handle, condition);
            string prior = Read();
            priorToggle = prior == "On";
            vm.Work.Execute(null);
            vm.BarInput = "Inspect the enrolled Character Map window. Find its Advanced view checkbox. Change it to the opposite of the state you actually observe, then obtain a fresh observation and verify the resulting control state with the objective verifier. Leave the rest of the app alone.";
            var running = vm.SubmitBarAsync();
            Guid lastReview = Guid.Empty;
            System.Windows.Window? prompt = null;
            while (!running.IsCompleted)
            {
                if (vm.Pending == null && prompt != null) { prompt.Close(); prompt = null; }
                if (vm.Pending is { } review && review.Challenge != lastReview)
                {
                    lastReview = review.Challenge;
                    prompt?.Close();
                    var details = review.Action.Details;
                    var body = new System.Windows.Controls.DockPanel { Margin = new System.Windows.Thickness(14) };
                    var buttons = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
                    System.Windows.Controls.DockPanel.SetDock(buttons, System.Windows.Controls.Dock.Bottom);
                    body.Children.Add(buttons);
                    foreach (bool allow in new[] { false, true })
                    {
                        var button = new System.Windows.Controls.Button { Content = allow ? "Approve this action" : "Deny", Padding = new System.Windows.Thickness(12, 6, 12, 6) };
                        button.Click += (_, _) => vm.Decide(review, allow);
                        buttons.Children.Add(button);
                    }
                    body.Children.Add(new System.Windows.Controls.TextBox { Text = $"{review.Action.Tool}\n{details.ResourceScope}\n{details.Target}\n\n{details.ReviewPreview ?? details.Payload}", IsReadOnly = true, TextWrapping = System.Windows.TextWrapping.Wrap, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto });
                    prompt = new System.Windows.Window { Title = "KYNOVELT — review live Character Map action", Owner = window.Window, Width = 760, Height = 540, Topmost = true, Content = body, WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen };
                    prompt.Show();
                    prompt.Activate();
                    System.Media.SystemSounds.Asterisk.Play();
                    Console.WriteLine($"Review ready: {review.Action.Tool}.");
                }
                await Task.Delay(150);
            }
            prompt?.Close();
            await running;
            var last = vm.Inspected!;
            Assert.True(last.ObjectiveStatus == ObjectiveState.Completed,
                $"{last.State} / {last.ObjectiveStatus}. {last.Detail}. {string.Join(", ", last.Steps.Select(s => s.Name + " " + s.State))}\n{vm.ChatGptDiagnosticReport}");
            Assert.Contains(last.Steps, s => s.Name == "window.set_state" && s.State == "Verified");
            Assert.Equal(prior == "On" ? "Off" : "On", Read());
            Console.WriteLine($"Live model {vm.ChatGptSelectedModel!.Slug}. Independent checkbox readback {prior} -> {Read()}. Actions: {string.Join(", ", last.Steps.Select(s => s.Name))}.");
        }
        finally
        {
            if (vm.ChatGptSelected != null) { await vm.DisconnectChatGptAsync(false); await vm.DisconnectChatGptAsync(true); }
            RestoreCheckbox(process, priorToggle);
            if (!process.HasExited) { process.CloseMainWindow(); if (!process.WaitForExit(1800)) process.Kill(); }
            workspace.Delete(true);
            await vm.DisposeAsync();
            var recovery = Path.Combine(store.Root, "recovery");
            if (Directory.Exists(recovery)) Directory.Delete(recovery);
        }
    }, 650);

    [Fact]
    public Task WorkWindowReferencesControlRealInstalledCharacterMap() =>
        Environment.GetEnvironmentVariable("KYNOVELT_LIVE_WINDOW_TEST") == "1" ? LiveWindowAcceptance() : WindowModeAcceptance(PermissionMode.AskMe);

    [Theory]
    [InlineData(PermissionMode.ApproveForMe)]
    [InlineData(PermissionMode.FullAccess)]
    public Task WindowReviewsFollowPermissionMode(PermissionMode mode) => WindowModeAcceptance(mode);

    private static Task WindowModeAcceptance(PermissionMode mode) => OnDesktop(async () =>
    {
        string target = "", expected = "";
        bool? priorToggle = null;
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe"))
        { UseShellExecute = false })!;
        var root = Directory.CreateTempSubdirectory("KYNOVELT-window-test-");
        try
        {
            await using var vm = AgentDesktop(new AgentFixture(Reply));
            if (mode != PermissionMode.AskMe) Assert.True(vm.SelectMode(mode, () => true));
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
            do
            {
                await vm.RefreshDesktopWindowsAsync();
                vm.WindowChoice = vm.WindowChoices.SingleOrDefault(w => w.Pid == process.Id);
                if (vm.WindowChoice == null) await Task.Delay(50, deadline.Token);
            } while (vm.WindowChoice == null);
            var candidate = vm.WindowChoice;
            await WaitForStableTargetWindowAsync(candidate.Handle, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
            vm.EnrollDesktopWindow();
            if (!vm.HasEnrolledWindows)
            {
                await vm.RefreshDesktopWindowsAsync();
                vm.WindowChoice = Assert.Single(vm.WindowChoices, w => w.Pid == process.Id);
                vm.EnrollDesktopWindow();
            }
            Assert.True(vm.HasEnrolledWindows, vm.WindowNotice);
            vm.Work.Execute(null);
            vm.Input = "Change the checkbox to its other state and confirm it from the window.";
            var run = vm.SubmitComposerAsync();
            var reviews = new List<string>();
            try
            {
                while (!run.IsCompleted)
                {
                    if (vm.Pending is { } p)
                    {
                        reviews.Add(p.Action.Tool);
                        Assert.True(vm.Decide(p, true));
                    }
                    await Task.Delay(12, deadline.Token);
                }
                await run;
                Assert.Equal(ObjectiveState.Completed, vm.Inspected!.ObjectiveStatus);
                string[] expectedReviews = mode switch
                {
                    PermissionMode.FullAccess => [],
                    PermissionMode.ApproveForMe => ["window.observe", "window.set_state", "window.observe", "objective.verify"],
                    _ => ["window.list", "window.observe", "window.set_state", "window.observe", "objective.verify"]
                };
                Assert.Equal(expectedReviews, reviews);
                // Read the actual HWND again via UIA outside the KYNOVELT driver.
                var win = AutomationElement.FromHandle(candidate.Handle);
                var checkbox = win.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
                var pattern = (TogglePattern)checkbox.GetCurrentPattern(TogglePattern.Pattern);
                Assert.Equal(expected, pattern.Current.ToggleState.ToString());
                vm.NewThread();
                Assert.False(vm.HasEnrolledWindows);
            }
            finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }
        }
        finally
        {
            RestoreCheckbox(process, priorToggle);
            if (!process.HasExited) { process.CloseMainWindow(); if (!process.WaitForExit(1800)) process.Kill(); }
            root.Delete(true);
        }

        Task<AgentReply> Reply(AgentRequest request, CancellationToken cancellation)
        {
            int turn = request.Exchanges.Count;
            JsonElement Last()
            {
                using var result = JsonDocument.Parse(request.Exchanges[^1].Results.Single().Data!);
                return result.RootElement.Clone();
            }
            object Check(string id) => new { kind = "controlState", path = id, expected };
            AgentReply next;
            switch (turn)
            {
                case 0: next = ActionReply("window.list", new { }, turn); break;
                case 1: target = Last()[0].GetProperty("target").GetString()!; next = ActionReply("window.observe", new { target }, turn); break;
                case 2:
                    var control = Last().GetProperty("controls").EnumerateArray().First(x => x.GetProperty("pattern").GetString() == "toggle");
                    priorToggle = control.GetProperty("state").GetString() == "On";
                    expected = priorToggle == false ? "On" : "Off";
                    next = ActionReply("window.set_state", new { element = control.GetProperty("element").GetString(), state = expected }, turn); break;
                case 3: next = ActionReply("window.observe", new { target }, turn); break;
                case 4:
                    var observed = Last().GetProperty("controls").EnumerateArray().First(x => x.GetProperty("pattern").GetString() == "toggle");
                    Assert.Equal(expected, observed.GetProperty("state").GetString());
                    next = ActionReply("objective.verify", new { checks = new[] { Check(observed.GetProperty("element").GetString()!) } }, turn); break;
                default: next = new("Observed the requested state.", []); break;
            }
            return Task.FromResult(next);
        }
    }, 30);

    private static async Task WaitForStableTargetWindowAsync(nint handle, Condition readyCondition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        (int Left, int Top, int Right, int Bottom, string State)? previous = null;
        var root = AutomationElement.FromHandle(handle);
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (GetWindowRect(handle, out var rect) &&
                root.FindFirst(TreeScope.Descendants, readyCondition) is { } el &&
                el.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern))
            {
                var current = (rect.Left, rect.Top, rect.Right, rect.Bottom, ((TogglePattern)pattern).Current.ToggleState.ToString());
                if (previous != null && previous == current) return;
                previous = current;
            }
            else
            {
                previous = null;
            }
            await Task.Delay(50, deadline.Token);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WindowBounds { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out WindowBounds rect);

    [Fact]
    public Task FullAccessPermitsReadOnlyObjectiveVerificationWhileRequiringReviewForFileTrash() => OnDesktop(async () =>
    {
        var root = Directory.CreateTempSubdirectory("KYNOVELT-fullaccess-mandatory-");
        using var store = new LocalStoreTests.Fixture();
        try
        {
            var provider = new AgentFixture((request, _) =>
            {
                return Task.FromResult(request.Exchanges.Count switch
                {
                    0 => ActionReply("file.create", new { fileName = "stay.txt", content = "stay" }, 0),
                    1 => ActionReply("file.create", new { fileName = "keep.txt", content = "hello" }, 1),
                    2 => ActionReply("file.trash", new { path = "keep.txt" }, 2),
                    3 => ActionReply("objective.verify", new { checks = new[] { new { kind = "text", path = "stay.txt", expected = "stay" } } }, 3),
                    _ => new AgentReply("Finished.", [])
                });
            });

            await using var vm = AgentDesktop(provider, store.Open());
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, writable: true));
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            vm.Work.Execute(null);
            vm.Input = "Create keep.txt, trash it, and verify objective.";
            var running = vm.SubmitComposerAsync();

            var reviewedTools = new List<string>();
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!running.IsCompleted)
                {
                    if (vm.Pending is { } review)
                    {
                        reviewedTools.Add(review.Action.Tool);
                        Assert.Equal(Risk.HighImpact, review.Action.Risk);
                        Assert.True(vm.Decide(review, true));
                    }
                    await Task.Delay(10, limit.Token);
                }
                await running;
            }
            finally
            {
                if (!running.IsCompleted) { vm.CancelCurrent(); await running; }
            }

            Assert.Equal(["file.trash"], reviewedTools);
            Assert.Equal(ObjectiveState.Completed, vm.Inspected!.ObjectiveStatus);
            Assert.False(File.Exists(Path.Combine(root.FullName, "keep.txt")));
        }
        finally
        {
            var recovery = Path.Combine(store.Root, "recovery");
            if (Directory.Exists(recovery)) Directory.Delete(recovery, true);
            if (Directory.Exists(root.FullName)) root.Delete(true);
        }
    });

    [Fact]
    public Task FullAccessReviewsHighImpactActionsAndPermitsRoutineCaptureAndLocalCheckbox() => OnDesktop(async () =>
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        var root = Directory.CreateTempSubdirectory("KYNOVELT-fullaccess-desktop-");
        bool? priorToggle = null;
        try
        {
            string targetId = "";
            string toggleToken = "";
            string enterToken = "";
            string screenObsId = "";
            int clickX = 0, clickY = 0;

            await using var vm = AgentDesktop(new AgentFixture(Reply));
            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            vm.ComputerUseEnabled = true;
            Assert.True(vm.GrantWorkspace(root.FullName, true));

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
            do
            {
                await vm.RefreshDesktopWindowsAsync();
                vm.WindowChoice = vm.WindowChoices.SingleOrDefault(w => w.Pid == process.Id);
                if (vm.WindowChoice == null) await Task.Delay(50, deadline.Token);
            } while (vm.WindowChoice == null);

            await WaitForStableTargetWindowAsync(vm.WindowChoice.Handle, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));
            // Own the foreground before sampling the checkbox. A newly started
            // Character Map can otherwise remain behind another test window.
            var inputOwner = CreateInputOwner("Character Map policy fixture");
            try
            {
                using var ready = DesktopTarget.Enroll(vm.WindowChoice, []);
                await ConfirmTestForegroundAsync(inputOwner, ready, deadline.Token);
            }
            finally { inputOwner.Close(); }
            vm.EnrollDesktopWindow();
            Assert.True(vm.HasEnrolledWindows, vm.WindowNotice);

            vm.Work.Execute(null);
            vm.Input = "List, observe, capture local metadata, enter text, and review pointer click in Full Access.";
            var run = vm.SubmitComposerAsync();
            var reviewed = new List<string>();
            try
            {
                while (!run.IsCompleted)
                {
                    if (vm.Pending is { } p)
                    {
                        reviewed.Add(p.Action.Tool);
                        // Approve window.observe / window.enter_text / objective.verify; deny pointer.act to verify mandatory review without injecting physical click.
                        bool approve = p.Action.Tool != "pointer.act";
                        Assert.True(vm.Decide(p, approve));
                    }
                    if (deadline.IsCancellationRequested) Assert.Fail(WindowRunSummary(vm));
                    await Task.Delay(12);
                }
                await run;

                // window.list, window.focus, screen.observe (Routine) and window.set_state (Sensitive BuiltIn) were auto-permitted.
                Assert.Contains(vm.Inspected!.Steps, step => step.Name == "window.observe" && step.IsVerified);
                Assert.DoesNotContain("window.observe", reviewed);
                Assert.DoesNotContain("window.enter_text", reviewed);
                Assert.True(reviewed.Contains("objective.verify"), WindowRunSummary(vm));
                Assert.DoesNotContain("window.list", reviewed);
                Assert.DoesNotContain("window.focus", reviewed);
                Assert.DoesNotContain("screen.observe", reviewed);
                Assert.DoesNotContain("window.set_state", reviewed);
            }
            finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }

            Task<AgentReply> Reply(AgentRequest request, CancellationToken _)
            {
                int turn = request.Exchanges.Count;
                JsonElement Last()
                {
                    using var result = JsonDocument.Parse(request.Exchanges[^1].Results.Single().Data!);
                    return result.RootElement.Clone();
                }

                switch (turn)
                {
                    case 0:
                        return Task.FromResult(ActionReply("window.list", new { }, turn));
                    case 1:
                        targetId = Last()[0].GetProperty("target").GetString()!;
                        return Task.FromResult(ActionReply("window.focus", new { target = targetId }, turn));
                    case 2:
                        return Task.FromResult(ActionReply("window.observe", new { target = targetId, role = "CheckBox" }, turn));
                    case 3:
                    {
                        var controls = Last().GetProperty("controls").EnumerateArray().ToArray();
                        var toggle = controls.First(c => c.GetProperty("pattern").GetString() == "toggle");
                        priorToggle = toggle.GetProperty("state").GetString() == "On";
                        toggleToken = toggle.GetProperty("element").GetString()!;
                        string desired = priorToggle.Value ? "Off" : "On";
                        return Task.FromResult(ActionReply("window.set_state", new { element = toggleToken, state = desired }, turn));
                    }
                    case 4:
                        var returned = Last().GetProperty("controls").EnumerateArray().ToArray();
                        Assert.NotEmpty(returned);
                        Assert.All(returned, row => Assert.Equal("CheckBox", row.GetProperty("role").GetString()));
                        return Task.FromResult(ActionReply("screen.observe", new { target = targetId }, turn));
                    case 5:
                    {
                        var screen = Last();
                        screenObsId = screen.GetProperty("obs").GetString()!;
                        var size = screen.GetProperty("size");
                        clickX = Math.Max(1, size.GetProperty("width").GetInt32() / 2);
                        clickY = Math.Max(1, size.GetProperty("height").GetInt32() / 2);
                        return Task.FromResult(ActionReply("window.observe", new { target = targetId }, turn));
                    }
                    case 6:
                    {
                        var controls = Last().GetProperty("controls").EnumerateArray().ToArray();
                        var edit = controls.FirstOrDefault(c => c.GetProperty("role").GetString() == "Edit" &&
                            c.GetProperty("pattern").GetString() == "text" &&
                            c.GetProperty("state").GetString() == "Empty" &&
                            c.GetProperty("enabled").GetBoolean());
                        if (edit.ValueKind == JsonValueKind.Object)
                        {
                            enterToken = edit.GetProperty("element").GetString()!;
                            return Task.FromResult(ActionReply("window.enter_text", new { element = enterToken, text = "FullAccess" }, turn));
                        }
                        return Task.FromResult(ActionReply("objective.verify", new
                        {
                            checks = new[] { new { kind = "unsupported", path = "FullAccess desktop policy check" } }
                        }, turn));
                    }
                    case 7:
                        return Task.FromResult(ActionReply("objective.verify", new
                        {
                            checks = new[] { new { kind = "unsupported", path = "FullAccess desktop policy check" } }
                        }, turn));
                    case 8:
                        return Task.FromResult(ActionReply("screen.observe",new { target=targetId },turn));
                    case 9:
                        screenObsId=Last().GetProperty("obs").GetString()!;
                        return Task.FromResult(ActionReply("pointer.act", new
                        {
                            target = targetId,
                            obs = screenObsId,
                            op = "click",
                            at = new { x = clickX, y = clickY },
                            space = "image"
                        }, turn));
                    default:
                        return Task.FromResult(new AgentReply("Completed Full Access policy checks.", []));
                }
            }
        }
        finally
        {
            RestoreCheckbox(process, priorToggle);
            if (!process.HasExited) { process.CloseMainWindow(); if (!process.WaitForExit(1800)) process.Kill(); }
            if (Directory.Exists(root.FullName)) root.Delete(true);
        }
    }, 35);
}
