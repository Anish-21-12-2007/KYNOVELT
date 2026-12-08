using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private AuthorizedWorkspace? activeWorkspace;
    private RecoveryJournal? recoveryJournal;
    private bool shareFilePages;
    private string workspaceNotice = "";
    private string folder = ".";
    private string localPreview = "";

    public ObservableCollection<AuthorizedWorkspace> WorkspaceGrants { get; } = [];
    public ObservableCollection<WorkspaceEntry> LocalEntries { get; } = [];
    public ObservableCollection<RecoveryRecord> RecoveryRecords { get; } = [];
    public AuthorizedWorkspace? ActiveWorkspace
    {
        get => activeWorkspace;
        set
        {
            if (!Editable || activeWorkspace == value || (value != null && !WorkspaceGrants.Contains(value))) return;
            if (!GuardEditorDrafts()) { Changed(nameof(ActiveWorkspace)); return; }
            activeWorkspace = value;
            ShareFilePages = false;
            StopBrowserService();
            StopWorkspacePreviewServer();
            folder = ".";
            LocalEntries.Clear();
            LocalPreview = "";
            WorkspaceNotice = "";
            Refresh();
            RefreshRecoveryRecords();
        }
    }
    public string WorkspaceRootLabel => ActiveWorkspace?.Root ?? (InWorkMode
        ? "No selected root · isolated Work workspace" : "No selected root · isolated create-only workspace");
    public string WorkspaceAccessLabel => ActiveWorkspace == null ? "" : ActiveWorkspace.Writable ? "Read/write" : "Read-only";
    public bool HasWorkspace => ActiveWorkspace != null;
    public bool HasWorkspaceGrants => WorkspaceGrants.Count != 0;
    public bool CanRemoveWorkspace => Editable && HasWorkspace;
    public bool CanBrowseWorkspace => Editable && !stopped && ActiveWorkspace != null;
    public bool ShareFilePages { get => shareFilePages; set => Set(ref shareFilePages, CanBrowseWorkspace && value); }
    public string WorkspaceNotice { get => workspaceNotice; private set => Set(ref workspaceNotice, value); }
    public string BrowseFolder => folder;
    public string LocalPreview { get => localPreview; private set => Set(ref localPreview, value); }

    internal bool GrantWorkspace(string path, bool writable)
    {
        if (!Editable || WorkspaceGrants.Count >= 12 || !GuardEditorDrafts()) return false;
        try
        {
            var scope = AuthorizedWorkspace.Open(path, writable);
            if (ContainsSessionSecret(scope.Root)) return false;
            var prior = WorkspaceGrants.FirstOrDefault(w => w.Root.Equals(scope.Root, StringComparison.OrdinalIgnoreCase));
            if (prior != null)
            {
                if (prior == activeWorkspace) ActiveWorkspace = null;
                WorkspaceGrants.Remove(prior);
            }
            WorkspaceGrants.Add(scope);
            ActiveWorkspace = scope;
            if (store != null && !store.NeedsReset)
            {
                try { recoveryJournal ??= new(store.RootDirectory); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RejectedRequest)
                { WorkspaceNotice = "Recovery storage is unavailable. Edit, move, rename, removal and recovery are disabled."; }
            }
            RefreshRecoveryRecords();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RejectedRequest or ArgumentException)
        {
            WorkspaceNotice = ex is RejectedRequest ? ex.Message : "Windows could not verify this workspace.";
            return false;
        }
    }

    internal void RemoveWorkspace()
    {
        if (!Editable || ActiveWorkspace == null || !GuardEditorDrafts()) return;
        var old = ActiveWorkspace;
        ActiveWorkspace = null;
        WorkspaceGrants.Remove(old);
        RefreshRecoveryRecords();
        Refresh();
    }

    internal Task BrowseWorkspaceAsync(string relative) => LocalInspectionAsync("Browsing local files", async (scope, token) =>
    {
        var entries = await Task.Run(() => scope.Browse(relative, token), token);
        folder = relative;
        LocalEntries.Clear();
        foreach (var entry in entries.Where(e => !ContainsSessionSecret(e.RelativePath))) LocalEntries.Add(entry);
        LocalPreview = "";
    });

    internal Task PreviewWorkspaceAsync(WorkspaceEntry entry) => LocalInspectionAsync("Reading local preview", async (scope, token) =>
    {
        var value = await Task.Run(() => scope.Preview(entry.RelativePath, token), token);
        LocalPreview = ContainsSessionSecret(value) ? "Preview withheld because it contains a session credential." : value;
    });

    private Task LocalInspectionAsync(string activityText, Func<AuthorizedWorkspace, CancellationToken, Task> inspect)
    {
        if (!CanBrowseWorkspace || ActiveWorkspace is not { } scope) return Task.CompletedTask;
        return operation = Inspect();

        async Task Inspect()
        {
            Begin(activityText);
            WorkspaceNotice = "";
            try { await inspect(scope, cancel!.Token); }
            catch (RejectedRequest error) { WorkspaceNotice = error.Message; }
            catch (OperationCanceledException) { WorkspaceNotice = "Local inspection cancelled."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { WorkspaceNotice = "Windows could not verify the local entry."; }
            finally { End(); }
        }
    }

    internal void RefreshRecoveryRecords()
    {
        RecoveryRecords.Clear();
        if (recoveryJournal == null || ActiveWorkspace == null) return;
        try
        {
            foreach (var record in recoveryJournal.History()
                         .Where(r => r.Workspace.Equals(ActiveWorkspace.Root, StringComparison.OrdinalIgnoreCase)))
                RecoveryRecords.Add(record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RejectedRequest or JsonException)
        { WorkspaceNotice = "Recovery history could not be read. No records were changed."; }
    }

    internal void ClearRestoredRecoveryHistory()
    {
        if (!Editable || recoveryJournal == null || ActiveWorkspace is not { } scope) return;
        try { WorkspaceNotice = $"Removed {recoveryJournal.ClearRestoredHistory(scope)} restored history records."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RejectedRequest or JsonException)
        { WorkspaceNotice = "The restored history could not be cleared completely."; }
        RefreshRecoveryRecords();
    }

    private static UserAuthority WorkspaceAuthority(AuthorizedWorkspace scope, IToolRegistry tools) =>
        new(tools.Declarations.Select(schema => new ScopeGrant(schema.Name, scope.Root)));

    internal Task RestoreWorkspaceAsync(RecoveryRecord record)
    {
        if (!CanBrowseWorkspace || ActiveWorkspace is not { Writable: true } scope || recoveryJournal == null ||
            record.State is not (RecoveryState.Available or RecoveryState.Pending) ||
            !RecoveryRecords.Contains(record)) return Task.CompletedTask;
        return operation = RestoreWorkspaceCoreAsync(scope, record);
    }

    private async Task RestoreWorkspaceCoreAsync(AuthorizedWorkspace scope, RecoveryRecord record)
    {
        Navigate("Conversation");
        Begin("Reviewing local recovery");
        var tools = FilesystemTool.Register(scope, recoveryJournal, knownCredential: ContainsSessionSecret);
        var owner = WorkspaceAuthority(scope, tools);
        owner.ChangeMode(mode);
        authority = owner;
        using var task = new ExecutionTask(tools, new ObservedPolicy(owner.Policy, ObserveProposal), this, ExecutionBudget.Default);
        execution = task;
        var run = new RunItem("Restore " + record.Original, "Local recovery", task.Id);
        inspected = run;
        Runs.Insert(0, run);
        thread.Runs.Add(run);
        pulse.Start();
        Refresh();
        try
        {
            var token = cancel!.Token;
            var result = await Task.Run(() => task.DispatchAsync(new("recovery-" + record.Id, "filesystem.recover",
                JsonSerializer.Serialize(new { recoveryId = record.Id })), token));
            ReadEvents();
            run.State = result.Status.ToString();
            run.Detail = result.Message;
            ApplyAction(run, new("filesystem.recover", result));
            thread.Messages.Add(new("Execution · " + run.DisplayState, run.Detail));
        }
        finally
        {
            pulse.Stop();
            pending = null; answer = null; authority = null; execution = null;
            run.Finished = DateTimeOffset.UtcNow;
            RefreshRecoveryRecords();
            WriteLocal(Snapshot());
            End();
        }
    }
}
