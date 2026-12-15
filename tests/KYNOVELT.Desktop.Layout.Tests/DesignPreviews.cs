using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Desktop.Controls;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using Xunit;

namespace KYNOVELT.Desktop.Layout.Tests;

public sealed partial class HudSurfaceLayoutTests
{
    [Fact]
    public void DesignPreviewsRecordingOverlay() => host.Run(() =>
    {
        // Arrange the real overlay visuals on an empty test surface. No windows
        // are placed over the desktop and no recorder or capture source is opened.
        var aura = new ComputerUseAuraWindow();
        var capsule = new WorkWindow();
        var badge = new ComputerUseBadgeWindow();
        try
        {
            badge.SetRecording(true);
            var background = Assert.IsType<Grid>(aura.Content);
            var bar = Assert.IsType<Border>(capsule.Content);
            var indicator = Assert.IsType<Border>(badge.Content);
            aura.Content = capsule.Content = badge.Content = null;
            background.Resources.MergedDictionaries.Add(aura.Resources);
            bar.Resources.MergedDictionaries.Add(capsule.Resources);
            background.DataContext = new { IsLiteProfile = true };
            bar.DataContext = new CapsuleLayoutData { Busy = true };
            bar.Width = capsule.Width - bar.Margin.Left - bar.Margin.Right;
            bar.HorizontalAlignment = HorizontalAlignment.Center;
            bar.VerticalAlignment = VerticalAlignment.Top;
            bar.Margin = new Thickness(0, 16, 0, 0);
            indicator.DataContext = new
            {
                IsRecording = true, RecordingElapsed = "01:43:25", StopRecording = LayoutCommand.Enabled, IsLiteProfile = true
            };
            indicator.Width = badge.Width;
            indicator.Height = badge.Height;
            indicator.HorizontalAlignment = HorizontalAlignment.Right;
            indicator.VerticalAlignment = VerticalAlignment.Top;
            indicator.Margin = new Thickness(0, 12, 18, 0);
            background.Children.Add(bar);
            background.Children.Add(indicator);
            var root = Page(background, 1120, 154);
            Save(root, "computer-use-hud");
            var stop = Named<Button>(indicator, "Stop recording");
            // Mixed DPI can round a DIP edge by part of one device pixel.
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(stop);
            Assert.InRange(Math.Abs(badge.Width - 4 - stop.ActualWidth) * dpi.DpiScaleX, 0, 1);
            Assert.InRange(Math.Abs(badge.Height - 4 - stop.ActualHeight) * dpi.DpiScaleY, 0, 1);
            Fits(Label(indicator, "01:43:25"), stop, root);
            Fits(Label(indicator, "Stop"), stop, root);
            Fits(Named<Button>(bar, "Stop current task"), bar, root);
            Assert.False(RectIn(bar, root).IntersectsWith(RectIn(indicator, root)));
        }
        finally
        {
            aura.Close();
            capsule.Close();
            badge.Close();
        }
    });

