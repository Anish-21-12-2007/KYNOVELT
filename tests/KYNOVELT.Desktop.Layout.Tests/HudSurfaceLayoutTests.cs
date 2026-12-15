using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Desktop.Controls;
using KYNOVELT.Providers;
using KYNOVELT.Tools;
using Xunit;
using Xunit.Abstractions;

namespace KYNOVELT.Desktop.Layout.Tests;

public sealed partial class HudSurfaceLayoutTests(LayoutDispatcher host, ITestOutputHelper output) : IClassFixture<LayoutDispatcher>
{
    [Theory]
    [InlineData(1050, 680)]
    [InlineData(600, 440)]
    public void MemoryHintTracksTextWithoutObscuringInput(int width, int height) => host.Run(() =>
    {
        var data = new MemoryLayoutData();
        var view = new MemoryView { DataContext = data };
        var root = Page(view, width, height);
        var search = Named<TextBox>(root, "Search memory");
        var hint = Label(root, "Search memories...");
        Assert.False(hint.IsHitTestVisible);
        Assert.Equal(Visibility.Visible, hint.Visibility);
        Fits(hint, search, root);
        Fits(Named<TextBox>(root, "Memory content"), root, root);
        Assert.True(Named<TextBox>(root, "Memory content").ActualWidth > 145);
        Assert.Equal(Visibility.Visible, Label(root, "No memories stored yet.").Visibility);
        Assert.Equal(Visibility.Visible, Label(root, "No learned skills yet.").Visibility);
        Save(root, "memory-empty");

        search.SetCurrentValue(TextBox.TextProperty, "fixture");
        Settle(root);
        Assert.Equal("fixture", data.MemorySearchQuery);
        Assert.Equal(Visibility.Collapsed, hint.Visibility);
        Assert.Equal(Visibility.Visible, Label(root, "No matching memories.").Visibility);
        data.MemoryEntries.Add(new { Category = "ProjectFact", Key = "Fixture", UpdatedAtText = "Local", Content = "Synthetic layout sample." });
        data.SkillEntries.Add(new { Name = "Fixture skill", StepsCount = 2, Summary = "Synthetic workflow.", LastUsedText = "Never" });
        Settle(root);
        Assert.Equal(Visibility.Collapsed, Label(root, "No matching memories.").Visibility);
        Assert.Equal(Visibility.Collapsed, Label(root, "No matching skills.").Visibility);
        Fits(Label(root, "Synthetic layout sample."), root, root);
        Save(root, "memory-query");
        search.SetCurrentValue(TextBox.TextProperty, "");
        Settle(root);
        Assert.Equal(Visibility.Visible, hint.Visibility);
    });

