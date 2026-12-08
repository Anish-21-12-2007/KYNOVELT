using KYNOVELT.Core;

namespace KYNOVELT.Tools;

/// <summary>
/// Truthful verification lifecycle stage for a tracked project change.
/// </summary>
public enum VerificationStage
{
    Proposed,
    Approved,
    Applied,
    FilesystemVerified,
    BuildVerified,
    TestVerified,
    PartiallyCompleted,
    Rejected,
    Uncertain
}

/// <summary>
/// UI-ready record correlating recovery journal state, session actions, and deterministic file diffs.
/// </summary>
public sealed record ProjectChangeRecord(
    Guid ChangeId,
    Guid TaskId,
    string ToolName,
    string RelativePath,
    VerificationStage Stage,
    string Summary,
    DateTimeOffset Timestamp,
    Guid? RecoveryId,
    bool RecoveryAvailable,
    string? BeforeSha256,
    string? AfterSha256,
    ProjectDiffResult? Diff,
    string? DiffError = null);

/// <summary>
/// Correlates <see cref="RecoveryJournal"/> records with session <see cref="AgentAction"/> outcomes
/// and <see cref="ExecutionEvent"/> transitions to produce deterministic change-review records.
/// </summary>
public static class ProjectChangeTracker
{
    private static readonly HashSet<string> MutatingTools = new(StringComparer.Ordinal)
    {
        "file.create",
        "file.edit",
        "project.patch",
        "editor.save",
        "file.copy",
        "file.move",
        "file.rename",
        "file.trash",
        "directory.create",
        "directory.copy",
        "directory.move",
        "directory.rename",
        "directory.trash",
        "filesystem.recover"
    };

    /// <summary>
    /// Collects correlated project change records for the active <paramref name="scope"/>.
    /// </summary>
    public static IReadOnlyList<ProjectChangeRecord> Collect(
        AuthorizedWorkspace scope,
        RecoveryJournal? journal,
        IReadOnlyList<AgentAction>? sessionActions = null,
        IReadOnlyList<ExecutionEvent>? events = null,
        Func<string, bool>? knownCredential = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var credentialFilter = knownCredential ?? (_ => false);

        var actionsById = new Dictionary<Guid, AgentAction>();
        if (sessionActions != null)
        {
            foreach (var action in sessionActions)
                actionsById[action.Id] = action;
        }

        var results = new List<ProjectChangeRecord>();
        var representedIds = new HashSet<Guid>();

        if (journal != null)
        {
            var records = journal.History()
                .Where(r => r.WorkspaceIdentity == scope.Identity &&
                            r.Workspace.Equals(scope.Root, StringComparison.OrdinalIgnoreCase));

            foreach (var record in records)
            {
                representedIds.Add(record.Id);
                actionsById.TryGetValue(record.Id, out var matchedAction);

                string toolName = matchedAction?.Name ?? record.Kind switch
                {
                    RecoveryKind.Edit => "file.edit",
                    RecoveryKind.Move => record.Directory ? "directory.move" : "file.move",
                    RecoveryKind.Trash => record.Directory ? "directory.trash" : "file.trash",
                    _ => "filesystem"
                };

                VerificationStage stage = record.State switch
                {
                    RecoveryState.Available or RecoveryState.Restored => VerificationStage.FilesystemVerified,
                    RecoveryState.Pending or RecoveryState.Restoring => VerificationStage.Uncertain,
                    _ => VerificationStage.Uncertain
                };

                string summary = record.State switch
                {
                    RecoveryState.Available => $"{record.Kind} verified on disk; prior content recoverable.",
                    RecoveryState.Restored => $"{record.Kind} restored to prior verified state.",
                    RecoveryState.Pending => $"{record.Kind} is pending; inspect workspace and journal before continuing.",
                    RecoveryState.Restoring => $"{record.Kind} restoration interrupted; inspect workspace and journal.",
                    _ => $"{record.Kind} state requires inspection."
                };

                ProjectDiffResult? diff = null;
                string? diffError = null;
                if (record.Kind == RecoveryKind.Edit && !record.Directory)
                    (diff, diffError) = ComputeEditDiff(scope, journal, record, credentialFilter);

                results.Add(new ProjectChangeRecord(
                    record.Id,
                    record.TaskId,
                    toolName,
                    record.Original,
                    stage,
                    matchedAction?.Result.Message ?? summary,
                    record.Timestamp,
                    record.Id,
                    record.State == RecoveryState.Available,
                    record.Before,
                    record.Expected,
                    diff,
                    diffError));
            }
        }

        if (sessionActions != null)
        {
            foreach (var action in sessionActions)
            {
                if (representedIds.Contains(action.Id))
                    continue;
                if (!MutatingTools.Contains(action.Name))
                    continue;

                representedIds.Add(action.Id);
                var result = action.Result;
                VerificationStage stage = MapStatus(result);

                string relativeTarget = ToRelativeTarget(scope, result.Evidence?.Target);
                string? afterSha = result.Evidence switch
                {
                    FileReadbackEvidence r => r.Sha256,
                    FilesystemEvidence f => f.Fingerprint,
                    ProjectPatchEvidence p => p.Sha256,
                    _ => null
                };
                Guid? recoveryId = result.Evidence switch
                {
                    FilesystemEvidence f => f.RecoveryId,
                    ProjectPatchEvidence p => p.RecoveryId,
                    _ => null
                };

                results.Add(new ProjectChangeRecord(
                    action.Id,
                    result.Identity?.TaskId ?? Guid.Empty,
                    action.Name,
                    relativeTarget,
                    stage,
                    result.Message,
                    DateTimeOffset.UtcNow,
                    recoveryId,
                    RecoveryAvailable: false,
                    BeforeSha256: null,
                    AfterSha256: afterSha,
                    Diff: null));
            }
        }

        if (events != null)
        {
            var latestByAction = events
                .GroupBy(e => e.ActionId)
                .Select(g => g.OrderBy(e => e.Sequence).Last());

            foreach (var ev in latestByAction)
            {
                if (representedIds.Contains(ev.ActionId))
                    continue;
                if (string.IsNullOrWhiteSpace(ev.RegisteredTool) || !MutatingTools.Contains(ev.RegisteredTool))
                    continue;

                VerificationStage stage = ev.State switch
                {
                    ActionState.Proposed or ActionState.AwaitingApproval => VerificationStage.Proposed,
                    ActionState.Approved => VerificationStage.Approved,
                    ActionState.Running => VerificationStage.Applied,
                    ActionState.Verified => VerificationStage.FilesystemVerified,
                    ActionState.Denied or ActionState.Failed or ActionState.Cancelled => VerificationStage.Rejected,
                    _ => VerificationStage.Uncertain
                };

                results.Add(new ProjectChangeRecord(
                    ev.ActionId,
                    ev.TaskId,
                    ev.RegisteredTool,
                    ".",
                    stage,
                    $"Action state: {ev.State}",
                    ev.Timestamp,
                    RecoveryId: null,
                    RecoveryAvailable: false,
                    BeforeSha256: null,
                    AfterSha256: null,
                    Diff: null));
            }
        }

        return results.OrderByDescending(r => r.Timestamp).ToArray();
    }

