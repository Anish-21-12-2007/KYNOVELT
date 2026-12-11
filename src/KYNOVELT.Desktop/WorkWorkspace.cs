using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private volatile TaskCompletionSource? workPause;
    private WorkClarification? workClarification;
    private bool capsuleReadOnly;
    public bool CapsuleReadOnly => capsuleReadOnly;
    private string clarificationDraft = "", clarificationNotice = "";

    public Command Work { get; }
    public Command OpenFloatingWork { get; }
    public Command SubmitWork { get; }
    public Command OpenFullWorkspace { get; }
    public event Action? FloatingWorkRequested;
    public event Action? FocusWorkInputRequested;
    public bool InWorkMode => page == "Work" && CanOpenWorkMode;
    public bool CanOpenWorkMode => ComputerUseEnabled || HasWorkspace;
    private string barInput = "";
    public string BarInput
    {
        get => barInput;
        set
        {
            if (!Set(ref barInput, value)) return;
            Changed(nameof(HasBarSubmission));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool WorkBarAvailable => ComputerUseEnabled && !sessionGraphicalRestricted && !closing;
    private bool CanRunWork(string text, bool fromBar = false) => (fromBar ? WorkBarAvailable : InWorkMode) && Editable && !paused && !stopped &&
        !string.IsNullOrWhiteSpace(text) && ((text.TrimStart().StartsWith('/') && !(fromBar && CapsuleReadOnly)) ||
        (WorkConversationReady && profile!.Connection is not ChatGptConnection { CanGenerate: false }));
    public bool CanSubmitBar => CanSteer ? WorkBarAvailable && !string.IsNullOrWhiteSpace(BarInput) : CanRunWork(BarInput, fromBar: true);

    internal async Task SubmitBarAsync()
    {
        if (!CanSubmitBar) return;
        if (CanSteer) { await SubmitRevision(BarInput, fromBar: true); return; }
        string instruction = BarInput.Trim();
        BarInput = "";
        if (ContainsSessionSecret(instruction)) { Feedback = "Input contained a session credential and was discarded."; return; }
        SelectWorkMode(true);
        if (!InWorkMode) { BarInput = instruction; return; }
        if (instruction.StartsWith('/'))
        {
            if (CapsuleReadOnly)
            {
                Feedback = "Local commands are disabled in the read-only capsule.";
                return;
            }
            await SubmitLocalCommand(instruction, fromBar: true);
            return;
        }
        await (operation = RunConversationAsync(profile!, instruction, work: true, conversationOnly: !WorkProviderReady, fromBar: true));
    }

    private bool WorkConversationReady => profile?.Connection is IAgentProvider;
    public string BarLastReply => thread.Messages.LastOrDefault(m => m.Author.EndsWith(" · model", StringComparison.Ordinal))?.Text ?? "";
    public bool HasBarReply => IsStreamingReply || !string.IsNullOrWhiteSpace(BarLastReply);
    public string BarDisplayReply => IsStreamingReply ? StreamingReplyText : BarLastReply;
    public string WorkBarResult
    {
        get
        {
            if (Busy) return "";
            var reply = thread.Messages.LastOrDefault(message => message.IsAssistant);
            if (reply == null) return "";
            return reply.ReplyParts.Select(part => part.FirstParagraph).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text))
                ?? "Open the workspace to see the reply.";
        }
    }
    public bool HasWorkBarResult => !string.IsNullOrEmpty(WorkBarResult);
    public string BarReplyHeaderLabel => IsStreamingReply ? "STREAMING RESPONSE" : "ASSISTANT REPLY";
    public bool WorkProviderReady => profile?.Config.Capabilities.NativeFunctions == true && profile.Connection is IAgentProvider;
    public string WorkModel => profile?.Label ?? "Local commands · no model selected";
    public string ComposerHeading => InWorkMode ? "Assign a task" : "Start a conversation";
    public string ComposerHint => InWorkMode ? "Describe the job for your model or run a local command in your workspace." : "Ask a question or continue an earlier conversation.";
    public string ComposerAction => CanSteer ? "Revise task" : InWorkMode ? "Run task" : "Send";
    public string ComposerPlaceholder => InWorkMode ? "Describe a task for KYNOVELT…" : "Message KYNOVELT…";
    public bool HasBarSubmission => !string.IsNullOrWhiteSpace(BarInput);
    public string WorkBarStatus => IsPaused ? "Paused" : HasForegroundAttention ? "Waiting for window focus" : ChatActivityLabel;
    public string CapsulePermissionLabel => CapsuleReadOnly || ViewOnlyMode ? "Read Only" : ModeLabel switch
    {
        "Ask Me" => "Ask to Approve",
        _ => ModeLabel
    };
    public bool CapsuleSendVisible => !Busy;
    internal void SetCapsuleReadOnly(bool value)
    {
        if (!Editable || !Set(ref capsuleReadOnly, value, nameof(CapsuleReadOnly))) return;
        Refresh();
    }
    public string WorkActivity => IsPaused && !stopped ? "Paused" : Activity;
    public string WorkPauseLabel => paused ? "Resume" : "Pause";
    public bool AwaitingClarification => CanReview && pending?.Action.Tool == WorkClarification.Definition.Name;
    public bool ShowActionReview => CanReview && !AwaitingClarification;
    public string PendingReviewButtonLabel => AwaitingClarification ? "Answer in workspace" : "Review pending action in workspace";
    public string ClarificationPrompt => AwaitingClarification ? pending!.Action.Details.Payload : "";
    public string ClarificationDestination => AwaitingClarification ? pending!.Action.Details.Target : "";
    public bool CanSendClarification => AwaitingClarification && ForegroundGraphics && !string.IsNullOrWhiteSpace(clarificationDraft);
    public bool NeedsForegroundToClarify => AwaitingClarification && !ForegroundGraphics;
    public string ClarificationNotice => clarificationNotice;
    public string ClarificationDraft
    {
        get => clarificationDraft;
        set
        {
            if (!AwaitingClarification || !Set(ref clarificationDraft, value)) return;
            clarificationNotice = "";
            Changed(nameof(ClarificationNotice));
            Changed(nameof(CanSendClarification));
        }
    }

    internal bool SendClarification(ApprovalRequest? displayed) =>
        CanSendClarification && ReferenceEquals(pending, displayed) &&
        CompleteReview(displayed, approve: true, clarificationDraft);
    public bool ExtendedWorkBudget
    {
        get => behavior.ExtendedWorkBudget;
        set
        {
            if (Editable && behavior.ExtendedWorkBudget != value)
                UpdateBehavior(behavior with { ExtendedWorkBudget = value });
        }
    }

    private ExecutionBudget WorkExecutionBudget => ExtendedWorkBudget
        ? new(40, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(2))
        : new(24, TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(2));

    private AgentLimits WorkAgentLimits => ExtendedWorkBudget
        ? new(MaxTurns: 24, MaxActions: 32, MaxFailures: 4)
        : new(MaxTurns: 14, MaxActions: 16, MaxFailures: 3);

    private void SelectWorkMode(bool work)
    {
        if (!Editable || (work && !CanOpenWorkMode)) return;
        if (behavior.PreferWorkMode != work && !UpdateBehavior(behavior with { PreferWorkMode = work })) return;
        if (InWorkMode != work) visionIntent = graphicalIntent = calculatorIntent = false;
        Navigate(work ? "Work" : "Conversation");
    }

    private void RequestFloatingWork()
    {
        if (!WorkBarAvailable) return;
        FloatingWorkRequested?.Invoke();
        FocusWorkInputRequested?.Invoke();
    }

    private async Task WaitForWorkAvailabilityAsync(CancellationToken cancellation)
    {
        while (workPause is { } gate)
            await gate.Task.WaitAsync(cancellation).ConfigureAwait(false);
    }
}