    [Theory]
    [InlineData(1050, 680)]
    [InlineData(780, 500)]
    [InlineData(600, 440)]
    public void GraphicalActionsStayVisibleWhileTargetsScroll(int width, int height) => host.Run(() =>
    {
        var view = new GraphicalView { DataContext = new GraphicalLayoutData() };
        var root = Page(view, width, height);
        var scroll = (ScrollViewer)view.FindName("GraphicalScroll");
        var viewport = (ScrollContentPresenter)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
        Fits(ButtonWith(root, "Find windows"), viewport, root);
        var pinned = new[] { "Pause", "Emergency stop", "Preview Plan", "Execute Task", "Open Voice HUD" }.Select(text => ButtonWith(root, text)).ToArray();
        var bounds = pinned.Select(button => RectIn(button, root)).ToArray();
        Assert.All(pinned, button => Fits(button, root, root));
        Assert.All(pinned, FullCaption);
        Assert.True(scroll.ViewportHeight >= 120);
        Assert.True(Named<TextBox>(root, "Computer Use command composer").ActualWidth >= 100);
        Save(root, "graphical-top");
        scroll.ScrollToEnd();
        Settle(root);
        Assert.True(scroll.VerticalOffset > 0);
        Assert.Equal(0, scroll.ScrollableWidth);
        Assert.Equal(bounds, pinned.Select(button => RectIn(button, root)).ToArray());
        Save(root, "graphical-end");
        foreach (var button in Descendants<Button>(viewport).Where(button => button.ActualHeight > 0))
        {
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + RectIn(button, viewport).Top - 3);
            Settle(root);
            Fits(button, viewport, root);
            FullCaption(button);
        }
        view.DataContext = new GraphicalLayoutData { ComputerUseBadge = "Computer Use: On · " + new string('W', 200) };
        Settle(root);
        Assert.All(pinned, button => Fits(button, root, root));
        Fits(Label(root, "Computer use"), root, root);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VoiceWindowCompactAndTranscriptModesFitCleanly(bool showTranscript) => host.Run(() =>
    {
        var window = new VoiceModeWindow
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        try
        {
            var data = new VoiceLayoutData { ShowFloatingVoiceCaption = showTranscript };
            var panel = Assert.IsType<VoiceModePanel>(window.Content);
            window.Content = null;
            panel.DataContext = data;
            int targetHeight = showTranscript ? 126 : 100;
            var root = Page(panel, 272, targetHeight, shell: false);
            Assert.Equal(272, panel.ActualWidth);
            Assert.InRange(panel.ActualHeight, 99, 127);
            Assert.False(panel.IsLoaded);
            var orb = Named<KYNOVELT.Desktop.Controls.AiCoreOrbControl>(root, "KYNOVELT voice core");
            var mic = Named<Button>(root, "Mute mic");
            Fits(orb, root, root);
            Fits(mic, orb, root);
            var bounds = RectIn(orb, root);
            var buttonBounds = RectIn(mic, root);
            Assert.InRange(bounds.Width, 95, 97);
            Assert.InRange(Math.Abs(bounds.X + bounds.Width / 2 - buttonBounds.X - buttonBounds.Width / 2), 0, 1);
            Assert.Equal(0, Named<Button>(root, "Switch to typing capsule").Opacity);
            Assert.Equal(0, Named<Button>(root, "Exit Voice Mode").Opacity);
            if (showTranscript)
            {
                WaitForTransitions(root);
                Fits(Named<TextBlock>(root, "Live voice caption"), root, root);
            }
            Save(root, showTranscript ? "voice-transcript" : "voice-compact");
            output.WriteLine($"Voice panel rendered {(showTranscript ? "transcript" : "compact")} at {panel.ActualWidth:F0}x{panel.ActualHeight:F0} DIP.");
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(420, false)]
    [InlineData(420, true)]
    [InlineData(560, false)]
    [InlineData(560, true)]
    public void CapsuleFitsPermissionInputAndApproval(int width, bool busy) => host.Run(() =>
        CheckCapsule(width, busy, review: busy));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DesignPreviewsCapsule(bool busy, bool review) => host.Run(() => CheckCapsule(640, busy, review));

    private static void CheckCapsule(int width, bool busy, bool review)
    {
        var window = new WorkWindow();
        try
        {
            var panel = Assert.IsType<Border>(window.Content);
            window.Content = null;
            panel.Resources.MergedDictionaries.Add(window.Resources);
            panel.DataContext = new CapsuleLayoutData { Busy = busy, CanReview = review };
            var root = Page(panel, width, review ? 142 : busy ? 101 : 60, shell: false);
            WaitForTransitions(root, 350);
            Fits(Named<TextBox>(root, "Work task"), root, root);
            Fits(Named<Button>(root, "Computer Use permission mode"), root, root);
            Fits(Named<Button>(root, busy ? "Stop current task" : "Run task"), root, root);
            if (busy) Fits(Named<Button>(root, "Pause or resume work"), root, root);
            if (busy && !review) Fits(Named<TextBlock>(root, "Elapsed step time"), root, root);
            if (review)
            {
                Fits(Named<Button>(root, "Review pending action"), root, root);
                Fits(Named<TextBlock>(root, "Pending approval summary"), root, root);
                foreach (string caption in new[] { "Allow", "Always", "Deny" })
                    Fits(ButtonWith(root, caption), root, root);
            }
            Save(root, review ? "computer-use-approval" : busy ? "computer-use-running" : "computer-use-idle");
        }
        finally { window.Close(); }
    }

    [Theory]
    [InlineData(1050, 680)]
    [InlineData(780, 500)]
    [InlineData(1280, 800)]
    public void SettingsVoiceAudioTabFitsControlsWithoutClipping(int width, int height) => host.Run(() =>
    {
        var view = new SettingsView { DataContext = new VoiceLayoutData { SettingsTabIndex = 2 } };
        var root = Page(view, width, height);
        var scroll = Descendants<ScrollViewer>(view).First();
        Assert.Equal(0, scroll.ScrollableWidth);
        Fits(Named<TextBlock>(root, "Active synthesis engine"), scroll, root);
        Fits(Named<ComboBox>(root, "Speech recognition language"), scroll, root);
        Fits(Named<ComboBox>(root, "English recognition model"), scroll, root);
        Fits(Named<ComboBox>(root, "Voice speaker selector"), scroll, root);
        Fits(Named<Slider>(root, "Voice volume"), scroll, root);
        Fits(Named<Slider>(root, "Speech speed"), scroll, root);
        var download = ButtonWith(view, "Download KYNOVELT Voice Pack");
        Fits(download, scroll, root);
        Fits(ButtonWith(view, "3-second Mic Diagnostics Test"), scroll, root);
        foreach (string caption in new[] { "Download KYNOVELT Voice Pack", "3-second Mic Diagnostics Test", "Download multilingual SenseVoice", "Open Voice Mode" })
            FullCaption(ButtonWith(view, caption));
        WaitForTransitions(root);
        Save(root, $"settings-voice-{width}x{height}");
        scroll.ScrollToEnd();
        WaitForTransitions(root);
        Fits(Named<TextBox>(root, "Voice vocabulary"), scroll, root);
        Save(root, $"settings-vocabulary-{width}x{height}");
    });

    [Fact]
    public void PermissionOptionsFitInSettings() => host.Run(() =>
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher) { SettingsTabIndex = 1 };
        var view = new SettingsView { DataContext = vm };
        var root = Page(view, 1050, 680);
        WaitForTransitions(root);
        var restart = ButtonWith(root, "Restart KYNOVELT as Administrator");
        Fits(restart, root, root);
        FullCaption(restart);
        var owner = Assert.Single(Descendants<CheckBox>(root), c => Equals(c.Content, "Zero-Approval Owner Mode (Personal PC)"));
        Assert.False(owner.IsChecked);
        Fits(owner, root, root);
        Save(root, "permissions-owner");
    });

    [Theory]
    [InlineData(1050, 680)]
    [InlineData(1280, 800)]
    public void NativeShellFitsCaptionButtonsHomeAndExpandedChatTimeline(int width, int height) => host.Run(() =>
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        var window = new MainWindow(vm)
        {
            Width = width,
            Height = height,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        try
        {
            window.Show();
            var root = Assert.IsType<Grid>(window.Content);
            WaitForTransitions(root, 475);
            var minimize = Named<Button>(root, "Minimize");
            var maximize = Named<Button>(root, "Maximize or restore");
            var close = Named<Button>(root, "Close");
            foreach (var button in new[] { minimize, maximize, close }) Fits(button, root, root);
            Assert.True(RectIn(minimize, root).Right <= RectIn(maximize, root).Left + 0.5);
            Assert.True(RectIn(maximize, root).Right <= RectIn(close, root).Left + 0.5);
            Assert.Equal(42, System.Windows.Shell.WindowChrome.GetWindowChrome(window).CaptionHeight);
            nint hwnd = new WindowInteropHelper(window).Handle;
            Assert.Equal(0, GetWindowLongW(hwnd, -16) & 0x00C00000);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) && !SystemParameters.HighContrast)
            {
                Assert.Equal(0, DwmGetWindowAttribute(hwnd, 38, out int backdrop, sizeof(int)));
                Assert.Equal(2, backdrop);
            }
            var point = maximize.PointToScreen(new Point(maximize.ActualWidth / 2, maximize.ActualHeight / 2));
            nint packed = unchecked((nint)((((int)point.Y & 0xffff) << 16) | ((int)point.X & 0xffff)));
            Assert.Equal(new IntPtr(9), SendMessageW(hwnd, 0x0084, 0, packed));

            foreach (string label in new[] { "Control an app", "Start KYNOVELT voice", "Open a project", "Search the web" })
                Fits(Named<Button>(root, label), root, root);
            Save(root, "main-home");

            var run = new RunItem("Check the example workspace", "Offline fixture", Guid.NewGuid());
            var launch = run.Step(Guid.NewGuid(), "application.launch");
            launch.Target = "Microsoft Edge";
            launch.State = "Verified";
            var file = run.Step(Guid.NewGuid(), "project.patch");
            file.Target = @"C:\Fixture\src\Main.cs";
            file.State = "Verified";
            var cli = run.Step(Guid.NewGuid(), "cli.run");
            cli.State = "Verified";
            cli.Badge = "CLI · dotnet build · exit 0";
            cli.CommandOutput = "Build succeeded.\n0 errors, 0 warnings";
            run.Step(Guid.NewGuid(), "window.observe").State = "Running";
            vm.SelectedThread.Title = "Check the example workspace";
            vm.SelectedThread.Messages.Add(new("You", "Open the example and update the greeting."));
            vm.SelectedThread.Messages.Add(new("Execution", "Offline fixture action details.") { Run = run });
            vm.SelectedThread.Messages.Add(new("Fixture · model", "I opened Edge and updated the greeting.\n\n```csharp\nConsole.WriteLine(\"Hello, world!\");\n```"));
            Settle(root);
            var activity = Descendants<Expander>(root).Single(expander => expander.IsVisible && expander.Header is StackPanel);
            activity.IsExpanded = true;
            WaitForTransitions(root);
            Fits(Label(root, "Opened Microsoft Edge"), root, root);
            Fits(Label(root, "Edited Main.cs"), root, root);
            Assert.False(Named<Button>(root, "Control an app").IsVisible);
            Fits(Label(root, cli.Badge), root, root);
            var command = Descendants<Expander>(activity).Single(row => row.DataContext == cli);
            command.IsExpanded = true;
            WaitForTransitions(root);
            var preview = Named<TextBox>(command, "Command output");
            Assert.True(preview.IsReadOnly);
            Assert.Contains("Build succeeded.", preview.Text);
            Fits(preview, root, root);
            Save(root, "main-chat-timeline");
        }
        finally
        {
            window.Close();
            Settle(window);
        }
    });

    [Fact]
    public void WorkspaceMotionFollowsPageVisibilityProfileAndWindowLifetime() => host.Run(() =>
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        var window = new MainWindow(vm)
        {
            Width = 1050, Height = 680, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        WorkspaceSignal? ribbon = null;
        SystemPulse? pulse = null;
        try
        {
            window.Show();
            var root = Assert.IsType<Grid>(window.Content);
            Settle(root);
            pulse = Assert.Single(Descendants<SystemPulse>(root));
            Assert.True(pulse.IsSampling);
            vm.ToggleSidebarCommand.Execute(null);
            WaitForTransitions(root, 350);
            Assert.False(vm.IsSidebarOpen);
            Assert.False(pulse.IsSampling);
            vm.ToggleSidebarCommand.Execute(null);
            WaitForTransitions(root, 350);
            Assert.True(vm.IsSidebarOpen);
            Assert.True(pulse.IsSampling);
            Fits(pulse, root, root);
            ribbon = Descendants<WorkspaceSignal>(root).Single(s => s.Kind == SignalKind.Ribbon);
            Fits(ribbon, root, root);
            Assert.False(ribbon.IsHitTestVisible);
            Assert.Equal(Motion.Enabled, ribbon.IsAnimating);
            vm.PerformanceProfile = HudPerformanceProfile.Lite;
            Settle(root);
            Assert.False(ribbon.IsAnimating);
            vm.PerformanceProfile = HudPerformanceProfile.Balanced;
            Settle(root);
            Assert.Equal(Motion.Enabled, ribbon.IsAnimating);
            window.WindowState = WindowState.Minimized;
            Settle(root);
            Assert.False(ribbon.IsAnimating);
            Assert.False(pulse.IsSampling);
            window.WindowState = WindowState.Normal;
            Settle(root);
            Assert.Equal(Motion.Enabled, ribbon.IsAnimating);
            Assert.True(pulse.IsSampling);
            vm.Settings.Execute(null);
            Settle(root);
            Assert.False(ribbon.IsAnimating);
            vm.New.Execute(null);
            WaitForTransitions(root, 475);
            Assert.Equal(Motion.Enabled, ribbon.IsAnimating);
            var chip = Named<Button>(root, "Control an app");
            Assert.Equal(1, chip.Opacity);
            Assert.True(chip.RenderTransform.Value.IsIdentity);
            vm.SelectedThread.Messages.Add(new("You", "Offline motion fixture"));
            Settle(root);
            Assert.False(ribbon.IsAnimating);
        }
        finally
        {
            window.Close();
            Settle(window);
        }
        Assert.False(ribbon.IsAnimating);
        Assert.False(pulse.IsSampling);
    });

    [Fact]
    public void StyledDropdownStillShowsTheConfiguredItemLabel() => host.Run(() =>
    {
        var select = new ComboBox
        {
            ItemsSource = new[] { new { Label = "Local account" } },
            DisplayMemberPath = "Label",
            SelectedIndex = 0
        };
        var root = Page(select, 240, 34);
        Fits(Label(root, "Local account"), select, root);
    });

    [Fact]
    public void AuraDoesNotActivateAndReturnsTransparentHitTests() => host.Run(() =>
    {
        var aura = new ComputerUseAuraWindow();
        try
        {
            aura.ShowOnForegroundMonitor();
            var handle = new WindowInteropHelper(aura).Handle;
            Assert.NotEqual(IntPtr.Zero, handle);
            Assert.Equal(0x080800A0, GetWindowLongW(handle, -20) & 0x080800A0);
            Assert.Equal(new IntPtr(-1), SendMessageW(handle, 0x0084, 0, 0));
            Assert.False(aura.ShowActivated);
            Assert.False(aura.IsHitTestVisible);
            aura.FadeOut();
            WaitForTransitions(aura);
            Assert.False(aura.IsVisible);
        }
        finally { aura.Close(); }
    });

    private sealed class MotionProvider : IDesktopConnection, IAgentProvider
    {
        internal readonly TaskCompletionSource<AgentReply> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token) => Response.Task.WaitAsync(token);
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token) => throw new NotSupportedException();
        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public Task ActiveChatSignalsStopWhenTheReplyArrives() => host.RunAsync(async () =>
    {
        var provider = new MotionProvider();
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider,
            automaticAppDiscovery: _ => new ApplicationCatalog([]));
        vm.NewProfile();
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.DisplayName = "Offline motion fixture";
        vm.Form.Model = "gpt-6-luna";
        vm.Form.Tools = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
        var window = new MainWindow(vm) { Width = 1050, Height = 680, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = Assert.IsType<Grid>(window.Content);
            vm.Input = "What is a prime number?";
            var pending = vm.SubmitComposerAsync();
            WaitForTransitions(root, 350);
            var indicators = Descendants<WorkspaceSignal>(root).Where(s => s.IsVisible).ToArray();
            Assert.Equal(2, indicators.Length);
            Assert.Contains(indicators, s => s.Kind == SignalKind.Thinking);
            Assert.Contains(indicators, s => s.Kind == SignalKind.Sweep);
            foreach (var signal in indicators)
            {
                Assert.Equal(Motion.Enabled, signal.IsAnimating);
                Assert.False(signal.IsHitTestVisible);
                Fits(signal, root, root);
            }
            Save(root, "main-working");
            provider.Response.SetResult(new AgentReply("A prime number has exactly two positive divisors.", []));
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Settle(root);
            Assert.All(indicators, s => Assert.False(s.IsAnimating));
            Assert.True(Named<Button>(root, "Send message").IsVisible);
        }
        finally
        {
            provider.Response.TrySetCanceled();
            vm.CancelCurrent();
            window.Close();
            Settle(window);
        }
    });

    private sealed class CaptureProvider : IDesktopConnection, IAgentProvider
    {
        public int Calls { get; private set; }
        public ApprovedAgentImage? Image { get; private set; }
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token)
        {
            Image = request.Image;
            return Task.FromResult(++Calls == 1
                ? new AgentReply("", [new ToolRequest("fixture", "desktop.capture_screen", "{}")])
                : new AgentReply("Observed the offline desktop fixture.", []));
        }
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token) => throw new NotSupportedException();
        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public Task DesktopMonitorVisionTests_MaximizedWorkspaceYieldsBeforeFullMonitorCapture() => host.RunAsync(async () =>
    {
        var provider = new CaptureProvider();
        var pictures = Directory.CreateTempSubdirectory("KYNOVELT-layout-pictures-");
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider,
            automaticAppDiscovery: _ => new ApplicationCatalog([])) { PicturesDirectory = pictures.FullName };
        vm.NewProfile();
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.DisplayName = "Offline desktop fixture";
        vm.Form.Model = "gpt-6-luna";
        vm.Form.Tools = vm.Form.Vision = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
        vm.ComputerUseEnabled = true;
        Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
        // The test process cannot be enrolled. Its colored surface must still appear in a monitor image.
        var backdrop = new Window { WindowStyle = WindowStyle.None, WindowState = WindowState.Maximized,
            Background = Brushes.MediumPurple, ShowInTaskbar = false, Content = new TextBlock { Text = "Offline capture" } };
        var main = new MainWindow(vm) { WindowState = WindowState.Maximized, ShowInTaskbar = false };
        try
        {
            // Let WPF paint the fixture before the maximized workspace occludes it.
            var painted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            backdrop.ContentRendered += (_, _) => painted.TrySetResult();
            backdrop.Show();
            await painted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            main.Show();
            main.Activate();
            WaitForTransitions(main);
            Assert.Equal(WindowState.Maximized, main.WindowState);
            main.StateChanged += (_, _) =>
            {
                if (main.WindowState == WindowState.Minimized)
                {
                    backdrop.Topmost = true;
                    backdrop.Activate();
                }
            };
            vm.Input = "Take a screenshot and tell me exactly what apps are visible on my screen right now";
            await vm.SubmitComposerAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Assert.Equal(WindowState.Minimized, main.WindowState);
            Assert.True(vm.DesktopCompanionActive);
            Assert.Equal(2, provider.Calls);
            Assert.NotNull(provider.Image);
            Assert.NotNull(vm.DesktopPreview);
            var bitmap = new FormatConvertedBitmap(vm.DesktopPreview, PixelFormats.Bgr32, null, 0);
            byte[] pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
            output.WriteLine($"Fixture center RGB {pixel[2]} {pixel[1]} {pixel[0]}, monitor {bitmap.PixelWidth}x{bitmap.PixelHeight}, backdrop active {backdrop.IsActive}");
            Assert.InRange(pixel[0], 205, 235);
            Assert.InRange(pixel[1], 95, 130);
            Assert.InRange(pixel[2], 135, 165);
        }
        finally
        {
            vm.CancelCurrent();
            main.Close();
            backdrop.Close();
            Settle(main);
            pictures.Delete(recursive: true);
        }
    });

    [Fact]
    public void CompanionCapsuleAndBadgeStayAvailableWhenMainWindowIsMinimized() => host.Run(() =>
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher);
        var window = new MainWindow(vm) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            vm.ComputerUseEnabled = true;
            vm.SetDesktopCompanionActive(true);
            window.WindowState = WindowState.Minimized;
            WaitForTransitions(window);
            var capsule = Application.Current.Windows.OfType<WorkWindow>().Single(w => w.IsVisible);
            var badge = Application.Current.Windows.OfType<ComputerUseBadgeWindow>().Single(w => w.IsVisible);
            Assert.Equal(WindowState.Normal, capsule.WindowState);
            Assert.True(capsule.Topmost);
            Assert.True(badge.Topmost);
            Assert.False(badge.ShowActivated);
            Save(Assert.IsType<Border>(badge.Content), "computer-use-badge");
            window.WindowState = WindowState.Normal;
            Settle(window);
            Assert.False(capsule.IsVisible);
        }
        finally
        {
            window.Close();
            Settle(window);
        }
    });

    [Theory]
    [InlineData(420)]
    [InlineData(740)]
    public void PendingSignInPanelShowsSelectableUrlAndBothActions(int width) => host.Run(() =>
    {
        const string link = "https://auth.example.test/authorize?state=layout-fixture&code_challenge=mock-value";
        var panel = new ChatGptSignInPanel
        {
            DataContext = new
            {
                HasPendingChatGptSignInUrl = true,
                PendingChatGptSignInUrl = link,
                CopyChatGptSignInLinkLabel = "Copy sign-in link",
                CopyChatGptSignInLinkCommand = LayoutCommand.Enabled,
                Cancel = LayoutCommand.Enabled
            }
        };
        var root = Page(panel, width, 125);
        var url = Named<TextBox>(root, "ChatGPT sign-in link");
        Assert.Equal(link, url.Text);
        Assert.True(url.IsReadOnly);
        Fits(url, root, root);
        Fits(Named<Button>(root, "Copy sign-in link"), root, root);
        Fits(Named<Button>(root, "Cancel ChatGPT sign-in"), root, root);
        Save(root, "chatgpt-sign-in-layout");
    });

    private static Border Page(FrameworkElement view, int width, int height, bool shell = true)
    {
        var root = new Border { Child = view, Background = (Brush)Application.Current.FindResource("Canvas"), UseLayoutRounding = true };
        TextElement.SetForeground(root, (Brush)Application.Current.FindResource("Ink"));
        if (shell)
        {
            TextElement.SetFontFamily(root, new FontFamily("Segoe UI Variable Text, Segoe UI"));
            TextElement.SetFontSize(root, 13);
        }
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
        var size = new Size(width, height);
        root.Measure(size);
        root.Arrange(new Rect(size));
        Settle(root);
        return root;
    }

    private static void Settle(FrameworkElement root)
    {
        root.UpdateLayout();
        root.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        root.UpdateLayout();
    }

    private static void WaitForTransitions(FrameworkElement root, int milliseconds = 190)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Normal, root.Dispatcher) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Settle(root);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static T Named<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        Assert.Single(Descendants<T>(root), element => AutomationProperties.GetName(element) == name);
    private static TextBlock Label(FrameworkElement root, string text) => Assert.Single(Descendants<TextBlock>(root), label => label.Text == text);
    private static Button ButtonWith(FrameworkElement root, string text) => Assert.Single(Descendants<Button>(root), button => Equals(button.Content, text));
    private static Rect RectIn(FrameworkElement element, FrameworkElement root) => element.TransformToVisual(root).TransformBounds(new Rect(element.RenderSize));

    private static void FullCaption(Button button)
    {
        var presenter = Descendants<ContentPresenter>(button).First();
        var natural = new TextBlock { Text = Assert.IsType<string>(button.Content), FontFamily = button.FontFamily,
            FontSize = button.FontSize, FontWeight = button.FontWeight, FontStyle = button.FontStyle };
        TextOptions.SetTextFormattingMode(natural, TextOptions.GetTextFormattingMode(button));
        natural.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(presenter.ActualWidth + 2 >= natural.DesiredSize.Width,
            $"Caption '{button.Content}' needs {natural.DesiredSize.Width:F1} DIP, has {presenter.ActualWidth:F1} DIP");
        Fits(presenter, button, button);
    }

    private static void Fits(FrameworkElement element, FrameworkElement container, FrameworkElement root)
    {
        var expected = RectIn(container, root);
        expected.Inflate(1, 1);
        var actual = RectIn(element, root);
        Assert.True(actual.Width > 0 && actual.Height > 0 && expected.Contains(actual), $"{element} at {actual} outside {container.GetType().Name} {expected}");
    }

    private static void Save(FrameworkElement root, string name)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Round(root.ActualWidth), (int)Math.Round(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        string? destination = Environment.GetEnvironmentVariable("KYNOVELT_LAYOUT_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(destination)) return;
        Directory.CreateDirectory(destination);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(destination, $"{name}-{bitmap.PixelWidth}x{bitmap.PixelHeight}.png"));
        encoder.Save(stream);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out ClientRect rect);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out ClientRect rect);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, int message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
}