    private static VerificationStage MapStatus(ToolResult result) => result.Status switch
    {
        ExecutionStatus.Verified => VerificationStage.FilesystemVerified,
        ExecutionStatus.Unverified => VerificationStage.Uncertain,
        ExecutionStatus.CompletedWithFailures => VerificationStage.PartiallyCompleted,
        ExecutionStatus.Rejected or ExecutionStatus.Denied or ExecutionStatus.ApprovalTimedOut or ExecutionStatus.Duplicate => VerificationStage.Rejected,
        ExecutionStatus.FileFailed or ExecutionStatus.ExecutionFailed =>
            result.Message.Contains("partial", StringComparison.OrdinalIgnoreCase)
                ? VerificationStage.PartiallyCompleted
                : VerificationStage.Rejected,
        ExecutionStatus.Cancelled or ExecutionStatus.TimedOut => VerificationStage.Uncertain,
        _ => VerificationStage.Uncertain
    };

    private static (ProjectDiffResult? Diff, string? Error) ComputeEditDiff(
        AuthorizedWorkspace scope,
        RecoveryJournal journal,
        RecoveryRecord record,
        Func<string, bool> credentialFilter)
    {
        try
        {
            string? backupLeaf = record.State == RecoveryState.Restored
                ? $"{record.Id:N}.displaced"
                : $"{record.Id:N}.object";

            byte[]? oldBytes = null;
            using (var lease = new EntryLease())
            {
                var journalDir = journal.Pin(lease);
                using var backupHandle = WindowsEntries.Open(journalDir, backupLeaf, WindowsEntries.Read, false, optional: true, share: FileShare.Read);
                if (backupHandle != null)
                {
                    EntryLease.Check(backupHandle, Path.Combine(journal.Root, backupLeaf), false);
                    oldBytes = EntryContent.Read(backupHandle, EntryContent.MaxTextFile, CancellationToken.None);
                }
            }

            if (oldBytes == null)
                return (null, "Prior content object is not available in the recovery journal.");

            string fullCurrent = scope.Resolve(record.Original);
            byte[] newBytes;
            using (var lease = new EntryLease())
            {
                var parent = scope.Parent(lease, fullCurrent);
                using var currentHandle = WindowsEntries.Open(parent, Path.GetFileName(fullCurrent), WindowsEntries.Read, false, optional: true, share: FileShare.Read);
                if (currentHandle == null)
                    return (null, "Current file no longer exists in the workspace.");
                EntryLease.Check(currentHandle, fullCurrent, false);
                newBytes = EntryContent.Read(currentHandle, EntryContent.MaxTextFile, CancellationToken.None);
            }

            string oldText = EntryContent.Decode(oldBytes).Text;
            string newText = EntryContent.Decode(newBytes).Text;

            if (EntryContent.LooksSecret(oldText) || EntryContent.LooksSecret(newText) ||
                credentialFilter(oldText) || credentialFilter(newText))
            {
                return (null, "Diff withheld because file content appears to contain credentials.");
            }

            string newSha = EntryContent.Hash(newBytes);
            string oldSha = EntryContent.Hash(oldBytes);
            return (ProjectDiff.Compute(record.Original, oldText, newText, oldSha, newSha), null);
        }
        catch (Exception ex) when (ex is RejectedRequest or IOException)
        {
            return (null, ex.Message);
        }
    }

    private static string ToRelativeTarget(AuthorizedWorkspace scope, string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return ".";
        try
        {
            if (AuthorizedWorkspace.Within(target, scope.Root))
            {
                string rel = Path.GetRelativePath(scope.Root, target);
                return string.IsNullOrWhiteSpace(rel) ? "." : rel;
            }
        }
        catch { }
        return target;
    }
}
