using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class TerminalFixtureScope : IDisposable
    {
        // The random suffix from CreateTempSubdirectory can look like a protected extension such as .key.
        private readonly string container = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"KYNOVELT-desktop-terminal-{Guid.NewGuid():N}")).FullName;

        public string WorkspaceRoot { get; }
        public string FixtureExePath { get; }
        public string FixtureSha256 { get; }

        public TerminalFixtureScope()
        {
            WorkspaceRoot = Path.Combine(container, "workspace");
            Directory.CreateDirectory(WorkspaceRoot);
            FixtureExePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe"));
            if (!File.Exists(FixtureExePath))
                throw new FileNotFoundException($"Synthetic fixture executable not found at '{FixtureExePath}'.");
            FixtureSha256 = CommandCatalog.PinExecutable(FixtureExePath).Sha256;
        }

        public CommandCatalog CreateCommandCatalog()
        {
            var entries = new List<CommandCatalogEntry>(CommandCatalog.CreateDefault().Entries)
            {
                new("fixture-echo", "Fixture Echo", FixtureExePath, "Echo deterministic text", true, null, 10, 20, ["--echo"], true),
                new("fixture-stderr", "Fixture Stdout/Stderr", FixtureExePath, "Write stdout/stderr and exit code", true, null, 10, 20, ["--stderr"], true),
                new("fixture-sleep", "Fixture Sleep", FixtureExePath, "Sleep for bounded duration", true, null, 10, 20, ["--sleep"], true),
                new("fixture-spawn-child", "Fixture Spawn Child", FixtureExePath, "Spawn child process and wait", true, null, 10, 20, ["--spawn-child"], true),
                new("fixture-secret-output", "Fixture Secret Output", FixtureExePath, "Emit synthetic secret patterns", true, null, 10, 20, ["--secret-output"], false)
            };
            return new CommandCatalog(entries);
        }

        public ApplicationCatalog CreateApplicationCatalog(bool approved = false, bool allowArguments = true) =>
            new([
                new ApprovedApplicationEntry(
                    Id: "fixture-app",
                    DisplayName: "Fixture Window App",
                    ExecutablePath: FixtureExePath,
                    Sha256: FixtureSha256,
                    ApprovedByUser: approved,
                    Source: "Synthetic Test Fixture",
                    Available: true,
                    AllowArguments: allowArguments),
                new ApprovedApplicationEntry(
                    Id: "fixture-app-locked",
                    DisplayName: "Fixture Locked App",
                    ExecutablePath: FixtureExePath,
                    Sha256: FixtureSha256,
                    ApprovedByUser: true,
                    Source: "Synthetic Test Fixture",
                    Available: true,
                    AllowArguments: false)
            ]);

        public void Dispose()
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (Directory.Exists(container))
                        Directory.Delete(container, recursive: true);
                    return;
                }
                catch (IOException) when (attempt < 9) { Thread.Sleep(50); }
                catch (UnauthorizedAccessException) when (attempt < 9) { Thread.Sleep(50); }
            }
        }
    }

    private static bool WaitForProcessExit(int pid, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                    return true;
            }
            catch (ArgumentException)
            {
                return true;
            }
            Thread.Sleep(50);
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    [Fact]
    public Task TerminalNavigationAndSessionSecurityDefaultsLockDuringBusyAndNeverPersist() => OnDesktop(async () =>
    {
        using var storage = new LocalStoreTests.Fixture();
        using var scope = new TerminalFixtureScope();
        var gate = new TaskCompletionSource<AgentReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new AgentFixture((_, _) => gate.Task);

        await using (var vm = AgentDesktop(provider, storage.Open()))
        {
            vm.UseTerminalCatalogs(scope.CreateCommandCatalog(), scope.CreateApplicationCatalog(approved: false));

            Assert.True(vm.Terminal.CanExecute(null));
            vm.Terminal.Execute(null);
            Assert.True(vm.InTerminal);
            Assert.Equal("Terminal", vm.Page);

            Assert.False(vm.AllowTerminalExecution);
            Assert.False(vm.ShareTerminalOutput);
            Assert.False(vm.AllowApplicationControl);
            Assert.True(vm.CanConfigureTerminal);
            Assert.False(vm.CanShareTerminalOutput);

            // Sharing terminal output requires terminal execution to be enabled first.
            vm.ShareTerminalOutput = true;
            Assert.False(vm.ShareTerminalOutput);

            vm.AllowTerminalExecution = true;
            Assert.True(vm.CanShareTerminalOutput);
            vm.ShareTerminalOutput = true;
            vm.AllowApplicationControl = true;
            Assert.True(vm.ShareTerminalOutput);
            Assert.True(vm.AllowApplicationControl);

            // Disabling terminal execution clears bounded output sharing.
            vm.AllowTerminalExecution = false;
            Assert.False(vm.ShareTerminalOutput);
            Assert.False(vm.CanShareTerminalOutput);

            vm.AllowTerminalExecution = true;
            vm.ShareTerminalOutput = true;
            var appItem = Assert.Single(vm.ApplicationCatalogItems, item => item.Id == "fixture-app");
            appItem.IsApproved = true;
            Assert.True(appItem.IsApproved);

            // Busy state locks all session terminal and application permissions.
            vm.Chat.Execute(null);
            vm.Input = "Hold provider turn open";
            var inFlight = vm.SubmitAsync();
            Assert.True(vm.Busy);
            Assert.False(vm.CanConfigureTerminal);
            Assert.False(vm.CanShareTerminalOutput);
            Assert.False(appItem.CanApprove);

            vm.AllowTerminalExecution = false;
            vm.ShareTerminalOutput = false;
            vm.AllowApplicationControl = false;
            appItem.IsApproved = false;

            Assert.True(vm.AllowTerminalExecution);
            Assert.True(vm.ShareTerminalOutput);
            Assert.True(vm.AllowApplicationControl);
            Assert.True(appItem.IsApproved);

            gate.SetResult(new AgentReply("Completed turn.", []));
            await inFlight;
            Assert.False(vm.Busy);
            Assert.True(vm.CanConfigureTerminal);
        }

        // Simulated restart never restores terminal execution, output sharing, app approval, or tracked processes.
        await using var restarted = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, storage.Open());
        Assert.False(restarted.AllowTerminalExecution);
        Assert.False(restarted.ShareTerminalOutput);
        Assert.False(restarted.AllowApplicationControl);
        Assert.False(restarted.CanShareTerminalOutput);
        Assert.False(restarted.Busy);
        Assert.Empty(restarted.TrackedProcesses);
        Assert.All(restarted.ApplicationCatalogItems, item => Assert.False(item.IsApproved));
    });

    [Fact]
    public Task PermittedTerminalCommandCapturesEvidenceAndTrackedProcessThroughDispatcher() => OnDesktop(async () =>
    {
        using var scope = new TerminalFixtureScope();
        var provider = new AgentFixture((request, _) =>
        {
            if (request.Exchanges.Count == 0)
            {
                return Task.FromResult(new AgentReply("Run fixture echo command.", [
                    new ToolRequest("term-1", "terminal.run", JsonSerializer.Serialize(new
                    {
                        commandId = "fixture-echo",
                        arguments = new[] { "Desktop terminal proof" }
                    }))
                ]));
            }

            var result = Assert.Single(request.Exchanges[0].Results);
            Assert.True(result.Verified);
            Assert.Contains("Desktop terminal proof", result.Data);
            return Task.FromResult(new AgentReply("Verified command output received.", []));
        });

        await using var vm = AgentDesktop(provider);
        vm.UseTerminalCatalogs(scope.CreateCommandCatalog(), scope.CreateApplicationCatalog());
        Assert.True(vm.GrantWorkspace(scope.WorkspaceRoot, true), vm.WorkspaceNotice);
        vm.AllowTerminalExecution = true;
        vm.ShareTerminalOutput = true;
        vm.Terminal.Execute(null);
        Assert.True(vm.InTerminal);

        vm.Chat.Execute(null);
        vm.Input = "Echo synthetic text";
        var task = vm.SubmitAsync();
        await WaitForReview(vm);

        Assert.True(vm.InChat);
        var review = vm.Pending!;
        Assert.Equal("terminal.run", review.Action.Tool);
        Assert.Equal(Risk.HighImpact, review.Action.Risk);
        Assert.Contains("fixture-echo", vm.Inspected!.Proposal);
        Assert.Contains("Desktop terminal proof", vm.Inspected.Proposal);

        Assert.True(vm.Decide(review, true));
        await task;

        Assert.Equal("Verified", vm.Inspected.State);
        var step = Assert.Single(vm.Inspected.Steps);
        Assert.Equal("Verified", step.State);
        Assert.Contains("Direct Windows process execution", step.Evidence);
        Assert.Contains("Command fixture-echo", step.Evidence);
        Assert.Contains("Exit code 0", step.Evidence);
        Assert.Contains("Job Object Yes", step.Evidence);
        Assert.Contains(scope.FixtureSha256, step.Evidence);
        Assert.Equal(step.Evidence, vm.Inspected.Evidence);

        var tracked = Assert.Single(vm.TrackedProcesses);
        Assert.Equal("fixture-echo", tracked.CommandOrAppId);
        Assert.Equal("Exited", tracked.LifecycleState);
        Assert.Equal(0, tracked.ExitCode);
        Assert.True(tracked.DurationMs >= 0);
        Assert.True(tracked.InJobObject);
        Assert.Equal(scope.FixtureSha256, tracked.ExecutableSha256);
        Assert.Contains("Desktop terminal proof", tracked.Stdout);
        Assert.Same(tracked, vm.SelectedProcess);
        Assert.Equal("0", vm.SelectedProcessExitCodeText);
        Assert.Equal("In session Job Object (lifecycle only)", vm.SelectedProcessJobStatus);
    });

    [Fact]
    public Task DeniedTerminalProposalDoesNotLaunchProcessOrTrackEntry() => OnDesktop(async () =>
    {
        using var scope = new TerminalFixtureScope();
        var provider = new AgentFixture((request, _) =>
        {
            if (request.Exchanges.Count == 0)
            {
                return Task.FromResult(new AgentReply("Propose fixture echo.", [
                    new ToolRequest("term-deny", "terminal.run", JsonSerializer.Serialize(new
                    {
                        commandId = "fixture-echo",
                        arguments = new[] { "Should not execute" }
                    }))
                ]));
            }
            return Task.FromResult(new AgentReply("Unexpected continuation.", []));
        });

        await using var vm = AgentDesktop(provider);
        vm.UseTerminalCatalogs(scope.CreateCommandCatalog(), scope.CreateApplicationCatalog());
        vm.AllowTerminalExecution = true;

        vm.Input = "Deny this command";
        var task = vm.SubmitAsync();
        await WaitForReview(vm);

        Assert.True(vm.Decide(vm.Pending, false));
        await task;

        Assert.Equal("Denied", vm.Inspected!.State);
        Assert.Empty(vm.TrackedProcesses);
        Assert.Empty(vm.TerminalRegistry.Snapshot());
    });

    [Fact]
    public Task EmergencyStopTerminatesRunningSpawnChildProcessAndLatchesStopped() => OnDesktop(async () =>
    {
        using var scope = new TerminalFixtureScope();
        var provider = new AgentFixture((request, _) =>
        {
            if (request.Exchanges.Count == 0)
            {
                return Task.FromResult(new AgentReply("Run spawn-child fixture.", [
                    new ToolRequest("term-stop", "terminal.run", JsonSerializer.Serialize(new
                    {
                        commandId = "fixture-spawn-child",
                        arguments = new[] { "30000" }
                    }))
                ]));
            }
            return Task.FromResult(new AgentReply("Done.", []));
        });

        await using var vm = AgentDesktop(provider);
        vm.UseTerminalCatalogs(scope.CreateCommandCatalog(), scope.CreateApplicationCatalog());
        vm.AllowTerminalExecution = true;

        vm.Input = "Start long child-spawning fixture";
        var task = vm.SubmitAsync();
        await WaitForReview(vm);
        Assert.True(vm.Decide(vm.Pending, true));

        TrackedProcessSnapshot? running = null;
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (running == null)
            {
                running = vm.TrackedProcesses.FirstOrDefault(p => p.LifecycleState == "Running");
                if (running == null)
                    await Task.Delay(25, limit.Token);
            }
        }

        int pid = running.ProcessId;
        vm.EmergencyStop();
        await task;

        Assert.Equal("Unverified", vm.Inspected!.State);
        Assert.Equal("Emergency stopped", vm.Activity);
        Assert.False(vm.CanSend);
        Assert.True(vm.TerminalRegistry.IsEmergencyStopped);
        Assert.DoesNotContain(vm.TrackedProcesses, p => p.LifecycleState == "Running");
        Assert.True(WaitForProcessExit(pid, 3000));

        vm.NewThread();
        Assert.False(vm.TerminalRegistry.IsEmergencyStopped);
    });

    [Fact]
    public Task ApplicationCatalogApprovalGatingAndLocalLifecycleControlsWork() => OnDesktop(async () =>
    {
        using var scope = new TerminalFixtureScope();
        int scenario = 0;
        var provider = new AgentFixture((request, _) =>
        {
            if (request.Exchanges.Count > 0)
                return Task.FromResult(new AgentReply("Completed application turn.", []));

            return Task.FromResult(scenario switch
            {
                0 => new AgentReply("Attempt launch before user approval.", [
                    new ToolRequest("app-unapproved", "application.launch", JsonSerializer.Serialize(new
                    {
                        appId = "fixture-app",
                        arguments = new[] { "--window", "Aura Unapproved Window" }
                    }))
                ]),
                1 => new AgentReply("Launch approved fixture window.", [
                    new ToolRequest("app-launch-1", "application.launch", JsonSerializer.Serialize(new
                    {
                        appId = "fixture-app",
                        arguments = new[] { "--window", "Aura Test Window" }
                    }))
                ]),
                _ => new AgentReply("Launch ignore-close fixture window.", [
                    new ToolRequest("app-launch-2", "application.launch", JsonSerializer.Serialize(new
                    {
                        appId = "fixture-app",
                        arguments = new[] { "--window", "Aura Ignore Close", "--ignore-close" }
                    }))
                ])
            });
        });

        await using var vm = AgentDesktop(provider);
        vm.UseTerminalCatalogs(scope.CreateCommandCatalog(), scope.CreateApplicationCatalog(approved: false));
        vm.AllowApplicationControl = true;
        vm.Terminal.Execute(null);

        // 1. Unapproved application in catalog is rejected before approval prompt or launch.
        vm.Chat.Execute(null);
        vm.Input = "Launch unapproved app";
        await vm.SubmitAsync();
        Assert.Null(vm.Pending);
        Assert.Empty(vm.TrackedProcesses);
        var rejectedStep = Assert.Single(vm.Inspected!.Steps);
        Assert.Equal("Rejected", rejectedStep.State);
        Assert.Contains("approval", rejectedStep.Detail, StringComparison.OrdinalIgnoreCase);

        // 2. Toggle approval in ApplicationCatalogItems, launch window, refresh status, and close gracefully.
        var appItem = Assert.Single(vm.ApplicationCatalogItems, a => a.Id == "fixture-app");
        appItem.IsApproved = true;
        Assert.True(appItem.IsApproved);

        scenario = 1;
        vm.Input = "Launch approved fixture window";
        var launchTask1 = vm.SubmitAsync();
        await WaitForReview(vm);
        Assert.Equal("application.launch", vm.Pending!.Action.Tool);
        Assert.True(vm.Decide(vm.Pending, true));
        await launchTask1;

        Assert.Equal("Verified", vm.Inspected.State);
        Assert.NotNull(vm.SelectedProcess);
        Assert.True(vm.SelectedProcess!.IsApplication);
        Assert.Equal("Running", vm.SelectedProcess.LifecycleState);
        Assert.Equal("Aura Test Window", vm.SelectedProcess.WindowTitle);
        Assert.True(vm.CanControlSelectedProcess);
        Assert.True(vm.CanFocusSelectedApplication);
        Assert.True(vm.CanCloseSelectedApplication);
        Assert.True(vm.CanStopSelectedProcess);

        int firstPid = vm.SelectedProcess.ProcessId;
        await vm.RefreshProcessStatusAsync();
        Assert.Equal("Running", vm.SelectedProcess.LifecycleState);
        Assert.Contains("verified", vm.TerminalNotice, StringComparison.OrdinalIgnoreCase);

        await vm.CloseSelectedApplicationAsync();
        Assert.Equal("Closed", vm.SelectedProcess.LifecycleState);
        Assert.Equal(0, vm.SelectedProcess.ExitCode);
        Assert.False(vm.CanStopSelectedProcess);
        Assert.True(WaitForProcessExit(firstPid, 3000));

        // 3. Window ignoring WM_CLOSE remains running until explicit StopSelectedProcessAsync confirmation.
        scenario = 2;
        vm.Chat.Execute(null);
        vm.Input = "Launch ignore-close fixture window";
        var launchTask2 = vm.SubmitAsync();
        await WaitForReview(vm);
        Assert.True(vm.Decide(vm.Pending, true));
        await launchTask2;

        vm.SelectedProcess = vm.TrackedProcesses.First(p => p.LifecycleState == "Running");
        Assert.Equal("Running", vm.SelectedProcess!.LifecycleState);
        int secondPid = vm.SelectedProcess.ProcessId;

        await vm.StopSelectedProcessAsync(() => false);
        Assert.Equal("Running", vm.SelectedProcess.LifecycleState);

        await vm.StopSelectedProcessAsync(() => true);
        Assert.Equal("Stopped", vm.SelectedProcess.LifecycleState);
        Assert.False(vm.CanStopSelectedProcess);
        Assert.True(WaitForProcessExit(secondPid, 3000));
    });

    private static async Task VerifyAndCaptureTerminalWorkspace(App app, bool captureScreenshots)
    {
        using var scope = new TerminalFixtureScope();
        int turn = 0;
        var provider = new AgentFixture((request, _) =>
        {
            if (turn == 0 && request.Exchanges.Count == 0)
            {
                return Task.FromResult(new AgentReply("Run echo for activity inspection.", [
                    new ToolRequest("ui-echo", "terminal.run", JsonSerializer.Serialize(new
                    {
                        commandId = "fixture-echo",
                        arguments = new[] { "Offline terminal activity verified in Job Object." }
                    }))
                ]));
            }
            if (turn == 0)
                return Task.FromResult(new AgentReply("Completed initial echo.", []));

            return Task.FromResult(new AgentReply("Propose a second command for approval.", [
                new ToolRequest("ui-review", "terminal.run", JsonSerializer.Serialize(new
                {
                    commandId = "fixture-stderr",
                    arguments = new[] { "pending-review-check", "--exit", "0" }
                }))
            ]));
        });

        await using var vm = AgentDesktop(provider);
        vm.UseTerminalCatalogs(scope.CreateCommandCatalog(), scope.CreateApplicationCatalog(approved: false));
        Assert.True(vm.GrantWorkspace(scope.WorkspaceRoot, true), vm.WorkspaceNotice);
        vm.AllowTerminalExecution = true;
        vm.ShareTerminalOutput = true;
        vm.AllowApplicationControl = true;
        vm.ApplicationCatalogItems.Single(a => a.Id == "fixture-app").IsApproved = true;

        // Populate a real verified tracked process before opening the Terminal UI.
        vm.Input = "Populate terminal activity";
        var seedTask = vm.SubmitAsync();
        await WaitForReview(vm);
        Assert.True(vm.Decide(vm.Pending, true));
        await seedTask;
        Assert.Single(vm.TrackedProcesses);

        vm.Terminal.Execute(null);
        Assert.True(vm.InTerminal);

        using var capture = new SettingsCaptureWindow(new MainWindow(vm)
        {
            Width = 1080,
            Height = 760,
            ShowActivated = false,
            ShowInTaskbar = false
        });
        var window = capture.Window;
        window.Show();

        try
        {
            // 1. Light theme layout + rail/control verification.
            app.SetDark(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            var root = (FrameworkElement)window.Content;
            var computerUseButton = FindByAutomationName<Button>(root, "Computer use");
            var terminalButton = FindByAutomationName<Button>(root, "Terminal");
            Assert.True(computerUseButton.IsEnabled);
            Assert.True(terminalButton.IsEnabled);
            AssertVisibleWithinWidth(computerUseButton, root);
            AssertVisibleWithinWidth(terminalButton, root);

            var terminalPanel = Assert.IsType<TerminalView>(window.FindName("TerminalPanel"));
            var allowTerminalBox = FindByAutomationName<CheckBox>(terminalPanel, "Allow terminal commands");
            var shareOutputBox = FindByAutomationName<CheckBox>(terminalPanel, "Share bounded output with provider");
            var allowAppsBox = FindByAutomationName<CheckBox>(terminalPanel, "Allow approved Windows applications");
            var trackedList = Assert.IsType<ListBox>(terminalPanel.FindName("TrackedProcessList"));
            var selectedActivity = FindByAutomationName<Border>(terminalPanel, "Selected process activity");

            AssertVisibleWithinWidth(allowTerminalBox, root);
            AssertVisibleWithinWidth(shareOutputBox, root);
            AssertVisibleWithinWidth(allowAppsBox, root);
            AssertVisibleWithinWidth(trackedList, root);
            AssertVisibleWithinWidth(selectedActivity, root);

            if (captureScreenshots)
                RenderTerminalCapture(window, "task08-offline-terminal-light.png");

            // 2. Dark theme at narrow 800x560 sizing.
            app.SetDark(true);
            window.Width = 800;
            window.Height = 560;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            AssertVisibleWithinWidth(terminalButton, root);
            AssertVisibleWithinWidth(allowTerminalBox, root);
            AssertVisibleWithinWidth(shareOutputBox, root);
            AssertVisibleWithinWidth(allowAppsBox, root);
            AssertVisibleWithinWidth(trackedList, root);
            AssertVisibleWithinWidth(selectedActivity, root);

            var allowAppsBounds = allowAppsBox.TransformToAncestor(root).TransformBounds(new Rect(allowAppsBox.RenderSize));
            Assert.True(allowAppsBounds.Top >= 0 && allowAppsBounds.Bottom <= root.ActualHeight);

            if (captureScreenshots)
                RenderTerminalCapture(window, "task08-offline-terminal-dark.png");

            // 3. Pending terminal proposal with Approve/Deny controls visible in InspectorView.
            app.SetDark(false);
            window.Width = 1040;
            window.Height = 760;
            turn = 1;
            vm.Chat.Execute(null);
            vm.Input = "Review pending terminal command";
            var pendingTask = vm.SubmitAsync();
            await WaitForReview(vm);
            Assert.True(vm.InChat);
            Assert.True(vm.ShowInspector);

            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            var inspector = Assert.IsType<InspectorView>(window.FindName("Inspector"));
            var approve = Assert.IsType<Button>(inspector.FindName("ApproveButton"));
            var deny = Assert.IsType<Button>(inspector.FindName("DenyButton"));
            Assert.Same(vm.Pending, approve.Tag);
            Assert.Same(vm.Pending, deny.Tag);
            Assert.Contains("fixture-stderr", vm.Inspected!.Proposal);
            AssertVisibleWithinViewport(approve, root);
            AssertVisibleWithinViewport(deny, root);

            if (captureScreenshots)
                RenderTerminalCapture(window, "task08-offline-terminal-approval.png");

            deny.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pendingTask;
            Assert.Equal("Denied", vm.Inspected!.State);
        }
        finally
        {
            app.SetDark(false);
        }
    }

    private static T FindByAutomationName<T>(DependencyObject root, string name) where T : DependencyObject
    {
        var found = TryFindByAutomationName<T>(root, name);
        return found ?? throw new InvalidOperationException($"Control '{name}' of type {typeof(T).Name} was not found.");
    }

    private static T? TryFindByAutomationName<T>(DependencyObject node, string name) where T : DependencyObject
    {
        if (node is T typed && string.Equals(AutomationProperties.GetName(typed), name, StringComparison.Ordinal))
            return typed;

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var match = TryFindByAutomationName<T>(VisualTreeHelper.GetChild(node, i), name);
            if (match != null)
                return match;
        }
        return null;
    }

    private static void AssertVisibleWithinWidth(FrameworkElement element, FrameworkElement root)
    {
        Assert.True(element.IsVisible);
        Assert.True(element.ActualWidth > 0);
        Assert.True(element.ActualHeight > 0);
        var bounds = element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Left >= -0.5 && bounds.Right <= root.ActualWidth + 0.5,
            $"Control '{AutomationProperties.GetName(element)}' horizontally clipped: {bounds} within width {root.ActualWidth}.");
    }

    private static void AssertVisibleWithinViewport(FrameworkElement element, FrameworkElement root)
    {
        AssertVisibleWithinWidth(element, root);
        var bounds = element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Top >= -0.5 && bounds.Bottom <= root.ActualHeight + 0.5,
            $"Control '{AutomationProperties.GetName(element)}' outside viewport: {bounds} within {root.ActualWidth}x{root.ActualHeight}.");
    }

    private static void RenderTerminalCapture(MainWindow window, string fileName)
    {
        window.UpdateLayout();
        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        string outputPath = Path.Combine(AppContext.BaseDirectory, fileName);
        using (var output = File.Create(outputPath))
            encoder.Save(output);

        string? docsScreenshots = FindDocsScreenshotsDirectory();
        if (docsScreenshots != null)
            File.Copy(outputPath, Path.Combine(docsScreenshots, fileName), overwrite: true);
    }

    private static string? FindDocsScreenshotsDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "KYNOVELT.slnx")))
            {
                string screenshots = Path.Combine(dir.FullName, "docs", "screenshots");
                Directory.CreateDirectory(screenshots);
                return screenshots;
            }
            dir = dir.Parent;
        }
        return null;
    }
}