public sealed class LayoutDispatcher : IDisposable
{
    private readonly Thread thread;
    private readonly TaskCompletionSource<Dispatcher> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LayoutDispatcher()
    {
        thread = new Thread(() =>
        {
            try
            {
                // Both WPF test assemblies can run at the same time under dotnet test.
                // Hold the desktop across layout assertions and physical monitor capture.
                using var screen = new Mutex(false, @"Local\KYNOVELT-WPF-test-display");
                try
                {
                    if (!screen.WaitOne(TimeSpan.FromMinutes(2))) throw new TimeoutException("Desktop fixture is busy.");
                }
                catch (AbandonedMutexException) { /* A previous test host exited. We own the mutex. */ }
#pragma warning disable WPF0001
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, ThemeMode = ThemeMode.Dark };
#pragma warning restore WPF0001
                foreach (string theme in new[] { "Dark", "Controls" })
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"/KYNOVELT.Desktop;component/Themes/{theme}.xaml", UriKind.Relative) });
                ready.SetResult(app.Dispatcher);
                try { Dispatcher.Run(); }
                finally { screen.ReleaseMutex(); }
            }
            catch (Exception error) { ready.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public void Run(Action action) => ready.Task.GetAwaiter().GetResult().Invoke(action);
    public Task RunAsync(Func<Task> action) => ready.Task.GetAwaiter().GetResult().InvokeAsync(action).Task.Unwrap();
    public void Dispose()
    {
        if (ready.Task.IsCompletedSuccessfully) Run(() => Application.Current.Shutdown());
        thread.Join(TimeSpan.FromSeconds(5));
    }
}
