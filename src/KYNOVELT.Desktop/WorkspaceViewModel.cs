using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Security;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel : Observable, IApprovalChannel, IAsyncDisposable
{
    private readonly Dispatcher ui;
    private readonly CliSession cliSession = new();
    internal AuthorizedWorkspace? DeveloperHomeOverride { get; init; }
    internal string? ChromeLocalState { get; init; }
    internal Func<string, string>? UserFolderResolver { get; init; }
    internal string PicturesDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
    private readonly Func<ProviderConfiguration, SessionCredential, IDesktopConnection> connect;
    private readonly ScreenRecorder recorder = new();
    public bool IsRecording => recorder.Active;
    public string RecordingElapsed => recorder.Elapsed.ToString(recorder.Elapsed.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss");
    public Command StopRecording { get; private set; } = null!;
    private readonly DispatcherTimer pulse;
    private string page = "Conversation", feedback = "", input = "", activity = "Idle";
    private bool busy, stopped, closing, inspector = true;
    private ThreadItem thread = new();
    private SessionProfile? profile;
    private PermissionMode mode;
    private RunItem? inspected;
    private ApprovalRequest? pending
    {
        get => thread.Session.Pending;
        set
        {
            if (ReferenceEquals(thread.Session.Pending, value)) return;
            thread.Session.Pending = value;
            clarificationDraft = clarificationNotice = "";
        }
    }
    private TaskCompletionSource<ApprovalResponse?>? answer;
    private CancellationToken reviewToken;
    private UserAuthority? authority;
    private ExecutionTask? execution;
    private CancellationTokenSource? cancel;
    private Task operation = Task.CompletedTask;
    private bool activeTaskFromBar;
    private DesktopOperations? activeDesktopOperations;
    internal event Func<bool>? YieldDesktopRequested;

    private async Task PrepareDesktopAsync(string tool, CancellationToken token)
    {
        if (tool is not ("application.launch" or "screen.observe" or "keyboard.act" or "pointer.act") &&
            !tool.StartsWith("desktop.", StringComparison.Ordinal) && !tool.StartsWith("window.", StringComparison.Ordinal))
            return;
        if (tool is "desktop.verify" or "window.list" or "desktop.list_windows") return;
        bool yielded = await ui.InvokeAsync(() => !closing && !stopped && mode == PermissionMode.FullAccess &&
            activeDesktopOperations is { IsRevoked: false } && YieldDesktopRequested?.Invoke() == true,
            DispatcherPriority.Send, token);
        if (yielded) await Task.Delay(120, token);
    }
    private string foregroundAttention = "";

    private readonly Func<CancellationToken, ApplicationCatalog>? automaticAppDiscovery;

    public WorkspaceViewModel(Dispatcher ui, Func<ProviderConfiguration, SessionCredential, IDesktopConnection>? connect = null, LocalStore? store = null,
        Func<ProviderKind, string, int, CancellationToken, Task<IReadOnlyList<CatalogModel>>>? listModels = null,
        ChatGptOAuth? chatGptOAuth = null, ChatGptPlanClient? chatGptPlan = null,
        Func<CancellationToken, Task<CodexProbe>>? probeCodex = null,
        BackgroundServices? backgroundServices = null,
        Func<CancellationToken, ApplicationCatalog>? automaticAppDiscovery = null)
    {
        this.ui = ui;
        this.automaticAppDiscovery = automaticAppDiscovery;
        this.connect = connect ?? ((c, k) => new DesktopConnection(new ProviderConnection(c, k)));
        this.store = store;
        this.listModels = listModels ?? ModelCatalog.ListAsync;
        this.chatGptOAuth = chatGptOAuth ?? new();
        this.chatGptPlan = chatGptPlan ?? new();
        this.chatGptPlan.Diagnostics = this.chatGptOAuth.Diagnostics;
        this.probeCodex = probeCodex ?? ProbeInstalledCodexAsync;
        RestoreLocalState();
        RestoreChatGpt();
        New = new(NewThread, () => Editable);
        Settings = new(() => Navigate("Settings"), () => Editable);
        Workspaces = new(() => Navigate("Workspaces"), () => Editable);
        Projects = new(() => Navigate("Projects"), () => Editable);
        Editor = new(() => Navigate("Editor"), () => Editable);
        Terminal = new(() => Navigate("Terminal"), () => Editable);
        ComputerUse = new(() => Navigate("Computer use"), () => Editable);
        RevokeGraphical = new(RevokeGraphicalAccess, () => HasGraphicalGrant);
        History = new(() => Navigate("Task history"), () => Editable);
        Chat = new(() => SelectWorkMode(false), () => Editable);
        Work = new(() => SelectWorkMode(true), () => Editable && CanOpenWorkMode);
        OpenFloatingWork = new(RequestFloatingWork, () => ComputerUseEnabled && !closing);
        SubmitWork = new(() => _ = SubmitBarAsync(), () => CanSubmitBar);
        OpenFullWorkspace = new(() => { if (CanReview) RestoreForApprovalReview(); else RestoreRequested?.Invoke(); }, () => !closing);
        ToggleInspector = new(() => { if (pending == null) { inspector = !inspector; Refresh(); } });
        Send = new(() => _ = SubmitComposerAsync(), () => CanSteer ? !string.IsNullOrWhiteSpace(Input) : InWorkMode ? CanRunWork(Input) : CanSend);
        ProgressReport = new(ShowActiveProgress, () => thread.Session.Active != null);
        Cancel = new(CancelCurrent, () => busy);
        Emergency = new(EmergencyStop, () => !stopped && !closing);
        Test = new(() => _ = TestAsync(), () => Editable && profile is { IsChatGpt: false, Connection: not null } && !stopped);
        InitializeTerminal();
        InitializeProject();
        InitializeBackground(backgroundServices);
        InitializeHud();
        StopRecording = new(recorder.RequestStop);
        var recordingClock = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background,
            (_, _) => Changed(nameof(RecordingElapsed)), ui);
        recordingClock.Stop();
        recorder.Changed += () => DispatchUi(() =>
        {
            recordingClock.IsEnabled = IsRecording && !closing;
            Changed(nameof(IsRecording)); Changed(nameof(RecordingElapsed)); Changed(nameof(AiCoreState));
            Changed(nameof(FloatingVoiceState));
            if (!IsRecording && recorder.Failure is { } failure) Feedback = failure;
        });
        pulse = new DispatcherTimer(TimeSpan.FromMilliseconds(90), DispatcherPriority.Background, (_, _) => ReadEvents(), ui);
        pulse.Stop();
        if (automaticAppDiscovery != null) _ = DiscoverInstalledAppsAsync();
    }

    public ProviderForm Form { get; } = new();
    public ObservableCollection<ThreadItem> Threads { get; } = [];
    public ObservableCollection<SessionProfile> Profiles { get; } = [];
    public ObservableCollection<RunItem> Runs { get; } = [];
    public Command New { get; }
    public Command Settings { get; }
    public Command Workspaces { get; }
    public Command Projects { get; }
    public Command Terminal { get; }
    public Command History { get; }
    public Command Chat { get; }
    public Command ToggleInspector { get; }
    public Command Send { get; }
    public Command ProgressReport { get; }
    public Command Cancel { get; }
    public Command Emergency { get; }
    public Command Test { get; }
    public bool VoiceEnabled => false;
    public string Page => page;
    public bool InChat => page is "Conversation" or "Work";
    public bool ShowChatFileScope => !graphicalIntent && !calculatorIntent;
    public bool InSettings => page == "Settings";
    public bool InWorkspaces => page == "Workspaces";
    public bool InProjects => page == "Projects";
    public bool InTerminal => page == "Terminal";
    public bool InHistory => page == "Task history";
    public bool CanConfigureContext => Editable && !graphicalIntent && !calculatorIntent && !visionIntent && profile?.Connection is IAgentProvider;
    public bool IncludeContext
    {
        get => behavior.SendRecentChatContext;
        set
        {
            if (!Editable || value == behavior.SendRecentChatContext) return;
            var previous = behavior;
            behavior = behavior with { SendRecentChatContext = value };
            if (!WriteLocal(Snapshot())) behavior = previous;
            Changed();
            Changed(nameof(VoiceConversationDestination));
        }
    }
    public bool ShowChatGptBar => HasChatGptAccount || UsingChatGpt || IsSigningInChatGpt;
    public bool ShowInspector => inspector && InChat;
    public bool Busy => busy;
    public bool Editable => !busy && !closing;
    public bool Empty => thread.Messages.Count == 0;
    public bool HasRuns => Runs.Count > 0;
    public bool NoRuns => !HasRuns;
    public bool HasRun => inspected != null;
    public bool NoRun => inspected == null;
    public bool NeedsProvider => profile?.Connection == null;
    public bool Configured => profile != null;
    public bool NoProfile => profile == null;
    public bool CanSend => InChat && Editable && !paused && !stopped && profile?.Connection != null &&
        (!graphicalIntent || CanBeginGraphicalObjective) &&
        (!calculatorIntent || CanStartCalculator) &&
        (!visionIntent || (desktopVision == null ? CanBeginVisionObjective : CanReviewDesktopImage)) &&
        profile.Connection is not ChatGptConnection { CanGenerate: false } && !string.IsNullOrWhiteSpace(input);
    public bool CanReview => pending != null && !reviewToken.IsCancellationRequested && !stopped;
    public string PendingReviewSummary
    {
        get
        {
            if (!CanReview || pending is not { } request) return "";
            if (AwaitingClarification) return "Waiting for your answer in the workspace.";
            string tool = request.Action.Tool;
            string target = request.Action.Details.Target;
            if (ContainsSessionSecret(target) || EntryContent.LooksSecret(target)) target = "(protected target)";
            else if (target.Length > 80) target = $"{target[..28]}…{target[^48..]}";
            return string.IsNullOrWhiteSpace(target) ? $"Pending review: {tool}" : $"Pending review: {tool} · {target}";
        }
    }

    public string PendingReviewTitle
    {
        get
        {
            if (!CanReview || pending is not { } request) return "";
            if (AwaitingClarification) return "Waiting for your answer in the workspace.";
            var action = request.Action;
            if (action.Tool == "vision.authorize_image") return "Share screenshot";
            if (action.Tool == "application.launch" &&
                action.Details.ReviewPreview?.Split('\n')[0] is { } heading &&
                heading.StartsWith("Application: ", StringComparison.Ordinal) &&
                !ContainsSessionSecret(heading) && !EntryContent.LooksSecret(heading))
            {
                const int prefixLength = 13;
                int open = heading.IndexOf(" (", prefixLength, StringComparison.Ordinal);
                string name = open >= 0 && heading.EndsWith(')') ? heading[(open + 2)..^1] : heading[prefixLength..];
                if (name.Length is > 0 and <= 90) return $"Open {name}";
            }
            return new ActionCard(action.ActionId, action.Tool) { Target = PendingReviewTarget }.CompactSummary;
        }
    }

    public string PendingReviewTarget
    {
        get
        {
            var target = pending?.Action.Details.Target;
            return target == null || ContainsSessionSecret(target) || EntryContent.LooksSecret(target) ? "" : target;
        }
    }
    public string ForegroundAttention => foregroundAttention;
    public bool HasForegroundAttention => foregroundAttention.Length != 0 && !stopped;
    public string Activity => HasForegroundAttention ? "Waiting for window focus" : activity;

    private Task ShowForegroundAttentionAsync(Guid task, string? instruction) => ui.InvokeAsync(() =>
    {
        if (execution?.Id != task) return;
        foregroundAttention = stopped || closing || cancel?.IsCancellationRequested != false ? "" : instruction ?? "";
        if (HasForegroundAttention) inspector = true;
        Refresh();
    }).Task;
    public string ConnectionState => profile?.Connection is ChatGptConnection plan ? plan.StateLabel : profile?.Status ?? "Not configured";
    public string ModeLabel => Label(mode);
    public bool ShowConnectBanner => NeedsProvider && !InWorkMode;
    public bool ShowChatConnect => ShowConnectBanner && !IsSigningInChatGpt;
    public bool ShowSendButton => !Busy;
    public bool ShowComposerStop => Busy && !IsSigningInChatGpt;
    public bool ShowHeaderStop => Busy && !InChat;
    public bool CanMinimizeToWorkBar => !closing && (DesktopCompanionActive || WorkBarAvailable || Editable);
    public bool HasActiveChatRun => Busy && inspected != null && ReferenceEquals(thread.Session.Active, inspected);
    public bool CanShowComposerRevision => CanSteer && !string.IsNullOrWhiteSpace(Input);
    public bool ChatApprovalPending => pending != null;
    private string? liveChatTool;
    public string ChatActivityLabel => ChatApprovalPending ? "Waiting for approval" :
        liveChatTool != null ? ActionCard.ToolTitle(liveChatTool) + "…" :
        inspected?.Steps.LastOrDefault() is { } step && !step.IsVerified && !step.IsFailed
            ? step.CompactSummary + "…" : HasForegroundAttention ? "Waiting for window focus" : "Working…";
    public string ComposerPermissionLabel => mode switch
    {
        PermissionMode.ApproveForMe => "Auto",
        PermissionMode.FullAccess => OwnerOverride ? "Full · Owner" : "Full",
        _ => "Ask"
    };
    public string HeaderWorkspaceName => ActiveWorkspace is { } workspace
        ? Path.GetFileName(Path.TrimEndingDirectorySeparator(workspace.Root)) : "";
    public bool HasFeedback => !string.IsNullOrWhiteSpace(Feedback);
    public bool HasStorageNotice => !string.IsNullOrWhiteSpace(StorageStatus);
    public string Feedback { get => feedback; private set { if (Set(ref feedback, value)) Changed(nameof(HasFeedback)); } }
    public RunItem? Inspected => inspected;
    public ApprovalRequest? Pending => pending;
    public string Input
    {
        get => input;
        set
        {
            if (!Set(ref input, value)) return;
            Changed(nameof(CanSend));
            Changed(nameof(CanShowComposerRevision));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public static string Label(PermissionMode value) => value switch
    {
        PermissionMode.AskMe => "Ask Me",
        PermissionMode.ApproveForMe => "Approve for Me",
        _ => "Full Access"
    };
    public ThreadItem SelectedThread
    {
        get => thread;
        set
        {
            if (!Editable || value == null || !Threads.Contains(value) || thread == value) return;
            if (!GuardEditorDrafts()) { Changed(nameof(SelectedThread)); return; }
            thread.Draft = input;
            thread.BarDraft = BarInput;
            ReleaseConversationGrants();
            thread = value; Input = value.Draft; BarInput = value.BarDraft; inspected = value.Runs.LastOrDefault();
            Navigate(InWorkMode ? "Work" : "Conversation");
        }
    }
    public SessionProfile? ActiveProfile
    {
        get => profile;
        set { if (Editable && value != null && value != profile && Profiles.Contains(value) &&
                  (value.IsChatGpt || ProviderPreset.IsSupported(value.Saved.Kind)) &&
                  WriteLocal(Snapshot() with { ActiveProfile = value.IsChatGpt ? null : value.Saved.Id }))
            { profile = value; Refresh(); } }
    }

    private void Refresh()
    {
        ui.VerifyAccess();
        if (cloudTranscriptionProfile != null && cloudTranscriptionProfile != profile)
            Volatile.Write(ref cloudTranscriptionProfile, null);
        if (windowProfile != null && windowProfile != profile) { activeDesktopOperations?.Revoke(); RevokeDesktopWindows(); }
        SyncProjectState(); NotifyTerminalStateChanged(); SyncBackgroundState(); SyncHudState(); Changed(""); CommandManager.InvalidateRequerySuggested();
    }
    private void Navigate(string destination)
    {
        if (destination is not ("Conversation" or "Work")) graphicalIntent = visionIntent = calculatorIntent = false;
        page = destination;
        Refresh();
    }
    public void NewThread()
    {
        if (!Editable || !GuardEditorDrafts()) return;
        var next = new ThreadItem();
        Threads.Insert(0, next); SelectedThread = next;
        stopped = false; mode = PermissionMode.AskMe; activity = paused ? "Paused for new objectives" : "Idle"; Feedback = "";
        if (!processRegistry.IsDisposed) processRegistry.ResetEmergencyStop();
        ResetHudStopState();
        ResetAgentCards(emergency: false);
        Refresh();
    }
    public void ShowRun(RunItem item)
    {
        if (!Editable || !Runs.Contains(item)) return;
        var target = Threads.First(t => t.Runs.Contains(item));
        SelectedThread = target;
        if (!ReferenceEquals(SelectedThread, target)) return;
        inspected = item; inspector = true; Navigate("Conversation");
    }
    public bool OwnerOverride => behavior.OwnerOverride;
    public string ElevationStatus => WindowsElevation.IsAdministrator ? "Running as administrator" : "Running as standard user";
    public bool CanRestartElevated => Editable && !WindowsElevation.IsAdministrator;
    internal bool SetOwnerOverride(bool enabled, Func<bool> confirm)
    {
        ui.VerifyAccess();
        if (enabled == OwnerOverride) return true;
        if (!Editable || stopped || (enabled && !confirm())) return false;
        behavior = behavior with { OwnerOverride = enabled };
        if (enabled) mode = PermissionMode.FullAccess;
        if (store != null) WriteLocal(Snapshot());
        Changed(nameof(OwnerOverride));
        Refresh();
        return true;
    }

    public bool SelectMode(PermissionMode selection, Func<bool> confirmFullAccess)
    {
        ui.VerifyAccess();
        if (!Editable || stopped || !Enum.IsDefined(selection)) return false;
        if (selection == PermissionMode.FullAccess && mode != selection && !confirmFullAccess()) return false;
        mode = selection; Refresh(); return true;
    }

    public Task TestAsync()
    {
        ui.VerifyAccess();
        if (!Editable || stopped || profile is not { IsChatGpt: false, Connection: not null }) return Task.CompletedTask;
        if (paused)
        {
            Feedback = "New objectives are paused. Resume availability before testing connections.";
            return Task.CompletedTask;
        }
        return operation = CheckAsync(profile);
    }
    private async Task CheckAsync(SessionProfile selected)
    {
        Begin("Testing connection"); selected.Status = "Testing connection"; selected.ConnectionCheckFeedback = ""; Refresh();
        var token = cancel!.Token;
        try
        {
            await Task.Run(() => selected.Connection!.CheckAsync(token), token);
            token.ThrowIfCancellationRequested();
            selected.Status = "Connection verified"; selected.ConnectionCheckFeedback = "Text connection verified for this model.";
        }
        catch (OperationCanceledException) { selected.Status = "Check cancelled"; selected.ConnectionCheckFeedback = "Connection check cancelled."; }
        catch (ProviderFailure ex) { selected.Status = "Connection failed"; selected.ConnectionCheckFeedback = ex.Message; }
        catch (Exception) { selected.Status = "Connection failed"; selected.ConnectionCheckFeedback = "The connection check failed."; }
        finally { End(); }
    }

    internal Task SubmitComposerAsync()
    {
        if (CanSteer) return SubmitRevision(Input, fromBar: false);
        if (InWorkMode && Input.TrimStart().StartsWith('/')) return SubmitLocalCommand(Input);
        if (InWorkMode && !WorkConversationReady) return Task.CompletedTask;
        return SubmitAsync(conversationOnly: !WorkProviderReady);
    }

    public Task SubmitAsync(bool conversationOnly = false)
    {
        ui.VerifyAccess();
        if (paused)
        {
            Feedback = "New objectives are paused. Resume availability to submit requests.";
            return Task.CompletedTask;
        }
        if (!CanSend) return Task.CompletedTask;
        if (ContainsSessionSecret(input))
        {
            Input = ""; Feedback = "Input contained a session credential and was discarded."; return Task.CompletedTask;
        }
        return operation = RunConversationAsync(profile!, input.Trim(), InWorkMode, conversationOnly, fromBar: false);
    }

    private async Task RunAsync(SessionProfile selected, string instruction, bool work, bool conversationOnly, bool fromBar,
        string requestText, RunItem run, Lazy<Workspace> workspace, bool clearComposerDraft = true,
        bool preserveComposer = false, CancellationToken requestCancellation = default, Action<int, string>? onReplySnapshot = null)
    {
        bool readOnlyCompanion = fromBar && CapsuleReadOnly;
        var capabilities = readOnlyCompanion ? ComputerUseCapabilities.ObservationOnly : CurrentComputerUseCapabilities;
        IToolRegistry FilterPracticeTools(IToolRegistry registry) => new RegisteredTools(registry.Declarations
            .Where(schema => capabilities.AllowsPracticeTool(schema.Name))
            .Select(schema => (schema, (Func<ITool>)(() => registry.Resolve(schema.Name)))).ToArray());

        void RestoreSubmission()
        {
            if (preserveComposer) return;
            if (fromBar) { if (BarInput.Length == 0) BarInput = instruction; }
            else if (Input.Length == 0) Input = instruction;
        }

        var visionTarget = !conversationOnly && visionIntent ? desktopVision ?? graphicalSession : null;
        bool isVision = visionTarget != null;
        var history = (conversationOnly || !(visionIntent || graphicalIntent || calculatorIntent)) && IncludeContext ? ConversationHistory(thread) : [];
        visionReply = null;
        activeTaskFromBar = fromBar;
        activeGraphicalWork = isVision;
        dedicatedGraphicalWork = isVision;
        StreamingReplyText = "";
        Begin(isVision ? "Capturing visual observation" : "Requesting provider", requestCancellation);
        var token = cancel!.Token;
        VisionObservation? observation = null;
        VisionSequence? imageReview = null;
        int visionTurns = allowVisionFollowUp ? 2 : 1;
        if (visionTarget != null)
        {
            try
            {
                observation = await CaptureVisionAsync(visionTarget, token);
                imageReview = new VisionSequence(observation, instruction,
                    frame => new VisionShareTool(visionTarget, frame, selected.Config.ImageRoute, selected.Saved.Id, selected.DisplayName, instruction, TimeProvider.System),
                    visionTurns == 2 ? ct => CaptureVisionFollowUpAsync(visionTarget, ct) : null);
            }
            catch (Exception e) when (e is OperationCanceledException or RejectedRequest or TimeoutException or
                InvalidOperationException or FormatException or System.IO.IOException or System.Runtime.InteropServices.COMException)
            {
                visionStatus = e is OperationCanceledException ? "Visual capture cancelled." :
                    e is RejectedRequest ? e.Message : "Windows could not prepare the authorized visual observation.";
                Feedback = visionStatus;
                ClearVisionImage();
                graphicalIntent = false;
                activeGraphicalWork = false;
                dedicatedGraphicalWork = false;
                activeTaskFromBar = false;
                End();
                return;
            }
        }
        Feedback = "";
        if (!preserveComposer)
        {
            if (clearComposerDraft && !fromBar) Input = "";
            page = work ? "Work" : "Conversation";
        }
        if (Empty) thread.Title = instruction.Length <= 32 ? instruction : instruction[..32] + "…";
        int userMessage = thread.Messages.Count;
        thread.Messages.Add(new("You", instruction));
        bool multiStep = selected.Connection is IAgentProvider;
        AuthorizedWorkspace? taskWorkspace = null;
        if (multiStep && !conversationOnly && !isVision)
        {
            try
            {
                if (mode == PermissionMode.FullAccess && !readOnlyCompanion && ActiveWorkspace is not { Writable: false })
                    taskWorkspace = UserFolderScope.FromInstruction(instruction, UserFolderResolver);
                if (taskWorkspace == null && ActiveWorkspace == null && mode == PermissionMode.FullAccess &&
                    !readOnlyCompanion && !graphicalIntent && !calculatorIntent &&
                    (automaticAppDiscovery != null || AllowTerminalExecution))
                    taskWorkspace = DeveloperHomeOverride ?? AuthorizedWorkspace.OpenProfile();
                if (work && taskWorkspace == null && ActiveWorkspace == null)
                    taskWorkspace = workspace.Value.OpenIsolatedFiles();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RejectedRequest)
            {
                Feedback = ex is RejectedRequest ? ex.Message : "Windows could not open the requested folder.";
                thread.Messages.Add(new("KYNOVELT", Feedback));
                activeTaskFromBar = false;
                End();
                return;
            }
        }
        var scope = multiStep && !isVision && !conversationOnly ? taskWorkspace ?? ActiveWorkspace : null;
        DeveloperPaths? developer = null;
        IToolRegistry tools;
        UserAuthority owner;
        ProjectContextReview? contextReview = null;
        DesktopCoordinateTools? coordinateTools = null;
        ContinuationVisionReviewTool? turnVisionReviewTool = null;
        bool isGraphical = isVision;
        bool generalDesktop = false;
        bool pureCalculator = false;
        if (conversationOnly)
        {
            tools = new RegisteredTools();
            owner = new UserAuthority(Array.Empty<ScopeGrant>());
        }
        else if (visionTarget != null && imageReview != null)
        {
            tools = FilterPracticeTools(VisionGroundedTool.Register(visionTarget, () => imageReview.Observation,
                imageReview, ContainsSessionSecret, TimeProvider.System));
            owner = new UserAuthority(tools.Declarations.Select(schema => new ScopeGrant(schema.Name, visionTarget.Scope)));
            graphicalControls = [];
            GraphicalSelectedControl = null;
            graphicalPreview = null;
            graphicalCaptureDescription = null;
        }
        else if (multiStep)
        {
            var registries = new List<IToolRegistry>();
            bool automaticTargets = automaticAppDiscovery != null && ComputerUseEnabled && CompanionDesktopAvailable;
            generalDesktop = automaticTargets;
            bool allowDesktopWindows = ComputerUseEnabled && !sessionGraphicalRestricted &&
                windowProfile == selected && HasEnrolledWindows &&
                (ForegroundGraphics || (presentationState == WindowPresentationState.Minimized && fromBar));
            if (allowDesktopWindows)
            {
                PruneEnrolledWindows();
                allowDesktopWindows = HasEnrolledWindows && windowProfile == selected;
            }
            var desktopTargets = allowDesktopWindows ? enrolledWindows.ToArray() : [];
            bool allowRoutineFullAccess = mode == PermissionMode.FullAccess;
            var desktop = allowDesktopWindows || automaticTargets
                ? new DesktopOperations(desktopTargets, graphicalWorker, selected.Label + " · " + selected.Config.Destination,
                    ContainsSessionSecret, ActiveWorkspace, ShowForegroundAttentionAsync, capabilities, automaticTargets, allowRoutineFullAccess)
                {
                    ChromeLocalState = ChromeLocalState,
                    RequestedChromeProfile = allowRoutineFullAccess ? ChromeProfiles.RequestedName(instruction) : null
                } : null;
            DesktopWindowNavigation? windowNavigation = automaticAppDiscovery == null ? null :
                new(desktop, graphicalWorker, applicationCatalog, ContainsSessionSecret, applicationDiscovery, instruction);
            activeDesktopOperations = desktop;
            bool allowVisionTurn = selected.Config.Capabilities is { Vision: true, NativeFunctions: true } && desktop != null;
            generalDesktop |= allowDesktopWindows;
            if (desktop != null)
            {
                if (automaticTargets) desktop.FindForegroundSuccessor = windowNavigation!.TryFollowForeground;
                registries.Add(desktop.Register());
                if (automaticTargets && capabilities.CanMutate)
                {
                    bool Allowed() => !desktop.IsRevoked && !closing && !stopped && ComputerUseEnabled &&
                        CompanionDesktopAvailable && !sessionGraphicalRestricted && CurrentComputerUseCapabilities.CanMutate;
                    registries.Add(new RegisteredTools(
                        (RecordingTool.Start, () => new RecordingTool(desktop.Scope, recorder, true, Allowed, ContainsSessionSecret)),
                        (RecordingTool.Stop, () => new RecordingTool(desktop.Scope, recorder, false, Allowed, ContainsSessionSecret))));
                }
                coordinateTools = new DesktopCoordinateTools(
                    desktopTargets,
                    graphicalWorker,
                    desktop,
                    ContainsSessionSecret,
                    ActiveWorkspace,
                    allowVisionTurn ? StageDesktopVisionObservation : null,
                    onLocalFrameCaptured: (png, target) => UpdateLocalScreenPreview(png, target,
                        () => ReferenceEquals(activeDesktopOperations, desktop) && !desktop.IsRevoked),
                    capabilities: capabilities,
                    automaticTargets: automaticTargets,
                    followForeground: automaticTargets ? windowNavigation!.TryFollowForeground : null,
                    monitorNavigation: allowVisionTurn && allowRoutineFullAccess && automaticTargets ? windowNavigation : null,
                    allowScreenshotSave: DesktopMonitorCapture.RequestsSave(instruction)) { PicturesDirectory = PicturesDirectory };
                registries.Add(coordinateTools);
                if (automaticTargets) registries.Add(windowNavigation!.Register(capabilities.CanMutate));
                if (automaticTargets && allowRoutineFullAccess && capabilities.CanMutate)
                {
                    var verifier = new DesktopObjectiveVerifier(desktop.Scope, requestText, coordinateTools, ContainsSessionSecret,
                        allowRoutineFullAccess: allowRoutineFullAccess);
                    registries.Add(new RegisteredTools((verifier.Schema, () => verifier)));
                }
                if (allowVisionTurn)
                    turnVisionReviewTool = coordinateTools.CreateImageReviewTool();
            }
            if (mode == PermissionMode.FullAccess && ComputerUseEnabled && CompanionDesktopAvailable && capabilities.CanType)
            {
                registries.Add(new RegisteredTools((DesktopGlobalHotkey.Definition, () => new DesktopGlobalHotkey(
                    () => mode == PermissionMode.FullAccess && ComputerUseEnabled && !stopped &&
                        CompanionDesktopAvailable && !sessionGraphicalRestricted && CurrentComputerUseCapabilities.CanType &&
                        GraphicalWindows.NormalDesktop(),
                    (modifiers, key, revalidate, before, ct) =>
                        DesktopCoordinateInput.SendShortcutPress(modifiers, key, false, revalidate, before, ct)))));
            }
            if (scope != null)
            {
                bool userRoot = scope.UserFolder != null || scope.IsProfileRoot;
                if (userRoot)
                {
                    var verifier = new FilesystemTool.ObjectiveVerifier(scope, requestText, ContainsSessionSecret,
                        allowRoutineFullAccess: allowRoutineFullAccess);
                    registries.Add(new RegisteredTools((verifier.Schema, () => verifier)));
                }
                else if (work)
                {
                    var verifier = new FilesystemTool.ObjectiveVerifier(scope, requestText, ContainsSessionSecret, desktop, allowRoutineFullAccess);
                    string destination = selected.Config.Destination.AbsoluteUri;
                    var clarification = new WorkClarification(scope.Root, destination, ContainsSessionSecret);
                    workClarification = clarification;
                    registries.Add(new RegisteredTools((verifier.Schema, () => verifier),
                        (WebsiteCheckTool.Definition, () => new WebsiteCheckTool(scope, destination, ContainsSessionSecret, allowRoutineFullAccess)),
                        (SourceCheckTool.Definition, () => new SourceCheckTool(scope, destination, ContainsSessionSecret, allowRoutineFullAccess)),
                        (clarification.Schema, () => clarification)));
                }
                registries.Add(FilesystemTool.Register(scope, !userRoot ? recoveryJournal : null,
                    ShareFilePages || userRoot ? selected.Config.Destination.AbsoluteUri : null,
                    ContainsSessionSecret, includeArchives: work && !userRoot, includeManifestValidation: work && !userRoot, allowRoutineContentSharing: allowRoutineFullAccess));
                if (taskWorkspace == null) registries.Add(ProjectTool.Register(scope, recoveryJournal, processRegistry, commandCatalog,
                    ShareFilePages ? selected.Config.Destination.AbsoluteUri : null, ContainsSessionSecret, allowRoutineFullAccess));
                if (IncludeProjectContext && !userRoot)
                {
                    contextReview = new ProjectContextReview(scope.Root, selected.Config.Destination.AbsoluteUri,
                        selected.DisplayName, selected.Config.Model);
                    registries.Add(new RegisteredTools((ProjectContextReview.Definition, () => contextReview)));
                    IncludeProjectContext = false;
                }
            }

            // Native CLI and physical desktop capabilities coexist in this task. Read-only
            // and dedicated practice sessions never acquire shell or write authority.
            if (!readOnlyCompanion && !graphicalIntent && !calculatorIntent && !isVision &&
                (automaticAppDiscovery != null || AllowTerminalExecution) && (allowRoutineFullAccess || scope != null))
            {
                var primary = allowRoutineFullAccess ? ActiveWorkspace : scope;
                developer = new DeveloperPaths(primary, allowRoutineFullAccess, DeveloperHomeOverride, UserFolderResolver)
                {
                    ElevationRequested = WindowsElevation.Requested(instruction),
                    ReportOutput = (id, output) => ui.BeginInvoke(() =>
                    {
                        if (!closing && !stopped && execution != null && inspected == run)
                            run.Step(id, "cli.run").CommandOutput = output;
                    }),
                    OpenRecovery = () => store == null || store.NeedsReset ? null : recoveryJournal ??= new(store.RootDirectory)
                };
                registries.Add(UnifiedFiles.Register(developer, ContainsSessionSecret, recoveryJournal));
                if (developer.Writable)
                    registries.Add(CliTool.Register(developer, ContainsSessionSecret, cliSession, recoveryJournal));
            }
            string? terminalScope = null;
            string applicationScope = "applications://approved";
            bool hasTerminalOrApp = AllowTerminalExecution || AllowApplicationControl || windowNavigation != null;
            if (hasTerminalOrApp)
            {
                terminalScope = scope?.Root ?? workspace.Value.Root;
                if (scope == null)
                    registries.Add(new RegisteredTools((FileCreationSchema.Definition, () => new FileCreate(workspace.Value, new FileVerifier()))));
                registries.Add(TerminalTool.Register(
                    processRegistry,
                    commandCatalog,
                    applicationCatalog,
                    terminalScope,
                    applicationScope,
                    terminalScope,
                    ShareTerminalOutput,
                    ShareTerminalOutput ? selected.Config.Destination.AbsoluteUri : null,
                    ContainsSessionSecret,
                    AllowTerminalExecution,
                    AllowApplicationControl || windowNavigation != null,
                    windowNavigation,
                    includeTrackedApplicationControls: AllowApplicationControl,
                    applicationDiscovery: windowNavigation != null ? applicationDiscovery : null));
            }

            bool hasBrowser = work && CompanionDesktopAvailable && AllowBrowserAutomation && !isVision;
            if (hasBrowser)
            {
                var browserActions = AllowedBrowserActionsFor(capabilities);
                var browserSvc = EnsureBrowserService();
                var previewSrv = browserSvc.PreviewServer ?? EnsureWorkspacePreviewServer();
                registries.Add(BrowserAutomationTool.Register(
                    browserSvc,
                    "browser://session",
                    ContainsSessionSecret,
                    selected.Config.Destination.AbsoluteUri,
                    browserActions,
                    previewServer: previewSrv,
                    allowScreenshotWhenScoped: previewSrv != null,
                    allowRoutineFullAccess: allowRoutineFullAccess));
            }

            if (work && !visionIntent && !graphicalIntent && !calculatorIntent && memoryStore != null &&
                IncludeMemoryAndSkillContext && selected == profile)
            {
                registries.Add(new MemorySkillTools(
                    memoryStore,
                    skillStore,
                    ContainsSessionSecret,
                    MemoryToolDestination(selected),
                    allowWrites: true));
            }

            bool hasCalculator = false;
            bool hasGraphical = false;
            if (ComputerUseEnabled && ForegroundGraphics)
            {
                if (capabilities.CanClick && capabilities.CanType &&
                    calculatorAuthorized && calculator is { IsDisposed: false } calculationTarget)
                {
                    registries.Add(new RegisteredTools((CalculatorTool.Definition, () => new CalculatorTool(calculationTarget, graphicalWorker))));
                    hasCalculator = true;
                }
                if (graphicalSession is { Revoked: false } graphics)
                {
                    graphics.InvalidateObservations();
                    registries.Add(FilterPracticeTools(GraphicalTool.Register(graphics, ContainsSessionSecret)));
                    graphicalControls = [];
                    GraphicalSelectedControl = null;
                    graphicalPreview = null;
                    graphicalCaptureDescription = null;
                    hasGraphical = true;
                }
            }

            if (registries.Count == 0)
                registries.Add(new RegisteredTools((FileCreationSchema.Definition, () => new FileCreate(workspace.Value, new FileVerifier()))));

            isGraphical = hasCalculator || hasGraphical || desktop != null || hasBrowser;
            bool hasNonGraphical = scope != null || AllowTerminalExecution || AllowApplicationControl;
            activeGraphicalWork = isGraphical;
            dedicatedGraphicalWork = isGraphical && !hasNonGraphical;
            pureCalculator = hasCalculator && !hasGraphical && !hasNonGraphical && (!automaticTargets || calculatorIntent);

            var composed = new CompositeToolRegistry([.. registries]);
            tools = readOnlyCompanion
                ? new RegisteredTools(composed.Declarations.Where(IsCompanionReadTool)
                    .Select(schema => (schema, (Func<ITool>)(() => composed.Resolve(schema.Name)))).ToArray())
                : composed;
            var grants = tools.Declarations.Select(schema => new ScopeGrant(
                schema.Name,
                schema.Name.StartsWith("cli.", StringComparison.Ordinal) || schema.Name.StartsWith("fs.", StringComparison.Ordinal)
                    ? developer!.Scope :
                schema.Name == DesktopGlobalHotkey.Name ? DesktopGlobalHotkey.Scope :
                schema.Name.StartsWith("window.", StringComparison.Ordinal) ||
                schema.Name.StartsWith("desktop.", StringComparison.Ordinal) ||
                schema.Name is "screen.observe" or "pointer.act" or "keyboard.act"
                    ? desktop!.Scope :
                schema.Name == CalculatorTool.Definition.Name
                    ? calculator!.Scope
                    : schema.Name.StartsWith("ui.", StringComparison.Ordinal)
                        ? graphicalSession!.Scope
                        : schema.Name.StartsWith("browser.", StringComparison.Ordinal)
                            ? "browser://session"
                            : schema.Name.StartsWith("application.", StringComparison.Ordinal)
                                ? applicationScope
                                : schema.Name == "terminal.run" || schema.Name.StartsWith("process.", StringComparison.Ordinal)
                                    ? terminalScope!
                                    : schema.Name.StartsWith("memory.", StringComparison.Ordinal) ||
                                      schema.Name.StartsWith("skill.", StringComparison.Ordinal)
                                        ? MemorySkillTools.MemoryScope
                                        : scope?.Root ?? workspace.Value.Root));
            if (turnVisionReviewTool != null && desktop != null)
                grants = grants.Append(new ScopeGrant(turnVisionReviewTool.Schema.Name, desktop.Scope));
            owner = new UserAuthority(grants, applicationApprovals: windowNavigation == null ? null : applicationApprovals);
        }
        else if (readOnlyCompanion)
        {
            tools = new RegisteredTools();
            owner = new UserAuthority(Array.Empty<ScopeGrant>());
        }
        else
        {
            tools = new RegisteredTools((FileCreationSchema.Definition, () => new FileCreate(workspace.Value, new FileVerifier())));
            owner = new UserAuthority(() => new ScopeGrant(FileCreationSchema.Definition.Name, workspace.Value.Root));
        }
        owner.ChangeMode(mode, OwnerOverride && !readOnlyCompanion && !ViewOnlyMode); authority = owner;
        var observedPolicy = new ObservedPolicy(owner.Policy, ObserveProposal);
        var taskBudget = imageReview != null ? new ExecutionBudget(visionTurns * 2, TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(90)) :
            developer != null ? UnifiedExecutionBudget :
            work && (!generalDesktop || ExtendedWorkBudget) ? WorkExecutionBudget :
            generalDesktop ? DesktopExecutionBudget :
            multiStep ? ExecutionTask.AgentBudget : ExecutionBudget.Default;
        using var task = new ExecutionTask(tools, observedPolicy, this, taskBudget, taskId: run.Id,
            prepareAuthorizedTool: generalDesktop && mode == PermissionMode.FullAccess && YieldDesktopRequested != null
                ? PrepareDesktopAsync : null);
        execution = task;
        inspected = run;
        if (isGraphical) lastGraphicalRun = run;
        Runs.Insert(0, run); thread.Runs.Add(run); pulse.Start(); Refresh();
        int visualResponses = 0;
        try
        {
            var provider = new GuardedProvider(selected.Connection!, Profiles.ToArray(), ChatGptAccounts.ToArray(), () => Interlocked.Increment(ref visualResponses));
            AgentOutcome outcome;
            int effectiveMaxTurns = work ? WorkAgentLimits.MaxTurns : AgentLimits.Default.MaxTurns;
            if (multiStep)
            {
                string agentObjective = observation?.Objective(instruction) ?? requestText;
                if (scope?.UserFolder is { } folder)
                    agentObjective += $"\n\nThe real Windows user folder {folder} is the authorized root for this task. " +
                        "Use directory_create with a relative path or fs_mkdir with the user folder prefix. For directory_list use . for the root. " +
                        "Use objective_verify for directory_create or text checks. For compound developer tasks use fs and cli tools with explicit folder paths.";
                ToolRequest? contextRequest = null;
                if (contextReview != null && scope != null)
                {
                    var contextSnapshot = await BuildSelectedProjectContextAsync(scope, selected.Config.Destination.AbsoluteUri, token);
                    if (contextSnapshot != null)
                    {
                        if (!string.Equals(contextSnapshot.ApprovedDestination, selected.Config.Destination.AbsoluteUri, StringComparison.Ordinal) ||
                            contextSnapshot.Items.Any(i => ContainsSessionSecret(i.Content)))
                        {
                            throw new ProviderFailure("Selected project context failed destination or credential safety validation.");
                        }
                        agentObjective = FormatBoundedProjectContextObjective(contextSnapshot, agentObjective);
                        if (contextSnapshot.Items.Count != 0) contextRequest = contextReview.Bind(agentObjective);
                    }
                }
                Func<AgentRequest, CancellationToken, Task<ApprovedAgentImage?>>? turnImageReview = null;
                if (coordinateTools != null && turnVisionReviewTool != null)
                {
                    turnImageReview = coordinateTools.CreateTurnImageReview(
                        turnVisionReviewTool,
                        observedPolicy,
                        this,
                        taskBudget.ApprovalWindow,
                        DateTimeOffset.UtcNow + taskBudget.Duration,
                        selected.Config.ImageRoute,
                        selected.Saved.Id,
                        selected.DisplayName,
                        agentObjective,
                        onObservationPreview: staged => HandleTurnVisionPreview(task, staged, token),
                        onActionRecorded: action => HandleTurnVisionAction(task, run, scope, action));
                }
                var effectiveLimits = imageReview != null ? new AgentLimits(visionTurns, visionTurns, 1, 64 * 1024, 32 * 1024) :
                    pureCalculator ? new AgentLimits(MaxTurns: 2, MaxActions: 1, MaxFailures: 1) :
                    developer != null ? UnifiedAgentLimits :
                    generalDesktop ? DesktopAgentLimits : work ? WorkAgentLimits : AgentLimits.Default;
                effectiveMaxTurns = effectiveLimits.MaxTurns;
                var progress = new Progress<AgentProgress>(p =>
                {
                    if (execution != task || stopped || token.IsCancellationRequested) return;
                    objectiveHub?.ReportTaskProgress(run.Id, run.Title, p, AgentRoleKind.Orchestrator, effectiveLimits.MaxTurns);
                    if (p.Action is { } action)
                    {
                        liveChatTool = null;
                        Changed(nameof(IsComputerUseAuraActive));
                        ReadEvents();
                        ApplyAction(run, action);
                        Changed(nameof(ChatActivityLabel));
                        Changed(nameof(WorkBarStatus));
                        if (scope != null) RecordSessionProjectAction(scope.Root, action);
                        return;
                    }
                    if (p.ActiveTool is { } tool)
                    {
                        liveChatTool = tool;
                        Changed(nameof(IsComputerUseAuraActive));
                        Changed(nameof(ChatActivityLabel));
                        Changed(nameof(WorkBarStatus));
                    }
                    if (p.ActiveTool != null || p.StreamDelta != null)
                        return;
                    run.Progress = p.ModelUpdate is null ? $"Provider turn {p.Turn}" : $"Provider update · {p.ModelUpdate}";
                    if (imageReview != null)
                    {
                        visionStatus = p.ModelUpdate == null ? "Sending the approved image request." : "Visual response received. Reviewing the proposed action.";
                        if (p.ModelUpdate != null) visionReply = p.ModelUpdate;
                        Changed(nameof(VisionStatus)); Changed(nameof(HasVisionReply)); Changed(nameof(VisionReply));
                    }
                    if (p.ModelUpdate is null && pending == null)
                    { run.State = "Requesting provider"; activity = run.Progress; Changed(nameof(Activity)); Changed(nameof(WorkActivity)); }
                });
                int activeStreamTurn = -1;
                int suppressedStreamTurn = -1;
                var streamBuffer = new System.Text.StringBuilder();
                void OnStreamDelta(ProviderTextDelta delta)
                {
                    if (execution != task || stopped || token.IsCancellationRequested) return;
                    if (delta.Turn != Volatile.Read(ref activeStreamTurn))
                    {
                        Volatile.Write(ref activeStreamTurn, delta.Turn);
                        streamBuffer.Clear();
                        DispatchUi(() =>
                        {
                            if (execution == task && Volatile.Read(ref activeStreamTurn) == delta.Turn) StreamingReplyText = "";
                        });
                    }
                    if (delta.IsReasoning || delta.Turn == Volatile.Read(ref suppressedStreamTurn))
                        return;
                    if (string.IsNullOrEmpty(delta.TextDelta)) return;
                    streamBuffer.Append(delta.TextDelta);
                    if (streamBuffer.Length > 32_768)
                        streamBuffer.Remove(0, streamBuffer.Length - 32_768);
                    string snapshotText = streamBuffer.ToString();
                    if (ContainsSessionSecret(snapshotText) || EntryContent.LooksSecret(snapshotText))
                    {
                        Volatile.Write(ref suppressedStreamTurn, delta.Turn);
                        DispatchUi(() =>
                        {
                            if (execution == task && Volatile.Read(ref activeStreamTurn) == delta.Turn) StreamingReplyText = "";
                        });
                        return;
                    }
                    string visibleText = AssistantReply.Clean(snapshotText);
                    DispatchUi(() =>
                    {
                        if (execution == task && !stopped && !token.IsCancellationRequested &&
                            Volatile.Read(ref activeStreamTurn) == delta.Turn && Volatile.Read(ref suppressedStreamTurn) != delta.Turn)
                        {
                            StreamingReplyText = visibleText;
                            onReplySnapshot?.Invoke(delta.Turn, visibleText);
                        }
                    });
                }
                string? effectiveEffort = selected.IsChatGpt
                    ? SelectedReasoningEffort
                    : null;
                bool offerFunctions = !conversationOnly && selected.Config.Capabilities.NativeFunctions;
                if (selected.IsChatGpt && work && scope != null && offerFunctions && imageReview == null && turnImageReview == null)
                {
                    await using var runner = new CodexCodingTaskRunner(provider, commandCatalog: commandCatalog);
                    outcome = await Task.Run(() => runner.RunAdmittedWorkAsync(task, new(agentObjective), history,
                        offerFunctions, selected.Config.Timeout, effectiveLimits, token, progress, contextRequest,
                        WaitForWorkAvailabilityAsync, OnStreamDelta, effectiveEffort));
                }
                else
                {
                    outcome = await Task.Run(() => task.RunAgentAsync(new(agentObjective), provider, history,
                        offerFunctions, selected.Config.Timeout, effectiveLimits, token, progress, imageReview,
                        contextRequest, work ? WaitForWorkAvailabilityAsync : null, turnImageReview, OnStreamDelta, effectiveEffort,
                        requireScreenshot: mode == PermissionMode.FullAccess && DesktopMonitorCapture.RequestsSave(instruction),
                        profileStillPending: () => activeDesktopOperations is { RequestedChromeProfile: not null, ConfirmedChromeProfile: null }));
                }
            }
            else
            {
                var result = await Task.Run(() => task.RunTurnAsync(new(instruction), provider, selected.Config.Timeout, token));
                outcome = new(result.Status, result.Status == ExecutionStatus.ConversationalReply ? "Text reply received." : result.Message,
                    result.Status == ExecutionStatus.ConversationalReply ? result.Message : null,
                    result.Identity == null ? [] : [new(FileCreationSchema.Definition.Name, result)], result.Failure);
            }
            ReadEvents();
            var assessment = ObjectiveAssessment.From(task.Id, outcome);
            run.ObjectiveStatus = assessment.State;
            run.State = outcome.Status.ToString();
            objectiveHub?.ReportTaskCompleted(run.Id, run.Title, outcome, AgentRoleKind.Orchestrator, effectiveMaxTurns);
            StreamingReplyText = "";
            int verified = outcome.Actions.Count(a => a.Result is
                { Status: ExecutionStatus.Verified, Evidence: not ClarificationEvidence });
            run.Detail = outcome.Status == ExecutionStatus.Verified || verified == 0 ? outcome.Summary :
                $"{outcome.Summary} {verified} earlier action(s) remain verified.";
            if (work && !isVision && outcome.Actions.Count != 0) run.Detail = assessment.Summary;
            foreach (var action in outcome.Actions)
            {
                ApplyAction(run, action);
                if (scope != null) RecordSessionProjectAction(scope.Root, action);
            }
            bool normalChat = imageReview == null && outcome.Status == ExecutionStatus.ConversationalReply;
            string modelReply = AssistantReply.Clean(outcome.ModelReply ?? "");
            if (assessment.State == ObjectiveState.Completed && outcome.Actions.All(a =>
                a.Result.Status == ExecutionStatus.Verified && a.Name is "application.launch" or "desktop.close_app" or
                    "desktop.close_window" or "desktop.verify" or "application.list" or "desktop.list_windows"))
                modelReply = AssistantReply.VerifiedWindowSequence(modelReply, VerifiedAppActions(outcome));
            if (activeDesktopOperations?.ConfirmedChromeProfile is { } confirmed)
                modelReply = AssistantReply.WithConfirmedProfile(modelReply, confirmed);
            if (coordinateTools?.SavedScreenshot is { } saved)
                modelReply = AssistantReply.WithSavedScreenshot(modelReply, saved);
            else if (coordinateTools?.ScreenshotSaveFailed == true)
                modelReply = "I captured the monitor, but Windows couldn't save and verify the PNG in Pictures.";
            bool desktopReply = outcome.Actions.Any(action => action.Name.StartsWith("desktop.", StringComparison.Ordinal) ||
                action.Name.StartsWith("cli.", StringComparison.Ordinal) || action.Name.StartsWith("fs.", StringComparison.Ordinal) ||
                action.Name.StartsWith("window.", StringComparison.Ordinal) ||
                action.Name is "application.launch" or "application.list" or "screen.observe" or "keyboard.act" or "pointer.act");
            bool userFolderReply = scope?.UserFolder != null && outcome.Status == ExecutionStatus.Verified &&
                outcome.Actions.Any(a => a.Name is "file.read" or "directory.list" or "file.search" or "file.metadata");
            bool showModelReply = imageReview == null && modelReply.Length != 0 &&
                (normalChat || !work || desktopReply || userFolderReply || assessment.State == ObjectiveState.Completed);
            bool rememberTurn = !isVision && (normalChat || outcome.Actions.Count != 0);
            string? recap = rememberTurn && !normalChat ? DescribeOutcome(outcome, assessment) : null;
            if (rememberTurn)
                thread.Messages[userMessage] = thread.Messages[userMessage] with { ContextRole = ConversationRole.User };
            if (work && normalChat) run.Detail = "Model reply received. No local action was verified.";
            if (!normalChat)
            {
                thread.Messages.Add(new("Execution · " + run.DisplayState, run.Detail)
                {
                    Run = run,
                    ContextRole = rememberTurn && !showModelReply ? ConversationRole.Assistant : null,
                    ContextSummary = !showModelReply ? recap : null
                });
            }
            if (imageReview != null)
            {
                if (outcome.ModelReply is { Length: > 0 } analysis) visionReply = analysis[..Math.Min(analysis.Length, 3000)];
                int responded = Volatile.Read(ref visualResponses);
                visionStatus = imageReview.TransfersStarted > responded
                    ? $"{run.DisplayState}. Delivery of the latest approved screenshot is unconfirmed. Responses received: {responded}."
                    : responded > 0 ? $"{run.DisplayState}. Visual responses received: {responded}." : $"{run.DisplayState}. No screenshot sent.";
            }
            else if (showModelReply)
            {
                thread.Messages.Add(new(selected.Config.ProviderId + " · model", modelReply)
                    { ContextRole = rememberTurn ? ConversationRole.Assistant : null, ContextSummary = recap });
                if (normalChat && work) thread.Messages.Add(new("Execution", run.Detail));
            }
            else
            {
                thread.Messages.Add(new("KYNOVELT", DescribeOutcome(outcome, assessment)));
            }
            if (outcome.Status == ExecutionStatus.ApprovalTimedOut)
            {
                Feedback = "Approval timed out. No action was executed.";
            }
            else if (outcome.Status is ExecutionStatus.ProviderFailed or ExecutionStatus.TimedOut)
            {
                selected.Status = "Request failed";
                if (outcome.Actions.Count == 0) RestoreSubmission();
                Feedback = outcome.Actions.Count == 0 ? "Review the error before sending again." :
                    "Review completed and failed actions before starting another task.";
            }
        }
        catch (OperationCanceledException)
        {
            run.ObjectiveStatus = ObjectiveState.Cancelled;
            run.State = "Cancelled";
            run.Detail = "Task cancelled before completion.";
            thread.Messages.Add(new("Execution · Cancelled", run.Detail) { Run = run });
            thread.Messages.Add(new("KYNOVELT", "Stopped."));
        }
        catch (ProviderFailure ex)
        {
            run.ObjectiveStatus = ObjectiveState.Failed;
            run.State = "ProviderFailed";
            run.Detail = ex.Message;
            Feedback = ex.Message;
            thread.Messages.Add(new("Execution · Provider failed", run.Detail) { Run = run });
            thread.Messages.Add(new("KYNOVELT", "The AI connection failed before I could finish."));
        }
        catch (Exception)
        {
            run.ObjectiveStatus = ObjectiveState.Unverified;
            run.State = "Unverified"; run.Detail = "The operation ended unexpectedly. Inspect the task before retrying.";
            thread.Messages.Add(new("Execution", run.Detail) { Run = run });
            thread.Messages.Add(new("KYNOVELT", "Something went wrong before I could finish."));
        }
        finally
        {
            StreamingReplyText = "";
            pulse.Stop(); pending = null; answer = null; authority = null; execution = null;
            workClarification?.Clear();
            workClarification = null;
            activeDesktopOperations?.Revoke();
            activeDesktopOperations = null;
            activeTaskFromBar = false;
            if (isGraphical) graphicalIntent = calculatorIntent = false;
            activeGraphicalWork = dedicatedGraphicalWork = false;
            if (imageReview != null) ClearVisionImage();
            else if (turnVisionReviewTool != null)
            {
                visionImagePreview = null;
                visionObservationDetails = null;
                visionStatus = "Vision uses a reviewed image from the authorized practice window.";
            }
            run.Progress = run.Steps.Count == 0 ? "" : $"{run.Steps.Count(s => s.State == "Verified")} of {run.Steps.Count} steps verified";
            run.Finished = DateTimeOffset.UtcNow;
            if (scope != null)
            {
                RecordSessionProjectEvents(scope.Root, task.Events);
                RefreshRecoveryRecords();
                if (ReferenceEquals(scope, ActiveWorkspace))
                    LoadProjectSnapshotCore(scope);
                else
                    RefreshProjectChanges();
            }
            if (work && memoryStore != null)
                RefreshMemoryAndSkills();
            WriteLocal(Snapshot());
            End();
        }
    }

    private static void ApplyAction(RunItem run, AgentAction action)
    {
        var result = action.Result;
        var step = run.Step(action.Id, action.Name);
        step.State = RunItem.Describe(result.Status.ToString());
        step.Detail = result.Message;
        if (result.Evidence is CliEvidence cli)
        {
            step.Target = cli.Command;
            step.Badge = "CLI · " + cli.Command + " · " + (cli.TimedOut ? "timeout" : cli.Running ? "running" :
                action.Name == "cli.background_stop" ? "stopped" : $"exit {cli.ExitCode}");
            step.CommandOutput = cli.DisplayOutput;
            step.Evidence = $"{cli.ElapsedMs} ms" + (cli.Pid == 0 ? "" : $" · PID {cli.Pid}");
        }
        else if (result.Evidence is ObjectiveEvidence objective)
        {
            step.Target = objective.Target;
            step.Evidence = string.Join("\n", objective.Requirements.Select(r => $"{r.Check} · {r.Target} · {r.State}"));
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is VisionAuthorizationEvidence image)
        {
            step.Target = image.Destination;
            step.Evidence = $"{image.Method}\nObservation {image.Observation:D}\nSHA-256 {image.Sha256}";
        }
        else if (result.Evidence is ProjectContextReview.ContextReviewEvidence projectContext)
        {
            step.Target = projectContext.Target;
            step.Evidence = $"{projectContext.Method}\nSHA-256 {projectContext.Digest}";
        }
        else if (result.Evidence is UiEvidence ui)
        {
            if (action.Name == "desktop.capture_screen" && result.ModelData != null)
            {
                using var frame = System.Text.Json.JsonDocument.Parse(result.ModelData);
                if (frame.RootElement.TryGetProperty("imageWidth", out var width) &&
                    frame.RootElement.TryGetProperty("imageHeight", out var height))
                    step.Badge = $"Vision · Captured {width}×{height}";
            }
            step.Target = ui.Control;
            step.Evidence = $"{ui.Method}\nPractice PID {ui.ProcessId}\n{ui.Outcome}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is CalculatorEvidence calculation)
        {
            step.Target = calculation.Target;
            step.Evidence = $"{calculation.Method}\nCalculator PID {calculation.ProcessId}\nDisplayed result {calculation.Result}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is FileReadbackEvidence e)
        {
            step.Target = e.Path;
            step.Evidence = $"{e.Method}\n{e.Path}\n{e.BytesCompared} bytes · UTF-8\nSHA-256\n{e.Sha256}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is FilesystemEvidence fs)
        {
            if (action.Name == "fs.patch") step.Badge = "Patch · " + result.Message.Replace("Updated ", "", StringComparison.Ordinal);
            step.Target = fs.Path;
            step.Evidence = fs.Method + "\n" + fs.Path + "\nObject " + fs.Identity +
                (fs.Fingerprint == null ? "" : "\nSHA-256 " + fs.Fingerprint) +
                (fs.RecoveryId is { } id ? "\nRecovery record " + id : "");
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ProcessExecutionEvidence pe)
        {
            step.Target = pe.Target;
            step.Evidence = $"{pe.Method}\nCommand {pe.CommandId} · PID {pe.ProcessId}\nExit code {pe.ExitCode} · {pe.DurationMs} ms\n" +
                $"Job Object {(pe.InJobObject ? "Yes" : "No")}\n" +
                $"Stdout {pe.StdoutBytes} B{(pe.StdoutTruncated ? " (truncated)" : "")} · Stderr {pe.StderrBytes} B{(pe.StderrTruncated ? " (truncated)" : "")}" +
                (pe.OutputRedacted ? "\nSensitive patterns scrubbed" : "") +
                $"\nSHA-256\n{pe.ExecutableSha256}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ProcessStatusEvidence ps)
        {
            step.Target = ps.Target;
            step.Evidence = $"{ps.Method}\nTracked ID {ps.AuraProcessId} · PID {ps.ProcessId}\nState {ps.LifecycleState}" +
                (ps.ExitCode is { } code ? $" · Exit code {code}" : "") +
                $"\nDuration {ps.DurationMs} ms · Job Object {(ps.InJobObject ? "Yes" : "No")}\n" +
                $"Stdout {ps.StdoutBytes} B · Stderr {ps.StderrBytes} B" +
                (string.IsNullOrWhiteSpace(ps.WindowTitle) ? "" : $"\nWindow {ps.WindowTitle}");
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ProcessOutputEvidence po)
        {
            step.Target = po.Target;
            step.Evidence = $"{po.Method}\nTracked ID {po.AuraProcessId}\nStream {po.Stream} · Lines {po.StartLine}..{po.StartLine + Math.Max(0, po.LineCount - 1)} ({po.LineCount} lines, {po.ReturnedBytes} B)" +
                (po.Truncated ? "\nTruncated" : "") +
                (po.Redacted ? "\nSensitive patterns scrubbed" : "");
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ProcessStopEvidence pstop)
        {
            step.Target = pstop.Target;
            step.Evidence = $"{pstop.Method}\nTracked ID {pstop.AuraProcessId} · PID {pstop.ProcessId}\nTerminated {(pstop.Terminated ? "Yes" : "No")}\n{pstop.Outcome}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ApplicationListEvidence al)
        {
            step.Target = al.Target;
            step.Evidence = $"{al.Method}\n{al.ApprovedCount} approved of {al.DiscoveredCount} discovered";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ApplicationLaunchEvidence alaunch)
        {
            step.Target = alaunch.DisplayName ?? alaunch.Target;
            step.Evidence = $"{alaunch.Method}\nApp {alaunch.AppId}" +
                (alaunch.ProcessId is { } pid ? $" · PID {pid}" : "") +
                (alaunch.WindowHandle is { } hwnd ? $" · HWND 0x{hwnd:X}" : "") +
                (alaunch.AuraProcessId is { } aid ? $"\nTracked ID {aid}" : "") +
                $"\nJob Object {(alaunch.InJobObject ? "Yes" : "No")}" +
                (string.IsNullOrWhiteSpace(alaunch.WindowTitle) ? "" : $"\nWindow {alaunch.WindowTitle}") +
                $"\n{alaunch.Outcome}" +
                (alaunch.Reason is { } reason ? $"\n{reason}" : "");
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ApplicationWindowEvidence aw)
        {
            step.Target = aw.Target;
            step.Evidence = $"{aw.Method}\nTracked ID {aw.AuraProcessId} · PID {aw.ProcessId}\nHWND 0x{aw.WindowHandle:X} · Foreground {(aw.ForegroundVerified ? "Yes" : "No")}" +
                (string.IsNullOrWhiteSpace(aw.WindowTitle) ? "" : $"\nWindow {aw.WindowTitle}") +
                $"\n{aw.Outcome}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ApplicationCloseEvidence ac)
        {
            step.Target = ac.Target;
            step.Evidence = $"{ac.Method}\nTracked ID {ac.AuraProcessId} · PID {ac.ProcessId}\nExited {(ac.Exited ? "Yes" : "No")}\n{ac.Outcome}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ProjectOverviewEvidence poe)
        {
            step.Target = poe.Target;
            step.Evidence = $"{poe.Method}\n{poe.Target}\nKind {poe.ProjectKind} · {poe.ManifestCount} manifest(s) · {poe.IndexedFileCount} indexed file(s)\nBuild/test runner {(poe.BuildRunnerEnabled ? "Enabled" : "Disabled")}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ProjectSearchEvidence pse)
        {
            step.Target = pse.Target;
            step.Evidence = $"{pse.Method}\n{pse.Target}\nQuery SHA-256 {pse.QueryHash}\nScanned {pse.FilesScanned} file(s) · {pse.MatchCount} match(es) · {pse.RedactedCount} secret file(s) withheld";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ProjectGitStatusEvidence pgs)
        {
            step.Target = pgs.Target;
            step.Evidence = $"{pgs.Method}\n{pgs.Target}\nRepo root verified {(pgs.RepoRootVerified ? "Yes" : "No")} · Branch {pgs.Branch}\nChanged entries {pgs.ChangedCount} · Job Object {(pgs.InJobObject ? "Yes" : "No")}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ProjectGitDiffEvidence pgd)
        {
            step.Target = pgd.Target;
            step.Evidence = $"{pgd.Method}\n{pgd.Target}\nScope {(pgd.Staged ? "Staged" : "Working tree")} · {pgd.DiffBytes:N0} B" +
                (pgd.Truncated ? " (truncated)" : "") +
                (pgd.Redacted ? " · Sensitive patterns scrubbed" : "") +
                $"\nJob Object {(pgd.InJobObject ? "Yes" : "No")}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ClarificationEvidence)
        {
            step.State = "Answered";
            step.Evidence = "The answer was bound to this action for the next model turn.";
        }
        else if (result.Evidence is WebsiteCheckEvidence site)
        {
            step.Target = site.Target;
            step.Evidence = $"{site.Method}\n{site.Target}\nSnapshot SHA-256\n{site.Snapshot}";
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is ProjectPatchEvidence ppe)
        {
            step.Target = ppe.Target;
            step.Evidence = $"{ppe.Method}\n{ppe.Target}\nObject {ppe.Identity}\nLines replaced {ppe.LinesReplaced}\nSHA-256\n{ppe.Sha256}" +
                (ppe.RecoveryId is { } rid ? $"\nRecovery record {rid}" : "");
            run.Evidence = step.Evidence;
        }
        else if (result.Evidence is MemorySkillEvidence mse)
        {
            step.Target = string.IsNullOrWhiteSpace(mse.ItemKey) ? mse.Target : $"{mse.Target} ({mse.ItemKey})";
            step.Evidence = $"{mse.Method}\n{mse.Target}\nCount {mse.Count}" +
                (string.IsNullOrWhiteSpace(mse.ItemKey) ? "" : $"\nKey {mse.ItemKey}");
            run.Evidence = step.Evidence;
        }
    }

    private string[] VerifiedAppActions(AgentOutcome outcome)
    {
        var apps = outcome.Actions
            .Where(action => action.Result.Status == ExecutionStatus.Verified)
            .Select(action => action.Result.Evidence switch
            {
                ApplicationLaunchEvidence { WindowHandle: not null } launch => (Verb: "Opened", Name: launch.DisplayName ?? ""),
                UiEvidence ui when action.Name is "desktop.focus_window" or "desktop.switch_window" or "window.focus" => (Verb: "Focused", Name: ui.Target),
                UiEvidence ui when action.Name is "desktop.close_app" or "desktop.close_window" => (Verb: "Closed", Name: ui.Target),
                UiEvidence ui when action.Name == DesktopGlobalHotkey.Name => (Verb: "Sent", Name: ui.Target),
                _ => (Verb: "", Name: "")
            })
            .Where(app => app.Name is { Length: > 0 and <= 90 } && !app.Name.Any(char.IsControl) &&
                !ContainsSessionSecret(app.Name) && !EntryContent.LooksSecret(app.Name))
            .Distinct().Take(5)
            .Select(app => $"{app.Verb} {app.Name}.");
        return apps.ToArray();
    }

    private string DescribeOutcome(AgentOutcome outcome, ObjectiveAssessment assessment)
    {
        if (outcome.Status == ExecutionStatus.Cancelled) return "Stopped.";
        var actions = VerifiedAppActions(outcome);
        string summary = actions.Length == 0 ? "" : string.Join(" ", actions) + " ";
        if (outcome.Actions.Count == 1 && outcome.Actions[0].Result.Status == ExecutionStatus.Verified &&
            outcome.Actions[0].Name is "directory.create" or "file.create")
            return outcome.Actions[0].Name == "directory.create" ? "Created the requested folder." : "Created the requested file.";
        if (assessment.State == ObjectiveState.Completed)
            return actions.Length == 0 ? "Done." : summary.TrimEnd();
        if (outcome.Status == ExecutionStatus.Verified && actions.Length > 0) return summary.TrimEnd();
        if (outcome.Status == ExecutionStatus.Verified && outcome.Actions.Any(action => action.Name == "desktop.capture_screen" &&
            action.Result.ModelData?.Contains("\"imagePendingReview\":true", StringComparison.Ordinal) == true))
            return "Captured the active monitor.";
        if (outcome.Status == ExecutionStatus.Verified && outcome.Actions.Any(action => action.Name == "desktop.list_windows"))
            return "Listed the open applications.";
        return summary + (outcome.Failure switch
        {
            FailureKind.DesktopElevationMismatch => DesktopWindowNavigation.ElevatedBlock,
            FailureKind.DesktopFocusChanged or FailureKind.DesktopFocusUnavailable =>
                "I lost access to the window before I could finish.",
            FailureKind.UserDenied or FailureKind.ApprovalExpired =>
                "I stopped when the action wasn't approved.",
            FailureKind.Provider when outcome.Summary == "Provider returned no final text or action." =>
                "I didn't receive a final reply.",
            FailureKind.Provider or FailureKind.Network =>
                "The AI connection ended before I could finish.",
            _ when outcome.Status == ExecutionStatus.ConversationalReply => "I didn't get a usable reply.",
            FailureKind.Verification => "The last action's effect could not be verified.",
            FailureKind.ScopeOrPermission => "The requested action was outside the allowed workspace or permissions.",
            FailureKind.Budget => "The task reached its execution limit before I could finish.",
            _ when outcome.Actions.LastOrDefault()?.Result.Message == "Destination already exists." =>
                "That name already exists, so I left it unchanged.",
            _ when outcome.Actions.LastOrDefault()?.Name == "directory.create" => "I couldn't create the folder at the requested location.",
            _ => "I couldn't verify that the requested task finished."
        });
    }

    private ConversationMessage[] ConversationHistory(ThreadItem source)
    {
        var history = new List<ConversationMessage>();
        Message? prompt = null;
        foreach (var message in source.Messages.TakeLast(40))
        {
            if (message.IsUser)
            {
                prompt = message.ContextRole == ConversationRole.User ? message : null;
                continue;
            }
            if (prompt == null || message.ContextRole != ConversationRole.Assistant) continue;

            string answer = message.ContextSummary is { } recap
                ? message.IsModel ? $"{BoundReply(message.DisplayText)}\n{AssistantReply.Clean(recap)}" : AssistantReply.Clean(recap)
                : BoundReply(message.DisplayText);
            if (!ContainsSessionSecret(prompt.Text) && !EntryContent.LooksSecret(prompt.Text) &&
                !ContainsSessionSecret(answer) && !EntryContent.LooksSecret(answer) &&
                (!message.IsModel || !ContainsSessionSecret(message.Text) && !EntryContent.LooksSecret(message.Text)))
            {
                history.Add(new(ConversationRole.User, prompt.Text));
                history.Add(new(ConversationRole.Assistant, answer));
            }
            prompt = null;
        }
        return history.TakeLast(16).ToArray();

        static string BoundReply(string text) => text.Length <= 4000 ? text : text[..4000];
    }

    private ThreadItem? activeRunThread;

    private void Begin(string state, CancellationToken requestCancellation = default)
    {
        cancel = requestCancellation.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(requestCancellation) : new();
        busy = true; activity = state;
        if (activeRunThread != null) activeRunThread.IsActive = false;
        activeRunThread = thread;
        activeRunThread.IsActive = true;
        Refresh();
    }
    private void End()
    {
        liveChatTool = null;
        Changed(nameof(IsComputerUseAuraActive));
        cancel?.Dispose(); cancel = null; busy = false; activeTaskFromBar = false; foregroundAttention = "";
        if (activeRunThread != null) { activeRunThread.IsActive = false; activeRunThread = null; }
        activity = stopped ? "Emergency stopped" : paused ? "Paused for new objectives" : "Idle"; Refresh();
    }
    private void ObserveProposal(ApprovalRequest request)
    {
        ui.Invoke(() => { if (execution?.Id == request.Action.TaskId && !stopped) inspected?.Observe(request); });
    }
    private void ReadEvents()
    {
        if (HasActiveChatRun)
        {
            Changed(nameof(ChatActivityLabel));
            Changed(nameof(WorkBarStatus));
        }
        if (execution == null || inspected == null) return;
        foreach (var active in inspected.Steps.Where(step => step.IsActiveStep)) active.Tick();
        var events = execution.Events;
        foreach (var e in events.Skip(inspected.Events.Count))
        {
            var display = RunItem.Describe(e.State.ToString());
            inspected.State = e.State == ActionState.Verified ? "Action verified" : e.State.ToString();
            if (e.RegisteredTool != null)
            {
                var card = inspected.Step(e.ActionId, e.RegisteredTool);
                card.State = display;
                card.UpdateElapsed(e.State, e.Timestamp);
            }
            inspected.Events.Add($"{e.Timestamp.ToLocalTime():HH:mm:ss}    {display}");
            AppendHudLog(e.RegisteredTool != null ? "Tool" : "Execution", e.State == ActionState.Failed ? "WARN" : "INFO",
                e.RegisteredTool != null ? $"{e.RegisteredTool}: {display}" : display);
            if (!stopped) activity = inspected.DisplayState;
            Changed(nameof(Activity)); Changed(nameof(WorkActivity));
            Changed(nameof(AiCoreState)); Changed(nameof(AiCoreStateLabel));
            SyncTimelineAndQueue();
        }
    }
    public async Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
    {
        var completion = new TaskCompletionSource<ApprovalResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await ui.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (stopped || closing || execution?.Id != request.Action.TaskId)
            {
                completion.TrySetResult(null);
                return;
            }
            pending = request; reviewToken = token; answer = completion; inspector = true;
            if (page is not ("Conversation" or "Work" or "Terminal" or "Projects" or "Editor"))
                page = behavior.PreferWorkMode && CanOpenWorkMode ? "Work" : "Conversation";
            ReadEvents();
            if (AwaitingClarification)
            {
                activity = "Waiting for your answer";
                if (inspected != null) inspected.State = activity;
            }
            if (ActiveAgents.Count > 0)
            {
                int idx = ObjectiveHub.MapToolToRole(request.Action.Tool) switch
                {
                    AgentRoleKind.Code => 1,
                    AgentRoleKind.ComputerUse or AgentRoleKind.System => 2,
                    AgentRoleKind.Browser => 3,
                    _ => 0
                };
                if (idx < ActiveAgents.Count)
                {
                    ActiveAgents[idx].Status = "WaitingForApproval";
                    ActiveAgents[idx].CurrentTask = $"Awaiting approval: {request.Action.Tool}";
                    ActiveAgents[idx].IsRunning = true;
                }
            }
            Refresh();
            AddHudNotification("Approval Required", PendingReviewSummary, HudSeverity.Warning);
            AppendHudLog("Security", "WARN", PendingReviewSummary);
            NotifyHiddenPendingApproval();
            _ = SpeakReviewAsync(request, completion.Task, token);
        });
        try { return await completion.Task.WaitAsync(token); }
        finally
        {
            if (!completion.Task.IsCompleted)
            {
                completion.TrySetResult(null);
                _ = ui.BeginInvoke(() =>
                {
                    if (ReferenceEquals(pending, request))
                    {
                        pending = null;
                        answer = null;
                        Refresh();
                    }
                });
            }
        }
    }
    public bool Decide(ApprovalRequest? displayed, bool approve) => CompleteReview(displayed, approve, null);

    internal static bool IsCompanionReadTool(ToolSchema tool) => tool.Name is
        "window.list" or "window.observe" or "desktop.list_windows" or "screen.observe" or
        "ui.tree" or "application.list" or "process.status" or "file.read" or "file.metadata" or "file.search" or
        "directory.list" or "project.overview" or "project.search_text" or "project.git_status" or "project.git_diff" or
        "project.check_source" or "project.check_website" or "browser.inspect" or "browser.screenshot" or "work.ask_user";

    private bool CanReviewInCompanion(ApprovalRequest? request) =>
        DesktopCompanionActive && CompanionDesktopAvailable && request is { Action.Risk: not Risk.HighImpact } &&
        !AwaitingClarification;

    private bool CompleteReview(ApprovalRequest? displayed, bool approve, string? clarification, bool rememberApplication = false)
    {
        ui.VerifyAccess();
        if (!CanReview || (!ForegroundGraphics && !CanReviewInCompanion(displayed)) ||
            displayed == null || pending != displayed || answer == null) return false;
        string? reply = null;
        if (approve && AwaitingClarification)
        {
            if (clarification == null || workClarification == null || !ReferenceEquals(pending, displayed)) return false;
            reply = workClarification.PrepareAnswer(clarification);
            if (reply == null)
            {
                clarificationNotice = "Enter a short answer without credentials or other protected information.";
                Changed(nameof(ClarificationNotice));
                return false;
            }
        }
        var receipt = approve ? (rememberApplication ? authority!.ApproveApplicationForSession(displayed) : authority!.Approve(displayed)) : null;
        if (receipt != null && reply != null) workClarification!.Stage(displayed.Action, reply);
        answer.TrySetResult(receipt); pending = null; answer = null; Refresh();
        return !approve || receipt != null;
    }
    public void CancelCurrent()
    {
        ui.VerifyAccess(); thread.Session.DiscardAmendment(); cancel?.Cancel(); cliSession.StopAll();
        workClarification?.Clear();
        pending = null; answer = null; Refresh();
    }
    public void EmergencyStop()
    {
        ui.VerifyAccess(); stopped = true; activity = "Emergency stopped";
        applicationApprovals.Clear();
        recorder.RequestStop();
        execution?.Stop(); processRegistry.EmergencyStop(); StopHudServices(); CancelCurrent();
        ResetAgentCards(emergency: true);
        activeDesktopOperations?.Revoke();
        RevokeDesktopWindows();
        StopCodex();
        RevokeCalculatorAccess();
        CloseGraphicalPractice();
        AppendHudLog("Security", "ALERT", "Emergency Stop engaged. All execution halted.");
        AddHudNotification("Emergency Stop", "All execution halted and device grants revoked.", HudSeverity.Alert);
        Feedback = "Stopped. Start a new conversation to allow new requests."; Refresh();
    }

    private bool PruneEnrolledWindows()
    {
        if (enrolledWindows.Count == 0) return false;
        bool removed = false;
        for (int i = enrolledWindows.Count - 1; i >= 0; i--)
        {
            var target = enrolledWindows[i];
            bool valid = false;
            try
            {
                if (!target.IsDisposed)
                {
                    target.Require();
                    valid = true;
                }
            }
            catch (RejectedRequest) { }
            if (!valid)
            {
                target.Dispose();
                enrolledWindows.RemoveAt(i);
                removed = true;
            }
        }
        if (removed)
        {
            DesktopPreview = null;
            if (desktopVision != null) ClearVisionImage();
            if (enrolledWindows.Count == 0)
            {
                windowProfile = null;
                activeDesktopOperations?.Revoke();
                WindowNotice = "";
            }
        }
        return removed;
    }

    internal void RevokeDesktopAccess()
    {
        ui.VerifyAccess();
        activeDesktopOperations?.Revoke();
        RevokeDesktopWindows();
    }

    private static readonly ExecutionBudget UnifiedExecutionBudget = new(100, TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(2));
    private static readonly AgentLimits UnifiedAgentLimits = new(MaxTurns: 40, MaxActions: 60, MaxFailures: 8, MaxContextBytes: 384 * 1024);
    private static readonly ExecutionBudget DesktopExecutionBudget = new(40, TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(2));
    private static readonly AgentLimits DesktopAgentLimits = new(MaxTurns: 28, MaxActions: 36, MaxFailures: 4);

    private void StageDesktopVisionObservation(VisionObservation obs)
    {
        DispatchUi(() =>
        {
            if (closing || stopped) return;
            visionObservationDetails = obs.Describe();
            visionStatus = "Screenshot captured locally.";
            Changed(nameof(VisionObservationDetails));
            Changed(nameof(VisionStatus));
        });
    }

    private void HandleTurnVisionPreview(ExecutionTask task, VisionObservation? staged, CancellationToken token)
    {
        if (staged == null)
        {
            DispatchUi(() =>
            {
                if (execution != task) return;
                visionImagePreview = null;
                visionObservationDetails = null;
                visionStatus = "Vision uses a reviewed image from the authorized practice window.";
                Changed(nameof(VisionImagePreview));
                Changed(nameof(VisionObservationDetails));
                Changed(nameof(VisionStatus));
                Changed(nameof(IsReviewingVisionImage));
                Changed(nameof(ReviewApprovalLabel));
            });
            return;
        }

        if (closing || token.IsCancellationRequested) return;
        var bitmap = VisionImageEncoder.DecodePreview(staged.Png);
        string details = staged.Describe();
        try
        {
            if (closing || token.IsCancellationRequested) return;
            ui.Invoke(() =>
            {
                if (closing || execution != task || stopped) return;
                visionImagePreview = bitmap;
                visionObservationDetails = details;
                visionStatus = "Screenshot captured locally. Awaiting the exact transfer review.";
                Changed(nameof(VisionImagePreview));
                Changed(nameof(VisionObservationDetails));
                Changed(nameof(VisionStatus));
                Changed(nameof(IsReviewingVisionImage));
                Changed(nameof(ReviewApprovalLabel));
            }, DispatcherPriority.Normal, token);
        }
        catch (OperationCanceledException) { }
    }

    private void HandleTurnVisionAction(ExecutionTask task, RunItem run, AuthorizedWorkspace? scope, AgentAction action)
    {
        DispatchUi(() =>
        {
            if (closing || execution != task || stopped) return;
            ReadEvents();
            ApplyAction(run, action);
            if (scope != null) RecordSessionProjectAction(scope.Root, action);
        });
    }
    public async ValueTask DisposeAsync()
    {
        ui.VerifyAccess();
        closing = true;
        applicationDiscoveryLifetime.Cancel();
        paused = true;
        EmergencyStop();
        if (recorder.Active) await Task.WhenAny(recorder.StopAsync(), Task.Delay(TimeSpan.FromSeconds(3)));
        await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(2)));
        await Task.WhenAny(codexShutdown, Task.Delay(TimeSpan.FromSeconds(2)));
        pulse.Stop();
        processRegistry.Changed -= OnProcessRegistryChanged;
        cliSession.Dispose();
        processRegistry.Dispose();
        try { if (store != null && !store.NeedsReset) WriteLocal(Snapshot()); }
        catch (ObjectDisposedException) { }
        foreach (var p in Profiles) p.Dispose();
        profile = null; Profiles.Clear(); ClearChatGpt();
        store?.Dispose();
        DisposeBackgroundServices();
        DisposeHud();
        Refresh();
        chatGptOAuth.Dispose(); chatGptPlan.Dispose();
    }


    private sealed class ObservedPolicy(IActionPolicy policy, Action<ApprovalRequest> observed) : IActionPolicy
    {
        public ApprovalRequest Evaluate(ActionBinding action, TimeSpan lifetime)
        {
            var request = policy.Evaluate(action, lifetime); observed(request); return request;
        }
        public bool Consume(ApprovalRequest request, ActionBinding action, ApprovalResponse? response) => policy.Consume(request, action, response);
        public void Close(ApprovalRequest request) => policy.Close(request);
    }
}
