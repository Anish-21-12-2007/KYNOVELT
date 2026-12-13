using KYNOVELT.Core;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private BackgroundServices backgroundServices = BackgroundServices.Headless();
    private ITrayHost trayHost = new NullTrayHost();
    private IGlobalShortcutHost shortcutHost = new NullGlobalShortcutHost();
    private ISessionLifecycleSource sessionMonitor = new NullSessionLifecycleSource();

    private ApplicationSettings behavior = ApplicationSettings.Default;
    private WindowPresentationState presentationState = WindowPresentationState.Foreground;
    private bool paused;
    private bool explicitExitRequested;
    private string openShortcutInput = ApplicationSettings.Default.OpenShortcut;
    private string emergencyStopShortcutInput = ApplicationSettings.Default.EmergencyStopShortcut;
    private string shortcutStatus = "Global shortcuts inactive.";
    private string startupStatus = "Disabled";
    private string sessionLifecycleNotice = "";

    public Command PauseResume { get; private set; } = null!;
    public Command HideToTrayCommand { get; private set; } = null!;
    public Command ExitAppCommand { get; private set; } = null!;
    public Command ApplyShortcutsCommand { get; private set; } = null!;

    public event Action? RestoreRequested;
    public event Action? HideRequested;
    public event Action? ExitRequested;

    public WindowPresentationState PresentationState => presentationState;
    public ExecutionLifecycleState ExecutionState
    {
        get
        {
            if (closing) return ExecutionLifecycleState.ShuttingDown;
            if (stopped) return ExecutionLifecycleState.Stopped;
            if (CanReview) return ExecutionLifecycleState.WaitingForApproval;
            if (HasForegroundAttention) return ExecutionLifecycleState.WaitingForWindowFocus;
            if (busy) return ExecutionLifecycleState.ExecutingTask;
            if (paused) return ExecutionLifecycleState.Paused;
            return ExecutionLifecycleState.Idle;
        }
    }

    public bool IsPaused => paused;
    public bool ExplicitExitRequested => explicitExitRequested;
    public bool TrayAvailable => trayHost.IsAvailable;
    public bool CanHideToTray => TrayAvailable && !closing;
    public string TrayStatus => trayHost.StatusDetail;
    public string ShortcutStatus => shortcutStatus;
    public string StartupStatus => startupStatus;
    public string SessionLifecycleNotice => sessionLifecycleNotice;

    public string PauseButtonLabel => paused ? "Resume availability" : "Pause new objectives";
    public string PresentationLabel => presentationState switch
    {
        WindowPresentationState.Foreground => "Foreground",
        WindowPresentationState.Minimized => "Minimized",
        WindowPresentationState.HiddenInTray => "Hidden in system tray",
        _ => presentationState.ToString()
    };

    public string ExecutionStateLabel => ExecutionState switch
    {
        ExecutionLifecycleState.Idle => "Idle",
        ExecutionLifecycleState.ExecutingTask => "Executing authorized task",
        ExecutionLifecycleState.WaitingForApproval => "Waiting for approval",
        ExecutionLifecycleState.WaitingForWindowFocus => "Waiting for window focus",
        ExecutionLifecycleState.Paused => "Paused for new objectives",
        ExecutionLifecycleState.Stopped => "Emergency stopped",
        ExecutionLifecycleState.ShuttingDown => "Shutting down",
        _ => ExecutionState.ToString()
    };

    public string LifecycleSummary => $"{ExecutionStateLabel} · Window: {PresentationLabel}";

    public bool CloseToTray
    {
        get => behavior.CloseToTray;
        set
        {
            if (!Editable || behavior.CloseToTray == value) return;
            UpdateBehavior(behavior with { CloseToTray = value });
        }
    }

    public bool EnableApprovalNotifications
    {
        get => behavior.EnableApprovalNotifications;
        set
        {
            if (!Editable || behavior.EnableApprovalNotifications == value) return;
            UpdateBehavior(behavior with { EnableApprovalNotifications = value });
        }
    }

    public bool EnableGlobalShortcuts
    {
        get => behavior.EnableGlobalShortcuts;
        set
        {
            if (!Editable || behavior.EnableGlobalShortcuts == value) return;
            if (UpdateBehavior(behavior with { EnableGlobalShortcuts = value }))
                ApplyGlobalShortcuts();
        }
    }

    public string OpenShortcutInput
    {
        get => openShortcutInput;
        set => Set(ref openShortcutInput, value ?? "");
    }

    public string EmergencyStopShortcutInput
    {
        get => emergencyStopShortcutInput;
        set => Set(ref emergencyStopShortcutInput, value ?? "");
    }

    public bool LaunchAtStartup
    {
        get => behavior.LaunchAtStartup;
        set
        {
            if (!Editable || behavior.LaunchAtStartup == value) return;
            SetStartupEnabled(value);
        }
    }

    public bool StartHiddenInTray
    {
        get => behavior.StartHiddenInTray;
        set
        {
            if (!Editable || behavior.StartHiddenInTray == value) return;
            if (!UpdateBehavior(behavior with { StartHiddenInTray = value })) return;
            if (behavior.LaunchAtStartup)
                RefreshStartupRegistration(reapply: true);
        }
    }

    public bool TrayHideExplained => behavior.TrayHideExplained;
    public bool ComputerUseEnabled
    {
        get => automaticAppDiscovery != null
            ? behavior.DesktopComputerUsePreference ?? true
            : behavior.ComputerUseEnabled;
        set
        {
            if ((!Editable && value) || ComputerUseEnabled == value) return;
            if (!value) recorder.RequestStop();
            var next = behavior with { ComputerUseEnabled = value, PreferWorkMode = value, DesktopComputerUsePreference = value };
            if (value && !UpdateBehavior(next)) return;
            if (!value)
            {
                behavior = next;
                if (busy) { execution?.Stop(); CancelCurrent(); }
                InterruptGraphicalWork();
                CloseGraphicalPractice();
                WriteLocal(Snapshot() with { Behavior = next });
                Refresh();
                if (page == "Work") Navigate("Conversation");
            }
            else
            {
                if (InChat) Navigate("Work");
                FloatingWorkRequested?.Invoke();
            }
        }
    }

    public bool CanChangeComputerUse => Editable || ComputerUseEnabled;
    public bool HasActiveScopes => HasEnrolledWindows || ActiveWorkspace != null || AllowTerminalExecution || AllowApplicationControl ||
        AllowBrowserAutomation ||
        (ComputerUseEnabled && (calculatorAuthorized || HasGraphicalGrant));

    public string ActiveScopeSummary
    {
        get
        {
            var parts = new List<string>();
            if (ActiveWorkspace is { } ws)
            {
                string name = System.IO.Path.GetFileName(ws.Root.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(name)) name = ws.Root;
                parts.Add($"Workspace: {name} ({(ws.Writable ? "RW" : "RO")})");
            }
            if (AllowTerminalExecution && AllowApplicationControl) parts.Add("Terminal & Apps");
            else if (AllowTerminalExecution) parts.Add("Terminal");
            else if (AllowApplicationControl) parts.Add("Apps");
            if (AllowBrowserAutomation) parts.Add("Browser");
            if (HasAnyDevCapability) parts.Add(DevToolchainCapabilityLabel);
            if (ComputerUseEnabled)
            {
                if (HasEnrolledWindows) parts.Add(EnrolledWindowNames);
                if (calculatorAuthorized) parts.Add("Calculator Ready");
                else if (HasGraphicalGrant) parts.Add("Practice Window Ready");
                else if (!ForegroundGraphics) parts.Add("Computer Use (Foreground required)");
                else parts.Add("Computer Use: On (No target)");
            }
            return parts.Count == 0 ? "No active workspace or device scopes" : string.Join(" · ", parts);
        }
    }

    public string ComputerUseBadge
    {
        get
        {
            if (!ComputerUseEnabled) return "Computer Use: Off";
            if (HasEnrolledWindows) return "Computer Use: On · " + EnrolledWindowNames;
            if (calculatorAuthorized) return "Computer Use: On · Calculator Ready";
            if (HasGraphicalGrant) return "Computer Use: On · Practice Ready";
            if (!ForegroundGraphics) return "Computer Use: On · Foreground required";
            return "Computer Use: On · No target";
        }
    }

    public string ComputerUseGuidance
    {
        get
        {
            if (!ComputerUseEnabled) return "";
            if (!ForegroundGraphics && HasEnrolledWindows && presentationState == WindowPresentationState.Minimized)
                return "Enrolled windows remain available for tasks submitted from the floating Work bar. High-impact actions require foreground review.";
            if (!ForegroundGraphics)
                return "Window control needs a foreground target. Restore the workspace to authorize Calculator or the practice window.";
            if (!calculatorAuthorized && !HasGraphicalGrant && !HasEnrolledWindows)
                return "Window control has no target. Authorize Calculator or the practice window to interact with its controls.";
            return "";
        }
    }

    public bool HasComputerUseGuidance => !string.IsNullOrEmpty(ComputerUseGuidance);

    private void EnableComputerUsePreference()
    {
        if (behavior.ComputerUseEnabled) return;
        if (!UpdateBehavior(behavior with { ComputerUseEnabled = true, DesktopComputerUsePreference = true }))
            behavior = behavior with { ComputerUseEnabled = true, DesktopComputerUsePreference = true };
    }

    public string CloseBehaviorDescription => CloseToTray
        ? "Closing the window hides KYNOVELT to the Windows system tray while keeping authorized work alive."
        : "Closing the window cancels active work, cleans up owned processes, and exits KYNOVELT completely.";

    internal void InitializeBackground(BackgroundServices? services)
    {
        backgroundServices = services ?? BackgroundServices.Headless();

        PauseResume = new(TogglePause, () => !closing && !stopped);
        HideToTrayCommand = new(RequestHideToTray, () => CanHideToTray);
        ExitAppCommand = new(RequestExitApplication, () => !closing);
        ApplyShortcutsCommand = new(() => ApplyConfiguredShortcuts(OpenShortcutInput, EmergencyStopShortcutInput), () => Editable);

        trayHost = backgroundServices.CreateTray();
        trayHost.OpenRequested += () => DispatchUi(RestoreWindowFromBackground);
        trayHost.ReviewApprovalRequested += () => DispatchUi(RestoreForApprovalReview);
        trayHost.PauseToggleRequested += () => DispatchUi(TogglePause);
        trayHost.EmergencyStopRequested += () => DispatchUi(TriggerGlobalEmergencyStop);
        trayHost.ExitRequested += () => DispatchUi(RequestExitApplication);
        trayHost.Initialize();

        shortcutHost = backgroundServices.CreateShortcuts();
        shortcutHost.OpenShortcutPressed += () => DispatchUi(RestoreWindowFromBackground);
        shortcutHost.EmergencyStopShortcutPressed += () => DispatchUi(TriggerGlobalEmergencyStop);

        sessionMonitor = backgroundServices.CreateSessionSource();
        sessionMonitor.SessionLocked += () => DispatchUi(() => OnSessionRestricted("Windows session locked"));
        sessionMonitor.SessionUnlocked += () => DispatchUi(OnSessionUnlocked);
        sessionMonitor.PowerSuspending += () => DispatchUi(() => OnSessionRestricted("Windows entering sleep"));
        sessionMonitor.PowerResumed += () => DispatchUi(OnPowerResumed);
        sessionMonitor.DisplayChanged += () => DispatchUi(OnDisplayChanged);
        sessionMonitor.SessionEnding += () => DispatchUi(OnSystemSessionEnding);

        ApplyGlobalShortcuts();
        RefreshStartupRegistration(reapply: false);
        SyncBackgroundState();
    }

    private void DispatchUi(Action action)
    {
        if (closing) return;
        if (ui.CheckAccess()) action();
        else _ = ui.BeginInvoke(action);
    }

    private void RestoreBehaviorSettings(ApplicationSettings? loaded)
    {
        behavior = (loaded ?? ApplicationSettings.Default) with { IncludeMemoryAndSkillContext = false };
        if (behavior.ComputerUseEnabled && behavior.PreferWorkMode) page = "Work";
        openShortcutInput = behavior.OpenShortcut;
        emergencyStopShortcutInput = behavior.EmergencyStopShortcut;
        memoryToolsGrant = null;
        performanceProfile = Enum.TryParse<HudPerformanceProfile>(behavior.PerformanceProfile, ignoreCase: true, out var parsedPerf) &&
            Enum.IsDefined(parsedPerf)
            ? parsedPerf
            : HudPerformanceProfile.Balanced;
        performanceController.SetProfile((PerformanceProfileKind)performanceProfile);
        voiceSpeed = Math.Clamp(Math.Round(behavior.VoiceSpeed ?? 1.0, 2), 0.75, 1.5);
        voiceVolume = Math.Clamp(behavior.VoiceVolume ?? 85.0, 0.0, 100.0);
        autoSpeakReplies = behavior.VoiceAutoSpeakPreference ?? true;
    }

    private ApplicationSettings SnapshotBehaviorSettings() => behavior with
    {
        PerformanceProfile = performanceProfile.ToString(),
        VoiceSpeed = voiceSpeed,
        VoiceVolume = voiceVolume,
        AutoSpeakReplies = autoSpeakReplies,
        VoiceAutoSpeakPreference = autoSpeakReplies
    };

    private void ResetBehaviorSettings()
    {
        behavior = ApplicationSettings.Default;
        openShortcutInput = behavior.OpenShortcut;
        emergencyStopShortcutInput = behavior.EmergencyStopShortcut;
        memoryToolsGrant = null;
        performanceProfile = HudPerformanceProfile.Balanced;
        performanceController.SetProfile(PerformanceProfileKind.Balanced);
        voiceSpeed = 1.0;
        voiceVolume = 85.0;
        autoSpeakReplies = true;
        ClearVoiceConversationConsent();
        RebuildVoiceCoordinatorIfIdle();
        Changed(nameof(VoiceRecognitionLanguageIndex));
        Changed(nameof(EnglishVoiceModelIndex));
        Changed(nameof(VoiceDraftOnly));
        Changed(nameof(AutoSpeakReplies));
        Changed(nameof(VoiceConversationDestination));
        pendingRestoredJobs = [];
        ClearAllScheduledJobs();
        InterruptGraphicalWork();
        CloseGraphicalPractice();
        RefreshStartupRegistration(reapply: true);
        ApplyGlobalShortcuts();
    }

    private bool UpdateBehavior(ApplicationSettings next)
    {
        if (!WriteLocal(Snapshot() with { Behavior = next }))
            return false;
        behavior = next;
        Refresh();
        return true;
    }

    internal void ConfirmTrayHideExplained()
    {
        ui.VerifyAccess();
        if (!behavior.TrayHideExplained)
            UpdateBehavior(behavior with { TrayHideExplained = true });
    }

    private bool sessionGraphicalRestricted;
    private bool desktopCompanionActive;
    public bool DesktopCompanionActive => desktopCompanionActive;
    public bool ShowComputerUseAura
    {
        get => behavior.ShowComputerUseAura;
        set
        {
            if (ShowComputerUseAura == value) return;
            if (!UpdateBehavior(behavior with { ShowComputerUseAura = value })) return;
            Changed();
            Changed(nameof(IsComputerUseAuraActive));
        }
    }

    internal bool IsComputerUseAuraActive => ShowComputerUseAura && ComputerUseEnabled && Busy &&
        !stopped && !closing && !paused && !CanReview && CompanionDesktopAvailable &&
        (liveChatTool is "pointer.act" or "keyboard.act" or "screen.observe" or "application.launch" or "calculator.evaluate" ||
         liveChatTool?.StartsWith("desktop.", StringComparison.Ordinal) == true ||
         liveChatTool?.StartsWith("window.", StringComparison.Ordinal) == true ||
         liveChatTool?.StartsWith("ui.", StringComparison.Ordinal) == true);

    private bool CompanionDesktopAvailable => ForegroundGraphics ||
        (desktopCompanionActive && presentationState == WindowPresentationState.Minimized && !sessionGraphicalRestricted);

    internal void SetDesktopCompanionActive(bool active)
    {
        ui.VerifyAccess();
        active = active && !closing && !sessionGraphicalRestricted && presentationState != WindowPresentationState.HiddenInTray;
        if (!Set(ref desktopCompanionActive, active, nameof(DesktopCompanionActive))) return;
        if (!active && presentationState == WindowPresentationState.Minimized)
        {
            SuspendInteractiveHud();
            InterruptGraphicalWork();
        }
        Refresh();
    }

    public void SetPresentationState(WindowPresentationState next)
    {
        ui.VerifyAccess();
        if (presentationState == next) return;
        presentationState = next;
        bool keepCompanion = next == WindowPresentationState.Minimized && desktopCompanionActive && !sessionGraphicalRestricted;
        if (next != WindowPresentationState.Foreground) SuspendInteractiveHud(keepCompanion);
        if (next == WindowPresentationState.HiddenInTray)
        {
            recorder.RequestStop();
            desktopCompanionActive = false;
            if (InterruptGraphicalWork(keepEnrolled: false) && ComputerUseEnabled)
                Feedback = "Window is not in the foreground. Graphical access was revoked; restore KYNOVELT and reauthorize before using Computer Use.";
        }
        else if (next == WindowPresentationState.Minimized)
        {
            bool keepEnrolled = !sessionGraphicalRestricted && ComputerUseEnabled && (!busy || activeTaskFromBar);
            if (InterruptGraphicalWork(keepEnrolled: keepEnrolled || keepCompanion, keepCompanion: keepCompanion) && ComputerUseEnabled && !keepCompanion)
                Feedback = "Window is not in the foreground. Graphical access was revoked; restore KYNOVELT and reauthorize before using Computer Use.";
        }
        Refresh();
    }

    internal void OnWorkBarHidden()
    {
        ui.VerifyAccess();
        if (desktopCompanionActive) return;
        if (presentationState == WindowPresentationState.Minimized &&
            InterruptGraphicalWork(keepEnrolled: false) && ComputerUseEnabled)
        {
            Feedback = "Work bar hidden while minimized. Graphical access was revoked; restore KYNOVELT to reauthorize.";
        }
        Refresh();
    }

    public void TogglePause()
    {
        ui.VerifyAccess();
        if (closing || stopped) return;
        paused = !paused;
        if (paused)
            workPause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        else
        {
            var gate = workPause;
            workPause = null;
            gate?.TrySetResult();
        }
        if (!busy) activity = paused ? "Paused for new objectives" : "Idle";
        Feedback = paused
            ? (InWorkMode ? "Work pauses between provider calls and actions. Its deadline still applies." :
                "New objectives paused. Existing authorized work continues until completion or cancellation.")
            : "Availability resumed. New objectives may be submitted.";
        Refresh();
    }

    public void RequestHideToTray()
    {
        ui.VerifyAccess();
        if (!CanHideToTray)
        {
            Feedback = "System tray is unavailable; keeping the main window visible.";
            return;
        }
        HideRequested?.Invoke();
    }

    public void RequestExitApplication()
    {
        ui.VerifyAccess();
        if (closing) return;
        explicitExitRequested = true;
        ExitRequested?.Invoke();
    }

    internal void CancelExplicitExitRequest()
    {
        ui.VerifyAccess();
        explicitExitRequested = false;
    }

    private void RestoreWindowFromBackground()
    {
        if (closing) return;
        if (ComputerUseEnabled && !CanReview && FloatingWorkRequested != null)
            RequestFloatingWork();
        else RestoreRequested?.Invoke();
    }

    private void RestoreForApprovalReview()
    {
        if (closing) return;
        if (CanReview && page is not ("Conversation" or "Work" or "Terminal" or "Projects" or "Editor"))
            Navigate(behavior.PreferWorkMode && CanOpenWorkMode ? "Work" : "Conversation");
        RestoreRequested?.Invoke();
    }

    private void TriggerGlobalEmergencyStop()
    {
        if (closing || stopped) return;
        EmergencyStop();
    }

    public bool ApplyConfiguredShortcuts(string openText, string stopText)
    {
        ui.VerifyAccess();
        if (!Editable) return false;
        if (!ShortcutParser.TryParse(openText, out var openBinding, out string openErr))
        {
            shortcutStatus = openErr;
            Feedback = openErr;
            Changed(nameof(ShortcutStatus));
            return false;
        }
        if (!ShortcutParser.TryParse(stopText, out var stopBinding, out string stopErr))
        {
            shortcutStatus = stopErr;
            Feedback = stopErr;
            Changed(nameof(ShortcutStatus));
            return false;
        }
        if (openBinding!.Modifiers == stopBinding!.Modifiers && openBinding.VirtualKey == stopBinding.VirtualKey)
        {
            shortcutStatus = "Conflict: Open KYNOVELT and Emergency stop shortcuts must be distinct.";
            Feedback = shortcutStatus;
            Changed(nameof(ShortcutStatus));
            return false;
        }

        openShortcutInput = openBinding.Canonical;
        emergencyStopShortcutInput = stopBinding.Canonical;
        var next = behavior with
        {
            OpenShortcut = openBinding.Canonical,
            EmergencyStopShortcut = stopBinding.Canonical
        };
        if (!UpdateBehavior(next)) return false;
        ApplyGlobalShortcuts();
        return true;
    }

    private void ApplyGlobalShortcuts()
    {
        var result = shortcutHost.Apply(behavior.EnableGlobalShortcuts, behavior.OpenShortcut, behavior.EmergencyStopShortcut);
        shortcutStatus = result.Summary;
        Changed(nameof(ShortcutStatus));
    }

    private void SetStartupEnabled(bool enable)
    {
        string? exe = Environment.ProcessPath;
        bool effectiveStartHidden = enable && behavior.StartHiddenInTray;
        var state = backgroundServices.Startup.SetEnabled(enable, exe, effectiveStartHidden);
        startupStatus = state.Status;
        if (enable && !state.Enabled)
        {
            Feedback = state.Status;
            Changed(nameof(StartupStatus));
            Changed(nameof(LaunchAtStartup));
            return;
        }
        var next = behavior with { LaunchAtStartup = state.Enabled };
        UpdateBehavior(next);
        Changed(nameof(StartupStatus));
    }

    private void RefreshStartupRegistration(bool reapply)
    {
        string? exe = Environment.ProcessPath;
        var state = reapply
            ? backgroundServices.Startup.SetEnabled(behavior.LaunchAtStartup, exe, behavior.StartHiddenInTray)
            : backgroundServices.Startup.Query(exe, behavior.StartHiddenInTray);
        startupStatus = state.Status;
        Changed(nameof(StartupStatus));
    }

    private void NotifyHiddenPendingApproval()
    {
        if (closing || !CanReview) return;
        SyncBackgroundState();
        if (presentationState != WindowPresentationState.Foreground && behavior.EnableApprovalNotifications)
        {
            trayHost.ShowGenericNotification(
                "KYNOVELT — Approval required",
                "An authorized task is waiting for foreground review. Open KYNOVELT to inspect details.");
        }
    }

    private void OnSessionRestricted(string reason)
    {
        if (closing) return;
        recorder.RequestStop();
        sessionGraphicalRestricted = true;
        desktopCompanionActive = false;
        SuspendInteractiveHud();
        if (InterruptGraphicalWork())
        {
            graphicalStatus = $"{reason}. Graphical observations invalidated; fresh foreground authorization is required.";
            visionStatus = $"{reason}. Screenshot review invalidated; capture again in foreground when unlocked.";
        }
        sessionLifecycleNotice = $"{reason} at {DateTime.Now:HH:mm:ss}.";
        Refresh();
    }

    private void OnSessionUnlocked()
    {
        if (closing) return;
        sessionGraphicalRestricted = false;
        sessionLifecycleNotice = $"Windows session unlocked at {DateTime.Now:HH:mm:ss}. Privileged or graphical work requires explicit foreground review.";
        Refresh();
    }

    private void OnPowerResumed()
    {
        if (closing) return;
        sessionGraphicalRestricted = !GraphicalWindows.NormalDesktop();
        sessionLifecycleNotice = $"System resumed at {DateTime.Now:HH:mm:ss}. Re-verify any active window or workspace before continuing.";
        Refresh();
    }

    private void OnDisplayChanged()
    {
        if (closing) return;
        if (InterruptGraphicalWork())
        {
            graphicalStatus = "Display settings changed. Authorize the target again before continuing.";
            Refresh();
        }
    }

    private bool InterruptGraphicalWork(bool keepEnrolled = false, bool keepCompanion = false)
    {
        bool hadLegacyGraphical = HasGraphicalGrant || graphicalIntent || visionIntent || CanRevokeCalculator || desktopVision != null;
        bool prunedEnrolled = false;
        if (keepEnrolled)
        {
            prunedEnrolled = PruneEnrolledWindows();
            if (!HasEnrolledWindows) keepEnrolled = false;
        }
        bool revokeEnrolled = !keepEnrolled && !keepCompanion && (HasEnrolledWindows || activeDesktopOperations != null);
        if (revokeEnrolled)
        {
            activeDesktopOperations?.Revoke();
            RevokeDesktopWindows();
        }
        bool continueDesktop = keepCompanion && !hadLegacyGraphical && activeDesktopOperations is { IsRevoked: false };
        bool cancelDedicated = dedicatedGraphicalWork && !continueDesktop &&
            (!keepEnrolled || !activeTaskFromBar || HasGraphicalGrant || CanRevokeCalculator);
        if (cancelDedicated)
        {
            execution?.Stop();
            CancelCurrent();
        }
        if (HasGraphicalGrant || graphicalIntent || visionIntent || desktopVision != null) RevokeGraphicalAccess();
        RevokeCalculatorAccess();
        return hadLegacyGraphical || revokeEnrolled || prunedEnrolled || cancelDedicated;
    }

    private void OnSystemSessionEnding()
    {
        if (closing) return;
        explicitExitRequested = true;
        ExitRequested?.Invoke();
    }

    private void SyncBackgroundState()
    {
        var state = ExecutionState;
        trayHost.UpdateState(state, paused, CanReview, ExecutionStateLabel);
    }

    private void DisposeBackgroundServices()
    {
        shortcutHost.Dispose();
        trayHost.Dispose();
        sessionMonitor.Dispose();
    }
}