    [Fact]
    public void DesignPreviewsVoiceCore() => host.Run(() =>
    {
        // Expansion normally clamps the popup to the nearest monitor. Keep the
        // native window invisible and render the panel into the fixture instead.
        var window = new VoiceModeWindow
        {
            DataContext = new VoiceLayoutData { ShowFloatingVoiceCaption = true, AudioLevel = .25 },
            Topmost = false, ShowActivated = false, ShowInTaskbar = false, IsHitTestVisible = false, Opacity = 0
        };
        try
        {
            window.Show();
            var panel = Assert.IsType<VoiceModePanel>(window.Content);
            WaitForTransitions(panel, 350);
            var compact = Named<AiCoreOrbControl>(panel, "KYNOVELT voice core");
            Fits(Named<Button>(panel, "Expand voice core"), panel, panel);
            Assert.Equal(Motion.Enabled, compact.IsAnimating);
            Save(panel, "voice-mini");

            window.SetExpanded(true);
            WaitForTransitions(panel, 350);
            Save(panel, "voice-core");
            var expanded = Named<AiCoreOrbControl>(panel, "Expanded voice core");
            Assert.True(expanded.IsVisible);
            Assert.False(compact.IsAnimating);
            Assert.Equal(Motion.Enabled, expanded.IsAnimating);
            Assert.Equal("speaking", expanded.OrbState);
            Assert.Equal(.25, expanded.AudioLevel);
            Fits(expanded, panel, panel);
            Fits(Named<TextBlock>(panel, "Expanded voice caption"), panel, panel);
            foreach (string action in new[] { "Toggle microphone", "Interrupt voice", "Switch to typing", "Compact voice core", "Close expanded voice core" })
                Fits(Named<Button>(panel, action), panel, panel);

            expanded.SetCurrentValue(AiCoreOrbControl.QualityProperty, "lite");
            Settle(panel);
            Assert.False(expanded.IsAnimating);
            expanded.SetCurrentValue(AiCoreOrbControl.QualityProperty, "balanced");
            Settle(panel);
            Assert.Equal(Motion.Enabled, expanded.IsAnimating);
            window.SetExpanded(false);
            WaitForTransitions(panel);
            Assert.False(expanded.IsVisible);
            Assert.False(expanded.IsAnimating);
            Assert.True(compact.IsVisible);
            Assert.Equal(Motion.Enabled, compact.IsAnimating);
            Assert.InRange(panel.ActualWidth, 279, 281);
            Assert.InRange(panel.ActualHeight, 99, 127);
        }
        finally { window.Close(); }
    });

    // KYNOVELT_LAYOUT_CAPTURE_DIR enables optional PNG export. Render only the WPF
    // content tree, never desktop pixels, and never open the user's workspace.
    [Fact]
    public Task DesignPreviewsDeckAndTimeline() => host.RunAsync(async () =>
    {
        var isolated = Directory.CreateTempSubdirectory("KYNOVELT-deck-preview-");
        try
        {
            using var store = new LocalStore(isolated.FullName);
            await CheckDeckAsync(store);
        }
        finally { isolated.Delete(recursive: true); }
    });

    private static async Task CheckDeckAsync(LocalStore store)
    {
        var provider = new MotionProvider();
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, store: store)
        {
            VoiceVocabulary = VoiceLayoutData.FixtureVocabulary
        };
        var window = new MainWindow(vm)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000, Width = 1280, Height = 820,
            ShowActivated = false, ShowInTaskbar = false
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            window.Show();
            var root = Assert.IsType<Grid>(window.Content);
            var chat = Assert.Single(Descendants<ChatView>(root));
            void Home(string name, int settleMilliseconds = 490)
            {
                WaitForTransitions(root, settleMilliseconds);
                Save(root, name);
                Fits(Named<TextBox>(chat, "Message"), root, root);
                foreach (string action in new[] { "Control an app", "Start KYNOVELT voice", "Open a project", "Search the web", "Send message" })
                    Fits(Named<Button>(chat, action), root, root);
            }

            Assert.True(vm.NeedsProvider);
            Assert.True(vm.CanConnectChatGpt);
            // The CPU percentage requires two samples, 1.5 seconds apart.
            Home("home-signed-out", 1750);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Home("home-compact");
            window.Width = 1280;
            window.Height = 820;

            vm.NewProfile();
            vm.Form.Kind = ProviderKind.OpenAI;
            vm.Form.DisplayName = "Offline demo";
            vm.Form.Model = "gpt-6-luna";
            vm.Form.Tools = true;
            Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
            await vm.TestAsync();
            Assert.Equal("Connection verified", vm.ConnectionState);
            vm.SelectedThread.Title = "Dashboard color study";
            vm.NewThread();
            vm.Threads.Add(new() { Title = "Review release notes" });
            vm.Threads.Add(new() { Title = "Organize screenshots" });
            Home("home-connected");
            try
            {
                SetPalette(false);
                Home("home-light", 1750);
            }
            finally { SetPalette(true); }

            window.Width = 1800;
            window.Height = 1080;
            vm.Input = "Update the dashboard colors and check the preview in Edge.";
            Home("home-wide-draft", 1750);
            Assert.True(Named<Button>(chat, "Send message").IsEnabled);

