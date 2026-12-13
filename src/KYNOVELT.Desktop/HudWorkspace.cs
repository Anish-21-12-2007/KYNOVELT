using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using KYNOVELT.Tools;
using KYNOVELT.Voice;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private readonly PerformanceProfileController performanceController = new(PerformanceProfileKind.Balanced);
    private SystemMetricsService? systemMetricsService;
    private ObjectiveHub? objectiveHub;
    private BackgroundScheduler? backgroundScheduler;
    private MemoryStore? memoryStore;
    private SkillStore? skillStore;
    private ConPtyManager? conPtyManager;
    private ConPtySession? activePtySession;
    private VoiceModelManager? voiceModelManager;
    private VoiceSessionCoordinator? voiceCoordinator;
    private CancellationTokenSource? voiceCapture;
    private DispatcherTimer? diagnosticsTimer;
    private bool downloadingVoiceModels;

    private string streamingReplyText = "";
    private bool allowBrowserAutomation;
    private bool allowDeveloperToolchain;
    private bool allowBlender;
    private bool voiceConversationEnabled;
    private bool autoSpeakReplies;
    private string selectedVoiceSpeaker = "";
    private IReadOnlyList<VoiceOption> availableVoiceOptions = [];
    private double voiceSpeed = 1.0;
    private string voiceEmotionBadge = "NEUTRAL";
    private string voiceLanguageBadge = "AUTO";
    private string? selectedReasoningEffort;
    private (SessionProfile Profile, ThreadItem Thread)? memoryToolsGrant;
    private BrowserAutomationService? browserService;
    private WorkspacePreviewServer? workspacePreviewServer;
    private byte[]? lastBrowserScreenshotBytes;
    private SavedScheduledJob[]? pendingRestoredJobs;
    private bool hudInitialized;

    private SystemMetricsSnapshot metrics = new(0, 0, 0, "0 / 0 GB", 0, "Integrated Display Adapter", 0, "Disk N/A", "0.0 KB/s", "AC", DateTimeOffset.UtcNow);
    private HudPerformanceProfile performanceProfile = HudPerformanceProfile.Balanced;
    private bool showWorkbench = false;
    private bool isSidebarOpen = true;
    private int selectedWorkbenchTab;
    private int settingsTabIndex;
    private bool showNotificationsDrawer;
    private string logFilter = "All";
    private string browserUrlInput = "about:blank";
    private string currentBrowserUrl = "about:blank";
    private string terminalBufferText = "Open a PowerShell session to enter commands.\r\n";

    // Computer Use HUD enhanced state
    private bool allowTakeControl = true;
    private bool allowPointerClick = true;
    private bool allowKeyboardType = true;
    private bool allowScroll = true;
    private bool viewOnlyMode;
    private string computerUseCommandInput = "";
    private string computerUsePlanText = "Select an eligible desktop window or Practice/Calculator target, then preview or execute a bounded objective.";
    private string activeTargetPointerText = "No target lock";

    // Voice Mode HUD state
    private bool voiceModeActive;
    private bool voiceListening;
    private bool voiceStopping;
    private bool micMuted;
    private double audioLevel;
    private string voiceStateLabel = "Idle";
    private string liveTranscription = "";
    private string spokenResponse = "";
    private string selectedVoiceEngine = "Windows SAPI";
    private double voiceVolume = 85;
    private string voiceModelStatus = "Windows SAPI Ready · Checking offline Sherpa-ONNX inventory...";

    // Memory / Agents / Scheduler state
    private string memorySearchQuery = "";
    private string newMemoryCategory = "UserPreference";
    private string newMemoryKey = "";
    private string newMemoryContent = "";
    private string newJobName = "";
    private string newJobSchedule = "Every 30m";
    private string newJobGoal = "";

    public Command CommandCenter { get; private set; } = null!;
    public Command ApplicationWorkspace { get; private set; } = null!;
    public Command AgentsPage { get; private set; } = null!;
    public Command MemoryPage { get; private set; } = null!;
    public Command SystemMonitorPage { get; private set; } = null!;
    public Command ToggleWorkbenchCommand { get; private set; } = null!;
    public Command ToggleSidebarCommand { get; private set; } = null!;
    public Command OpenWorkbenchFilesCommand { get; private set; } = null!;
    public Command OpenWorkbenchDiffCommand { get; private set; } = null!;
    public Command OpenWorkbenchTerminalCommand { get; private set; } = null!;
    public Command OpenWorkbenchPreviewCommand { get; private set; } = null!;
    public Command OpenWorkbenchActivityCommand { get; private set; } = null!;
    public Command ToggleNotificationsCommand { get; private set; } = null!;
    public Command ClearNotificationsCommand { get; private set; } = null!;
    public Command ToggleVoiceModeCommand { get; private set; } = null!;
    public Command ToggleVoiceListeningCommand { get; private set; } = null!;
    public Command UseVoiceDraftCommand { get; private set; } = null!;
    public Command ReadLastReplyCommand { get; private set; } = null!;
    public Command TestVoiceSpeechCommand { get; private set; } = null!;
    public Command TestMicrophoneCommand { get; private set; } = null!;
    public Command ToggleMicCommand { get; private set; } = null!;
    public Command OpenVoiceAudioSettingsCommand { get; private set; } = null!;
    public Command InterruptVoiceCommand { get; private set; } = null!;
    public Command DownloadVoiceModelsCommand { get; private set; } = null!;
    public Command UpgradeEnglishVoiceCommand { get; private set; } = null!;
    public Command DownloadMultilingualVoiceCommand { get; private set; } = null!;
    public Command SetLiteProfileCommand { get; private set; } = null!;
    public Command SetBalancedProfileCommand { get; private set; } = null!;
    public Command SetUltraProfileCommand { get; private set; } = null!;
    public Command AddMemoryCommand { get; private set; } = null!;
    public Command AddScheduledJobCommand { get; private set; } = null!;
    public Command PreviewComputerUsePlanCommand { get; private set; } = null!;
    public Command ExecuteComputerUseTaskCommand { get; private set; } = null!;
    public Command ClearLogsCommand { get; private set; } = null!;
    public Command NavigateBrowserCommand { get; private set; } = null!;
    public Command StopPtyShellCommand { get; private set; } = null!;

    public event Action? VoiceModeWindowRequested;
    public event Action? VoiceDraftPlaced;
    public event Action<string>? BrowserNavigateRequested;
    public event Action<string>? TerminalOutputPosted;

    public ObservableCollection<HudNotificationItem> Notifications { get; } = [];
    public ObservableCollection<HudLogEntry> HudLogs { get; } = [];
    public ObservableCollection<HudLogEntry> FilteredHudLogs { get; } = [];
    public ObservableCollection<HudAgentCardItem> ActiveAgents { get; } = [];
    public ObservableCollection<HudTimelineNode> TimelineNodes { get; } = [];
    public ObservableCollection<HudTaskQueueItem> TaskQueue { get; } = [];
    public ObservableCollection<HudMemoryEntryView> MemoryEntries { get; } = [];
    public ObservableCollection<HudSkillEntryView> SkillEntries { get; } = [];
    public ObservableCollection<HudScheduledJobView> ScheduledJobs { get; } = [];
    public ObservableCollection<HudWaveformBar> VoiceWaveformBars { get; } = [];
    public ObservableCollection<HudWaveformBar> VoiceWaveformLeft { get; } = [];
    public ObservableCollection<HudWaveformBar> VoiceWaveformRight { get; } = [];
    public ObservableCollection<HudDiffLine> DiffLines { get; } = [];

    public bool InAgents => page == "Agents";
    public bool InMemory => page == "Memory";
    public bool InSystemMonitor => page == "System monitor";
    public bool InApplicationSection => InProjects || InEditor || InWorkspaces || InTerminal;
    public bool IsSpaciousPage => InComputerUse || InProjects || InEditor || InWorkspaces || InTerminal || InSettings;
    public bool IsWorkbenchOpen => showWorkbench;
    public bool IsSidebarOpen { get => isSidebarOpen; set => Set(ref isSidebarOpen, value); }
    public int SettingsTabIndex { get => settingsTabIndex; set => Set(ref settingsTabIndex, Math.Clamp(value, 0, 4)); }
    public bool HasConnectedModel => profile?.Connection != null && profile.Connection is not ChatGptConnection { CanGenerate: false };
    public string HeaderModelLabel => profile is { } p
        ? (p.Connection is ChatGptConnection { CanGenerate: false }
            ? $"{p.Config.Model} · Reconnect"
            : p.Config.Model)
        : "Connect AI";
    public string HeaderTitle => InChat ? SelectedThread.Title : Page;
    public bool IsTaskRunningOrReview => busy || CanReview;

    public string StreamingReplyText
    {
        get => streamingReplyText;
        internal set
        {
            if (Set(ref streamingReplyText, value ?? ""))
            {
                Changed(nameof(IsStreamingReply));
                Changed(nameof(HasBarReply));
                Changed(nameof(BarDisplayReply));
                Changed(nameof(VoiceDisplayReply));
                Changed(nameof(HasVoiceReply));
                Changed(nameof(HasVoiceContent));
                NotifyVoiceCaption();
            }
        }
    }
    public bool IsStreamingReply => !string.IsNullOrEmpty(streamingReplyText);
    public bool HasVoiceTranscript => !string.IsNullOrWhiteSpace(liveTranscription);
    public bool HasVoiceReply => !string.IsNullOrWhiteSpace(VoiceDisplayReply);
    public bool HasVoiceContent => HasVoiceTranscript || HasVoiceReply || IsStreamingReply;
    public bool ShowVoiceTranscriptCaption => HasVoiceTranscript &&
        (!HasVoiceReply || !VoiceConversationEnabled || (VoiceStateLabel == "Thinking" && !IsStreamingReply));
    public bool ShowVoiceReplyCaption => HasVoiceReply && !ShowVoiceTranscriptCaption;

    private void NotifyVoiceCaption()
    {
        Changed(nameof(ShowVoiceTranscriptCaption));
        Changed(nameof(ShowVoiceReplyCaption));
        NotifyFloatingVoiceCaption();
    }

    private void NotifyFloatingVoiceCaption()
    {
        Changed(nameof(FloatingVoiceState));
        Changed(nameof(ShowFloatingVoiceCaption));
        Changed(nameof(FloatingVoiceCaption));
    }

    public string VoiceDisplayReply
    {
        get
        {
            if (IsStreamingReply) return StreamingReplyText;
            if (VoiceConversationEnabled || string.IsNullOrWhiteSpace(SpokenResponse)) return LastModelReply() ?? "";
            return SpokenResponse;
        }
    }

    private string browserWorkPageInput = "";
    private Uri? approvedBrowserPage;

    public string BrowserWorkPageInput
    {
        get => browserWorkPageInput;
        set
        {
            if (CanConfigureTerminal && Set(ref browserWorkPageInput, value ?? "") && AllowBrowserAutomation)
                AllowBrowserAutomation = false;
        }
    }

    public bool AllowBrowserAutomation
    {
        get => allowBrowserAutomation && (approvedBrowserPage != null || (ActiveWorkspace != null && workspacePreviewServer is { IsEmergencyStopped: false }));
        set
        {
            if (!CanConfigureTerminal) return;
            if (value && !AllowBrowserAutomation)
            {
                if (string.IsNullOrWhiteSpace(BrowserWorkPageInput) && ActiveWorkspace != null)
                {
                    approvedBrowserPage = null;
                    if (EnsureWorkspacePreviewServer() == null)
                    {
                        Changed(nameof(AllowBrowserAutomation));
                        return;
                    }
                }
                else
                {
                    try
                    {
                        if (ContainsSessionSecret(BrowserWorkPageInput) || EntryContent.LooksSecret(BrowserWorkPageInput))
                            throw new RejectedRequest("Credentials cannot be included in the browser page grant.");
                        approvedBrowserPage = BrowserAutomationService.ValidateLocalWorkPage(BrowserWorkPageInput);
                        if (ActiveWorkspace != null)
                            EnsureWorkspacePreviewServer();
                    }
                    catch (RejectedRequest e)
                    {
                        TerminalNotice = e.Message;
                        Feedback = e.Message;
                        Changed(nameof(AllowBrowserAutomation));
                        return;
                    }
                }
            }
            if (!value)
            {
                approvedBrowserPage = null;
                StopBrowserService();
                StopWorkspacePreviewServer();
            }
            if (Set(ref allowBrowserAutomation, value))
            {
                Changed(nameof(BrowserCapabilityLabel));
                Changed(nameof(ActiveScopeSummary));
                Changed(nameof(HasActiveScopes));
                AppendHudLog("Security", "INFO", $"Session Browser Automation {(value ? "enabled" : "disabled")}.");
            }
        }
    }

    public bool AllowDeveloperToolchain
    {
        get => allowDeveloperToolchain;
        set
        {
            if (!CanConfigureTerminal) return;
            if (Set(ref allowDeveloperToolchain, value))
            {
                RebuildCommandCatalogForSession();
                Changed(nameof(DevToolchainCapabilityLabel));
                Changed(nameof(HasAnyDevCapability));
                Changed(nameof(ActiveScopeSummary));
                Changed(nameof(HasActiveScopes));
            }
        }
    }

    public bool AllowBuildAndTest => commandCatalog.AllowBuildAndTest;

    public bool AllowBlender
    {
        get => allowBlender;
        set
        {
            if (!CanConfigureTerminal) return;
            if (Set(ref allowBlender, value))
            {
                RebuildCommandCatalogForSession();
                Changed(nameof(DevToolchainCapabilityLabel));
                Changed(nameof(HasAnyDevCapability));
                Changed(nameof(ActiveScopeSummary));
                Changed(nameof(HasActiveScopes));
            }
        }
    }

    private void RebuildCommandCatalogForSession()
    {
        commandCatalog = CommandCatalog.Create(
            allowDeveloperToolchain: allowDeveloperToolchain,
            allowBlender: allowBlender);
        RebuildTerminalCatalogs();
    }

    public bool HasWorkspaceCapability => ActiveWorkspace != null;
    public string WorkspaceCapabilityLabel => ActiveWorkspace is { } ws
        ? $"{(Path.GetFileName(ws.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } n ? n : ws.Root)} ({(ws.Writable ? "RW" : "RO")})"
        : "No Folder";
    public string BrowserCapabilityLabel => AllowBrowserAutomation ? "Browser: On" : "Browser: Off";
    public bool HasAnyDevCapability => AllowTerminalExecution && (commandCatalog.IsDeveloperToolchainEnabled || commandCatalog.IsBlenderEnabled);
    public string DevToolchainCapabilityLabel => (AllowTerminalExecution && commandCatalog.IsDeveloperToolchainEnabled,
        AllowTerminalExecution && commandCatalog.IsBlenderEnabled) switch
    {
        (true, true) => "Developer and Blender version checks",
        (true, false) => "Developer version checks",
        (false, true) => "Blender version check",
        _ => "No optional version checks active"
    };
    public string ComputerUseCapabilitySummary => !ComputerUseEnabled ? "Off" : CurrentComputerUseCapabilities.CanMutate ? "Active" : "View Only";

    internal WorkspacePreviewServer? WorkspacePreview => workspacePreviewServer;

    internal WorkspacePreviewServer? EnsureWorkspacePreviewServer()
    {
        if (ActiveWorkspace is not { } ws || stopped || closing)
            return null;
        if (workspacePreviewServer != null &&
            ReferenceEquals(workspacePreviewServer.Workspace, ws) &&
            !workspacePreviewServer.IsEmergencyStopped)
        {
            return workspacePreviewServer;
        }
        StopWorkspacePreviewServer();
        workspacePreviewServer = new WorkspacePreviewServer(ws, ContainsSessionSecret);
        return workspacePreviewServer;
    }

    internal void StopWorkspacePreviewServer()
    {
        if (workspacePreviewServer == null) return;
        try { workspacePreviewServer.Stop(); } catch { }
        try { workspacePreviewServer.Dispose(); } catch { }
        workspacePreviewServer = null;
    }

    internal BrowserAutomationService EnsureBrowserService()
    {
        var preview = EnsureWorkspacePreviewServer();
        if (!AllowBrowserAutomation || (approvedBrowserPage == null && preview == null))
            throw new RejectedRequest("Enroll a local development page or workspace before running browser Work.", FailureKind.ScopeOrPermission);
        if (browserService is { IsEmergencyStopped: false } &&
            ReferenceEquals(browserService.PreviewServer, preview) &&
            Equals(browserService.ApprovedPage, approvedBrowserPage))
            return browserService;
        if (browserService != null)
        {
            browserService.StateChanged -= OnBrowserServiceStateChanged;
            browserService.Dispose();
        }
        browserService = new BrowserAutomationService(
            registry: processRegistry,
            approvedPage: approvedBrowserPage,
            allowSameLoopbackOrigin: true,
            previewServer: preview);
        browserService.StateChanged += OnBrowserServiceStateChanged;
        return browserService;
    }

    private void OnBrowserServiceStateChanged()
    {
        DispatchUi(() =>
        {
            if (closing || stopped || browserService is not { } svc) return;
            if (!string.IsNullOrWhiteSpace(svc.CurrentUrl))
            {
                CurrentBrowserUrl = svc.CurrentUrl;
                if (string.IsNullOrWhiteSpace(BrowserUrlInput) ||
                    string.Equals(BrowserUrlInput, "about:blank", StringComparison.OrdinalIgnoreCase))
                {
                    BrowserUrlInput = svc.CurrentUrl;
                }
                if (string.IsNullOrWhiteSpace(svc.LatestScreenshotPng is { Length: > 0 } ? null : "x"))
                {
                    ActiveTargetPointerText = string.IsNullOrWhiteSpace(svc.CurrentTitle)
                        ? $"Browser · {svc.CurrentUrl}"
                        : $"Browser · {svc.CurrentTitle}";
                }
            }
            if (svc.LatestScreenshotPng is { Length: > 0 } png && !ReferenceEquals(png, lastBrowserScreenshotBytes))
            {
                lastBrowserScreenshotBytes = png;
                try
                {
                    using var stream = new MemoryStream(png, writable: false);
                    var decoded = new System.Windows.Media.Imaging.PngBitmapDecoder(
                        stream,
                        System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                        System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
                    decoded.Freeze();
                    DesktopPreview = decoded;
                    string titleOrUrl = string.IsNullOrWhiteSpace(svc.CurrentTitle) ? (svc.CurrentUrl ?? "Browser") : svc.CurrentTitle;
                    ActiveTargetPointerText = $"Browser · {titleOrUrl}";
                    Changed(nameof(DesktopPreview));
                    Changed(nameof(MiniPreviewImage));
                    Changed(nameof(HasMiniPreview));
                }
                catch { }
            }
        });
    }

    internal void StopBrowserService()
    {
        if (browserService == null) return;
        browserService.StateChanged -= OnBrowserServiceStateChanged;
        lastBrowserScreenshotBytes = null;
        try { browserService.Stop(); }
        catch { }
        try { browserService.Dispose(); }
        catch { }
        browserService = null;
    }

    public bool IncludeMemoryAndSkillContext
    {
        get => memoryToolsGrant is { } grant && grant.Profile == profile && grant.Thread == thread;
        set
        {
            ui.VerifyAccess();
            if (CanConfigureMemoryTools)
                Set(ref memoryToolsGrant, value ? (profile!, thread) : null);
        }
    }

    public bool CanConfigureMemoryTools => CanConfigureContext && !stopped && memoryStore != null &&
        profile!.Config.Capabilities.NativeFunctions;

    public string MemoryToolsNotice => profile == null ? "Select a provider profile to enable reviewed Work memory tools." :
        $"For this conversation and profile only: allow Work to request memory and skill searches or changes. " +
        $"Review each write and the exact data sent to {profile.Label} at {MemoryToolDestination(profile)}. Nothing is added to your prompt automatically.";

    private static string MemoryToolDestination(SessionProfile selected)
    {
        string destination = selected.Config.Destination.AbsoluteUri;
        return selected.Connection is IStreamingAgentProvider && selected.Config.Protocol == ApiProtocol.Gemini
            ? destination[..^":generateContent".Length] + ":streamGenerateContent?alt=sse"
            : destination;
    }

    public ObservableCollection<string> ReasoningEffortChoices { get; } = [];
    public bool HasReasoningEffortChoices => ReasoningEffortChoices.Count > 0;
    public string? SelectedReasoningEffort
    {
        get => selectedReasoningEffort;
        set => Set(ref selectedReasoningEffort, ReasoningEffortChoices.FirstOrDefault(c =>
            string.Equals(c, value, StringComparison.OrdinalIgnoreCase)));
    }

    internal void SyncReasoningEffortFromModel(IReadOnlyList<string>? supportedEfforts, string? defaultEffort)
    {
        string[] choices = supportedEfforts?.Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        string? previous = selectedReasoningEffort;
        ReasoningEffortChoices.Clear();
        foreach (var c in choices) ReasoningEffortChoices.Add(c);

        SelectedReasoningEffort = choices.FirstOrDefault(c => string.Equals(c, defaultEffort, StringComparison.OrdinalIgnoreCase)) ??
            choices.FirstOrDefault(c => string.Equals(c, previous, StringComparison.OrdinalIgnoreCase)) ?? choices.FirstOrDefault();
        Changed(nameof(HasReasoningEffortChoices));
    }

    internal PerformanceProfileController PerformanceController => performanceController;
    internal ObjectiveHub? Hub => objectiveHub;
    internal BackgroundScheduler? Scheduler => backgroundScheduler;
    internal MemoryStore? MemoryStorage => memoryStore;
    internal SkillStore? SkillStorage => skillStore;
    internal ConPtyManager? PtyManager => conPtyManager;
    public bool HasActivePty => activePtySession is { IsRunning: true };
    private bool CanUseWorkbenchTerminal => ForegroundGraphics && !closing && !stopped;
    public bool CanStartPtyShell => CanUseWorkbenchTerminal && !HasActivePty;
    public bool CanSendPtyInput => CanUseWorkbenchTerminal && HasActivePty;
    public string InteractiveShellStatus => HasActivePty ? "PowerShell session open" : "Shell closed";
    public string InteractiveShellDirectory => activePtySession?.WorkingDirectory ?? ActiveWorkspace?.Root ?? Environment.SystemDirectory;
    private bool CanUseVoiceControls => VoiceModeActive && CompanionDesktopAvailable && !closing && !stopped;
    public bool IsVoiceListening => voiceListening;
    public string VoiceListenButtonLabel => voiceListening ? "Stop Listening" : "Start Listening";

    public SystemMetricsSnapshot Metrics => metrics;
    public int SystemLoadPercent => metrics.SystemLoadPercent;
    public int CpuPercent => metrics.CpuPercent;
    public int RamPercent => metrics.RamPercent;
    public string RamUsedText => metrics.RamUsedText;
    public int GpuPercent => metrics.GpuPercent;
    public string GpuName => metrics.GpuName;
    public int DiskPercent => metrics.DiskPercent;
    public string DiskText => metrics.DiskText;
    public string NetworkText => metrics.NetworkText;
    public string PowerText => metrics.PowerText;
    public string CpuHeaderText => $"CPU {metrics.CpuPercent}%";
    public string RamHeaderText => $"RAM {metrics.RamPercent}%";
    public string DiskHeaderText => $"DISK {metrics.DiskPercent}%";

    public HudPerformanceProfile PerformanceProfile
    {
        get => performanceProfile;
        set
        {
            if (!Set(ref performanceProfile, value)) return;
            performanceController.SetProfile((PerformanceProfileKind)value);
            behavior = behavior with { PerformanceProfile = value.ToString() };
            if (hudInitialized) WriteLocal(Snapshot());
            UpdateDiagnosticsInterval();
            AppendHudLog("System", "INFO", $"Performance profile switched to {value}.");
            Changed(nameof(PerformanceProfileLabel));
            Changed(nameof(PerformanceQualityKey));
            Changed(nameof(PerformanceBudgetSummary));
            Changed(nameof(IsLiteProfile));
            Changed(nameof(IsBalancedProfile));
            Changed(nameof(IsUltraProfile));
        }
    }

    public string PerformanceProfileLabel => performanceProfile.ToString();
    public string PerformanceQualityKey => performanceProfile.ToString().ToLowerInvariant();
    public bool IsLiteProfile => performanceProfile == HudPerformanceProfile.Lite;
    public bool IsBalancedProfile => performanceProfile == HudPerformanceProfile.Balanced;
    public bool IsUltraProfile => performanceProfile == HudPerformanceProfile.Ultra;
    public string PerformanceBudgetSummary => performanceController.Budget is { } b
        ? $"{(b.EnableWebGlOrb ? "WebGL" : "2D")} · {b.UiOrOrbFps} FPS Orb · {(int)b.MetricsPollInterval.TotalMilliseconds}ms telemetry · {b.MaxConcurrentObjectives} concurrent objective(s)"
        : "Balanced telemetry budget";

    public bool ShowWorkbench
    {
        get => showWorkbench;
        set
        {
            if (Set(ref showWorkbench, value))
            {
                Changed(nameof(IsWorkbenchOpen));
                NotifyInteractiveShell();
            }
        }
    }

    private void ToggleWorkbenchVisibility()
    {
        ShowWorkbench = !ShowWorkbench;
    }

    public int SelectedWorkbenchTab
    {
        get => selectedWorkbenchTab;
        set { if (Set(ref selectedWorkbenchTab, value)) NotifyInteractiveShell(); }
    }

    public bool ShowNotificationsDrawer
    {
        get => showNotificationsDrawer;
        set
        {
            if (Set(ref showNotificationsDrawer, value) && value)
            {
                foreach (var n in Notifications) n.IsUnread = false;
                Changed(nameof(UnreadNotificationCount));
                Changed(nameof(HasUnreadNotifications));
            }
        }
    }

    public int UnreadNotificationCount => Notifications.Count(n => n.IsUnread);
    public bool HasUnreadNotifications => UnreadNotificationCount > 0;

    public string SystemHeaderStatus => stopped ? "EMERGENCY STOP" : paused ? "SYSTEM PAUSED" : busy ? "EXECUTING" : "SYSTEM ONLINE";
    public string AiCoreState
    {
        get
        {
            if (stopped) return "alert";
            if (AwaitingVoiceApproval) return "approval";
            if (IsRecording) return "recording";
            if (voiceStateLabel.StartsWith("Speaking", StringComparison.OrdinalIgnoreCase)) return "speaking";
            if (voiceModeActive && voiceStateLabel.StartsWith("Listening", StringComparison.OrdinalIgnoreCase)) return "listening";
            if (CanReview || HasForegroundAttention) return "thinking";
            if (busy) return "executing";
            return "idle";
        }
    }
    public string AiCoreStateLabel => AiCoreState.ToUpperInvariant();

    public string LogFilter
    {
        get => logFilter;
        set
        {
            if (Set(ref logFilter, value ?? "All"))
                RebuildFilteredLogs();
        }
    }

    public string[] LogFilterChoices { get; } = ["All", "Execution", "Security", "Tool", "System", "Voice"];

    public string BrowserUrlInput
    {
        get => browserUrlInput;
        set => Set(ref browserUrlInput, value ?? "");
    }

    public string CurrentBrowserUrl
    {
        get => currentBrowserUrl;
        set => Set(ref currentBrowserUrl, value ?? "");
    }

    public string TerminalBufferText
    {
        get => terminalBufferText;
        set
        {
            string text = value ?? "";
            Set(ref terminalBufferText, text.Length > 64_000 ? text[^48_000..] : text);
        }
    }

    public bool AllowTakeControl
    {
        get => allowTakeControl;
        set => ApplyComputerUseCapabilityToggles(value, allowPointerClick, allowKeyboardType, allowScroll, viewOnly: value ? false : viewOnlyMode);
    }

    public bool AllowPointerClick
    {
        get => allowPointerClick;
        set => ApplyComputerUseCapabilityToggles(allowTakeControl, value, allowKeyboardType, allowScroll, viewOnly: value ? false : viewOnlyMode);
    }

    public bool AllowKeyboardType
    {
        get => allowKeyboardType;
        set => ApplyComputerUseCapabilityToggles(allowTakeControl, allowPointerClick, value, allowScroll, viewOnly: value ? false : viewOnlyMode);
    }

    public bool AllowScroll
    {
        get => allowScroll;
        set => ApplyComputerUseCapabilityToggles(allowTakeControl, allowPointerClick, allowKeyboardType, value, viewOnly: value ? false : viewOnlyMode);
    }

    public bool ViewOnlyMode
    {
        get => viewOnlyMode;
        set => ApplyComputerUseCapabilityToggles(allowTakeControl, allowPointerClick, allowKeyboardType, allowScroll, viewOnly: value);
    }

    public bool CanApproveInline => ShowActionReview && (ForegroundGraphics || CanReviewInCompanion(pending));
    public bool HasMiniPreview => (DesktopPreview ?? GraphicalPreview) != null;
    public ImageSource? MiniPreviewImage => DesktopPreview ?? GraphicalPreview;
    public string CapabilityBadgeLabel => CurrentComputerUseCapabilities.CanMutate ? "Take Control" : "View Only";

    public string ComputerUseCommandInput
    {
        get => computerUseCommandInput;
        set => Set(ref computerUseCommandInput, value ?? "");
    }

    public string ComputerUsePlanText
    {
        get => computerUsePlanText;
        set => Set(ref computerUsePlanText, value ?? "");
    }

    public string ActiveTargetPointerText
    {
        get => activeTargetPointerText;
        set => Set(ref activeTargetPointerText, value ?? "");
    }

    public bool VoiceModeActive
    {
        get => voiceModeActive;
        set
        {
            if (Set(ref voiceModeActive, value))
            {
                if (!value) _ = StopVoiceCaptureAsync(clearDraft: true);
                Changed(nameof(CanEnableVoiceConversation));
                Changed(nameof(ShowVoiceDestinationCaption));
                Changed(nameof(AiCoreState));
                Changed(nameof(AiCoreStateLabel));
                Changed(nameof(VoiceStatusSummary));
            }
        }
    }

    public bool MicMuted
    {
        get => micMuted;
        set
        {
            if (Set(ref micMuted, value))
            {
                voiceCoordinator?.SetMuted(value);
                Changed(nameof(MicButtonLabel));
                Changed(nameof(FloatingVoiceState));
                Changed(nameof(ShowFloatingVoiceCaption));
            }
        }
    }

    public string FloatingVoiceState => MicMuted ? "muted" : AiCoreState;
    private bool voiceSpeechDetected;
    public bool ShowFloatingVoiceCaption => !MicMuted &&
        (voiceSpeechDetected || VoiceStateLabel == "Speaking");
    public string FloatingVoiceCaption => VoiceStateLabel == "Speaking" ? VoiceDisplayReply :
        string.IsNullOrWhiteSpace(LiveTranscription) ? "Listening…" : LiveTranscription;

    internal Task StartCompanionVoiceAsync() =>
        voiceListening ? Task.CompletedTask : StartVoiceListeningAsync(authorizeConversation: true);

    internal void ToggleCompanionMicrophone()
    {
        if (!CanUseVoiceControls) return;
        MicMuted = !MicMuted;
        if (MicMuted && (Busy || VoiceStateLabel == "Speaking")) InterruptActiveVoice();
        else if (!MicMuted && !voiceListening) _ = StartCompanionVoiceAsync();
    }

    internal void TransferCompanionVoiceDraft()
    {
        if (!VoiceDraftOnly || !Editable || !HasVoiceTranscript) return;
        BarInput = string.IsNullOrWhiteSpace(BarInput) ? LiveTranscription : $"{BarInput.TrimEnd()} {LiveTranscription}";
    }

    private ThreadItem? voiceConversationThread;
    private SessionProfile? voiceConversationProfile;
    private object? voiceConversationConnection;
    private ProviderConfiguration? voiceConversationConfiguration;
    private CancellationTokenSource? automaticVoiceTurn;
    private object? queuedVoiceFollowUp;

    public bool CanConfigureVoice => !closing && !stopped;
    public bool CanEnableVoiceConversation => CanUseVoiceControls && !VoiceDraftOnly &&
        profile?.Connection is IAgentProvider and not ChatGptConnection { CanGenerate: false };
    public bool ShowVoiceDestinationCaption => CanEnableVoiceConversation && !IsVoiceListening;

    public string VoiceConversationDestination => VoiceDraftOnly
        ? "Voice transcripts stay in the draft."
        : profile?.Connection is IAgentProvider and not ChatGptConnection { CanGenerate: false }
            ? $"Start Listening sends transcripts{(IncludeContext ? " with recent turns from this conversation" : "")} to {MemoryToolDestination(profile)}."
            : "Connect a model for hands-free conversation.";

    public bool VoiceDraftOnly
    {
        get => behavior.VoiceDraftOnly;
        set
        {
            if (!CanConfigureVoice || value == behavior.VoiceDraftOnly) return;
            behavior = behavior with { VoiceDraftOnly = value };
            if (value) ClearVoiceConversationConsent();
            Changed(nameof(VoiceDraftOnly));
            Changed(nameof(CanEnableVoiceConversation));
            Changed(nameof(VoiceConversationDestination));
            if (hudInitialized) WriteLocal(Snapshot());
        }
    }

    public bool VoiceConversationEnabled
    {
        get => voiceConversationEnabled && VoiceConversationMatchesSelection();
        set
        {
            if (!value)
            {
                ClearVoiceConversationConsent();
                return;
            }
            if (!CanEnableVoiceConversation || VoiceConversationEnabled) return;
            voiceConversationThread = thread;
            voiceConversationProfile = profile;
            voiceConversationConnection = profile!.Connection;
            voiceConversationConfiguration = profile.Config;
            voiceConversationEnabled = true;
            Changed(nameof(VoiceConversationEnabled));
            NotifyVoiceCaption();
            Changed(nameof(VoiceStatusSummary));
            Changed(nameof(VoiceDisplayReply));
        }
    }

    private bool VoiceConversationMatchesSelection() =>
        ReferenceEquals(voiceConversationThread, thread) && ReferenceEquals(voiceConversationProfile, profile) &&
        voiceConversationConnection != null && ReferenceEquals(voiceConversationConnection, profile?.Connection) &&
        Equals(voiceConversationConfiguration, profile?.Config);

    private void ClearVoiceConversationConsent(bool interrupt = true)
    {
        if (!voiceConversationEnabled) return;
        voiceConversationEnabled = false;
        voiceConversationThread = null;
        voiceConversationProfile = null;
        voiceConversationConnection = null;
        voiceConversationConfiguration = null;
        automaticVoiceTurn?.Cancel();
        if (interrupt && voiceListening) voiceCoordinator?.Interrupt();
        Changed(nameof(VoiceConversationEnabled));
        NotifyVoiceCaption();
        Changed(nameof(VoiceStatusSummary));
        Changed(nameof(VoiceDisplayReply));
    }
    public bool AutoSpeakReplies
    {
        get => autoSpeakReplies;
        set
        {
            if (!CanConfigureVoice || !Set(ref autoSpeakReplies, value)) return;
            behavior = behavior with { AutoSpeakReplies = value, VoiceAutoSpeakPreference = value };
            if (hudInitialized) WriteLocal(Snapshot());
            if (!value && (automaticVoiceTurn != null || (voiceListening && VoiceStateLabel == "Speaking")))
                voiceCoordinator?.Interrupt();
        }
    }
    private ObservableCollection<string> voiceSpeakerChoices = [];
    public ObservableCollection<string> VoiceSpeakerChoices => voiceSpeakerChoices;
    public string SelectedVoiceSpeaker
    {
        get => selectedVoiceSpeaker;
        set
        {
            if (Set(ref selectedVoiceSpeaker, value ?? ""))
                RebuildVoiceCoordinatorIfIdle();
        }
    }
    public double VoiceSpeed
    {
        get => voiceSpeed;
        set
        {
            double clamped = Math.Clamp(Math.Round(value, 2), 0.75, 1.5);
            if (!Set(ref voiceSpeed, clamped)) return;
            behavior = behavior with { VoiceSpeed = clamped };
            if (hudInitialized) WriteLocal(Snapshot());
            if (voiceCoordinator != null)
                voiceCoordinator.UpdateConfig(BuildVoiceConfig());
        }
    }
    public string VoiceEmotionBadge { get => voiceEmotionBadge; set { if (Set(ref voiceEmotionBadge, value ?? "NEUTRAL")) Changed(nameof(HasVoiceEmotion)); } }
    public string VoiceLanguageBadge { get => voiceLanguageBadge; set => Set(ref voiceLanguageBadge, value ?? "AUTO"); }
    public bool HasVoiceEmotion => !string.IsNullOrWhiteSpace(voiceEmotionBadge);

    public string MicButtonLabel => MicMuted ? "Unmute mic" : "Mute mic";
    public string VoiceStatusSummary => voiceListening ? (VoiceConversationEnabled ? "Voice Conv" : $"Voice: {VoiceStateLabel}") : VoiceModeActive ? "Voice HUD" : "Voice Ready";

    public double AudioLevel
    {
        get => audioLevel;
        set
        {
            double clamped = Math.Clamp(value, 0.0, 1.0);
            if (Set(ref audioLevel, clamped))
                UpdateWaveformBars(clamped);
        }
    }

    public string VoiceStateLabel
    {
        get => voiceStateLabel;
        set
        {
            if (Set(ref voiceStateLabel, value ?? "Idle"))
            {
                NotifyVoiceCaption();
                Changed(nameof(AiCoreState));
                Changed(nameof(AiCoreStateLabel));
                Changed(nameof(VoiceStatusSummary));
            }
        }
    }

    public string LiveTranscription
    {
        get => liveTranscription;
        private set
        {
            if (Set(ref liveTranscription, value))
            {
                Changed(nameof(HasVoiceTranscript));
                Changed(nameof(HasVoiceContent));
                NotifyVoiceCaption();
                System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public string SpokenResponse
    {
        get => spokenResponse;
        set
        {
            if (Set(ref spokenResponse, value ?? ""))
            {
                Changed(nameof(VoiceDisplayReply));
                Changed(nameof(HasVoiceReply));
                Changed(nameof(HasVoiceContent));
                NotifyVoiceCaption();
            }
        }
    }
    public string SelectedVoiceEngine => selectedVoiceEngine;
    public double VoiceVolume
    {
        get => voiceVolume;
        set
        {
            double clamped = Math.Clamp(value, 0, 100);
            if (!Set(ref voiceVolume, clamped)) return;
            behavior = behavior with { VoiceVolume = clamped };
            if (hudInitialized) WriteLocal(Snapshot());
            if (voiceCoordinator != null)
                voiceCoordinator.UpdateConfig(BuildVoiceConfig());
        }
    }
    public string VoiceModelStatus { get => voiceModelStatus; set => Set(ref voiceModelStatus, value ?? ""); }
    public string VoiceRecognitionEngine { get; private set; } = "Windows SAPI";
    public bool UsesLegacyEnglishVoice => behavior.RecognitionLanguage == "en" &&
        VoiceRecognitionEngine == "SenseVoiceSmall";
    private SessionProfile? cloudTranscriptionProfile;
    public bool CanEnableCloudTranscription => CanChangeVoiceModel && Editable && profile?.CanTranscribeAudio == true;
    public bool UseCloudTranscription
    {
        get => profile != null && ReferenceEquals(profile, cloudTranscriptionProfile);
        set
        {
            if (!CanEnableCloudTranscription || value == UseCloudTranscription) return;
            Volatile.Write(ref cloudTranscriptionProfile, value ? profile : null);
            Changed();
        }
    }
    public string VoiceVocabulary
    {
        get => behavior.VoiceVocabulary ?? SpeechNames.Defaults;
        set
        {
            if (value == VoiceVocabulary || value.Length > 4096 || ContainsSessionSecret(value)) return;
            behavior = behavior with { VoiceVocabulary = value };
            voiceCoordinator?.UpdateConfig(BuildVoiceConfig());
            Changed();
            if (hudInitialized) WriteLocal(Snapshot());
        }
    }
    public string CloudTranscriptionDisclosure => profile?.CanTranscribeAudio == true
        ? $"Sends microphone speech, audible diagnostics and vocabulary names to {OpenAiAudioTranscription.Destination} for this session, including in draft-only mode."
        : "Available with a configured OpenAI API profile.";

    private Task<string?> TranscribeVoiceIfAllowedAsync(EncodedAudio audio, CancellationToken token)
    {
        var selected = Volatile.Read(ref cloudTranscriptionProfile);
        return selected != null && ReferenceEquals(selected, Volatile.Read(ref profile))
            ? selected.TranscribeAudioAsync(audio, token, SpeechNames.Prompt(VoiceVocabulary)) : Task.FromResult<string?>(null);
    }
    private CancellationTokenSource? microphoneDiagnostic;
    private string microphoneDiagnosticText = "";
    public string MicrophoneDiagnosticText => microphoneDiagnosticText;
    public bool CanChangeVoiceModel => CanConfigureVoice && !voiceListening && !voiceStopping && microphoneDiagnostic == null;
    private EnglishSpeechModel PreferredEnglishModel => Enum.TryParse(behavior.EnglishVoiceModel, out EnglishSpeechModel model) &&
        Enum.IsDefined(model) ? model : EnglishSpeechModel.Auto;
    public IReadOnlyList<MenuChoice> EnglishVoiceModels { get; } =
        [new("Automatic"), new("Whisper Small EN"), new("Parakeet TDT")];
    public int EnglishVoiceModelIndex
    {
        get => (int)PreferredEnglishModel;
        set
        {
            if (!CanChangeVoiceModel || value < 0 || value >= EnglishVoiceModels.Count || value == EnglishVoiceModelIndex) return;
            behavior = behavior with { EnglishVoiceModel = ((EnglishSpeechModel)value).ToString() };
            RebuildVoiceCoordinatorIfIdle();
            RefreshVoiceInventory();
            Changed(nameof(EnglishVoiceModelIndex));
            if (hudInitialized) WriteLocal(Snapshot());
        }
    }
    public bool VoicePackMissing { get; private set; }
    private bool usesWindowsVoiceRecognition;
    public bool UsesWindowsVoiceRecognition
    {
        get => usesWindowsVoiceRecognition;
        private set => Set(ref usesWindowsVoiceRecognition, value);
    }
    public IReadOnlyList<MenuChoice> VoiceRecognitionLanguages { get; } = VoiceSessionConfig.RecognitionLanguages
        .Select(code => new MenuChoice(code switch
        {
            "auto" => "Auto",
            "en" => "English (en)",
            "zh" => "Mandarin Chinese (zh)",
            "yue" => "Cantonese (yue)",
            "ja" => "Japanese (ja)",
            "ko" => "Korean (ko)",
            _ => code
        })).ToArray();
    public int VoiceRecognitionLanguageIndex
    {
        get
        {
            var languages = VoiceSessionConfig.RecognitionLanguages;
            for (int i = 0; i < languages.Count; i++)
                if (languages[i] == behavior.RecognitionLanguage) return i;
            return 1; // English
        }
        set
        {
            if (!CanChangeVoiceModel || value < 0 || value >= VoiceSessionConfig.RecognitionLanguages.Count) return;
            string language = VoiceSessionConfig.RecognitionLanguages[value];
            if (behavior.RecognitionLanguage == language) return;
            behavior = behavior with { RecognitionLanguage = language };
            RebuildVoiceCoordinatorIfIdle();
            RefreshVoiceInventory();
            Changed(nameof(VoiceRecognitionLanguageIndex));
            if (hudInitialized) WriteLocal(Snapshot());
        }
    }

    public string MemorySearchQuery
    {
        get => memorySearchQuery;
        set
        {
            if (Set(ref memorySearchQuery, value ?? ""))
                RefreshMemoryAndSkills();
        }
    }
    public string[] MemoryCategories { get; } = ["UserPreference", "ProjectFact", "MistakeNote", "WorkflowContext"];
    public string NewMemoryCategory { get => newMemoryCategory; set => Set(ref newMemoryCategory, value ?? "UserPreference"); }
    public string NewMemoryKey { get => newMemoryKey; set => Set(ref newMemoryKey, value ?? ""); }
    public string NewMemoryContent { get => newMemoryContent; set => Set(ref newMemoryContent, value ?? ""); }
    public string NewJobName { get => newJobName; set => Set(ref newJobName, value ?? ""); }
    public string NewJobSchedule { get => newJobSchedule; set => Set(ref newJobSchedule, value ?? ""); }
    public string NewJobGoal { get => newJobGoal; set => Set(ref newJobGoal, value ?? ""); }

    internal void InitializeHud()
    {
        systemMetricsService = new SystemMetricsService(performanceController);
        objectiveHub = new ObjectiveHub(performanceController);
        objectiveHub.SnapshotChanged += snap => DispatchUi(() => OnObjectiveSnapshotChanged(snap));
        objectiveHub.RoleActivityChanged += snap => DispatchUi(() => OnObjectiveSnapshotChanged(snap));
        objectiveHub.EventLogged += ev => DispatchUi(() =>
            AppendHudLog("Execution", ev.Status == AgentRunStatus.Failed ? "WARN" : "INFO", $"[{ev.Role}] {ev.Message}"));

        backgroundScheduler = new BackgroundScheduler(performanceController);

        conPtyManager = new ConPtyManager(() => CanUseWorkbenchTerminal, ActiveWorkspace?.Root);

        bool isProductionStore = store != null && !store.NeedsReset &&
            string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(store.RootDirectory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(LocalStore.DefaultRoot)),
                StringComparison.OrdinalIgnoreCase);
        if (isProductionStore)
        {
            try
            {
                memoryStore = new MemoryStore(MemoryStore.DefaultRoot);
                skillStore = new SkillStore(SkillStore.DefaultRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppendHudLog("System", "WARN", $"Persistent memory/skills unavailable: {ex.Message}");
            }
        }

        string voiceModelsRoot = isProductionStore
            ? VoiceModelManager.GetDefaultModelsRoot()
            : Path.Combine(Path.GetTempPath(), "KYNOVELT-voice-check-empty");
        voiceModelManager = new VoiceModelManager(voiceModelsRoot);
        RefreshVoiceInventory();
        RefreshVoiceSpeakers();

        CommandCenter = new(() => Navigate(behavior.PreferWorkMode && CanOpenWorkMode ? "Work" : "Conversation"), () => Editable);
        ApplicationWorkspace = new(() => Navigate("Projects"), () => Editable);
        AgentsPage = new(() => Navigate("Agents"), () => Editable);
        MemoryPage = new(() => Navigate("Memory"), () => Editable);
        SystemMonitorPage = new(() => Navigate("System monitor"), () => Editable);
        ToggleWorkbenchCommand = new(ToggleWorkbenchVisibility);
        ToggleSidebarCommand = new(() => IsSidebarOpen = !IsSidebarOpen);
        OpenWorkbenchFilesCommand = new(() => { SelectedWorkbenchTab = 0; ShowWorkbench = true; });
        OpenWorkbenchDiffCommand = new(() => { SelectedWorkbenchTab = 1; ShowWorkbench = true; });
        OpenWorkbenchTerminalCommand = new(() => { SelectedWorkbenchTab = 2; ShowWorkbench = true; });
        OpenWorkbenchPreviewCommand = new(() => { SelectedWorkbenchTab = 3; ShowWorkbench = true; });
        OpenWorkbenchActivityCommand = new(() => { SelectedWorkbenchTab = 4; ShowWorkbench = true; });
        ToggleNotificationsCommand = new(() => ShowNotificationsDrawer = !ShowNotificationsDrawer);
        ClearNotificationsCommand = new(() =>
        {
            Notifications.Clear();
            Changed(nameof(UnreadNotificationCount));
            Changed(nameof(HasUnreadNotifications));
        });
        ToggleVoiceModeCommand = new(() => VoiceModeWindowRequested?.Invoke());
        ToggleVoiceListeningCommand = new(() => _ = ToggleVoiceListeningAsync(), () => CanUseVoiceControls && !voiceStopping);
        UseVoiceDraftCommand = new(UseVoiceDraft, () => CanUseVoiceControls && Editable && LiveTranscription.Length > 0);
        ReadLastReplyCommand = new(() => _ = SpeakVoiceTextAsync(LastModelReply()), () => CanUseVoiceControls && Editable && LastModelReply() != null);
        TestVoiceSpeechCommand = new(() => _ = SpeakTestVoiceAsync(), () => CanConfigureVoice && ForegroundGraphics && Editable);
        TestMicrophoneCommand = new(() => _ = RunMicrophoneDiagnosticsAsync(),
            () => CanChangeVoiceModel && ForegroundGraphics && Editable && voiceModelManager != null);
        OpenVoiceAudioSettingsCommand = new(() =>
        {
            VoiceModeActive = false;
            SettingsTabIndex = 2;
            Settings.Execute(null);
        }, () => Editable);
        ToggleMicCommand = new(() => MicMuted = !MicMuted, () => CanUseVoiceControls && voiceListening);
        InterruptVoiceCommand = new(InterruptActiveVoice);
        DownloadVoiceModelsCommand = new(() => _ = DownloadVoiceModelsAsync(), () => VoicePackMissing && !downloadingVoiceModels && !closing);
        UpgradeEnglishVoiceCommand = new(() => _ = DownloadVoiceModelsAsync(upgradeEnglish: true),
            () => UsesLegacyEnglishVoice && CanChangeVoiceModel && !downloadingVoiceModels);
        DownloadMultilingualVoiceCommand = new(() => _ = DownloadVoiceModelsAsync(multilingualOnly: true),
            () => !downloadingVoiceModels && !closing && voiceModelManager?.GetStatus(VoiceModelManager.SenseVoiceModelId).IsInstalled == false);
        SetLiteProfileCommand = new(() => PerformanceProfile = HudPerformanceProfile.Lite);
        SetBalancedProfileCommand = new(() => PerformanceProfile = HudPerformanceProfile.Balanced);
        SetUltraProfileCommand = new(() => PerformanceProfile = HudPerformanceProfile.Ultra);
        AddMemoryCommand = new(AddMemoryEntry);
        AddScheduledJobCommand = new(AddScheduledJobEntry, () => ForegroundGraphics && Editable && !stopped);
        PreviewComputerUsePlanCommand = new(PreviewComputerUsePlan);
        ExecuteComputerUseTaskCommand = new(() => _ = ExecuteComputerUseFromHudAsync());
        ClearLogsCommand = new(() => { HudLogs.Clear(); FilteredHudLogs.Clear(); });
        NavigateBrowserCommand = new(() =>
        {
            if ((string.IsNullOrWhiteSpace(BrowserUrlInput) ||
                 string.Equals(BrowserUrlInput.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase)) &&
                ActiveWorkspace != null && !stopped)
            {
                try
                {
                    if (EnsureWorkspacePreviewServer() is { } preview)
                        BrowserUrlInput = preview.Start().AbsoluteUri;
                }
                catch (RejectedRequest ex)
                {
                    Feedback = ex.Message;
                }
            }
            CurrentBrowserUrl = BrowserUrlInput;
            BrowserNavigateRequested?.Invoke(BrowserUrlInput);
        });
        StopPtyShellCommand = new(StopInteractivePtyShell, () => HasActivePty);

        for (int i = 0; i < 32; i++)
        {
            var bar = new HudWaveformBar { Index = i, Height = 6, Opacity = 0.45 };
            VoiceWaveformBars.Add(bar);
            if (i < 16) VoiceWaveformLeft.Insert(0, bar);
            else VoiceWaveformRight.Add(bar);
        }

        ActiveAgents.Add(new HudAgentCardItem { AgentId = "orch-01", Role = "Orchestrator", Description = "Primary task planner & verifier", Status = "Standby", CurrentTask = "Awaiting objective" });
        ActiveAgents.Add(new HudAgentCardItem { AgentId = "code-01", Role = "Code", Description = "Workspace indexer, diff & patch", Status = "Standby", CurrentTask = "Ready" });
        ActiveAgents.Add(new HudAgentCardItem { AgentId = "ui-01", Role = "Computer Use", Description = "Bounded UIA & desktop input", Status = "Standby", CurrentTask = "Ready" });
        ActiveAgents.Add(new HudAgentCardItem { AgentId = "net-01", Role = "Browser", Description = "Sandboxed WebView2 / Edge CDP", Status = "Standby", CurrentTask = "Ready" });

        RefreshMemoryAndSkills();
        RestoreScheduledJobs();

        var audioReadiness = WindowsAudioDevices.CheckAudioDeviceReadiness();
        AppendHudLog("Voice", audioReadiness.IsReady ? "INFO" : "WARN", audioReadiness.DiagnosticSummary);
        AddHudNotification("System Online", "KYNOVELT HUD initialized with Ask Me security policy.", HudSeverity.Success);
        AppendHudLog("System", "INFO", "KYNOVELT HUD initialized.");

        diagnosticsTimer = new DispatcherTimer(performanceController.Budget.MetricsPollInterval, DispatcherPriority.Background, (_, _) => SampleSystemMetrics(), ui);
        diagnosticsTimer.Stop();
        hudInitialized = true;
    }

    private void RefreshVoiceInventory()
    {
        if (voiceModelManager == null) return;
        try
        {
            var inv = voiceModelManager.GetInventory();
            Set(ref selectedVoiceEngine, inv.CanRunLocalTts ? "Kokoro-82M (ONNX CPU)" : "Windows SAPI",
                nameof(SelectedVoiceEngine));
            var recommendedAsr = RecommendedRecognitionModel(inv);
            var recognizer = VoiceEngineFactory.CreateSpeechRecognizer(BuildVoiceConfig(), voiceModelManager);
            using var lifetime = recognizer as IDisposable;
            VoiceRecognitionEngine = voiceListening && voiceCoordinator != null
                ? voiceCoordinator.ActiveRecognitionBackendName : recognizer.BackendName;
            UsesWindowsVoiceRecognition = VoiceRecognitionEngine.StartsWith("Windows SAPI", StringComparison.Ordinal);
            Changed(nameof(VoiceRecognitionEngine));
            Changed(nameof(UsesLegacyEnglishVoice));
            bool turbo = VoiceRecognitionEngine.StartsWith("Whisper Large-v3-Turbo", StringComparison.Ordinal);
            var missing = new[] { recommendedAsr, inv.SileroVad, inv.Kokoro }
                .Where(a => !a.IsInstalled && (!turbo || a != recommendedAsr)).Select(a => a.DisplayName).ToArray();
            VoicePackMissing = missing.Length != 0;
            Changed(nameof(VoicePackMissing));
            VoiceModelStatus = VoicePackMissing
                ? $"Voice pack needs {string.Join(", ", missing)}."
                : $"Voice pack ready · {VoiceRecognitionEngine}, Silero VAD and Kokoro";
        }
        catch (Exception ex)
        {
            UsesWindowsVoiceRecognition = true;
            VoiceRecognitionEngine = "Windows SAPI";
            Changed(nameof(VoiceRecognitionEngine));
            Changed(nameof(UsesLegacyEnglishVoice));
            VoicePackMissing = true;
            Changed(nameof(VoicePackMissing));
            VoiceModelStatus = $"Windows SAPI Ready · Inventory check skipped ({ex.Message})";
        }
    }

    private VoiceModelArtifactStatus RecommendedRecognitionModel(VoiceModelInventory inventory)
    {
        if (behavior.RecognitionLanguage != "en") return inventory.SenseVoice;
        if (PreferredEnglishModel == EnglishSpeechModel.Parakeet) return inventory.Parakeet!;
        if (PreferredEnglishModel == EnglishSpeechModel.Auto && inventory.WhisperSmallEnglish?.IsInstalled == false &&
            inventory.Parakeet?.IsInstalled == true)
            return inventory.Parakeet;
        return inventory.WhisperSmallEnglish!;
    }

    private async Task RunMicrophoneDiagnosticsAsync()
    {
        if (!CanChangeVoiceModel || !ForegroundGraphics || !Editable || voiceModelManager == null) return;
        using var diagnostic = new CancellationTokenSource();
        microphoneDiagnostic = diagnostic;
        Set(ref microphoneDiagnosticText, "Listening for three seconds… Speak into your microphone.", nameof(MicrophoneDiagnosticText));
        Changed(nameof(CanChangeVoiceModel));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        try
        {
            var result = await MicrophoneDiagnostics.RunAsync(BuildVoiceConfig(), voiceModelManager, diagnostic.Token,
                UseCloudTranscription ? TranscribeVoiceIfAllowedAsync : null);
            diagnostic.Token.ThrowIfCancellationRequested();
            string peak = double.IsNegativeInfinity(result.PeakRmsDb) ? "silent" : $"{result.PeakRmsDb:F1} dBFS";
            string transcript = !result.HasAudibleInput ? "Input was too quiet to transcribe." :
                string.IsNullOrWhiteSpace(result.Transcript) ? "No speech recognized" : result.Transcript;
            Set(ref microphoneDiagnosticText,
                $"{result.SourceFormat.SampleRate:N0} Hz input · {result.SourceFormat.Channels} channel(s) · Peak RMS {peak}\n" +
                $"{result.Engine} · Raw: {transcript}\nCorrected: {SpeechNames.Correct(transcript, VoiceVocabulary)}", nameof(MicrophoneDiagnosticText));
        }
        catch (OperationCanceledException) { Set(ref microphoneDiagnosticText, "", nameof(MicrophoneDiagnosticText)); }
        catch (Exception ex) when (!closing)
        {
            Set(ref microphoneDiagnosticText, $"Microphone test could not finish. {ex.Message}", nameof(MicrophoneDiagnosticText));
        }
        finally
        {
            microphoneDiagnostic = null;
            Changed(nameof(CanChangeVoiceModel));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    private void RefreshVoiceSpeakers()
    {
        if (voiceModelManager == null) return;
        bool preferOnnx = voiceModelManager.ResolveKokoroPaths() is not null;
        try
        {
            availableVoiceOptions = VoiceEngineFactory.GetAvailableVoices(
                preferOnnx ? VoiceBackendKind.SherpaOnnx : VoiceBackendKind.WindowsNative,
                voiceModelManager);
        }
        catch
        {
            availableVoiceOptions = [];
        }

        VoiceSpeakerChoices.Clear();
        foreach (var opt in availableVoiceOptions)
            VoiceSpeakerChoices.Add($"{opt.Id} · {opt.DisplayName}");

        if (VoiceSpeakerChoices.Count == 0)
            VoiceSpeakerChoices.Add("System Default");

        if (!VoiceSpeakerChoices.Contains(selectedVoiceSpeaker))
            SelectedVoiceSpeaker = VoiceSpeakerChoices[0];
    }

    private string? ResolveSelectedVoiceId()
    {
        int idx = VoiceSpeakerChoices.IndexOf(selectedVoiceSpeaker);
        if (idx >= 0 && idx < availableVoiceOptions.Count)
            return availableVoiceOptions[idx].Id;
        return null;
    }

    private ApprovalRequest? spokenReview;
    public bool AwaitingVoiceApproval => spokenReview != null && ReferenceEquals(pending, spokenReview);
    public bool VoiceApproved { get; private set; }
    public bool VoiceDenied { get; private set; }

    private async Task SpeakReviewAsync(ApprovalRequest request, Task completed, CancellationToken token)
    {
        if (mode != PermissionMode.AskMe || request.Mode != PermissionMode.AskMe || !CanUseVoiceControls ||
            MicMuted || AwaitingClarification || !CanApproveInline || voiceCapture == null ||
            voiceCoordinator is not { IsListening: true } coordinator) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, voiceCapture.Token);
        spokenReview = request;
        Signal();
        try
        {
            string summary = PendingReviewTitle;
            if (ContainsSessionSecret(summary) || EntryContent.LooksSecret(summary) || summary.Length > 160)
                summary = "Check the protected details on your screen";
            var speech = coordinator.AskPermissionAsync(summary, lifetime.Token);
            if (await Task.WhenAny(completed, speech) != speech || await speech is not bool allow || !Current()) return;
            VoiceApproved = allow;
            VoiceDenied = !allow;
            Signal();
            await Task.Delay(210, lifetime.Token);
            if (Current()) Decide(request, allow);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { AppendHudLog("Voice", "WARN", "Use the on-screen permission buttons."); }
        finally
        {
            lifetime.Cancel();
            if (ReferenceEquals(spokenReview, request))
            {
                spokenReview = null;
                VoiceApproved = VoiceDenied = false;
                Signal();
            }
        }

        bool Current() => !completed.IsCompleted && !lifetime.IsCancellationRequested && CanUseVoiceControls &&
            !MicMuted && coordinator.IsListening && ReferenceEquals(voiceCoordinator, coordinator) &&
            ReferenceEquals(pending, request) && CanApproveInline && mode == PermissionMode.AskMe &&
            DateTimeOffset.UtcNow < request.ExpiresAt;

        void Signal()
        {
            Changed(nameof(VoiceApproved)); Changed(nameof(VoiceDenied)); Changed(nameof(AwaitingVoiceApproval));
            Changed(nameof(AiCoreState)); Changed(nameof(AiCoreStateLabel)); Changed(nameof(FloatingVoiceState));
        }
    }

    private VoiceSessionConfig BuildVoiceConfig()
    {
        string? voiceId = ResolveSelectedVoiceId();
        return new VoiceSessionConfig(
            ModelsRootDirectory: voiceModelManager?.RootDirectory,
            SpeechSpeed: (float)VoiceSpeed,
            Volume: (float)(VoiceVolume / 100.0),
            AllowBargeIn: true,
            VoiceId: voiceId,
            Speed: (float)VoiceSpeed,
            SpectrumBandCount: 32,
            RecognitionLanguage: behavior.RecognitionLanguage,
            EnglishModel: PreferredEnglishModel, Vocabulary: VoiceVocabulary);
    }

    internal Func<VoiceSessionConfig, VoiceModelManager?, VoiceSessionCoordinator>? CompanionVoiceFactory { get; set; }

    private VoiceSessionCoordinator EnsureVoiceCoordinator()
    {
        if (voiceCoordinator != null) return voiceCoordinator;
        var config = BuildVoiceConfig();
        var coordinator = CompanionVoiceFactory?.Invoke(config, voiceModelManager) ??
            VoiceEngineFactory.CreateCoordinator(config, voiceModelManager);
        coordinator.CloudTranscription = TranscribeVoiceIfAllowedAsync;
        coordinator.ActiveExecution = () => Volatile.Read(ref cancel);
        coordinator.DuringExecution = (executionId, transcript, stop, ct) =>
            ui.InvokeAsync<Task>(() => HandleSpeechDuringExecutionAsync(coordinator, executionId, transcript.Text, stop, ct),
                DispatcherPriority.Normal, ct).Task.Unwrap();
        coordinator.StateChanged += (_, s) => DispatchUi(() =>
        {
            if (closing || stopped || !ReferenceEquals(voiceCoordinator, coordinator)) return;
            VoiceStateLabel = s.ToString();
            if (s is VoiceSessionState.Idle or VoiceSessionState.Interrupted)
            {
                AudioLevel = 0;
                ResetWaveformBars();
            }
        });
        coordinator.InputLevelChanged += (_, lvl) => DispatchUi(() =>
        {
            if (CanUseVoiceControls && voiceListening && ReferenceEquals(voiceCoordinator, coordinator)) AudioLevel = lvl;
        });
        coordinator.OutputLevelChanged += (_, lvl) => DispatchUi(() =>
        {
            if (!closing && !stopped && CompanionDesktopAvailable && ReferenceEquals(voiceCoordinator, coordinator)) AudioLevel = lvl;
        });
        coordinator.AudioSpectrumChanged += (_, bands) => DispatchUi(() =>
        {
            if (!closing && !stopped && CompanionDesktopAvailable && ReferenceEquals(voiceCoordinator, coordinator))
                UpdateWaveformBands(bands);
        });
        coordinator.SpeechActivityChanged += (_, detected) => DispatchUi(() =>
        {
            if (!ReferenceEquals(voiceCoordinator, coordinator) || !CanUseVoiceControls) return;
            voiceSpeechDetected = detected;
            NotifyFloatingVoiceCaption();
        });
        coordinator.TranscriptReady += (_, transcript) => DispatchUi(() =>
        {
            if (!CanUseVoiceControls || !ReferenceEquals(voiceCoordinator, coordinator)) return;
            VoiceEmotionBadge = transcript.Emotion == VoiceEmotion.Unknown
                ? "NEUTRAL"
                : transcript.Emotion.ToString().ToUpperInvariant();
            VoiceLanguageBadge = string.IsNullOrWhiteSpace(transcript.Language)
                ? "AUTO"
                : transcript.Language.ToUpperInvariant();
        });
        coordinator.SpokenResponseStarted += (_, text) => DispatchUi(() =>
        {
            if (closing || stopped || !ReferenceEquals(voiceCoordinator, coordinator)) return;
            SpokenResponse = text;
            Changed(nameof(VoiceDisplayReply));
            AppendHudLog("Voice", "INFO", "Speaking response aloud.");
        });
        coordinator.Faulted += (_, ex) => DispatchUi(() =>
        {
            VoiceStateLabel = "Idle";
            AppendHudLog("Voice", "WARN", $"Voice engine error: {ex.Message}");
        });
        voiceCoordinator = coordinator;
        return coordinator;
    }

    private void RebuildVoiceCoordinatorIfIdle()
    {
        if (voiceCoordinator == null || voiceListening || voiceStopping || VoiceStateLabel == "Speaking") return;
        voiceCoordinator.Dispose();
        voiceCoordinator = null;
    }

    internal async Task ToggleVoiceListeningAsync()
    {
        if (!CanUseVoiceControls || voiceStopping) return;
        if (voiceCapture != null)
        {
            await StopVoiceCaptureAsync(clearDraft: false);
            return;
        }

        await StartVoiceListeningAsync(authorizeConversation: true);
    }

    private async Task StartVoiceListeningAsync(bool authorizeConversation)
    {
        if (!CanUseVoiceControls || voiceStopping || voiceCapture is not null || microphoneDiagnostic != null) return;
        var capture = new CancellationTokenSource();
        voiceCapture = capture;
        voiceListening = true;
        VoiceConversationEnabled = authorizeConversation && CanEnableVoiceConversation;
        NotifyVoiceCapture();
        try
        {
            var coordinator = EnsureVoiceCoordinator();
            coordinator.SetMuted(MicMuted);
            await coordinator.StartListeningAsync((transcript, ct) => ui.InvokeAsync<Task<string?>>(async () =>
            {
                if (!ReferenceEquals(voiceCapture, capture) || ct.IsCancellationRequested)
                    return null;
                if (cancel is { } currentTask)
                {
                    _ = HandleSpeechDuringExecutionAsync(coordinator, currentTask, transcript.Text,
                        VoiceSessionCoordinator.IsStopCommand(transcript.Text), capture.Token);
                    return null;
                }
                StageVoiceTranscript(transcript.Text);
                VoiceEmotionBadge = transcript.Emotion == VoiceEmotion.Unknown
                    ? "NEUTRAL"
                    : transcript.Emotion.ToString().ToUpperInvariant();
                VoiceLanguageBadge = string.IsNullOrWhiteSpace(transcript.Language)
                    ? "AUTO"
                    : transcript.Language.ToUpperInvariant();
                if (VoiceConversationEnabled)
                    return await SubmitVoiceTranscriptAsync(transcript.Text, ct,
                        (sentence, token) => _ = coordinator.SpeakQueuedAsync(sentence, token));
                return null;
            }, DispatcherPriority.Normal, ct).Task.Unwrap(), capture.Token);
            if (ReferenceEquals(voiceCapture, capture))
                AppendHudLog("Voice", "INFO", $"Listening via {coordinator.ActiveRecognitionBackendName}.");
        }
        catch (OperationCanceledException) when (!ReferenceEquals(voiceCapture, capture)) { }
        catch (Exception ex)
        {
            if (!ReferenceEquals(voiceCapture, capture)) return;
            await StopVoiceCaptureAsync(clearDraft: false);
            VoiceStateLabel = "Unavailable";
            AppendHudLog("Voice", "WARN", $"Microphone start failed: {ex.Message}");
            Feedback = $"Voice microphone could not start: {ex.Message}";
        }
    }

    private async Task HandleSpeechDuringExecutionAsync(VoiceSessionCoordinator coordinator, object executionId,
        string text, bool stop, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !CanUseVoiceControls || MicMuted ||
            !ReferenceEquals(coordinator, voiceCoordinator) || !ReferenceEquals(cancel, executionId))
            return;
        if (stop)
        {
            InterruptActiveVoice();
            return;
        }
        if (!VoiceConversationEnabled || queuedVoiceFollowUp != null ||
            text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(word => word.Any(char.IsLetterOrDigit)) < 3)
            return;

        var ticket = new object();
        var currentThread = thread;
        var selected = profile;
        queuedVoiceFollowUp = ticket;
        try
        {
            await operation.WaitAsync(ct);
            if (!ReferenceEquals(queuedVoiceFollowUp, ticket) || !ReferenceEquals(thread, currentThread) ||
                !ReferenceEquals(profile, selected) || !ReferenceEquals(coordinator, voiceCoordinator) ||
                ct.IsCancellationRequested || MicMuted || !Editable)
                return;
            queuedVoiceFollowUp = null;
            StageVoiceTranscript(text);
            var reply = await SubmitVoiceTranscriptAsync(text, ct);
            if (!string.IsNullOrWhiteSpace(reply) && !ct.IsCancellationRequested && ReferenceEquals(coordinator, voiceCoordinator))
                await coordinator.SpeakAsync(reply, ct);
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(queuedVoiceFollowUp, ticket)) queuedVoiceFollowUp = null; }
    }

    internal async Task<string?> SubmitVoiceTranscriptAsync(string text, CancellationToken ct,
        Action<string, CancellationToken>? enqueueSpeech = null)
    {
        if (!VoiceConversationEnabled || !CanEnableVoiceConversation || MicMuted || !Editable || paused ||
            ct.IsCancellationRequested || profile is not { } selected)
            return null;
        string trimmed = SenseVoiceTagParser.Parse(text).Text;
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 4_000 ||
            ContainsSessionSecret(trimmed) || EntryContent.LooksSecret(trimmed))
            return null;

        var conversation = thread;
        int beforeCount = conversation.Messages.Count;
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(ct);
        automaticVoiceTurn = turn;
        string queuedPrefix = "";
        int streamTurn = -1;
        void SpeakCompletedSentences(int providerTurn, string snapshot)
        {
            if (enqueueSpeech == null || turn.IsCancellationRequested || !VoiceConversationEnabled || !AutoSpeakReplies ||
                snapshot.Length > 8_000)
                return;
            if (providerTurn != streamTurn)
            {
                streamTurn = providerTurn;
                queuedPrefix = "";
            }
            if (!snapshot.StartsWith(queuedPrefix, StringComparison.Ordinal)) return;
            // Do not stream a partial Markdown fence or link. The final reply
            // passes the complete remaining markup to the speech sanitizer.
            if (snapshot.AsSpan(queuedPrefix.Length).Contains("\u0060\u0060\u0060", StringComparison.Ordinal) ||
                snapshot.AsSpan(queuedPrefix.Length).Contains("~~~", StringComparison.Ordinal) ||
                snapshot.AsSpan(queuedPrefix.Length).Contains('[')) return;
            int end = VoiceSessionCoordinator.FindCompletedSentenceEnd(snapshot, queuedPrefix.Length);
            if (end == queuedPrefix.Length) return;
            if (end > 480) return;
            string next = snapshot[queuedPrefix.Length..end].Trim();
            queuedPrefix = snapshot[..end];
            next = TtsTextSanitizer.Sanitize(AssistantReply.Clean(next));
            if (next.Length != 0) enqueueSpeech(next, ct);
        }

        try
        {
            bool fromCompanion = DesktopCompanionActive && ComputerUseEnabled;
            await (operation = RunConversationAsync(selected, trimmed, work: InWorkMode || fromCompanion, conversationOnly: !WorkProviderReady, fromBar: fromCompanion,
                preserveComposer: true, requestCancellation: turn.Token,
                onReplySnapshot: enqueueSpeech == null || InWorkMode || fromCompanion ? null : SpeakCompletedSentences));
            if (turn.IsCancellationRequested || !VoiceConversationEnabled || !AutoSpeakReplies) return null;
            var reply = conversation.Messages.Skip(beforeCount)
                .LastOrDefault(m => m.Run == null && (m.Author == "KYNOVELT" || m.Author.EndsWith(" · model", StringComparison.Ordinal)))?.Text;
            if (string.IsNullOrWhiteSpace(reply) || reply.Length > 8_000 || ContainsSessionSecret(reply) ||
                EntryContent.LooksSecret(reply))
                return null;
            reply = AssistantReply.Clean(reply);
            var remainder = reply.StartsWith(queuedPrefix, StringComparison.Ordinal)
                ? reply[queuedPrefix.Length..].Trim()
                : reply.Trim();
            remainder = TtsTextSanitizer.ConciseReply(remainder, Math.Max(0, 480 - queuedPrefix.Length));
            return remainder.Length == 0 ? null : remainder;
        }
        finally { if (ReferenceEquals(automaticVoiceTurn, turn)) automaticVoiceTurn = null; }
    }

    internal void StageVoiceTranscript(string text)
    {
        if (!CanUseVoiceControls || MicMuted || string.IsNullOrWhiteSpace(text)) return;
        text = SenseVoiceTagParser.Parse(text).Text;
        if (text.Length == 0) return;
        if (text.Length > 4_000 || ContainsSessionSecret(text) || EntryContent.LooksSecret(text))
        {
            Feedback = "The local transcript exceeded the draft limit or contained protected information.";
            LiveTranscription = "";
            return;
        }
        LiveTranscription = text;
    }

    private void UseVoiceDraft()
    {
        if (!CanUseVoiceControls || !Editable || LiveTranscription.Length == 0) return;
        string draft = LiveTranscription;
        LiveTranscription = "";
        if (!InChat) Navigate("Conversation");
        Input = string.IsNullOrWhiteSpace(Input) ? draft : Input + Environment.NewLine + draft;
        VoiceDraftPlaced?.Invoke();
    }

    private string? LastModelReply() => thread.Messages.LastOrDefault(m =>
        m.Run == null && m.IsAssistant)?.DisplayText;

    internal Task SpeakTestVoiceAsync() => SpeakReplyAsync("KYNOVELT voice playback is ready.");

    internal Task SpeakReplyAsync(string? text)
    {
        if (!ForegroundGraphics || closing || stopped || string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;
        return SpeakVoiceTextCoreAsync(text);
    }

    private Task SpeakVoiceTextAsync(string? text)
    {
        if (!CanUseVoiceControls || string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;
        return SpeakVoiceTextCoreAsync(text);
    }

    private async Task SpeakVoiceTextCoreAsync(string text)
    {
        text = AssistantReply.Clean(text);
        if (text.Length == 0) return;
        if (text.Length > 8_000 || ContainsSessionSecret(text) || EntryContent.LooksSecret(text))
        {
            Feedback = "This reply exceeds the playback limit or contains protected information.";
            return;
        }
        try
        {
            var coordinator = EnsureVoiceCoordinator();
            await coordinator.SpeakQueuedAsync(text);
        }
        catch (Exception ex)
        {
            AppendHudLog("Voice", "WARN", $"Voice playback failed: {ex.Message}");
            Feedback = $"Voice synthesis failed: {ex.Message}";
        }
    }

    private async Task StopVoiceCaptureAsync(bool clearDraft)
    {
        ClearVoiceConversationConsent(interrupt: false);
        if (clearDraft)
        {
            LiveTranscription = "";
            SpokenResponse = "";
        }
        if (voiceStopping) return;
        var capture = voiceCapture;
        voiceCapture = null;
        voiceListening = false;
        voiceStopping = true;
        VoiceStateLabel = "Idle";
        NotifyVoiceCapture();
        try
        {
            if (voiceCoordinator != null)
                await voiceCoordinator.StopListeningAsync();
            capture?.Cancel();
        }
        finally
        {
            capture?.Dispose();
            voiceStopping = false;
            VoiceStateLabel = "Idle";
            RebuildVoiceCoordinatorIfIdle();
            AudioLevel = 0;
            ResetWaveformBars();
            NotifyVoiceCapture();
        }
    }

    private void NotifyVoiceCapture()
    {
        if (!voiceListening) voiceSpeechDetected = false;
        NotifyFloatingVoiceCaption();
        Changed(nameof(IsVoiceListening));
        Changed(nameof(CanChangeVoiceModel));
        Changed(nameof(CanEnableCloudTranscription));
        Changed(nameof(ShowVoiceDestinationCaption));
        Changed(nameof(VoiceListenButtonLabel));
        Changed(nameof(VoiceStatusSummary));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private async Task DownloadVoiceModelsAsync(bool multilingualOnly = false, bool upgradeEnglish = false)
    {
        if (voiceModelManager == null || downloadingVoiceModels || closing) return;
        downloadingVoiceModels = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        try
        {
            var progress = new Progress<VoiceModelDownloadProgress>(p =>
            {
                if (!downloadingVoiceModels || closing || p.Stage == "Completed") return;
                const double bytesPerMb = 1_000_000;
                string total = p.TotalBytes is long bytes ? $" / {bytes / bytesPerMb:F1} MB" : "";
                string percent = p.Fraction is double fraction ? $" ({fraction:P0})" : "";
                VoiceModelStatus = $"{p.Stage} {p.ModelId} · {p.BytesReceived / bytesPerMb:F1} MB{total}{percent}";
            });

            string asrModel = RecommendedRecognitionModel(voiceModelManager.GetInventory()).ModelId;
            string[] models = upgradeEnglish ? [VoiceModelManager.WhisperSmallEnglishModelId]
                : multilingualOnly ? [VoiceModelManager.SenseVoiceModelId]
                : [asrModel, VoiceModelManager.SileroVadModelId, VoiceModelManager.KokoroModelId];
            string? englishDownload = null;
            foreach (string modelId in models)
            {
                if (modelId == VoiceModelManager.WhisperSmallEnglishModelId)
                {
                    try
                    {
                        if (!voiceModelManager.GetStatus(modelId).IsInstalled)
                            await voiceModelManager.DownloadModelAsync(modelId, progress);
                        englishDownload = nameof(EnglishSpeechModel.WhisperSmallEnglish);
                    }
                    catch (Exception ex) when (!closing &&
                        ex is System.Net.Http.HttpRequestException or IOException or InvalidDataException or TimeoutException)
                    {
                        VoiceModelStatus = "Whisper Small EN could not be installed. Trying Parakeet TDT.";
                        if (!voiceModelManager.GetStatus(VoiceModelManager.ParakeetModelId).IsInstalled)
                            await voiceModelManager.DownloadModelAsync(VoiceModelManager.ParakeetModelId, progress);
                        englishDownload = nameof(EnglishSpeechModel.Parakeet);
                    }
                    continue;
                }
                if (!voiceModelManager.GetStatus(modelId).IsInstalled)
                    await voiceModelManager.DownloadModelAsync(modelId, progress);
            }
            if (closing) return;
            bool resume = voiceListening;
            bool wasAuthorized = VoiceConversationEnabled;
            SessionProfile? previousProfile = profile;
            object? previousConnection = previousProfile?.Connection;
            ProviderConfiguration? previousConfiguration = previousProfile?.Config;
            ThreadItem previousThread = thread;
            await StopVoiceCaptureAsync(clearDraft: false);
            if (englishDownload != null && behavior.RecognitionLanguage == "en" &&
                (upgradeEnglish || englishDownload == nameof(EnglishSpeechModel.Parakeet)))
            {
                behavior = behavior with { EnglishVoiceModel = englishDownload };
                Changed(nameof(EnglishVoiceModelIndex));
                Changed(nameof(VoiceRecognitionLanguageIndex));
                if (hudInitialized) WriteLocal(Snapshot());
            }
            RefreshVoiceInventory();
            RefreshVoiceSpeakers();
            RebuildVoiceCoordinatorIfIdle();
            if (resume && CanUseVoiceControls)
            {
                bool resumeConversation = wasAuthorized && ReferenceEquals(previousProfile, profile) &&
                    ReferenceEquals(previousConnection, profile?.Connection) && Equals(previousConfiguration, profile?.Config) &&
                    ReferenceEquals(previousThread, thread);
                await StartVoiceListeningAsync(resumeConversation);
            }
            AppendHudLog("Voice", "INFO", VoiceModelStatus);
        }
        catch (Exception ex)
        {
            VoiceModelStatus = $"Download failed: {ex.Message}";
            AppendHudLog("Voice", "WARN", VoiceModelStatus);
        }
        finally
        {
            downloadingVoiceModels = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    internal void StartInteractivePtyShell(Func<bool> confirm)
    {
        var directory = ActiveWorkspace;
        if (conPtyManager == null || !CanStartPtyShell || !confirm() || !CanStartPtyShell ||
            !ReferenceEquals(directory, ActiveWorkspace)) return;
        try
        {
            StopInteractivePtyShell();
            conPtyManager.SetAuthorizedWorkspaceRoot(directory?.Root);
            var session = conPtyManager.CreateSession(new ConPtyLaunchOptions(WorkingDirectory: directory?.Root), pending =>
            {
                activePtySession = pending;
                pending.OutputReceived += chunk => DispatchUi(() =>
                {
                    if (!ReferenceEquals(activePtySession, pending)) return;
                    TerminalBufferText += chunk;
                    TerminalOutputPosted?.Invoke(chunk);
                });
                pending.Exited += code => DispatchUi(() =>
                {
                    if (!ReferenceEquals(activePtySession, pending)) return;
                    activePtySession = null;
                    conPtyManager?.CloseSession(pending.SessionId);
                    NotifyInteractiveShell();
                    PostTerminalLine($"\r\n[PowerShell exited with code {code?.ToString() ?? "unknown"}]");
                });
            });
            NotifyInteractiveShell();
            PostTerminalLine($"[PowerShell started in {session.WorkingDirectory}]");
            AppendHudLog("Tool", "INFO", $"ConPTY shell started (PID {session.ProcessId}).");
        }
        catch (Exception ex)
        {
            PostTerminalLine($"[ConPTY unavailable: {ex.Message}]");
            AppendHudLog("Tool", "WARN", $"ConPTY start failed: {ex.Message}");
        }
    }

    internal void StopInteractivePtyShell()
    {
        if (activePtySession == null) return;
        var id = activePtySession.SessionId;
        activePtySession = null;
        conPtyManager?.CloseSession(id);
        NotifyInteractiveShell();
        PostTerminalLine("\r\n[PowerShell session closed]");
    }

    internal async Task SendPtyInputAsync(string inputData)
    {
        if (!CanSendPtyInput || activePtySession is not { } session || inputData.Length is 0 or > 32_768) return;
        try { await session.WriteInputAsync(inputData); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or RejectedRequest)
        {
            if (ReferenceEquals(activePtySession, session)) PostTerminalLine($"[Terminal input unavailable: {ex.Message}]");
        }
    }

    internal void ResizePty(int cols, int rows)
    {
        if (CanSendPtyInput && activePtySession is { } session)
            session.Resize((short)Math.Clamp(cols, 20, 320), (short)Math.Clamp(rows, 6, 160));
    }

    private void NotifyInteractiveShell()
    {
        Changed(nameof(HasActivePty));
        Changed(nameof(CanStartPtyShell));
        Changed(nameof(CanSendPtyInput));
        Changed(nameof(InteractiveShellStatus));
        Changed(nameof(InteractiveShellDirectory));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void SuspendInteractiveHud(bool keepCompanion = false)
    {
        microphoneDiagnostic?.Cancel();
        Set(ref microphoneDiagnosticText, "", nameof(MicrophoneDiagnosticText));
        StopInteractivePtyShell();
        if (keepCompanion) return;
        StopBrowserService();
        _ = StopVoiceCaptureAsync(clearDraft: true);
    }

    private void OnObjectiveSnapshotChanged(AgentStatusSnapshot snap)
    {
        int idx = snap.Role switch
        {
            AgentRoleKind.Code => 1,
            AgentRoleKind.ComputerUse or AgentRoleKind.System => 2,
            AgentRoleKind.Browser => 3,
            _ => 0
        };
        if (idx < ActiveAgents.Count)
        {
            var card = ActiveAgents[idx];
            card.Status = snap.Status.ToString();
            card.CurrentTask = string.IsNullOrWhiteSpace(snap.LastMessage) ? snap.Title : snap.LastMessage;
            bool terminal = snap.Status is AgentRunStatus.Completed or AgentRunStatus.PartiallyCompleted or
                AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Stopped;
            card.IsPaused = !terminal && snap.IsPaused;
            card.IsRunning = snap.Status is AgentRunStatus.Running or AgentRunStatus.Queued or AgentRunStatus.WaitingForApproval;
            card.ProgressPercent = snap.Status == AgentRunStatus.Completed
                ? 100
                : snap.MaxTurns > 0 ? (int)Math.Round(snap.CurrentTurn * 100.0 / snap.MaxTurns) : 0;
        }
    }

    private void ResetAgentCards(bool emergency)
    {
        for (int i = 0; i < ActiveAgents.Count; i++)
        {
            var card = ActiveAgents[i];
            card.IsRunning = false;
            card.IsPaused = false;
            if (emergency)
            {
                if (card.Status is "Running" or "Queued" or "WaitingForApproval" or "Paused")
                    card.Status = "Stopped";
            }
            else
            {
                card.Status = "Standby";
                card.ProgressPercent = 0;
                card.CurrentTask = i == 0 ? "Awaiting objective" : "Ready";
            }
        }
    }

    private void UpdateDiagnosticsInterval()
    {
        if (diagnosticsTimer == null) return;
        diagnosticsTimer.Interval = performanceController.Budget.MetricsPollInterval;
    }

    private void SampleSystemMetrics()
    {
        if (closing) return;
        if (systemMetricsService != null)
        {
            var real = systemMetricsService.Sample(force: true);
            string ramText = real.MemoryTotalBytes > 0
                ? $"{real.MemoryUsedBytes / (1024.0 * 1024.0 * 1024.0):F1} / {real.MemoryTotalBytes / (1024.0 * 1024.0 * 1024.0):F1} GB"
                : "0 / 0 GB";
            string diskText = real.DiskTotalBytes > 0
                ? $"{real.DiskFreeBytes / (1024.0 * 1024.0 * 1024.0):F0} GB free"
                : "Disk N/A";
            double totalBps = real.NetworkRxBytesPerSec + real.NetworkTxBytesPerSec;
            string netText = totalBps >= 1024 * 1024 ? $"{totalBps / (1024.0 * 1024.0):F1} MB/s" : $"{totalBps / 1024.0:F1} KB/s";
            string powerText = (real.OnAcPower ? "AC" : "BAT") + (real.BatteryPercent is { } bp ? $" {bp}%" : "");
            int gpuPct = real.GpuPercent.HasValue ? (int)Math.Round(real.GpuPercent.Value) : Math.Clamp((int)Math.Round(real.CpuPercent * 0.45), 2, 95);

            metrics = new SystemMetricsSnapshot(
                (int)Math.Round(real.SystemLoadPercent),
                (int)Math.Round(real.CpuPercent),
                (int)Math.Round(real.MemoryPercent),
                ramText,
                gpuPct,
                real.GpuName,
                (int)Math.Round(real.DiskPercent),
                diskText,
                netText,
                powerText,
                real.TimestampUtc);
        }

        Changed(nameof(Metrics));
        Changed(nameof(SystemLoadPercent));
        Changed(nameof(CpuPercent));
        Changed(nameof(RamPercent));
        Changed(nameof(RamUsedText));
        Changed(nameof(GpuPercent));
        Changed(nameof(GpuName));
        Changed(nameof(DiskPercent));
        Changed(nameof(DiskText));
        Changed(nameof(NetworkText));
        Changed(nameof(PowerText));
        Changed(nameof(CpuHeaderText));
        Changed(nameof(RamHeaderText));
        Changed(nameof(DiskHeaderText));
    }

    internal void SyncHudState()
    {
        if (stopped || !IncludeMemoryAndSkillContext) memoryToolsGrant = null;
        Changed(nameof(InAgents));
        Changed(nameof(InMemory));
        Changed(nameof(InSystemMonitor));
        if (diagnosticsTimer != null)
        {
            if (InSystemMonitor && !closing)
            {
                SampleSystemMetrics();
                if (!diagnosticsTimer.IsEnabled) diagnosticsTimer.Start();
            }
            else if (diagnosticsTimer.IsEnabled)
            {
                diagnosticsTimer.Stop();
            }
        }
        Changed(nameof(InApplicationSection));
        Changed(nameof(IsSpaciousPage));
        Changed(nameof(IsWorkbenchOpen));
        Changed(nameof(HeaderModelLabel));
        Changed(nameof(HasConnectedModel));
        Changed(nameof(HeaderTitle));
        Changed(nameof(HeaderWorkspaceName));
        Changed(nameof(ComposerPermissionLabel));
        Changed(nameof(HasActiveChatRun));
        Changed(nameof(IsComputerUseAuraActive));
        Changed(nameof(ChatActivityLabel));
        Changed(nameof(WorkBarStatus));
        Changed(nameof(ShowChatConnect));
        Changed(nameof(ShowHeaderStop));
        Changed(nameof(ShowSendButton));
        Changed(nameof(ShowComposerStop));
        Changed(nameof(ChatApprovalPending));
        Changed(nameof(PendingReviewTarget));
        Changed(nameof(PendingReviewTitle));
        Changed(nameof(CanMinimizeToWorkBar));
        Changed(nameof(IsTaskRunningOrReview));
        Changed(nameof(SystemHeaderStatus));
        Changed(nameof(AiCoreState));
        Changed(nameof(AiCoreStateLabel));
        Changed(nameof(WorkspaceCapabilityLabel));
        Changed(nameof(HasWorkspaceCapability));
        Changed(nameof(BrowserCapabilityLabel));
        Changed(nameof(DevToolchainCapabilityLabel));
        Changed(nameof(HasAnyDevCapability));
        Changed(nameof(ComputerUseCapabilitySummary));
        Changed(nameof(HasBarReply));
        Changed(nameof(BarDisplayReply));
        Changed(nameof(WorkBarResult));
        Changed(nameof(HasWorkBarResult));
        Changed(nameof(VoiceDisplayReply));
        Changed(nameof(HasVoiceReply));
        Changed(nameof(HasVoiceContent));
        NotifyVoiceCaption();
        Changed(nameof(CanConfigureVoice));
        if (voiceConversationEnabled && !VoiceConversationMatchesSelection()) ClearVoiceConversationConsent();
        Changed(nameof(CanEnableVoiceConversation));
        Changed(nameof(VoiceConversationDestination));
        Changed(nameof(ShowVoiceDestinationCaption));
        NotifyInteractiveShell();

        conPtyManager?.SetAuthorizedWorkspaceRoot(ActiveWorkspace?.Root);

        if (ActiveAgents.Count > 0)
        {
            var primary = ActiveAgents[0];
            primary.IsRunning = busy;
            primary.IsPaused = paused;
            primary.Status = stopped ? "Stopped" : CanReview ? "AwaitingApproval" : busy ? "Running" : paused ? "Paused" : "Standby";
            primary.CurrentTask = inspected?.Title ?? (busy ? "Executing objective" : "Awaiting objective");
            if (inspected != null && inspected.Steps.Count > 0)
            {
                int done = inspected.Steps.Count(s => s.State is "Verified" or "Completed");
                primary.ProgressPercent = (int)Math.Round(done * 100.0 / inspected.Steps.Count);
            }
            else
            {
                primary.ProgressPercent = busy ? 35 : 0;
            }
        }

        SyncTimelineAndQueue();
        SyncDiffLines();
    }

    private void SyncTimelineAndQueue()
    {
        TimelineNodes.Clear();
        if (inspected != null)
        {
            foreach (var step in inspected.Steps.TakeLast(16))
            {
                TimelineNodes.Add(new HudTimelineNode
                {
                    Id = step.Id,
                    Title = step.CompactSummary,
                    Category = step.Name.StartsWith("window.", StringComparison.Ordinal) || step.Name.StartsWith("ui.", StringComparison.Ordinal) || step.Name.StartsWith("desktop.", StringComparison.Ordinal) || step.Name is "screen.observe" or "pointer.act" or "keyboard.act" ? "ComputerUse" : "Tool",
                    Time = step.At.ToLocalTime().ToString("HH:mm:ss"),
                    Status = step.State,
                    Detail = string.IsNullOrWhiteSpace(step.Detail) ? step.Target : step.Detail,
                    Thumbnail = step.Name == "screen.observe" ? DesktopPreview : null
                });
            }
        }

        TaskQueue.Clear();
        foreach (var run in Runs.Take(8))
        {
            int done = run.Steps.Count(s => s.State is "Verified" or "Completed");
            int pct = run.Steps.Count > 0 ? (int)Math.Round(done * 100.0 / run.Steps.Count) : run.Finished != null ? 100 : 25;
            TaskQueue.Add(new HudTaskQueueItem
            {
                Id = run.Id,
                Title = run.Title,
                ModeLabel = ModeLabel,
                Status = run.DisplayState,
                Progress = pct
            });
        }
    }

    private void SyncDiffLines()
    {
        DiffLines.Clear();
        if (SelectedEditorTab != null && SelectedEditorTab.DiffRows.Count > 0)
        {
            foreach (string row in SelectedEditorTab.DiffRows)
                DiffLines.Add(ParseDiffLine(row));
        }
        else if (SelectedProjectChange?.Diff is { UnifiedText.Length: > 0 } changeDiff)
        {
            foreach (string row in changeDiff.UnifiedText.Split('\n'))
                DiffLines.Add(ParseDiffLine(row.TrimEnd('\r')));
        }
        else if (!string.IsNullOrWhiteSpace(ProjectGitDiffText))
        {
            foreach (string row in ProjectGitDiffText.Split('\n'))
                DiffLines.Add(ParseDiffLine(row.TrimEnd('\r')));
        }
    }

    private static HudDiffLine ParseDiffLine(string line)
    {
        bool added = line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal);
        bool removed = line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal);
        bool header = line.StartsWith("@@", StringComparison.Ordinal) || line.StartsWith("diff ", StringComparison.Ordinal) ||
                      line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal);
        return new HudDiffLine(added ? "+" : removed ? "-" : " ", line, added, removed, header);
    }

    internal void AddHudNotification(string title, string detail, HudSeverity severity)
    {
        Notifications.Insert(0, new HudNotificationItem { Title = title, Detail = detail, Severity = severity });
        while (Notifications.Count > 40)
            Notifications.RemoveAt(Notifications.Count - 1);
        Changed(nameof(UnreadNotificationCount));
        Changed(nameof(HasUnreadNotifications));
    }

    internal void AppendHudLog(string category, string level, string message)
    {
        if (ContainsSessionSecret(message))
            message = "[REDACTED SECRET CONTENT]";
        var entry = new HudLogEntry(DateTime.Now.ToString("HH:mm:ss"), category, level, message);
        HudLogs.Insert(0, entry);
        while (HudLogs.Count > 250)
            HudLogs.RemoveAt(HudLogs.Count - 1);
        if (logFilter == "All" || string.Equals(logFilter, category, StringComparison.OrdinalIgnoreCase))
        {
            FilteredHudLogs.Insert(0, entry);
            while (FilteredHudLogs.Count > 250)
                FilteredHudLogs.RemoveAt(FilteredHudLogs.Count - 1);
        }
    }

    private void RebuildFilteredLogs()
    {
        FilteredHudLogs.Clear();
        foreach (var entry in HudLogs)
        {
            if (logFilter == "All" || string.Equals(logFilter, entry.Category, StringComparison.OrdinalIgnoreCase))
                FilteredHudLogs.Add(entry);
        }
    }

    internal void PostTerminalLine(string text)
    {
        TerminalBufferText += text + "\r\n";
        TerminalOutputPosted?.Invoke(text + "\r\n");
    }

    private void UpdateWaveformBands(float[] bands)
    {
        if (bands.Length == 0 || VoiceWaveformBars.Count == 0) return;
        int count = VoiceWaveformBars.Count;
        for (int i = 0; i < count; i++)
        {
            int srcIdx = Math.Clamp(i * bands.Length / count, 0, bands.Length - 1);
            float mag = Math.Clamp(bands[srcIdx], 0f, 1f);
            double h = 6 + mag * 76.0;
            VoiceWaveformBars[i].Height = Math.Clamp(h, 6, 82);
            VoiceWaveformBars[i].Opacity = Math.Clamp(0.38 + mag * 0.62, 0.38, 1.0);
        }
    }

    private void ResetWaveformBars()
    {
        for (int i = 0; i < VoiceWaveformBars.Count; i++)
        {
            VoiceWaveformBars[i].Height = 6;
            VoiceWaveformBars[i].Opacity = 0.42;
        }
    }

    private void UpdateWaveformBars(double level)
    {
        double now = DateTime.UtcNow.Ticks / 1_000_000.0;
        int half = Math.Max(1, VoiceWaveformBars.Count / 2);
        for (int i = 0; i < VoiceWaveformBars.Count; i++)
        {
            int distFromCenter = i < half ? (half - 1 - i) : (i - half);
            double envelope = 1.0 - (distFromCenter / (double)half) * 0.48;
            double wave = 0.55 + 0.45 * Math.Abs(Math.Sin(now * 0.45 + distFromCenter * 0.55));
            double h = 6 + (level * 74.0 * envelope * wave);
            VoiceWaveformBars[i].Height = Math.Clamp(h, 6, 82);
            VoiceWaveformBars[i].Opacity = Math.Clamp(0.38 + level * 0.62 * envelope, 0.38, 1.0);
        }
    }

    private void InterruptActiveVoice()
    {
        queuedVoiceFollowUp = null;
        if (Busy) CancelCurrent();
        voiceCoordinator?.Interrupt();
        VoiceStateLabel = voiceListening ? "Listening" : "Idle";
        AudioLevel = 0;
        AppendHudLog("Voice", "INFO", "Voice output interrupted by user barge-in.");
    }

    private void AddMemoryEntry()
    {
        if (string.IsNullOrWhiteSpace(NewMemoryKey) || string.IsNullOrWhiteSpace(NewMemoryContent)) return;
        if (ContainsSessionSecret(NewMemoryContent) || ContainsSessionSecret(NewMemoryKey) ||
            EntryContent.LooksSecret(NewMemoryContent) || EntryContent.LooksSecret(NewMemoryKey))
        {
            Feedback = "Secrets or credentials cannot be saved to Memory.";
            return;
        }

        string key = NewMemoryKey.Trim();
        string content = NewMemoryContent.Trim();
        var cat = Enum.TryParse<MemoryCategory>(NewMemoryCategory, out var parsed) ? parsed : MemoryCategory.UserPreference;

        try
        {
            if (memoryStore != null)
            {
                var saved = memoryStore.Add(cat, key, content);
                MemoryEntries.Insert(0, ToHudMemoryView(saved));
            }
            else
            {
                MemoryEntries.Insert(0, new HudMemoryEntryView
                {
                    Id = Guid.NewGuid().ToString("N")[..8],
                    Category = NewMemoryCategory,
                    Key = key,
                    Content = content,
                    Source = "Session",
                    UpdatedAtText = DateTime.Now.ToString("HH:mm")
                });
            }
            NewMemoryKey = "";
            NewMemoryContent = "";
            AppendHudLog("System", "INFO", $"Added non-secret memory '{key}'.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            Feedback = ex.Message;
        }
    }

    internal void DeleteMemoryEntry(HudMemoryEntryView? item)
    {
        if (item == null) return;
        if (memoryStore != null && Guid.TryParse(item.Id, out var id))
            memoryStore.Delete(id);
        MemoryEntries.Remove(item);
        AppendHudLog("System", "INFO", $"Removed memory '{item.Key}'.");
    }

    internal void AttachStoresForTest(MemoryStore memory, SkillStore skills)
    {
        memoryStore = memory ?? throw new ArgumentNullException(nameof(memory));
        skillStore = skills ?? throw new ArgumentNullException(nameof(skills));
        RefreshMemoryAndSkills();
    }

    internal void RefreshMemoryAndSkills()
    {
        if (memoryStore != null)
        {
            MemoryEntries.Clear();
            var list = string.IsNullOrWhiteSpace(MemorySearchQuery)
                ? memoryStore.ListAll()
                : memoryStore.Search(MemorySearchQuery);
            foreach (var entry in list)
                MemoryEntries.Add(ToHudMemoryView(entry));
        }

        if (skillStore != null)
        {
            SkillEntries.Clear();
            foreach (var sk in skillStore.Search(MemorySearchQuery))
            {
                SkillEntries.Add(new HudSkillEntryView
                {
                    Id = sk.Id.ToString("D"),
                    Name = sk.Name,
                    Summary = sk.Description,
                    Trigger = sk.TriggerPattern,
                    StepsCount = sk.Steps.Length,
                    LastUsedText = sk.UsageCount == 0 ? "Never" : $"{sk.UsageCount}x ({sk.UpdatedAtUtc.ToLocalTime():g})"
                });
            }
        }

        Changed(nameof(MemoryEntries));
        Changed(nameof(SkillEntries));
    }

    private static HudMemoryEntryView ToHudMemoryView(MemoryEntry entry) => new()
    {
        Id = entry.Id.ToString("D"),
        Category = entry.Category.ToString(),
        Key = entry.Key,
        Content = entry.Value,
        Source = entry.Scope ?? "User",
        UpdatedAtText = entry.UpdatedAtUtc.ToLocalTime().ToString("HH:mm")
    };

    internal void PauseAgentCard(HudAgentCardItem item)
    {
        if (objectiveHub != null)
        {
            var role = RoleForCard(item.AgentId);
            foreach (var snap in objectiveHub.GetActiveSnapshots().Where(s => s.Role == role))
                objectiveHub.Pause(snap.ObjectiveId);
        }
        if ((item.AgentId == "orch-01" || item.IsRunning) && !paused)
            TogglePause();
        item.IsPaused = true;
        item.Status = "Paused";
    }

    internal void ResumeAgentCard(HudAgentCardItem item)
    {
        if (objectiveHub != null)
        {
            var role = RoleForCard(item.AgentId);
            foreach (var snap in objectiveHub.GetActiveSnapshots().Where(s => s.Role == role && s.IsPaused))
                objectiveHub.Resume(snap.ObjectiveId);
        }
        if ((item.AgentId == "orch-01" || item.IsPaused) && paused)
            TogglePause();
        item.IsPaused = false;
        item.Status = item.IsRunning ? "Running" : "Standby";
    }

    internal void CancelAgentCard(HudAgentCardItem item)
    {
        if (objectiveHub != null)
        {
            var role = RoleForCard(item.AgentId);
            foreach (var snap in objectiveHub.GetActiveSnapshots().Where(s => s.Role == role))
                objectiveHub.Cancel(snap.ObjectiveId);
        }
        if ((item.AgentId == "orch-01" || item.IsRunning) && busy)
            CancelCurrent();
        item.IsRunning = false;
        item.IsPaused = false;
        item.Status = "Cancelled";
    }

    private static AgentRoleKind RoleForCard(string agentId) => agentId switch
    {
        "code-01" => AgentRoleKind.Code,
        "ui-01" => AgentRoleKind.ComputerUse,
        "net-01" => AgentRoleKind.Browser,
        _ => AgentRoleKind.Orchestrator
    };

    private void ClearAllScheduledJobs()
    {
        foreach (var job in ScheduledJobs.ToArray())
        {
            if (backgroundScheduler != null)
                backgroundScheduler.Cancel(job.FullId);
            job.EnabledChanged = null;
        }
        ScheduledJobs.Clear();
    }

    private void PreviewComputerUsePlan()
    {
        string text = string.IsNullOrWhiteSpace(ComputerUseCommandInput)
            ? "(Enter an objective above to preview its bounded plan)"
            : ComputerUseCommandInput.Trim();
        string caps = ViewOnlyMode
            ? "View Only (observation only)"
            : string.Join(", ", new[]
            {
                AllowTakeControl ? "Take Control" : null,
                AllowPointerClick ? "Click" : null,
                AllowKeyboardType ? "Type" : null,
                AllowScroll ? "Scroll" : null
            }.Where(x => x != null));
        ComputerUsePlanText = $"Target: {ComputerUseBadge}\nCapabilities: {caps}\nPermission Policy: {ModeLabel}\nProposed Objective: {text}";
    }

    private async Task ExecuteComputerUseFromHudAsync()
    {
        string cmd = ComputerUseCommandInput.Trim();
        if (string.IsNullOrWhiteSpace(cmd)) return;
        if (!ComputerUseEnabled)
            EnableComputerUsePreference();
        ComputerUseCommandInput = "";
        BarInput = cmd;
        await SubmitBarAsync();
    }

    internal void StopHudServices()
    {
        objectiveHub?.Stop();
        backgroundScheduler?.Stop();
        SuspendInteractiveHud();
        StopBrowserService();
        StopWorkspacePreviewServer();
        conPtyManager?.Stop();
        StreamingReplyText = "";
    }

    internal void ResetHudStopState()
    {
        objectiveHub?.ResetEmergencyStop();
        backgroundScheduler?.ResetEmergencyStop();
        conPtyManager?.ResetEmergencyStop();
    }

    internal void DisposeHud()
    {
        diagnosticsTimer?.Stop();
        diagnosticsTimer = null;
        SuspendInteractiveHud();
        StopBrowserService();
        StopWorkspacePreviewServer();
        if (voiceCoordinator != null)
        {
            voiceCoordinator.Dispose();
            voiceCoordinator = null;
        }
        voiceModelManager?.Dispose();
        voiceModelManager = null;
        activePtySession?.Dispose();
        activePtySession = null;
        conPtyManager?.Dispose();
        conPtyManager = null;
        backgroundScheduler?.Dispose();
        backgroundScheduler = null;
        objectiveHub?.Dispose();
        objectiveHub = null;
        systemMetricsService?.Dispose();
        systemMetricsService = null;
    }
}
