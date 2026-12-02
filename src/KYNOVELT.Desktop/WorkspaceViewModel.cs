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
    private readonly Func<ProviderConfiguration, SessionCredential, IDesktopConnection> connect;
    private readonly DispatcherTimer pulse;
    private string page = "Conversation", feedback = "", input = "", activity = "Idle";
    private bool busy, stopped, closing, inspector = true;
    private ThreadItem thread = new();
    private SessionProfile? profile;
    private PermissionMode mode;
    private RunItem? inspected;
    private ApprovalRequest? pending;
    private TaskCompletionSource<ApprovalResponse?>? answer;
    private CancellationToken reviewToken;
    private UserAuthority? authority;
    private ExecutionTask? execution;
    private CancellationTokenSource? cancel;
    private Task operation = Task.CompletedTask;

    public WorkspaceViewModel(Dispatcher ui, Func<ProviderConfiguration, SessionCredential, IDesktopConnection>? connect = null, LocalStore? store = null,
        Func<ProviderKind, string, int, CancellationToken, Task<IReadOnlyList<CatalogModel>>>? listModels = null,
        ChatGptOAuth? chatGptOAuth = null, ChatGptPlanClient? chatGptPlan = null,
        Func<CancellationToken, Task<CodexProbe>>? probeCodex = null,
        BackgroundServices? backgroundServices = null)
    {
        this.ui = ui;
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
        Terminal = new(() => Navigate("Terminal"), () => Editable);
        ComputerUse = new(() => Navigate("Computer use"), () => Editable);
        RevokeGraphical = new(RevokeGraphicalAccess, () => HasGraphicalGrant);
        History = new(() => Navigate("Task history"), () => Editable);
        Chat = new(() => SelectWorkMode(false), () => Editable);
        Work = new(() => SelectWorkMode(true), () => Editable && ComputerUseEnabled);
        OpenFloatingWork = new(RequestFloatingWork, () => ComputerUseEnabled && !closing);
        SubmitWork = new(() => _ = SubmitComposerAsync(), () => InWorkMode && WorkProviderReady && CanSend);
        OpenFullWorkspace = new(() => RestoreRequested?.Invoke(), () => !closing);
        ToggleInspector = new(() => { if (pending == null) { inspector = !inspector; Refresh(); } });
        Send = new(() => _ = SubmitComposerAsync(), () => CanSend && (!InWorkMode || WorkProviderReady));
        Cancel = new(CancelCurrent, () => busy);
        Emergency = new(EmergencyStop, () => !stopped && !closing);
        Test = new(() => _ = TestAsync(), () => Editable && profile is { IsChatGpt: false, Connection: not null } && !stopped);
        InitializeTerminal();
        InitializeProject();
        InitializeBackground(backgroundServices);
        pulse = new DispatcherTimer(TimeSpan.FromMilliseconds(90), DispatcherPriority.Background, (_, _) => ReadEvents(), ui);
        pulse.Stop();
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
        get => !graphicalIntent && !calculatorIntent && !visionIntent && profile != null && thread.ContextProfile == profile.Config.Credential.Id;
        set
        {
            if (CanConfigureContext && profile != null && IncludeContext != value)
            {
                thread.ContextProfile = value ? profile.Config.Credential.Id : null;
                Changed();
            }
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
        (!visionIntent || CanBeginVisionObjective) &&
        profile.Connection is not ChatGptConnection { CanGenerate: false } && !string.IsNullOrWhiteSpace(input);
    public bool CanReview => pending != null && !reviewToken.IsCancellationRequested && !stopped;
    public string Activity => activity;
    public string ConnectionState => profile?.Connection is ChatGptConnection plan ? plan.StateLabel : profile?.Status ?? "Not configured";
    public string ModeLabel => Label(mode);
    public string Feedback { get => feedback; private set => Set(ref feedback, value); }
    public RunItem? Inspected => inspected;
    public ApprovalRequest? Pending => pending;
    public string Input { get => input; set { if (Set(ref input, value)) { Changed(nameof(CanSend)); CommandManager.InvalidateRequerySuggested(); } } }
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
            thread.Draft = input; thread = value; Input = value.Draft; inspected = value.Runs.LastOrDefault();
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
        ui.VerifyAccess(); SyncProjectState(); NotifyTerminalStateChanged(); SyncBackgroundState(); Changed(""); CommandManager.InvalidateRequerySuggested();
    }
    private void Navigate(string destination)
    {
        if (destination is not ("Conversation" or "Work")) graphicalIntent = visionIntent = calculatorIntent = false;
        page = destination;
        Refresh();
    }
    public void NewThread()
    {
        if (!Editable) return;
        var next = new ThreadItem();
        Threads.Insert(0, next); SelectedThread = next;
        stopped = false; mode = PermissionMode.AskMe; activity = paused ? "Paused for new objectives" : "Idle"; Feedback = "";
        if (!processRegistry.IsDisposed) processRegistry.ResetEmergencyStop();
        Refresh();
    }
    public void ShowRun(RunItem item)
    {
        if (!Editable || !Runs.Contains(item)) return;
        SelectedThread = Threads.First(t => t.Runs.Contains(item));
        inspected = item; inspector = true; Navigate("Conversation");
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
        if (InWorkMode && !WorkProviderReady) return Task.CompletedTask;
        return SubmitAsync(conversationOnly: !InWorkMode && !(graphicalIntent || calculatorIntent || visionIntent));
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
        return operation = RunAsync(profile!, input.Trim(), InWorkMode, conversationOnly);
    }

    private async Task RunAsync(SessionProfile selected, string instruction, bool work, bool conversationOnly)
    {
        bool isVision = visionIntent && graphicalSession != null;
        var visionTarget = isVision ? graphicalSession : null;
        var history = !(visionIntent || graphicalIntent || calculatorIntent) && IncludeContext ? ConversationHistory(thread) : [];
        visionReply = null;
        activeGraphicalWork = isVision;
        dedicatedGraphicalWork = isVision;
        Begin(isVision ? "Capturing visual observation" : "Requesting provider");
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
                End();
                return;
            }
        }
        Feedback = ""; Input = ""; page = work ? "Work" : "Conversation";
        if (Empty) thread.Title = instruction.Length <= 32 ? instruction : instruction[..32] + "…";
        int userMessage = thread.Messages.Count;
        thread.Messages.Add(new("You", instruction));
        var workspace = new Lazy<Workspace>(Workspace.Create);
        bool multiStep = selected.Connection is IAgentProvider;
        AuthorizedWorkspace? syntheticScope = null;
        if (work && ActiveWorkspace == null)
        {
            try { syntheticScope = workspace.Value.OpenIsolatedFiles(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RejectedRequest)
            {
                if (workspace.IsValueCreated) workspace.Value.Dispose();
                Input = instruction;
                thread.Messages.RemoveAt(userMessage);
                Feedback = "Windows could not prepare an isolated workspace. Select an authorized folder to continue.";
                End();
                return;
            }
        }
        var scope = multiStep && !isVision && !conversationOnly ? ActiveWorkspace ?? syntheticScope : null;
        IToolRegistry tools;
        UserAuthority owner;
        ProjectContextReview? contextReview = null;
        bool isGraphical = isVision;
        bool pureCalculator = false;
        if (conversationOnly)
        {
            tools = new RegisteredTools();
            owner = new UserAuthority(Array.Empty<ScopeGrant>());
        }
        else if (visionTarget != null && imageReview != null)
        {
            tools = VisionGroundedTool.Register(visionTarget, () => imageReview.Observation, imageReview, ContainsSessionSecret, TimeProvider.System);
            owner = new UserAuthority(tools.Declarations.Select(schema => new ScopeGrant(schema.Name, visionTarget.Scope)));
            graphicalControls = [];
            GraphicalSelectedControl = null;
            graphicalPreview = null;
            graphicalCaptureDescription = null;
        }
        else if (multiStep)
        {
            var registries = new List<IToolRegistry>();
            if (scope != null)
            {
                registries.Add(FilesystemTool.Register(scope, recoveryJournal, ShareFilePages ? selected.Config.Destination.AbsoluteUri : null, ContainsSessionSecret, includeArchives: work));
                if (syntheticScope == null) registries.Add(ProjectTool.Register(scope, recoveryJournal, processRegistry, commandCatalog, ShareFilePages ? selected.Config.Destination.AbsoluteUri : null, ContainsSessionSecret));
                if (IncludeProjectContext)
                {
                    contextReview = new ProjectContextReview(scope.Root, selected.Config.Destination.AbsoluteUri,
                        selected.DisplayName, selected.Config.Model);
                    registries.Add(new RegisteredTools((ProjectContextReview.Definition, () => contextReview)));
                    IncludeProjectContext = false;
                }
            }

            string? terminalScope = null;
            string applicationScope = "applications://approved";
            bool hasTerminalOrApp = AllowTerminalExecution || AllowApplicationControl;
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
                    AllowApplicationControl));
            }

            bool hasCalculator = false;
            bool hasGraphical = false;
            if (ComputerUseEnabled && ForegroundGraphics)
            {
                if (calculatorAuthorized && calculator is { IsDisposed: false } calculationTarget)
                {
                    registries.Add(new RegisteredTools((CalculatorTool.Definition, () => new CalculatorTool(calculationTarget, graphicalWorker))));
                    hasCalculator = true;
                }
                if (graphicalSession is { Revoked: false } graphics)
                {
                    graphics.InvalidateObservations();
                    registries.Add(GraphicalTool.Register(graphics, ContainsSessionSecret));
                    graphicalControls = [];
                    GraphicalSelectedControl = null;
                    graphicalPreview = null;
                    graphicalCaptureDescription = null;
                    hasGraphical = true;
                }
            }

            if (registries.Count == 0)
                registries.Add(new RegisteredTools((FileCreationSchema.Definition, () => new FileCreate(workspace.Value, new FileVerifier()))));

            isGraphical = hasCalculator || hasGraphical;
            bool hasNonGraphical = scope != null || hasTerminalOrApp;
            activeGraphicalWork = isGraphical;
            dedicatedGraphicalWork = isGraphical && !hasNonGraphical;
            pureCalculator = hasCalculator && !hasGraphical && !hasNonGraphical;

            tools = new CompositeToolRegistry([.. registries]);
            owner = new UserAuthority(tools.Declarations.Select(schema => new ScopeGrant(
                schema.Name,
                schema.Name == CalculatorTool.Definition.Name
                    ? calculator!.Scope
                    : schema.Name.StartsWith("ui.", StringComparison.Ordinal)
                        ? graphicalSession!.Scope
                        : schema.Name.StartsWith("application.", StringComparison.Ordinal)
                            ? applicationScope
                            : schema.Name == "terminal.run" || schema.Name.StartsWith("process.", StringComparison.Ordinal)
                                ? terminalScope!
                                : scope?.Root ?? workspace.Value.Root)));
        }
        else
        {
            tools = new RegisteredTools((FileCreationSchema.Definition, () => new FileCreate(workspace.Value, new FileVerifier())));
            owner = new UserAuthority(() => new ScopeGrant(FileCreationSchema.Definition.Name, workspace.Value.Root));
        }
        owner.ChangeMode(mode); authority = owner;
        using var task = new ExecutionTask(tools, new ObservedPolicy(owner.Policy, ObserveProposal), this,
            imageReview != null ? new ExecutionBudget(visionTurns * 2, TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(90)) :
            work ? WorkExecutionBudget : multiStep ? ExecutionTask.AgentBudget : ExecutionBudget.Default);
        execution = task;
        var run = new RunItem(instruction, selected.Label, task.Id); inspected = run;
        if (isGraphical) lastGraphicalRun = run;
        Runs.Insert(0, run); thread.Runs.Add(run); pulse.Start(); Refresh();
        int visualResponses = 0;
        try
        {
            var provider = new GuardedProvider(selected.Connection!, Profiles.ToArray(), ChatGptAccounts.ToArray(), () => Interlocked.Increment(ref visualResponses));
            AgentOutcome outcome;
            if (multiStep)
            {
                string agentObjective = observation?.Objective(instruction) ?? instruction;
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
                        agentObjective = FormatBoundedProjectContextObjective(contextSnapshot, instruction);
                        if (contextSnapshot.Items.Count != 0) contextRequest = contextReview.Bind(agentObjective);
                    }
                }
                var progress = new Progress<AgentProgress>(p =>
                {
                    if (execution != task || stopped || token.IsCancellationRequested) return;
                    if (p.Action is { } action)
                    {
                        ReadEvents();
                        ApplyAction(run, action);
                        if (scope != null) RecordSessionProjectAction(scope.Root, action);
                        return;
                    }
                    run.Progress = p.ModelUpdate is null ? $"Provider turn {p.Turn}" : $"Provider update · {p.ModelUpdate}";
                    if (imageReview != null)
                    {
                        visionStatus = p.ModelUpdate == null ? "Sending the approved image request." : "Visual response received. Reviewing the proposed action.";
                        if (p.ModelUpdate != null) visionReply = p.ModelUpdate;
                        Changed(nameof(VisionStatus)); Changed(nameof(HasVisionReply)); Changed(nameof(VisionReply));
                    }
                    if (p.ModelUpdate is null && pending == null)
                    { run.State = "Requesting provider"; activity = run.Progress; Changed(nameof(Activity)); }
                });
                outcome = await Task.Run(() => task.RunAgentAsync(new(agentObjective), provider, history,
                    !conversationOnly && selected.Config.Capabilities.NativeFunctions, selected.Config.Timeout,
                    imageReview != null ? new AgentLimits(visionTurns, visionTurns, 1, 64 * 1024, 32 * 1024) :
                    pureCalculator ? new AgentLimits(MaxTurns: 2, MaxActions: 1, MaxFailures: 1) :
                    work ? WorkAgentLimits : AgentLimits.Default,
                    token, progress, imageReview, contextRequest, work ? WaitForWorkAvailabilityAsync : null));
            }
            else
            {
                var result = await Task.Run(() => task.RunTurnAsync(new(instruction), provider, selected.Config.Timeout, token));
                outcome = new(result.Status, result.Status == ExecutionStatus.ConversationalReply ? "Text reply received." : result.Message,
                    result.Status == ExecutionStatus.ConversationalReply ? result.Message : null,
                    result.Identity == null ? [] : [new(FileCreationSchema.Definition.Name, result)], result.Failure);
            }
            ReadEvents();
            run.State = outcome.Status.ToString();
            int verified = outcome.Actions.Count(a => a.Result.Status == ExecutionStatus.Verified);
            run.Detail = outcome.Status == ExecutionStatus.Verified || verified == 0 ? outcome.Summary :
                $"{outcome.Summary} {verified} earlier action(s) remain verified.";
            foreach (var action in outcome.Actions)
            {
                ApplyAction(run, action);
                if (scope != null) RecordSessionProjectAction(scope.Root, action);
            }
            bool normalChat = imageReview == null && outcome.Status == ExecutionStatus.ConversationalReply;
            if (!normalChat) thread.Messages.Add(new("Execution · " + run.DisplayState, run.Detail));
            if (imageReview != null)
            {
                if (outcome.ModelReply is { Length: > 0 } analysis) visionReply = analysis[..Math.Min(analysis.Length, 3000)];
                int responded = Volatile.Read(ref visualResponses);
                visionStatus = imageReview.TransfersStarted > responded
                    ? $"{run.DisplayState}. Delivery of the latest approved screenshot is unconfirmed. Responses received: {responded}."
                    : responded > 0 ? $"{run.DisplayState}. Visual responses received: {responded}." : $"{run.DisplayState}. No screenshot sent.";
            }
            else if (outcome.ModelReply is string reply)
            {
                if (normalChat) thread.Messages[userMessage] = thread.Messages[userMessage] with { ContextRole = ConversationRole.User };
                thread.Messages.Add(new(selected.Config.ProviderId + " · model", reply)
                    { ContextRole = normalChat ? ConversationRole.Assistant : null });
            }
            if (outcome.Status is ExecutionStatus.ProviderFailed or ExecutionStatus.TimedOut)
            {
                selected.Status = "Request failed";
                if (outcome.Actions.Count == 0 && Input.Length == 0) Input = instruction;
                Feedback = outcome.Actions.Count == 0 ? "Review the error before sending again." :
                    "Review completed and failed actions before starting another task.";
            }
        }
        catch (OperationCanceledException)
        {
            run.State = "Cancelled";
            run.Detail = "Task cancelled before completion.";
            thread.Messages.Add(new("Execution · Cancelled", run.Detail));
        }
        catch (ProviderFailure ex)
        {
            run.State = "ProviderFailed";
            run.Detail = ex.Message;
            Feedback = ex.Message;
            thread.Messages.Add(new("Execution · Provider failed", run.Detail));
        }
        catch (Exception)
        {
            run.State = "Unverified"; run.Detail = "The operation ended unexpectedly. Inspect the task before retrying.";
            thread.Messages.Add(new("Execution", run.Detail));
        }
        finally
        {
            pulse.Stop(); pending = null; answer = null; authority = null; execution = null;
            if (isGraphical) graphicalIntent = calculatorIntent = false;
            activeGraphicalWork = dedicatedGraphicalWork = false;
            if (imageReview != null) ClearVisionImage();
            run.Progress = "";
            run.Finished = DateTimeOffset.UtcNow;
            if (workspace.IsValueCreated) workspace.Value.Dispose();
            if (scope != null)
            {
                RecordSessionProjectEvents(scope.Root, task.Events);
                RefreshRecoveryRecords();
                if (ReferenceEquals(scope, ActiveWorkspace))
                    LoadProjectSnapshotCore(scope);
                else
                    RefreshProjectChanges();
            }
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
        if (result.Evidence is VisionAuthorizationEvidence image)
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
            step.Target = alaunch.Target;
            step.Evidence = $"{alaunch.Method}\nApp {alaunch.AppId}" +
                (alaunch.ProcessId is { } pid ? $" · PID {pid}" : "") +
                (alaunch.AuraProcessId is { } aid ? $"\nTracked ID {aid}" : "") +
                $"\nJob Object {(alaunch.InJobObject ? "Yes" : "No")}" +
                (string.IsNullOrWhiteSpace(alaunch.WindowTitle) ? "" : $"\nWindow {alaunch.WindowTitle}") +
                $"\n{alaunch.Outcome}";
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
        else if (result.Evidence is ProjectPatchEvidence ppe)
        {
            step.Target = ppe.Target;
            step.Evidence = $"{ppe.Method}\n{ppe.Target}\nObject {ppe.Identity}\nLines replaced {ppe.LinesReplaced}\nSHA-256\n{ppe.Sha256}" +
                (ppe.RecoveryId is { } rid ? $"\nRecovery record {rid}" : "");
            run.Evidence = step.Evidence;
        }
    }

    private static ConversationMessage[] ConversationHistory(ThreadItem source)
    {
        var messages = source.Messages;
        var history = new List<ConversationMessage>();
        for (int i = Math.Max(0, messages.Count - 40); i + 1 < messages.Count; i++)
        {
            if (messages[i].ContextRole != ConversationRole.User || messages[i + 1].ContextRole != ConversationRole.Assistant)
                continue;
            history.Add(new(ConversationRole.User, messages[i].Text));
            history.Add(new(ConversationRole.Assistant, messages[++i].Text));
        }
        return history.ToArray();
    }

    private void Begin(string state)
    {
        cancel = new(); busy = true; activity = state; Refresh();
    }
    private void End()
    {
        cancel?.Dispose(); cancel = null; busy = false; activity = stopped ? "Emergency stopped" : paused ? "Paused for new objectives" : "Idle"; Refresh();
    }
    private void ObserveProposal(ApprovalRequest request)
    {
        ui.Invoke(() => { inspected?.Observe(request); });
    }
    private void ReadEvents()
    {
        if (execution == null || inspected == null) return;
        var events = execution.Events;
        foreach (var e in events.Skip(inspected.Events.Count))
        {
            var display = RunItem.Describe(e.State.ToString());
            inspected.State = e.State == ActionState.Verified ? "Action verified" : e.State.ToString();
            if (e.RegisteredTool != null)
                inspected.Step(e.ActionId, e.RegisteredTool).State = display;
            inspected.Events.Add($"{e.Timestamp.ToLocalTime():HH:mm:ss}    {display}");
            if (!stopped) activity = inspected.DisplayState;
            Changed(nameof(Activity));
        }
    }
    public async Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
    {
        var completion = new TaskCompletionSource<ApprovalResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await ui.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (stopped || closing || execution?.Id != request.Action.TaskId) return;
            pending = request; reviewToken = token; answer = completion; inspector = true;
            if (page is not ("Terminal" or "Projects")) page = "Conversation";
            ReadEvents(); Refresh();
            NotifyHiddenPendingApproval();
        });
        return await completion.Task.WaitAsync(token);
    }
    public bool Decide(ApprovalRequest? displayed, bool approve)
    {
        ui.VerifyAccess();
        if (!CanReview || !ForegroundGraphics || displayed == null || pending != displayed || answer == null) return false;
        var receipt = approve ? authority!.Approve(displayed) : null;
        answer.TrySetResult(receipt); pending = null; answer = null; Refresh();
        return !approve || receipt != null;
    }
    public void CancelCurrent()
    {
        ui.VerifyAccess(); cancel?.Cancel(); pending = null; Refresh();
    }
    public void EmergencyStop()
    {
        ui.VerifyAccess(); stopped = true; activity = "Emergency stopped";
        execution?.Stop(); processRegistry.EmergencyStop(); CancelCurrent();
        StopCodex();
        RevokeCalculatorAccess();
        CloseGraphicalPractice();
        Feedback = "Stopped. Start a new conversation to allow new requests."; Refresh();
    }
    public async ValueTask DisposeAsync()
    {
        ui.VerifyAccess();
        closing = true;
        paused = true;
        EmergencyStop();
        await Task.WhenAny(operation, Task.Delay(TimeSpan.FromSeconds(2)));
        await Task.WhenAny(codexShutdown, Task.Delay(TimeSpan.FromSeconds(2)));
        pulse.Stop();
        processRegistry.Changed -= OnProcessRegistryChanged;
        processRegistry.Dispose();
        try { if (store != null && !store.NeedsReset) WriteLocal(Snapshot()); }
        catch (ObjectDisposedException) { }
        foreach (var p in Profiles) p.Dispose();
        profile = null; Profiles.Clear(); ClearChatGpt();
        store?.Dispose();
        DisposeBackgroundServices();
        Refresh();
        chatGptOAuth.Dispose(); chatGptPlan.Dispose();
    }

    private sealed class CompositeToolRegistry : IToolRegistry
    {
        private readonly Dictionary<string, IToolRegistry> owners = new(StringComparer.Ordinal);
        public IReadOnlyList<ToolSchema> Declarations { get; }

        public CompositeToolRegistry(params IToolRegistry[] registries)
        {
            var schemas = new List<ToolSchema>();
            var wireNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var registry in registries)
            {
                foreach (var schema in registry.Declarations)
                {
                    if (!owners.TryAdd(schema.Name, registry))
                        throw new ArgumentException($"Duplicate tool '{schema.Name}'.", nameof(registries));
                    if (!wireNames.Add(schema.WireName))
                        throw new ArgumentException($"Duplicate wire tool '{schema.WireName}'.", nameof(registries));
                    schemas.Add(schema);
                }
            }
            Declarations = schemas.AsReadOnly();
        }

        public ITool Resolve(string name) =>
            owners.TryGetValue(name, out var registry) ? registry.Resolve(name) : throw new RejectedRequest("Unsupported tool.");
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