            window.Width = 800;
            window.Height = 560;
            // The native diff page exercises the dock without loading an embedded browser.
            vm.OpenWorkbenchDiffCommand.Execute(null);
            WaitForTransitions(root, 490);
            Save(root, "home-compact-workbench");
            Assert.True(vm.IsWorkbenchOpen);
            Fits(Named<Button>(root, "Close workbench"), root, root);
            FrameworkElement[] controls = [Named<TextBox>(chat, "Message"), Named<Button>(chat, "Permission mode"), Named<Button>(chat, "Send message")];
            foreach (var control in controls)
            {
                Assert.True(control.IsVisible);
                Assert.True(control.IsEnabled);
                Fits(control, chat, root);
            }
            vm.ToggleWorkbenchCommand.Execute(null);
            vm.Input = "";
            window.Width = 1280;
            window.Height = 820;

            vm.Settings.Execute(null);
            vm.SettingsTabIndex = 2;
            WaitForTransitions(root, 1750);
            Save(root, "deck-settings-voice");
            Fits(Named<ComboBox>(root, "Speech recognition language"), root, root);
            vm.SettingsTabIndex = 1;
            WaitForTransitions(root, 350);
            Save(root, "deck-settings-permissions");
            Assert.False(vm.OwnerOverride);
            vm.Chat.Execute(null);

            // The in-memory provider waits without receiving any registered tools.
            // Add synthetic rows to the presentation model only.
            vm.Input = "Update the dashboard colors, build the app and check the preview in Edge.";
            var pending = vm.SubmitAsync(conversationOnly: true);
            try
            {
                WaitForTransitions(root, 350);
                Assert.True(vm.HasActiveChatRun);
                var run = Assert.IsType<RunItem>(vm.Inspected);
                vm.SelectedThread.Title = "Dashboard preview";
                Step("fs.read", "Theme.xaml", 8);
                Step("project.patch", "Theme.xaml", 27);
                var build = Step("cli.run", "dotnet build", 1830);
                build.CommandOutput = "Build succeeded.\n0 warnings, 0 errors";
                Step("application.launch", "Microsoft Edge", 704);
                Step("screen.observe", "Dashboard preview", null);
                var active = Named<Expander>(chat, "Current task activity");
                Assert.Equal(["Patch", "CLI", "App", "Vision"], run.RecentSteps.Select(card => card.StepLabel));
                Assert.Same(run.LatestStep, run.RecentSteps[^1]);
                active.IsExpanded = true;
                Settle(root);
                var command = Descendants<Expander>(active).Single(e => e.DataContext == build);
                command.IsExpanded = true;
                WaitForTransitions(root, 400);
                Save(root, "deck-timeline");
                foreach (string kind in new[] { "Patch", "CLI", "App", "Vision" }) Fits(Label(active, kind), active, root);
                Fits(Named<Button>(chat, "Stop current task"), root, root);
                Fits(Named<TextBox>(command, "Command output"), root, root);
                Assert.True(Named<TextBox>(command, "Command output").IsReadOnly);

                ActionCard Step(string tool, string target, int? milliseconds)
                {
                    var card = run.Step(Guid.NewGuid(), tool);
                    card.Target = target;
                    var now = DateTimeOffset.UtcNow;
                    card.UpdateElapsed(ActionState.Running, now.AddMilliseconds(-(milliseconds ?? 0)));
                    if (milliseconds.HasValue) card.UpdateElapsed(ActionState.Verified, now);
                    card.State = milliseconds.HasValue ? "Verified" : "Running";
                    return card;
                }
            }
            finally
            {
                provider.Response.TrySetResult(new AgentReply("Offline layout fixture complete.", []));
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
            }

            void SetPalette(bool dark)
            {
                Assert.True(vm.SetTheme(dark));
                var dictionaries = Application.Current.Resources.MergedDictionaries;
                var palette = dictionaries.Single(d => d.Contains("Rail"));
                dictionaries[dictionaries.IndexOf(palette)] = new ResourceDictionary
                {
                    Source = new Uri($"/KYNOVELT.Desktop;component/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative)
                };
#pragma warning disable WPF0001
                Application.Current.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
            }
        }
        finally
        {
            vm.CancelCurrent();
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
