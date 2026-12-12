using System.Collections.Specialized;
using System.ComponentModel;
using System.Text;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

// UI-dispatcher owned. Both composers use this admission point. Worker callbacks are
// associated with the execution ID and marshal back to the dispatcher.
internal sealed class AgentSession
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public RunItem? Active { get; private set; }
    public string? Amendment { get; private set; }
    public bool AmendmentFromBar { get; private set; }
    private ApprovalRequest? pending;
    public ApprovalRequest? Pending
    {
        get => pending;
        set
        {
            if (pending == value) return;
            pending = value;
            Publish();
        }
    }
    private bool acceptsRevisions;
    public long Sequence { get; private set; }
    public event EventHandler? Changed;
    public bool CanAmend => acceptsRevisions && Active != null && Amendment == null;

    public void Start(RunItem run, bool acceptsRevisions = true)
    {
        if (Active != null) throw new InvalidOperationException("A conversation objective is already active.");
        Active = run;
        this.acceptsRevisions = acceptsRevisions;
        run.PropertyChanged += OnProgress;
        run.Events.CollectionChanged += OnActivity;
        run.Steps.CollectionChanged += OnActivity;
        Publish();
    }

    public bool TryAmend(string text, bool fromBar = false)
    {
        if (!CanAmend || string.IsNullOrWhiteSpace(text) || text.Length > 4096) return false;
        Amendment = text;
        AmendmentFromBar = fromBar;
        Publish();
        return true;
    }

    public void DiscardAmendment() { Amendment = null; AmendmentFromBar = false; Publish(); }

    public string? Finish(RunItem run) => Finish(run, out _);

    public string? Finish(RunItem run, out bool amendmentFromBar)
    {
        if (!ReferenceEquals(Active, run)) throw new InvalidOperationException("Conversation objective identity changed.");
        run.PropertyChanged -= OnProgress;
        run.Events.CollectionChanged -= OnActivity;
        run.Steps.CollectionChanged -= OnActivity;
        acceptsRevisions = false;
        var next = Amendment;
        amendmentFromBar = next != null && AmendmentFromBar;
        Active = null;
        Amendment = null;
        AmendmentFromBar = false;
        Publish();
        return next;
    }

    private void OnActivity(object? sender, NotifyCollectionChangedEventArgs _) => Publish();
    private void OnProgress(object? sender, PropertyChangedEventArgs _) => Publish();
    private void Publish() { Sequence++; Changed?.Invoke(this, EventArgs.Empty); }
}

internal sealed partial class WorkspaceViewModel
{
    private void ReleaseConversationGrants()
    {
        cliSession.StopAll();
        activeDesktopOperations?.Revoke();
        RevokeDesktopWindows();
        ActiveWorkspace = null;
        WorkspaceGrants.Clear();
        shareFilePages = shareTerminalOutput = allowTerminalExecution = allowApplicationControl = false;
        allowBrowserAutomation = allowDeveloperToolchain = allowBlender = false;
        approvedBrowserPage = null;
        browserWorkPageInput = "";
        streamingReplyText = "";
        StopBrowserService();
        StopWorkspacePreviewServer();
        commandCatalog = CommandCatalog.CreateDefault();
        RebuildTerminalCatalogs();
        ResetProjectContextConsent();
        projectSessionActions.Clear();
        projectSessionEvents.Clear();
        mode = PermissionMode.AskMe;
        if (calculator != null) RevokeCalculatorAccess();
        if (graphicalTarget != null) CloseGraphicalPractice();
        foreach (var app in applicationCatalog.Entries.Where(a => a.ApprovedByUser))
            applicationCatalog.SetApproval(app.Id, false);
        UseTerminalCatalogs(registry: new ProcessSessionRegistry());
    }

    internal void ShowActiveProgress()
    {
        if (thread.Session.Active is not { } run) return;
        int completed = run.Steps.Count(step => step.State == "Verified");
        string phase = pending is { } review ? $"Awaiting approval for {review.Action.Tool}" : WorkActivity;
        Feedback = $"{phase}. {completed} of {run.Steps.Count} observed actions verified.";
    }

    private bool CanSteer => busy && !closing && !stopped && thread.Session.CanAmend &&
        cancel is { IsCancellationRequested: false } && execution != null && !dedicatedGraphicalWork;
    public bool CanEditTaskMessage => Editable || CanSteer;
    public string BarSubmitLabel => CanSteer ? "Revise task" : "Run task";

    private Task SubmitRevision(string text, bool fromBar)
    {
        ui.VerifyAccess();
        if (!CanSteer || string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;
        if (ContainsSessionSecret(text) || !thread.Session.TryAmend(text.Trim(), fromBar))
        {
            Feedback = "Revision was not queued. Use up to 4096 characters without credentials.";
            return Task.CompletedTask;
        }
        if (fromBar) BarInput = ""; else Input = "";
        execution!.Stop();
        cancel!.Cancel();
        pending = null;
        answer = null;
        Feedback = "Revision queued. Waiting for the previous action to settle.";
        Refresh();
        return operation;
    }

    private async Task RunConversationAsync(SessionProfile selected, string instruction, bool work, bool conversationOnly, bool fromBar,
        bool preserveComposer = false, CancellationToken requestCancellation = default, Action<int, string>? onReplySnapshot = null)
    {
        var session = thread.Session;
        var workspace = new Lazy<Workspace>(Workspace.Create);
        string request = instruction;
        try
        {
            for (int revision = 0; ; revision++)
            {
                if (requestCancellation.IsCancellationRequested) break;
                var run = new RunItem(instruction, selected.Label, Guid.NewGuid());
                session.Start(run);
                string? next;
                bool nextFromBar;
                try
                {
                    await RunAsync(selected, instruction, work, conversationOnly, fromBar, request, run, workspace,
                        clearComposerDraft: revision == 0, preserveComposer, requestCancellation, onReplySnapshot);
                }
                finally { next = session.Finish(run, out nextFromBar); }
                if (next == null) break;
                if (stopped || closing || session != thread.Session || profile != selected) break;
                bool uncertain = run.Steps.Any(s => s.State == "Unverified") || run.State == "Unverified";
                if (uncertain || paused || revision >= 3 || request.Length + next.Length > 16000)
                {
                    thread.Messages.Add(new("You", next));
                    Feedback = "Revision saved in this conversation. Inspect any uncertain effects and explicitly submit a new objective.";
                    thread.Messages.Add(new("Execution", Feedback));
                    WriteLocal(Snapshot());
                    break;
                }
                // Feedback about the interrupted run contains only registered tool names and host statuses.
                string previous = string.Join(", ", run.Steps.Take(32).Select(s => s.Name + ": " + s.State));
                request += $"\n\nEarlier action outcomes: {previous}. Re-observe relevant state before acting.\nUser revision: {next}";
                if (Encoding.UTF8.GetByteCount(request) > 32768)
                {
                    thread.Messages.Add(new("You", next));
                    Feedback = "Revision retained. Submit a shorter objective to continue within the context budget.";
                    WriteLocal(Snapshot());
                    break;
                }
                instruction = next;
                fromBar = nextFromBar;
            }
        }
        finally { if (workspace.IsValueCreated) workspace.Value.Dispose(); Refresh(); }
    }
}
