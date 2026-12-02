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
                Assert.True(bgCard.ActualWidth <= 616, $"Expected <= 616, got {bgCard.ActualWidth}");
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
