using System.Text.Json;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public enum RecoveryKind { Edit, Move, Trash }
public enum RecoveryState { Pending, Available, Restored, Restoring }

public sealed record RecoveryRecord(Guid Id, Guid TaskId, string Workspace, string WorkspaceIdentity, RecoveryKind Kind, bool Directory,
    string Original, string Destination, string Before, string? Expected, string? CurrentIdentity,
    DateTimeOffset Timestamp, RecoveryState State);

public sealed class RecoveryJournal
{
    private readonly AuthorizedWorkspace area;
    public string Root => area.Root;
    private const int Limit = 32;
    private readonly object gate = new();

    public RecoveryJournal(string trustedDataDirectory)
    {
        string parentPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trustedDataDirectory));
        using var lease = new EntryLease();
        var parent = lease.AbsoluteDirectory(parentPath);
        string path = Path.Combine(parentPath, "recovery");
        using var entry = WindowsEntries.Open(parent, "recovery", WindowsEntries.Read, true, optional: true) ??
            WindowsEntries.Open(parent, "recovery", WindowsEntries.Read, true, create: true)!;
        EntryLease.Check(entry, path, true);
        area = AuthorizedWorkspace.OpenRecovery(path);
    }

    internal SafeFileHandle Pin(EntryLease lease) => area.Pin(lease);
    internal string ObjectPath(Guid id) => Path.Combine(Root, $"{id:N}.object");

    internal void Begin(RecoveryRecord record)
    {
        lock (gate)
        {
            using var lease = new EntryLease();
            var handle = Pin(lease);
            if (RecordFiles().Take(Limit).Count() >= Limit)
                throw new RejectedRequest("Recovery journal is full. Review and clear old records from the workspace panel.");
            Write(handle, record, "pending");
        }
    }

    internal void Complete(RecoveryRecord record)
    {
        using var lease = new EntryLease();
        Write(Pin(lease), record with { State = RecoveryState.Available }, "ready");
    }

    internal void StartRecovery(RecoveryRecord record)
    {
        using var lease = new EntryLease();
        Write(Pin(lease), record with { State = RecoveryState.Restoring }, "restoring");
    }

    internal void Restored(RecoveryRecord record)
    {
        using var lease = new EntryLease();
        Write(Pin(lease), record with { State = RecoveryState.Restored }, "restored");
    }

    public IReadOnlyList<RecoveryRecord> History()
    {
        lock (gate)
        {
            using var lease = new EntryLease();
            var directory = Pin(lease);
            var result = new List<RecoveryRecord>();
            foreach (string path in RecordFiles().Take(Limit))
            {
                if (!Guid.TryParseExact(Path.GetFileName(path).Split('.')[0], "N", out var id)) continue;
                var record = Read(directory, id, "restored") ?? Read(directory, id, "restoring") ??
                    Read(directory, id, "ready") ?? Read(directory, id, "pending");
                if (record != null) result.Add(record);
            }
            return result.OrderByDescending(r => r.Timestamp).ToArray();
        }
    }

    internal RecoveryRecord Find(AuthorizedWorkspace scope, Guid id)
    {
        var record = History().SingleOrDefault(r => r.Id == id);
        if (record == null || record.State is not (RecoveryState.Available or RecoveryState.Pending) ||
            !record.Workspace.Equals(scope.Root, StringComparison.OrdinalIgnoreCase) || record.WorkspaceIdentity != scope.Identity)
            throw new RejectedRequest("Choose an available recovery record for the active workspace.");
        return record;
    }

    // This trusted UI operation discards a journal's completed history. It can
    // never discard pending work or the only copy of a trashed filesystem object.
    public int ClearRestoredHistory(AuthorizedWorkspace workspace)
    {
        lock (gate)
        {
            int removed = 0;
            foreach (var record in History().Where(r => r.State == RecoveryState.Restored &&
                r.WorkspaceIdentity == workspace.Identity && r.Workspace.Equals(workspace.Root, StringComparison.OrdinalIgnoreCase)))
            {
                using var lease = new EntryLease();
                var directory = Pin(lease);
                if (record.Kind == RecoveryKind.Edit) DeleteOwned(directory, $"{record.Id:N}.displaced");
                foreach (var marker in new[] { "pending", "ready", "restoring", "restored" })
                    DeleteOwned(directory, $"{record.Id:N}.{marker}.json");
                removed++;
            }
            return removed;
        }
    }

    private IEnumerable<string> RecordFiles() => Directory.EnumerateFiles(Root, "*.pending.json");

    private void Write(SafeFileHandle directory, RecoveryRecord record, string marker)
    {
        var leaf = $"{record.Id:N}.{marker}.json";
        string temporary = leaf + ".pending";
        using var file = WindowsEntries.Open(directory, temporary, WindowsEntries.Write | WindowsEntries.Delete, false,
            create: true, share: FileShare.Read)!;
        EntryLease.Check(file, Path.Combine(Root, temporary), false);
        EntryContent.Write(file, JsonSerializer.SerializeToUtf8Bytes(record), default);
        WindowsEntries.Rename(file, directory, leaf);
    }

    private void DeleteOwned(SafeFileHandle directory, string leaf)
    {
        using var file = WindowsEntries.Open(directory, leaf, WindowsEntries.Delete, false, optional: true, share: FileShare.Read);
        if (file == null) return;
        EntryLease.Check(file, Path.Combine(Root, leaf), false);
        WindowsEntries.RemoveJournalFile(file);
    }

    private RecoveryRecord? Read(SafeFileHandle directory, Guid id, string marker)
    {
        string leaf = $"{id:N}.{marker}.json";
        using var file = WindowsEntries.Open(directory, leaf, WindowsEntries.Read, false, optional: true, share: FileShare.Read);
        if (file == null) return null;
        EntryLease.Check(file, Path.Combine(Root, leaf), false);
        var record = JsonSerializer.Deserialize<RecoveryRecord>(EntryContent.Read(file, 8192, default));
        if (record == null || record.Id != id) throw new IOException("Recovery record identity is invalid.");
        return record;
    }
}
