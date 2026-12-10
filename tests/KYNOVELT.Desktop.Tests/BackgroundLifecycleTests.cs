using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using KYNOVELT.Tools;
using Microsoft.Win32;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    private sealed class FakeTrayHost(bool initializeSucceeds = true) : ITrayHost
    {
        public bool IsAvailable { get; private set; }
        public string StatusDetail => IsAvailable ? "System tray active (test)" : "Windows notification area unavailable (test)";
        public bool Disposed { get; private set; }
        public List<(ExecutionLifecycleState State, bool Paused, bool Pending, string Summary)> StateUpdates { get; } = [];
        public List<(string Title, string Body)> Notifications { get; } = [];

        public event Action? OpenRequested;
        public event Action? ReviewApprovalRequested;
        public event Action? PauseToggleRequested;
        public event Action? EmergencyStopRequested;
        public event Action? ExitRequested;

        public bool Initialize()
        {
            IsAvailable = initializeSucceeds;
            return IsAvailable;
        }

        public void UpdateState(ExecutionLifecycleState executionState, bool isPaused, bool hasPendingApproval, string statusSummary)
            => StateUpdates.Add((executionState, isPaused, hasPendingApproval, statusSummary));

        public void ShowGenericNotification(string title, string body)
            => Notifications.Add((title, body));

        public void SimulateOpen() => OpenRequested?.Invoke();
        public void SimulateReviewApproval() => ReviewApprovalRequested?.Invoke();
        public void SimulatePauseToggle() => PauseToggleRequested?.Invoke();
        public void SimulateEmergencyStop() => EmergencyStopRequested?.Invoke();
        public void SimulateExit() => ExitRequested?.Invoke();

        public void Dispose()
        {
            IsAvailable = false;
            Disposed = true;
        }
    }

    private sealed class FakeGlobalShortcutHost : IGlobalShortcutHost
    {
        public bool Disposed { get; private set; }
        public List<(bool Enabled, string Open, string Stop)> Applications { get; } = [];
        public Func<string, string, ShortcutRegistrationResult>? CustomHandler { get; set; }

        public event Action? OpenShortcutPressed;
        public event Action? EmergencyStopShortcutPressed;

        public ShortcutRegistrationResult Apply(bool enabled, string openShortcut, string emergencyStopShortcut)
        {
            Applications.Add((enabled, openShortcut, emergencyStopShortcut));
            if (!enabled)
                return new(false, false, "Disabled", "Disabled", "Global shortcuts disabled.");
            if (CustomHandler != null)
                return CustomHandler(openShortcut, emergencyStopShortcut);
            return new(true, true, $"Registered ({openShortcut})", $"Registered ({emergencyStopShortcut})",
                $"Open: Registered ({openShortcut}) · Stop: Registered ({emergencyStopShortcut})");
        }

        public void TriggerOpen() => OpenShortcutPressed?.Invoke();
        public void TriggerEmergencyStop() => EmergencyStopShortcutPressed?.Invoke();
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeSessionLifecycleSource : ISessionLifecycleSource
    {
        public bool Disposed { get; private set; }
        public event Action? SessionLocked;
        public event Action? SessionUnlocked;
        public event Action? PowerSuspending;
        public event Action? PowerResumed;
        public event Action? DisplayChanged;
        public event Action? SessionEnding;

        public void RaiseLock() => SessionLocked?.Invoke();
        public void RaiseUnlock() => SessionUnlocked?.Invoke();
        public void RaiseSuspend() => PowerSuspending?.Invoke();
        public void RaiseResume() => PowerResumed?.Invoke();
        public void RaiseDisplayChanged() => DisplayChanged?.Invoke();
        public void RaiseSessionEnding() => SessionEnding?.Invoke();
        public void Dispose() => Disposed = true;
    }

    private sealed class AgentDesktopFixture : IDesktopConnection, IAgentProvider
    {
        private readonly Func<AgentRequest, CancellationToken, Task<AgentReply>> continueHandler;
        public int Calls;
        public bool Disposed;

        public AgentDesktopFixture(Func<AgentRequest, CancellationToken, Task<AgentReply>> continueHandler)
            => this.continueHandler = continueHandler;

        public Task CheckAsync(CancellationToken token) => Task.CompletedTask;
        public Task<ProviderReply> RequestAsync(string text, CancellationToken token) =>
            Task.FromResult<ProviderReply>(new Conversation("Unused single-turn"));
        public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return continueHandler(request, token);
        }
        public void Dispose() => Disposed = true;
    }

    private static WorkspaceViewModel BackgroundDesktop(
        IDesktopConnection connection,
        LocalStore? store,
        BackgroundServices services,
        string? apiKey = null)
    {
        var vm = new WorkspaceViewModel(
            Dispatcher.CurrentDispatcher,
            (_, _) => connection,
            store: store,
            backgroundServices: services);
        if (vm.ActiveProfile == null)
        {
            vm.Form.Kind = ProviderKind.OpenAI;
            vm.Form.Protocol = ApiProtocol.ChatCompletions;
            vm.Form.DisplayName = "Offline agent fixture";
            vm.Form.Model = "test-model";
            vm.Form.Tools = true;
            vm.Form.Remember = false;
            Assert.True(vm.Configure(apiKey ?? Guid.NewGuid().ToString("N")));
        }
        return vm;
    }

    [Fact]
    public Task OfflineBackgroundIntegrationDemonstratesHidePendingNotificationRestoreApproveStopExitAndSafeRestart() => OnDesktop(async () =>
    {
        string storeRoot = Directory.CreateTempSubdirectory("KYNOVELT-bg-store-").FullName;
        using var workspaceDir = KYNOVELT.Tools.Workspace.Create();
        string targetPath = Path.Combine(workspaceDir.Root, "bg-proof.txt");
        string secretKey = "sk-test-secret-" + Guid.NewGuid().ToString("N");
        try
        {
            var tray = new FakeTrayHost();
            var shortcuts = new FakeGlobalShortcutHost();
            var startup = new InMemoryStartupRegistration();
            var session = new FakeSessionLifecycleSource();
            var services = new BackgroundServices(() => tray, () => shortcuts, startup, () => session);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int turn = 0;
            var provider = new AgentDesktopFixture(async (request, token) =>
            {
                turn++;
                if (turn == 1)
                {
                    await gate.Task.WaitAsync(token);
                    return new AgentReply("Creating file", [
                        new ToolRequest("bg-call-1", "file.create",
                            """{"fileName":"bg-proof.txt","content":"Background verified content."}""")
                    ]);
                }
                return new AgentReply("Completed file creation.", []);
            });

            using var store = new LocalStore(storeRoot);
            var vm = BackgroundDesktop(provider, store, services, secretKey);
            vm.CloseToTray = true;
            vm.ConfirmTrayHideExplained();
            vm.EnableApprovalNotifications = true;
            Assert.True(vm.GrantWorkspace(workspaceDir.Root, writable: true));

            bool hostVisible = true;
            vm.HideRequested += () => { hostVisible = false; vm.SetPresentationState(WindowPresentationState.HiddenInTray); };
            vm.RestoreRequested += () => { hostVisible = true; vm.SetPresentationState(WindowPresentationState.Foreground); };
            Task exitDispose = Task.CompletedTask;
            vm.ExitRequested += () => { exitDispose = vm.DisposeAsync().AsTask(); };

            Assert.Equal(WindowPresentationState.Foreground, vm.PresentationState);
            Assert.Equal(ExecutionLifecycleState.Idle, vm.ExecutionState);

            // 1. Start authorized synthetic objective, then hide to tray while provider call is in-flight.
            vm.Input = "Create bg-proof.txt";
            var runTask = vm.SubmitAsync();
            Assert.Equal(ExecutionLifecycleState.ExecutingTask, vm.ExecutionState);

            vm.RequestHideToTray();
            Assert.Equal(WindowPresentationState.HiddenInTray, vm.PresentationState);
            Assert.False(hostVisible);
            Assert.True(vm.Busy);

            // 2. Allow provider to return tool proposal -> enters WaitingForApproval and sends generic notification.
            gate.SetResult();
            await WaitForReview(vm);
            Assert.Equal(ExecutionLifecycleState.WaitingForApproval, vm.ExecutionState);
            Assert.False(File.Exists(targetPath));

            var note = Assert.Single(tray.Notifications);
            Assert.Contains("Approval", note.Title, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secretKey, note.Title + note.Body);
            Assert.DoesNotContain("bg-proof.txt", note.Title + note.Body);
            Assert.DoesNotContain("Background verified content.", note.Title + note.Body);
            Assert.DoesNotContain(workspaceDir.Root, note.Title + note.Body);

            // 3. Restore main window via tray "Review pending approval" control.
            tray.SimulateReviewApproval();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal(WindowPresentationState.Foreground, vm.PresentationState);
            Assert.True(hostVisible);

            // 4. Approve in foreground and independently verify file on disk.
            Assert.True(vm.Decide(vm.Pending, true));
            await runTask;
            Assert.Equal("Verified", vm.Inspected!.State);
            Assert.Equal("Background verified content.", File.ReadAllText(targetPath));
            Assert.Contains(targetPath, vm.Inspected.Evidence);

            // 5. Hide again and trigger Emergency Stop via global shortcut.
            vm.RequestHideToTray();
            Assert.Equal(WindowPresentationState.HiddenInTray, vm.PresentationState);
            shortcuts.TriggerEmergencyStop();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal(ExecutionLifecycleState.Stopped, vm.ExecutionState);

            // Subsequent request cannot execute while stopped.
            int callsBefore = provider.Calls;
            vm.Input = "Should not run";
            await vm.SubmitAsync();
            Assert.Equal(callsBefore, provider.Calls);

            // 6. Complete exit via tray Exit -> cleans up tray, shortcuts, session, and credentials.
            tray.SimulateExit();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await exitDispose;
            Assert.True(tray.Disposed);
            Assert.True(shortcuts.Disposed);
            Assert.True(session.Disposed);
            Assert.True(provider.Disposed);

            // 7. Safe restart from persisted store: restores nonsecret preferences, NO grants/approvals/tasks, Ask Me mode.
            using var reopenedStore = new LocalStore(storeRoot);
            await using var restarted = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: reopenedStore, backgroundServices: new BackgroundServices(
                () => new FakeTrayHost(), () => new FakeGlobalShortcutHost(), new InMemoryStartupRegistration(), () => new FakeSessionLifecycleSource()));
            Assert.True(restarted.CloseToTray);
            Assert.True(restarted.TrayHideExplained);
            Assert.Equal("Ask Me", restarted.ModeLabel);
            Assert.Null(restarted.ActiveWorkspace);
            Assert.Empty(restarted.WorkspaceGrants);
            Assert.False(restarted.AllowTerminalExecution);
            Assert.False(restarted.AllowApplicationControl);
            Assert.Null(restarted.Pending);
            Assert.False(restarted.Busy);
            Assert.Equal(ExecutionLifecycleState.Idle, restarted.ExecutionState);
        }
        finally
        {
            if (Directory.Exists(storeRoot)) Directory.Delete(storeRoot, recursive: true);
        }
    });

    [Fact]
    public Task TrayFailureFallbackRetainsVisibleControllableWindow() => OnDesktop(async () =>
    {
        var failingTray = new FakeTrayHost(initializeSucceeds: false);
        var services = new BackgroundServices(
            () => failingTray,
            () => new FakeGlobalShortcutHost(),
            new InMemoryStartupRegistration(),
            () => new FakeSessionLifecycleSource());

        await using var vm = BackgroundDesktop(new Offline(), null, services);
        vm.CloseToTray = true;
        vm.ConfirmTrayHideExplained();
        Assert.False(vm.TrayAvailable);
        Assert.False(vm.CanHideToTray);

        vm.RequestHideToTray();
        Assert.Equal(WindowPresentationState.Foreground, vm.PresentationState);
        Assert.Contains("unavailable", vm.Feedback, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public Task PauseBlocksNewObjectivesWhileKeepingLocalInspectionAvailable() => OnDesktop(async () =>
    {
        using var dir = KYNOVELT.Tools.Workspace.Create();
        File.WriteAllText(Path.Combine(dir.Root, "notes.txt"), "local readable notes");
        var provider = new AgentDesktopFixture((_, _) => Task.FromResult(new AgentReply("Should not run", [])));
        var services = BackgroundServices.Headless();

        await using var vm = BackgroundDesktop(provider, null, services);
        Assert.True(vm.GrantWorkspace(dir.Root, writable: false));

        vm.TogglePause();
        Assert.True(vm.IsPaused);
        Assert.Equal(ExecutionLifecycleState.Paused, vm.ExecutionState);
        Assert.False(vm.CanSend);

        vm.Input = "Try running while paused";
        await vm.SubmitAsync();
        Assert.Equal(0, provider.Calls);
        Assert.Contains("paused", vm.Feedback, StringComparison.OrdinalIgnoreCase);

        // Local workspace browsing still works while paused.
        await vm.BrowseWorkspaceAsync(".");
        Assert.Single(vm.LocalEntries);

        vm.TogglePause();
        Assert.False(vm.IsPaused);
        Assert.Equal(ExecutionLifecycleState.Idle, vm.ExecutionState);
        Assert.True(vm.CanSend);
    });

    [Fact]
    public Task ShortcutParserAndRealWin32HotKeyRegistrationHandleCollisionsAndCleanup() => OnDesktop(() =>
    {
        Assert.True(ShortcutParser.TryParse("Ctrl+Alt+Space", out var openBinding, out _));
        Assert.Equal("Ctrl+Alt+Space", openBinding!.Canonical);
        Assert.True(ShortcutParser.TryParse("Ctrl+Alt+Shift+F12", out var stopBinding, out _));
        Assert.Equal("Ctrl+Alt+Shift+F12", stopBinding!.Canonical);

        Assert.False(ShortcutParser.TryParse("Space", out _, out _));
        Assert.False(ShortcutParser.TryParse("Ctrl", out _, out _));
        Assert.False(ShortcutParser.TryParse("Ctrl+InvalidKeyName", out _, out _));

        // Use uncommon high-F-key test combinations on real Win32 RegisterHotKey to avoid interfering with user keys.
        const string testOpen = "Ctrl+Alt+Shift+F10";
        const string testStop = "Ctrl+Alt+Shift+F11";

        using var host1 = new Win32GlobalShortcutHost();
        var first = host1.Apply(true, testOpen, testStop);
        Assert.True(first.OpenRegistered, first.OpenStatus);
        Assert.True(first.EmergencyStopRegistered, first.EmergencyStopStatus);

        // Second host attempting same bindings must report conflict cleanly rather than silently replacing.
        using (var host2 = new Win32GlobalShortcutHost())
        {
            var collision = host2.Apply(true, testOpen, testStop);
            Assert.False(collision.OpenRegistered);
            Assert.False(collision.EmergencyStopRegistered);
            Assert.Contains("Conflict", collision.OpenStatus, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Conflict", collision.EmergencyStopStatus, StringComparison.OrdinalIgnoreCase);
        }

        // Disabling unregisters cleanly so a subsequent host can claim them.
        var disabled = host1.Apply(false, testOpen, testStop);
        Assert.False(disabled.OpenRegistered);
        Assert.False(disabled.EmergencyStopRegistered);

        using var host3 = new Win32GlobalShortcutHost();
        var reacquired = host3.Apply(true, testOpen, testStop);
        Assert.True(reacquired.OpenRegistered, reacquired.OpenStatus);
        Assert.True(reacquired.EmergencyStopRegistered, reacquired.EmergencyStopStatus);
        return Task.CompletedTask;
    });

    [Fact]
    public async Task SingleInstanceCoordinatorActivatesPrimaryRejectsMalformedIpcAndExemptsPracticeArgs()
    {
        Assert.True(SingleInstanceCoordinator.IsPracticeProcessArgs([GraphicalWindows.PracticeSwitch, Guid.NewGuid().ToString("N")]));
        Assert.False(SingleInstanceCoordinator.IsPracticeProcessArgs(["--tray"]));

        Assert.True(SingleInstanceCoordinator.ValidateActivationPayload(Encoding.UTF8.GetBytes("ACTIVATE\n")));
        Assert.False(SingleInstanceCoordinator.ValidateActivationPayload(Encoding.UTF8.GetBytes("EXEC calc.exe\n")));
        Assert.False(SingleInstanceCoordinator.ValidateActivationPayload(Encoding.UTF8.GetBytes(new string('A', 65))));
        Assert.False(SingleInstanceCoordinator.ValidateActivationPayload([]));

        string scope = "test-" + Guid.NewGuid().ToString("N");
        Assert.True(SingleInstanceCoordinator.TryAcquirePrimary([], out var primary, scope));
        Assert.NotNull(primary);
        try
        {
            var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            primary!.ActivationRequested += () => activated.TrySetResult();

            Assert.False(SingleInstanceCoordinator.TryAcquirePrimary([], out var secondary, scope));
            Assert.Null(secondary);

            await activated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            primary!.Dispose();
        }
    }

    [Fact]
    public void StartupDefaultsAreDisabledAndIsolatedRegistryRegistrationVerifiesAndRemoves()
    {
        Assert.False(ApplicationSettings.Default.LaunchAtStartup);
        Assert.False(ApplicationSettings.Default.StartHiddenInTray);
        Assert.False(ApplicationSettings.Default.CloseToTray);

        string testSubKey = $@"Software\KYNOVELT_Test_{Guid.NewGuid():N}\Run";
        string fakeExeDir = Path.Combine(Path.GetTempPath(), "KYNOVELT-startup-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fakeExeDir);
        string exePath = Path.Combine(fakeExeDir, "KYNOVELT.Desktop.exe");
        File.WriteAllBytes(exePath, [0x4D, 0x5A]); // MZ header stub for File.Exists/.exe test

        try
        {
            var reg = new RegistryStartupRegistration(testSubKey, "KYNOVELT_Test");
            var initial = reg.Query(exePath, expectedStartHidden: false);
            Assert.False(initial.Enabled);

            var enabled = reg.SetEnabled(true, exePath, startHidden: true);
            Assert.True(enabled.Enabled);
            Assert.True(enabled.Verified);
            Assert.True(enabled.StartHidden);
            Assert.Contains("--tray", enabled.RegisteredCommand);

            var movedMismatch = reg.Query(Path.Combine(fakeExeDir, "Moved", "KYNOVELT.Desktop.exe"), expectedStartHidden: true);
            Assert.True(movedMismatch.Enabled);
            Assert.False(movedMismatch.Verified);

            var removed = reg.SetEnabled(false, exePath, startHidden: false);
            Assert.False(removed.Enabled);
            Assert.False(reg.Query(exePath, false).Enabled);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubKey.Split('\\')[0] + "\\" + testSubKey.Split('\\')[1], throwOnMissingSubKey: false);
            if (Directory.Exists(fakeExeDir)) Directory.Delete(fakeExeDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void LegacyStartupMigrationRespectsExistingOptInAndRegistration(bool optedIn, bool recognized, bool currentExists)
    {
        string testRoot = $@"Software\KYNOVELT_Upgrade_{Guid.NewGuid():N}";
        string testSubKey = testRoot + @"\Run";
        var fixture = Directory.CreateTempSubdirectory("KYNOVELT-startup-");
        string exe = Path.Combine(fixture.FullName, "KYNOVELT.Desktop.exe");
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        string legacy = RegistryStartupRegistration.BuildCommandLine(Path.Combine(fixture.FullName,
            recognized ? "Aura.Desktop.exe" : "Different.exe"), true);
        const string current = "existing registered value";
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(testSubKey);
            key.SetValue("AURA", legacy);
            if (currentExists) key.SetValue("KYNOVELT", current);
            var registration = new RegistryStartupRegistration(testSubKey);
            string foreignExe = Path.Combine(fixture.FullName, "testhost.exe");
            File.WriteAllBytes(foreignExe, [0x4D, 0x5A]);
            Assert.False(registration.SetEnabled(true, foreignExe, true).Verified);
            Assert.False(registration.SetEnabled(false, foreignExe, false).Verified);
            registration.MigrateLegacy(foreignExe, new(LaunchAtStartup: optedIn, StartHiddenInTray: true));
            Assert.Equal(legacy, key.GetValue("AURA"));
            Assert.Equal(currentExists ? current : null, key.GetValue("KYNOVELT"));

            registration.MigrateLegacy(exe, new(LaunchAtStartup: optedIn, StartHiddenInTray: true));
            Assert.Equal(recognized ? null : legacy, key.GetValue("AURA"));
            var expected = currentExists ? current :
                optedIn && recognized ? RegistryStartupRegistration.BuildCommandLine(exe, true) : null;
            Assert.Equal(expected, key.GetValue("KYNOVELT"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false);
            fixture.Delete(recursive: true);
        }
    }

    [Fact]
    public Task SessionLockAndSleepInvalidateVisualContextAndRequireFreshAuthorization() => OnDesktop(async () =>
    {
        var sessionSource = new FakeSessionLifecycleSource();
        var services = new BackgroundServices(
            () => new FakeTrayHost(),
            () => new FakeGlobalShortcutHost(),
            new InMemoryStartupRegistration(),
            () => sessionSource);

        await using var vm = BackgroundDesktop(new Offline(), null, services);

        sessionSource.RaiseLock();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Contains("locked", vm.SessionLifecycleNotice, StringComparison.OrdinalIgnoreCase);

        sessionSource.RaiseUnlock();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Contains("unlocked", vm.SessionLifecycleNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Ask Me", vm.ModeLabel);

        sessionSource.RaiseSuspend();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Contains("sleep", vm.SessionLifecycleNotice, StringComparison.OrdinalIgnoreCase);

        sessionSource.RaiseResume();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.Contains("resumed", vm.SessionLifecycleNotice, StringComparison.OrdinalIgnoreCase);

        bool exitRaised = false;
        vm.ExitRequested += () => exitRaised = true;
        sessionSource.RaiseSessionEnding();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.True(exitRaised);
        Assert.True(vm.ExplicitExitRequested);
    });

    [Fact]
    public Task BoundedShutdownDoesNotHangOnUnresponsiveProviderAndMakesNoIdleCalls() => OnDesktop(async () =>
    {
        var tray = new FakeTrayHost();
        var shortcuts = new FakeGlobalShortcutHost();
        var session = new FakeSessionLifecycleSource();
        var services = new BackgroundServices(() => tray, () => shortcuts, new InMemoryStartupRegistration(), () => session);

        var hungProvider = new AgentDesktopFixture(async (_, _) =>
        {
            // Deliberately ignore cancellation token to prove bounded shutdown returns quickly.
            await Task.Delay(TimeSpan.FromSeconds(30));
            return new AgentReply("Late", []);
        });

        var vm = BackgroundDesktop(hungProvider, null, services);
        // Idle instance makes zero background requests.
        await Task.Delay(50);
        Assert.Equal(0, hungProvider.Calls);

        vm.Input = "Start slow request";
        var task = vm.SubmitAsync();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await vm.DisposeAsync();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Shutdown took {sw.Elapsed}");
        Assert.True(tray.Disposed);
        Assert.True(shortcuts.Disposed);
        Assert.True(session.Disposed);
        Assert.True(hungProvider.Disposed);
    });

    [Fact]
    public Task RealWin32TrayHostInitializesUpdatesAndCleansUpWithoutLeaks() => OnDesktop(() =>
    {
        using var tray = new Win32TrayHost();
        bool added = tray.Initialize();
        if (added)
        {
            Assert.True(tray.IsAvailable);
            tray.UpdateState(ExecutionLifecycleState.WaitingForApproval, isPaused: false, hasPendingApproval: true, "Waiting for approval");
            tray.ShowGenericNotification("KYNOVELT — Approval required", "Generic test notification");
        }
        else
        {
            Assert.False(tray.IsAvailable);
            Assert.Contains("unavailable", tray.StatusDetail, StringComparison.OrdinalIgnoreCase);
        }
        tray.Dispose();
        Assert.False(tray.IsAvailable);
        return Task.CompletedTask;
    });

    internal static async Task VerifyAndCaptureBackgroundSettingsAsync(App app, bool captureScreenshots)
    {
        var tray = new FakeTrayHost();
        var shortcuts = new FakeGlobalShortcutHost();
        var startup = new InMemoryStartupRegistration();
        var session = new FakeSessionLifecycleSource();
        var services = new BackgroundServices(() => tray, () => shortcuts, startup, () => session);

        await using var vm = BackgroundDesktop(new Offline(), null, services);
        vm.CloseToTray = true;
        vm.ConfirmTrayHideExplained();
        vm.SettingsTabIndex = 4;
        vm.Settings.Execute(null);

        var window = new MainWindow(vm) { Width = 1220, Height = 784, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();

            // Verify real MainWindow close-to-tray hide & restore cycle.
            window.Close();
            Assert.Equal(WindowPresentationState.HiddenInTray, vm.PresentationState);
            Assert.False(window.IsVisible);
            Assert.False(window.ShowInTaskbar);

            tray.SimulateOpen();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.Equal(WindowPresentationState.Foreground, vm.PresentationState);
            Assert.True(window.IsVisible);
            Assert.True(window.ShowInTaskbar);

            var settingsView = FindChild<SettingsView>(window);
            Assert.NotNull(settingsView);
            var bgCard = FindNamedElement<Border>(settingsView!, "Background operation and shortcuts");
            Assert.NotNull(bgCard);
            Assert.True(bgCard!.ActualHeight > 0);
            Assert.True(bgCard.ActualWidth > 0);

            if (captureScreenshots)
            {
                bgCard.BringIntoView();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                SaveWindowPng(window, "task12-offline-background-light.png");

                // Narrow 800x560 Dark theme
                app.SetDark(true);
                window.Width = 800;
                window.Height = 560;
                bgCard.BringIntoView();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Assert.True(bgCard.ActualWidth <= 576, $"Expected <= 576, got {bgCard.ActualWidth}");
                SaveWindowPng(window, "task12-offline-background-dark.png");

                // Paused state capture in Light theme
                app.SetDark(false);
                window.Width = 1040;
                window.Height = 680;
                vm.TogglePause();
                bgCard.BringIntoView();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                SaveWindowPng(window, "task12-offline-background-paused-stopped.png");
                vm.TogglePause();
            }
        }
        finally
        {
            app.SetDark(false);
            vm.CloseToTray = false;
            window.Close();
        }
    }

    [Fact]
    public Task PersistentComputerUsePreferenceRestoresAcrossRestartWithoutRestoringGrantsApprovalsOrTasks() => OnDesktop(async () =>
    {
        string storeRoot = Directory.CreateTempSubdirectory("KYNOVELT-cu-store-").FullName;
        using var workspaceDir = KYNOVELT.Tools.Workspace.Create();
        try
        {
        var sessionSource = new FakeSessionLifecycleSource();
        var services = new BackgroundServices(
            () => new FakeTrayHost(),
            () => new FakeGlobalShortcutHost(),
            new InMemoryStartupRegistration(),
            () => sessionSource);

        using (var store = new LocalStore(storeRoot))
        await using (var vm = BackgroundDesktop(new Offline(), store, services))
        {
            Assert.False(vm.ComputerUseEnabled);
            Assert.Equal("Computer Use: Off", vm.ComputerUseBadge);
            Assert.False(vm.HasComputerUseGuidance);

            vm.ComputerUseEnabled = true;
            Assert.True(vm.ComputerUseEnabled);
            Assert.Equal("Computer Use: On · No target", vm.ComputerUseBadge);
            Assert.True(vm.HasComputerUseGuidance);
            Assert.True(vm.GrantWorkspace(workspaceDir.Root, writable: true));
            vm.AllowTerminalExecution = true;
            vm.AllowApplicationControl = true;
            Assert.True(vm.SelectMode(PermissionMode.ApproveForMe, () => true));
            Assert.Contains("Workspace:", vm.ActiveScopeSummary);
            Assert.Contains("Terminal & Apps", vm.ActiveScopeSummary);
            Assert.Contains("Computer Use: On (No target)", vm.ActiveScopeSummary);

            vm.Input = "Completed offline turn";
            await vm.SubmitAsync();
            Assert.Equal("ConversationalReply", vm.Inspected!.State);
        }

        using var reopenedStore = new LocalStore(storeRoot);
        await using var restarted = new WorkspaceViewModel(
            Dispatcher.CurrentDispatcher,
            (_, _) => new Offline(),
            reopenedStore,
            backgroundServices: new BackgroundServices(
                () => new FakeTrayHost(),
                () => new FakeGlobalShortcutHost(),
                new InMemoryStartupRegistration(),
                () => new FakeSessionLifecycleSource()));

        Assert.True(restarted.ComputerUseEnabled);
        Assert.Equal("Computer Use: On · No target", restarted.ComputerUseBadge);
        Assert.True(restarted.HasComputerUseGuidance);
        Assert.False(restarted.HasGraphicalGrant);
        Assert.False(restarted.CanRevokeCalculator);
        Assert.Null(restarted.ActiveWorkspace);
        Assert.Empty(restarted.WorkspaceGrants);
        Assert.False(restarted.AllowTerminalExecution);
        Assert.False(restarted.AllowApplicationControl);
        Assert.Null(restarted.Pending);
        Assert.False(restarted.Busy);
        Assert.Equal("Ask Me", restarted.ModeLabel);
        Assert.Equal(ExecutionLifecycleState.Idle, restarted.ExecutionState);

        restarted.ComputerUseEnabled = false;
        Assert.False(restarted.ComputerUseEnabled);
        Assert.Equal("Computer Use: Off", restarted.ComputerUseBadge);
        Assert.False(restarted.HasComputerUseGuidance);
        }
        finally
        {
            if (Directory.Exists(storeRoot)) Directory.Delete(storeRoot, recursive: true);
        }
    });

    [Fact]
    public Task AgentSessionPreservesActualFromBarProvenanceAcrossRevisionsAndRestoresForApproval() => OnDesktop(async () =>
    {
        var session = new AgentSession();
        var r1 = new RunItem("First", "Offline", Guid.NewGuid());
        session.Start(r1);
        Assert.True(session.TryAmend("Revised from composer", fromBar: false));
        Assert.Equal("Revised from composer", session.Finish(r1, out bool fromBar1));
        Assert.False(fromBar1);

        var r2 = new RunItem("Second", "Offline", Guid.NewGuid());
        session.Start(r2);
        Assert.True(session.TryAmend("Revised from bar", fromBar: true));
        Assert.Equal("Revised from bar", session.Finish(r2, out bool fromBar2));
        Assert.True(fromBar2);

        // Verify minimized Work bar submission + OpenFullWorkspace RestoreForApprovalReview + Foreground Decide requirement.
        using var dir = KYNOVELT.Tools.Workspace.Create();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new AgentDesktopFixture(async (request, token) =>
        {
            if (request.Exchanges.Count == 0)
            {
                await gate.Task.WaitAsync(token);
                return new AgentReply("Creating file", [
                    new ToolRequest("c1", "file.create", """{"fileName":"rev.txt","content":"ok"}""")
                ]);
            }
            return new AgentReply("Done.", []);
        });

        await using var vm = BackgroundDesktop(provider, null, BackgroundServices.Headless());
        vm.ComputerUseEnabled = true;
        Assert.True(vm.GrantWorkspace(dir.Root, writable: true));
        vm.Settings.Execute(null);
        Assert.True(vm.InSettings);

        bool restored = false;
        vm.RestoreRequested += () =>
        {
            restored = true;
            vm.SetPresentationState(WindowPresentationState.Foreground);
        };

        vm.SetPresentationState(WindowPresentationState.Minimized);
        vm.BarInput = "Create rev.txt";
        var run = vm.SubmitBarAsync();
        gate.SetResult();
        await WaitForReview(vm);

        // Decide refuses while minimized; OpenFullWorkspace restores foreground + Work page for review.
        Assert.False(vm.Decide(vm.Pending, true));
        vm.OpenFullWorkspace.Execute(null);
        Assert.True(restored);
        Assert.Equal(WindowPresentationState.Foreground, vm.PresentationState);
        Assert.Equal("Work", vm.Page);
        Assert.True(vm.Decide(vm.Pending, true));
        await run;
        Assert.Equal("ok", File.ReadAllText(Path.Combine(dir.Root, "rev.txt")));
    });

    [Fact]
    public Task MinimizedHideTrayStopSessionInvalidationsAndUnauthorizedBackgroundFailClosedWithoutDesktopTargets() => OnDesktop(async () =>
    {
        var session = new FakeSessionLifecycleSource();
        var services = new BackgroundServices(() => new FakeTrayHost(), () => new FakeGlobalShortcutHost(),
            new InMemoryStartupRegistration(), () => session);
        var observedTools = new List<string[]>();
        var provider = new AgentDesktopFixture((request, _) =>
        {
            observedTools.Add(request.Tools.Select(t => t.Name).ToArray());
            return Task.FromResult(new AgentReply("Completed.", []));
        });

        await using var vm = BackgroundDesktop(provider, null, services);
        vm.ComputerUseEnabled = true;

        // 1. Non-fromBar submission while Minimized receives zero window/coordinate tools.
        vm.SetPresentationState(WindowPresentationState.Minimized);
        vm.Work.Execute(null);
        vm.Input = "Unauthorized minimized composer submission";
        await vm.SubmitComposerAsync();
        Assert.Single(observedTools);
        Assert.DoesNotContain(observedTools[0], n => n.StartsWith("window.", StringComparison.Ordinal) || n is "screen.observe" or "pointer.act" or "keyboard.act");

        // 2. OnWorkBarHidden while Minimized revokes enrolled/active bar graphical access and refreshes state.
        vm.SetPresentationState(WindowPresentationState.Minimized);
        vm.OnWorkBarHidden();
        Assert.False(vm.HasEnrolledWindows);

        // 3. HiddenInTray, SessionLocked, PowerSuspending, DisplayChanged, ComputerUseEnabled=false, EmergencyStop enforce fail-closed states.
        vm.SetPresentationState(WindowPresentationState.HiddenInTray);
        Assert.False(vm.CanPickWindow);
        Assert.Contains("Foreground required", vm.ComputerUseBadge, StringComparison.Ordinal);

        vm.SetPresentationState(WindowPresentationState.Foreground);
        session.RaiseLock();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.False(vm.WorkBarAvailable);
        Assert.Contains("locked", vm.SessionLifecycleNotice, StringComparison.OrdinalIgnoreCase);

        session.RaiseUnlock();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.True(vm.WorkBarAvailable);

        session.RaiseSuspend();
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.False(vm.WorkBarAvailable);

        session.RaiseResume();
        await Dispatcher.Yield(DispatcherPriority.Background);

        session.RaiseDisplayChanged();
        await Dispatcher.Yield(DispatcherPriority.Background);

        vm.ComputerUseEnabled = false;
        Assert.False(vm.WorkBarAvailable);

        vm.ComputerUseEnabled = true;
        vm.EmergencyStop();
        Assert.Equal(ExecutionLifecycleState.Stopped, vm.ExecutionState);
        int callsBefore = provider.Calls;
        vm.BarInput = "Should be blocked after emergency stop";
        await vm.SubmitBarAsync();
        Assert.Equal(callsBefore, provider.Calls);
    });

    [Fact]
    public Task MinimizedActiveFromBarTaskContinuesAndFreshFromBarReceivesDesktopAndCoordinateTools() => OnDesktop(async () =>
    {
        using var app = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        try
        {
            var services = BackgroundServices.Headless();
            var toolNamesPerTurn = new List<string[]>();
            var turn1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var turn1Proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int mode = 0; // 0 = active-bar minimize test, 1 = fresh-bar while minimized, 2 = non-bar composer while minimized, 3 = composer revision of bar task

            var provider = new AgentDesktopFixture(async (request, token) =>
            {
                toolNamesPerTurn.Add(request.Tools.Select(t => t.Name).ToArray());
                if (mode == 0 && request.Exchanges.Count == 0)
                {
                    turn1Entered.TrySetResult();
                    await turn1Proceed.Task.WaitAsync(token);
                    return new AgentReply("List windows", [new ToolRequest("w-list", "window.list", "{}")]);
                }
                if (mode == 3 && request.Exchanges.Count == 0 && !turn1Entered.Task.IsCompleted)
                {
                    turn1Entered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                return new AgentReply("Completed turn.", []);
            });

            await using var vm = BackgroundDesktop(provider, null, services);
            vm.ComputerUseEnabled = true;
            await EnrollRealWindowAsync(vm, app.Id);
            Assert.True(vm.HasEnrolledWindows);

            Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
            // 1. Active fromBar task continues across Foreground -> Minimized and admits desktop + coordinate tools.
            vm.BarInput = "List enrolled windows from bar";
            var activeBarRun = vm.SubmitBarAsync();
            await turn1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.SetPresentationState(WindowPresentationState.Minimized);
            Assert.True(vm.HasEnrolledWindows);
            turn1Proceed.SetResult();
            await activeBarRun;
            Assert.Contains("window.list", toolNamesPerTurn[0]);
            Assert.Contains("window.invoke", toolNamesPerTurn[0]);
            Assert.Contains("screen.observe", toolNamesPerTurn[0]);
            Assert.Contains("pointer.act", toolNamesPerTurn[0]);
            Assert.Contains("keyboard.act", toolNamesPerTurn[0]);
            Assert.Equal("Verified", vm.Inspected!.State);

            // 2. Fresh fromBar submission while already Minimized receives DesktopOperations + DesktopCoordinateTools.
            mode = 1;
            toolNamesPerTurn.Clear();
            vm.BarInput = "Fresh minimized bar task";
            await vm.SubmitBarAsync();
            Assert.Single(toolNamesPerTurn);
            Assert.Contains("window.list", toolNamesPerTurn[0]);
            Assert.Contains("screen.observe", toolNamesPerTurn[0]);
            Assert.Contains("pointer.act", toolNamesPerTurn[0]);
            Assert.Contains("keyboard.act", toolNamesPerTurn[0]);

            // 3. Non-fromBar submission while Minimized NEVER receives desktop or coordinate tools.
            mode = 2;
            toolNamesPerTurn.Clear();
            vm.Work.Execute(null);
            vm.Input = "Background composer submission while minimized";
            await vm.SubmitComposerAsync();
            Assert.Single(toolNamesPerTurn);
            Assert.DoesNotContain(toolNamesPerTurn[0], n => n.StartsWith("window.", StringComparison.Ordinal));
            Assert.DoesNotContain(toolNamesPerTurn[0], n => n is "screen.observe" or "pointer.act" or "keyboard.act");

            // 4. Revising an active fromBar task from the main composer does NOT inherit fromBar privilege.
            mode = 3;
            toolNamesPerTurn.Clear();
            turn1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.BarInput = "Start bar task for revision check";
            var revRun = vm.SubmitBarAsync();
            await turn1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.Input = "Composer revision while minimized";
            await vm.SubmitComposerAsync();
            await revRun;
            Assert.Equal(2, toolNamesPerTurn.Count);
            Assert.Contains("window.list", toolNamesPerTurn[0]);
            Assert.DoesNotContain(toolNamesPerTurn[1], n => n.StartsWith("window.", StringComparison.Ordinal));
            Assert.DoesNotContain(toolNamesPerTurn[1], n => n is "screen.observe" or "pointer.act" or "keyboard.act");
        }
        finally
        {
            if (!app.HasExited) { app.CloseMainWindow(); if (!app.WaitForExit(2000)) app.Kill(); }
        }
    }, 35);

    [Fact]
    public Task StaleEnrollmentsArePrunedOnMinimizeAndAdmissionAndHideTrayStopSessionEventsFailClosed() => OnDesktop(async () =>
    {
        var session = new FakeSessionLifecycleSource();
        var services = new BackgroundServices(() => new FakeTrayHost(), () => new FakeGlobalShortcutHost(),
            new InMemoryStartupRegistration(), () => session);
        var observedTools = new List<string[]>();
        var provider = new AgentDesktopFixture((request, _) =>
        {
            observedTools.Add(request.Tools.Select(t => t.Name).ToArray());
            return Task.FromResult(new AgentReply("Ok.", []));
        });

        await using var vm = BackgroundDesktop(provider, null, services);
        vm.ComputerUseEnabled = true;

        // 1. Stale enrollment closed before minimizing is pruned on SetPresentationState(Minimized).
        using (var stale1 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!)
        {
            await EnrollRealWindowAsync(vm, stale1.Id);
            Assert.True(vm.HasEnrolledWindows);
            stale1.CloseMainWindow();
            Assert.True(stale1.WaitForExit(3000));
            vm.SetPresentationState(WindowPresentationState.Minimized);
            Assert.False(vm.HasEnrolledWindows);
        }

        // 2. Stale enrollment closed while already minimized is pruned at admission before Register().
        vm.SetPresentationState(WindowPresentationState.Foreground);
        using (var stale2 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!)
        {
            await EnrollRealWindowAsync(vm, stale2.Id);
            vm.SetPresentationState(WindowPresentationState.Minimized);
            Assert.True(vm.HasEnrolledWindows);
            stale2.CloseMainWindow();
            Assert.True(stale2.WaitForExit(3000));
            observedTools.Clear();
            vm.BarInput = "Should prune closed target at admission";
            await vm.SubmitBarAsync();
            Assert.False(vm.HasEnrolledWindows);
            Assert.DoesNotContain(observedTools.Single(), n => n.StartsWith("window.", StringComparison.Ordinal) || n is "screen.observe" or "pointer.act" or "keyboard.act");
        }

        // 3. WorkWindow HideClicked (OnWorkBarHidden), HiddenInTray, ComputerUseEnabled=false, Lock, Suspend, DisplayChanged, EmergencyStop all revoke.
        using var app = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "charmap.exe")) { UseShellExecute = false })!;
        try
        {
            // 3a. Work bar hidden while Minimized calls OnWorkBarHidden() and revokes enrolled windows.
            vm.SetPresentationState(WindowPresentationState.Foreground);
            await EnrollRealWindowAsync(vm, app.Id);
            vm.SetPresentationState(WindowPresentationState.Minimized);
            vm.OnWorkBarHidden();
            Assert.False(vm.HasEnrolledWindows);

            // 3b. HiddenInTray revokes enrolled windows.
            vm.SetPresentationState(WindowPresentationState.Foreground);
            await EnrollRealWindowAsync(vm, app.Id);
            vm.SetPresentationState(WindowPresentationState.HiddenInTray);
            Assert.False(vm.HasEnrolledWindows);

            // 3c. DisplayChanged revokes enrolled windows.
            vm.SetPresentationState(WindowPresentationState.Foreground);
            await EnrollRealWindowAsync(vm, app.Id);
            session.RaiseDisplayChanged();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.False(vm.HasEnrolledWindows);

            // 3d. SessionLocked & PowerSuspending revoke enrolled windows.
            await EnrollRealWindowAsync(vm, app.Id);
            session.RaiseLock();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.False(vm.HasEnrolledWindows);
            session.RaiseUnlock();
            await Dispatcher.Yield(DispatcherPriority.Background);

            await EnrollRealWindowAsync(vm, app.Id);
            session.RaiseSuspend();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.False(vm.HasEnrolledWindows);
            session.RaiseResume();
            await Dispatcher.Yield(DispatcherPriority.Background);

            // 3e. ComputerUseEnabled = false revokes enrolled windows.
            await EnrollRealWindowAsync(vm, app.Id);
            vm.ComputerUseEnabled = false;
            Assert.False(vm.HasEnrolledWindows);

            // 3f. EmergencyStop revokes enrolled windows.
            vm.ComputerUseEnabled = true;
            await EnrollRealWindowAsync(vm, app.Id);
            vm.EmergencyStop();
            Assert.False(vm.HasEnrolledWindows);
        }
        finally
        {
            if (!app.HasExited) { app.CloseMainWindow(); if (!app.WaitForExit(2000)) app.Kill(); }
        }
    }, 45);

    private static async Task EnrollRealWindowAsync(WorkspaceViewModel vm, int pid)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        do
        {
            await vm.RefreshDesktopWindowsAsync();
            vm.WindowChoice = vm.WindowChoices.SingleOrDefault(w => w.Pid == pid);
            if (vm.WindowChoice == null) await Task.Delay(50, deadline.Token);
        } while (vm.WindowChoice == null);
        vm.EnrollDesktopWindow();
        Assert.True(vm.HasEnrolledWindows, vm.WindowNotice);
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindChild<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private static T? FindNamedElement<T>(DependencyObject root, string automationName) where T : FrameworkElement
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T fe && System.Windows.Automation.AutomationProperties.GetName(fe) == automationName)
                return fe;
            var nested = FindNamedElement<T>(child, automationName);
            if (nested != null) return nested;
        }
        return null;
    }

    private static void SaveWindowPng(Window window, string fileName)
    {
        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Max(1, root.ActualWidth), (int)Math.Max(1, root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "KYNOVELT.slnx")))
            dir = Directory.GetParent(dir)?.FullName;
        string targetDir = dir != null ? Path.Combine(dir, "docs", "screenshots") : AppContext.BaseDirectory;
        Directory.CreateDirectory(targetDir);
        using var output = File.Create(Path.Combine(targetDir, fileName));
        encoder.Save(output);
    }
}
