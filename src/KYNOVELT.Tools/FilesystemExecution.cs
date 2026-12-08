using System.Text;
using System.Text.Json;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public sealed partial class FilesystemTool
{
    private sealed record TreeFile(string Relative, byte[] Bytes);
    private sealed record Shape(string Hash, IReadOnlyList<string> Directories, IReadOnlyList<TreeFile> Files);

    public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context) =>
        Task.FromResult(Execute(details, context));

    private ToolResult Execute(ActionDetails details, ActionExecutionContext context)
    {
        bool changed = false;
        try
        {
            var plan = JsonSerializer.Deserialize<Plan>(details.Payload) ?? throw new IOException("Invalid validated plan.");
            if (details.ResourceScope != scope.Root || details.Target != EvidenceTarget(plan) || (spec.Write && !scope.Writable))
                throw new RejectedRequest("Action no longer matches the trusted workspace scope.");
            using var timing = CancellationTokenSource.CreateLinkedTokenSource(context.Cancellation);
            timing.CancelAfter(TimeSpan.FromSeconds(15));
            var token = timing.Token;
            token.ThrowIfCancellationRequested();
            using var lease = new EntryLease();
            bool root = plan.Source == scope.Root;
            var parent = root ? scope.Pin(lease) : scope.Parent(lease, plan.Source);
            RequireIdentity(parent, plan.ParentIdentity);
            string name = Schema.Name;
            bool directory = IsDirectorySource(name) || plan.Recovery?.Directory == true;

            ToolResult Verified(string message, string method, EntryInfo i, string? hash = null, Guid? record = null, string? data = null)
            {
                if (data != null && (knownCredential(data) || EntryContent.LooksSecret(data)))
                    data = null;
                return new(ExecutionStatus.Verified, message, new FilesystemEvidence(plan.Source, method, i.Identity, hash, record), ModelData: data);
            }

            if (plan.Filter is { } filter)
            {
                using var opened = root ? null : Open(parent, plan.Source, true, WindowsEntries.Read, FileShare.ReadWrite);
                var target = opened ?? parent;
                var info = EntryLease.Check(target, plan.Source, true);
                RequireSameEntry(info, plan.Reviewed!, allowDirectoryUpdate: true);
                var entries = EntryEnumeration.Read(scope, target, plan.Source, filter, token);
                var data = new List<WorkspaceEntry>();
                foreach (var entry in entries)
                {
                    data.Add(entry);
                    if (JsonSerializer.Serialize(data).Length <= 3500) continue;
                    data.RemoveAt(data.Count - 1);
                    break;
                }
                return Verified($"Observed {data.Count} permitted entries within the enumeration and result limits.",
                    "Handle-checked directory and observed entries", info, data: JsonSerializer.Serialize(data));
            }
            if (name is "file.create" or "directory.create")
            {
                EnsureMissing(parent, plan.Source);
                byte[] contents = directory ? [] : Encoding.UTF8.GetBytes(plan.Content!);
                var created = Create(parent, plan.Source, directory, contents, token, () => changed = true);
                using var readback = Open(parent, plan.Source, directory, WindowsEntries.Read, FileShare.Read);
                var verified = EntryLease.Check(readback, plan.Source, directory);
                RequireIdentity(readback, created.Identity);
                var observed = Snapshot(readback, plan.Source, directory, token);
                if (directory ? observed.Directories.Count + observed.Files.Count != 0 : !contents.AsSpan().SequenceEqual(observed.Files.Single().Bytes))
                    return Uncertain("Created entry. Independent read-back differs from the intended result.");
                return Verified(directory ? "Created and verified an empty directory." : "Created and independently verified the new file.",
                    "Reopened new entry and compared contents", verified, observed.Hash);
            }
            if (plan.Recovery is { } recovery)
            {
                var (info, hash) = Restore(plan, parent, recovery, lease, token, () => changed = true);
                return Verified("Restored and independently verified the recovery record.",
                    "Reopened restored entry and matched the original fingerprint", info, hash, recovery.Id);
            }

            bool rename = name.EndsWith(".move", StringComparison.Ordinal) || name.EndsWith(".rename", StringComparison.Ordinal);
            bool trash = name.EndsWith(".trash", StringComparison.Ordinal);
            using var source = Open(parent, plan.Source, directory,
                WindowsEntries.Read | (rename || trash || name == "file.edit" ? WindowsEntries.Delete : 0), FileShare.Read);
            var before = EntryLease.Check(source, plan.Source, directory);
            RequireSameEntry(before, plan.Reviewed!);
            if (name == "file.validate_manifest")
            {
                WindowsEntries.RequireDefaultStream(source);
                var data = EntryContent.Read(source, EntryContent.MaxTextFile, token);
                var hash = EntryContent.Hash(data);
                if (hash != plan.Fingerprint) throw new RejectedRequest("Manifest changed since review.");
                var message = ManifestSyntax.Check(plan.Source, EntryContent.Decode(data).Text, token);
                return Verified(message, "Reopened the reviewed file, matched its hash and parsed its syntax locally", before, hash);
            }
            if (name == "file.metadata")
            {
                WindowsEntries.RequireDefaultStream(source);
                string? hash = before.Length <= EntryContent.MaxFile ?
                    EntryContent.Hash(EntryContent.Read(source, EntryContent.MaxFile, token)) : null;
                return Verified("Inspected the authorized file identity and metadata.", "Handle identity, size and modification time",
                    before, hash, data: JsonSerializer.Serialize(new
                    { bytes = before.Length, modified = DateTime.FromFileTimeUtc(before.Written), sha256 = hash }));
            }
            if (name == "file.read")
            {
                var data = EntryContent.Read(source, EntryContent.MaxTextFile, token);
                string hash = EntryContent.Hash(data);
                if (hash != plan.Fingerprint) throw new RejectedRequest("The file changed after the page was reviewed.");
                string fullText = EntryContent.Decode(data).Text;
                if (knownCredential(fullText)) throw new RejectedRequest("A session credential was detected. File data was withheld.");
                string page = EntryContent.Page(data, plan.Line, plan.Count);
                return Verified("Read a bounded text page from the approved file. Content is eligible for the approved provider continuation.",
                    "Matched reviewed object and hash; checked byte bound, encoding and line page", before, hash, data: page);
            }

            var expected = Snapshot(source, plan.Source, directory, token);
            if (plan.Fingerprint != expected.Hash) throw new RejectedRequest("The source changed since review.");
            if (name.StartsWith("archive.", StringComparison.Ordinal))
                return ExecuteArchive(name, plan, expected, source, before, lease, token, () => changed = true);
            if (name == "file.edit")
            {
                var outcome = CommitJournaledFileEdit(
                    scope,
                    journal!,
                    context,
                    plan.Source,
                    plan.ParentIdentity,
                    plan.Reviewed!,
                    plan.Fingerprint!,
                    oldBytes => Edit(oldBytes, plan.EditMode!, plan.Content!),
                    token,
                    source,
                    before,
                    lease,
                    parent,
                    () => changed = true);
                source.Dispose();
                return outcome.Status == ExecutionStatus.Verified
                    ? Verified("Replaced and independently verified the text. Prior content is available for recovery.",
                        "Reopened replacement; matched intended bytes and prior-content backup",
                        outcome.Edited!, outcome.Sha256, outcome.RecoveryId)
                    : new(outcome.Status, outcome.Message, Failure: outcome.Failure);
            }

            string destination = trash ? journal!.ObjectPath(context.Identity.ActionId) : plan.Destination!;
            var destinationParent = trash ? journal!.Pin(lease) : scope.Parent(lease, destination);
            if (trash) RequireSameStoreVolume(lease, before);
            else RequireIdentity(destinationParent, plan.DestinationParent!);
            EnsureMissing(destinationParent, destination);
            if (directory && expected.Directories.Concat(expected.Files.Select(f => f.Relative))
                .Any(relative => Path.Combine(destination, relative).Length > 240 ||
                    (!trash && Path.GetRelativePath(scope.Root, Path.Combine(destination, relative)).Count(c => c == '\\') >= 12)))
                throw new RejectedRequest("The destination tree exceeds the supported path length or depth.");

            if (rename || trash)
            {
                if (directory && !WindowsEntries.Inspect(source).Directory) throw new RejectedRequest("Directory identity changed.");
                var record = NewRecord(trash ? RecoveryKind.Trash : RecoveryKind.Move,
                    trash ? destination : Path.GetRelativePath(scope.Root, destination), expected.Hash);
                journal!.Begin(record);
                token.ThrowIfCancellationRequested();
                WindowsEntries.Rename(source, destinationParent, Path.GetFileName(destination));
                changed = true;
                source.Dispose();
                EnsureMissing(parent, plan.Source);
                var result = Verify(destinationParent, destination, directory, before.Identity, expected.Hash, token);
                journal.Complete(record with { Expected = expected.Hash, CurrentIdentity = result.Identity });
                return Verified(trash ? "Moved into protected recovery storage and verified original absence." :
                    "Moved or renamed and independently verified original absence and destination contents.",
                    "Original name absent; reopened destination and matched identity and fingerprint", result, expected.Hash, record.Id);
            }

            var copied = CopyTree(expected, destinationParent, destination, directory, token, () => changed = true);
            var checkedCopy = Verify(destinationParent, destination, directory, copied.Identity, expected.Hash, token);
            if (Snapshot(source, plan.Source, directory, token).Hash != expected.Hash)
                return Uncertain("Destination exists. The source changed during copy.");
            return Verified("Copied and independently matched the source and destination contents.",
                "Reopened destination; independently matched source and destination fingerprints", checkedCopy, expected.Hash);

            RecoveryRecord NewRecord(RecoveryKind kind, string destination, string hash) =>
                new(context.Identity.ActionId, context.Identity.TaskId, scope.Root, scope.Identity, kind, directory,
                    Path.GetRelativePath(scope.Root, plan.Source), destination, hash, null, before.Identity, DateTimeOffset.UtcNow, RecoveryState.Pending);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RejectedRequest or OperationCanceledException or JsonException or InvalidDataException)
        {
            string diagnostic = ex.InnerException is System.ComponentModel.Win32Exception win
                ? $" Windows error {win.NativeErrorCode}." : "";
            if (changed) return Uncertain("An effect may have occurred. Inspect both entries and the recovery journal before proceeding." + diagnostic);
            if (ex is OperationCanceledException) throw;
            return new(ExecutionStatus.FileFailed, ex is RejectedRequest ? ex.Message : "Windows could not perform the protected filesystem operation." + diagnostic);
        }
    }

    internal sealed record JournaledEditOutcome(
        ExecutionStatus Status,
        string Message,
        EntryInfo? Edited,
        string? Sha256,
        Guid? RecoveryId,
        FailureKind Failure = FailureKind.None);

    internal static JournaledEditOutcome CommitJournaledFileEdit(
        AuthorizedWorkspace scope,
        RecoveryJournal journal,
        ActionExecutionContext context,
        string sourcePath,
        string parentIdentity,
        EntryInfo reviewed,
        string expectedHash,
        Func<byte[], byte[]> computeNext,
        CancellationToken cancellation)
    {
        bool changed = false;
        try
        {
            using var timing = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timing.CancelAfter(TimeSpan.FromSeconds(15));
            var token = timing.Token;
            token.ThrowIfCancellationRequested();

            using var lease = new EntryLease();
            var parent = scope.Parent(lease, sourcePath);
            RequireIdentity(parent, parentIdentity);
            using var source = Open(parent, sourcePath, false, WindowsEntries.Read | WindowsEntries.Delete, FileShare.Read);
            var before = EntryLease.Check(source, sourcePath, false);
            RequireSameEntry(before, reviewed);

            var outcome = CommitJournaledFileEdit(
                scope,
                journal,
                context,
                sourcePath,
                parentIdentity,
                reviewed,
                expectedHash,
                computeNext,
                token,
                source,
                before,
                lease,
                parent,
                () => changed = true);
            return outcome;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RejectedRequest or OperationCanceledException or JsonException)
        {
            string diagnostic = ex.InnerException is System.ComponentModel.Win32Exception win
                ? $" Windows error {win.NativeErrorCode}." : "";
            if (changed)
                return new(ExecutionStatus.Unverified,
                    "An effect may have occurred. Inspect both entries and the recovery journal before proceeding." + diagnostic,
                    null, null, null, FailureKind.Verification);
            if (ex is OperationCanceledException) throw;
            return new(ExecutionStatus.FileFailed,
                ex is RejectedRequest ? ex.Message : "Windows could not perform the protected filesystem operation." + diagnostic,
                null, null, null, FailureKind.Execution);
        }
    }

    private static JournaledEditOutcome CommitJournaledFileEdit(
        AuthorizedWorkspace scope,
        RecoveryJournal journal,
        ActionExecutionContext context,
        string sourcePath,
        string parentIdentity,
        EntryInfo reviewed,
        string expectedHash,
        Func<byte[], byte[]> computeNext,
        CancellationToken token,
        SafeFileHandle source,
        EntryInfo before,
        EntryLease lease,
        SafeFileHandle parent,
        Action markChanged)
    {
        _ = parentIdentity;
        _ = reviewed;
        var expected = Snapshot(source, sourcePath, false, token);
        if (!string.Equals(expectedHash, expected.Hash, StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("The source changed since review.");

        if (WindowsEntries.Inspect(journal.Pin(lease)).Volume != before.Volume)
            throw new RejectedRequest("Protected recovery is available only on the recovery store's local volume.");

        var target = journal.Pin(lease);
        byte[] old = expected.Files.Single().Bytes;
        byte[] next = computeNext(old);
        if (next.Length > EntryContent.MaxTextFile)
            throw new RejectedRequest("Edited text exceeds 256 KiB.");
        if (old.AsSpan().SequenceEqual(next))
            throw new RejectedRequest("The edit leaves the file unchanged.");

        var record = new RecoveryRecord(
            context.Identity.ActionId,
            context.Identity.TaskId,
            scope.Root,
            scope.Identity,
            RecoveryKind.Edit,
            false,
            Path.GetRelativePath(scope.Root, sourcePath),
            journal.ObjectPath(context.Identity.ActionId),
            expected.Hash,
            null,
            before.Identity,
            DateTimeOffset.UtcNow,
            RecoveryState.Pending);

        journal.Begin(record);
        string stage = Path.Combine(journal.Root, $"{record.Id:N}.stage");
        using var staged = WindowsEntries.Open(target, Path.GetFileName(stage), WindowsEntries.Write | WindowsEntries.Delete,
            false, create: true, share: FileShare.Read)!;
        markChanged();
        var stagedInfo = EntryLease.Check(staged, stage, false);
        EntryContent.Write(staged, next, token);
        token.ThrowIfCancellationRequested();
        string backup = journal.ObjectPath(record.Id);
        WindowsEntries.Rename(source, target, Path.GetFileName(backup));
        source.Dispose();
        WindowsEntries.Rename(staged, parent, Path.GetFileName(sourcePath));
        staged.Dispose();
        string hash = EntryContent.Hash(next);
        Verify(target, backup, false, before.Identity, expected.Hash, token);
        var edited = Verify(parent, sourcePath, false, stagedInfo.Identity, hash, token);
        journal.Complete(record with { Expected = hash, CurrentIdentity = edited.Identity });
        return new(ExecutionStatus.Verified,
            "Replaced and independently verified the text. Prior content is available for recovery.",
            edited, hash, record.Id);
    }

    private (EntryInfo Info, string Hash) Restore(Plan plan, SafeFileHandle parent, RecoveryRecord record,
        EntryLease lease, CancellationToken token, Action changed)
    {
        var current = journal!.Find(scope, record.Id);
        if (current != record) throw new RejectedRequest("Recovery record changed since review.");
        bool edit = record.Kind == RecoveryKind.Edit && record.State == RecoveryState.Available;
        bool move = record.Kind == RecoveryKind.Move;
        string oldLocation = move ? scope.Resolve(record.Destination) : journal.ObjectPath(record.Id);
        var oldParent = move ? scope.Parent(lease, oldLocation) : journal.Pin(lease);
        using var source = Open(oldParent, oldLocation, record.Directory, WindowsEntries.Read | WindowsEntries.Delete, FileShare.Read);
        var oldInfo = EntryLease.Check(source, oldLocation, record.Directory);
        if ((!edit && oldInfo.Identity != record.CurrentIdentity) ||
            Snapshot(source, oldLocation, record.Directory, token).Hash != record.Before)
            throw new RejectedRequest("The recovery source changed or is missing.");
        using var occupied = edit ? Open(parent, plan.Source, false, WindowsEntries.Read | WindowsEntries.Delete, FileShare.Read) : null;
        if (occupied != null)
        {
            var info = EntryLease.Check(occupied, plan.Source, false);
            RequireSameEntry(info, plan.Reviewed!);
            if (info.Identity != record.CurrentIdentity || Snapshot(occupied, plan.Source, false, token).Hash != record.Expected)
                throw new RejectedRequest("The edited target changed since the original action.");
        }
        else EnsureMissing(parent, plan.Source);
        journal.StartRecovery(record);
        token.ThrowIfCancellationRequested();
        if (occupied != null)
        {
            WindowsEntries.Rename(occupied, oldParent, $"{record.Id:N}.displaced");
            changed();
            occupied.Dispose();
        }
        WindowsEntries.Rename(source, parent, Path.GetFileName(plan.Source));
        changed();
        source.Dispose();
        EnsureMissing(oldParent, oldLocation);
        var verified = Verify(parent, plan.Source, record.Directory, oldInfo.Identity, record.Before, token);
        journal.Restored(record);
        return (verified, record.Before);
    }

    private static EntryInfo CopyTree(Shape shape, SafeFileHandle parent, string target, bool directory, CancellationToken token, Action changed)
    {
        if (!directory) return Create(parent, target, false, shape.Files.Single().Bytes, token, changed);
        var info = Create(parent, target, true, [], token, changed);
        using var lease = new EntryLease();
        var folders = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase)
        {
            [""] = lease.ChildDirectory(parent, Path.GetFileName(target), target)
        };
        RequireIdentity(folders[""], info.Identity);
        foreach (string relative in shape.Directories)
        {
            token.ThrowIfCancellationRequested();
            string full = Path.Combine(target, relative);
            var container = folders[Path.GetDirectoryName(relative) ?? ""];
            var created = Create(container, full, true, [], token, changed);
            var handle = lease.ChildDirectory(container, Path.GetFileName(full), full);
            RequireIdentity(handle, created.Identity);
            folders.Add(relative, handle);
        }
        foreach (var file in shape.Files)
            Create(folders[Path.GetDirectoryName(file.Relative) ?? ""], Path.Combine(target, file.Relative), false, file.Bytes, token, changed);
        return info;
    }

    private static EntryInfo Create(SafeFileHandle parent, string path, bool directory, byte[] content,
        CancellationToken token, Action changed)
    {
        token.ThrowIfCancellationRequested();
        using var handle = WindowsEntries.Open(parent, Path.GetFileName(path), directory ? WindowsEntries.Read : WindowsEntries.Write,
            directory, create: true, share: FileShare.Read)!;
        changed();
        var info = EntryLease.Check(handle, path, directory);
        if (!directory) EntryContent.Write(handle, content, token);
        return info;
    }

    private static EntryInfo Verify(SafeFileHandle parent, string path, bool directory, string id, string hash, CancellationToken token)
    {
        using var handle = Open(parent, path, directory, WindowsEntries.Read, FileShare.Read);
        var info = EntryLease.Check(handle, path, directory);
        if (info.Identity != id || Snapshot(handle, path, directory, token).Hash != hash)
            throw new IOException("Independent identity or content mismatch.");
        return info;
    }

    private static void RequireIdentity(SafeFileHandle handle, string id)
    {
        if (WindowsEntries.Inspect(handle).Identity != id) throw new RejectedRequest("A workspace directory or object changed since review.");
    }
    private static void RequireSameEntry(EntryInfo current, EntryInfo before, bool allowDirectoryUpdate = false)
    {
        if (current.Identity != before.Identity || (!allowDirectoryUpdate && current != before))
            throw new RejectedRequest("The entry changed since the action was reviewed.");
    }

    private static ToolResult Uncertain(string message) => new(ExecutionStatus.Unverified, message, Failure: FailureKind.Verification);

    private static Shape Snapshot(SafeFileHandle root, string path, bool directory, CancellationToken token)
    {
        if (!directory)
        {
            byte[] bytes = EntryContent.Read(root, EntryContent.MaxFile, token);
            return new(EntryContent.Hash(bytes), [], [new("", bytes)]);
        }

        // The held directory identities anchor the managed enumeration paths;
        // every enumerated child is independently opened without reparse.
        var folders = new List<string>();
        var files = new List<TreeFile>();
        int remaining = EntryContent.MaxFile;
        Visit(root, path, 0);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            folders = folders.Order(StringComparer.Ordinal).ToArray(),
            files = files.OrderBy(x => x.Relative, StringComparer.Ordinal).Select(x => new { x.Relative, hash = EntryContent.Hash(x.Bytes) })
        });
        return new(EntryContent.Hash(manifest), folders, files);

        void Visit(SafeFileHandle parent, string container, int depth)
        {
            WindowsEntries.RequireDefaultStream(parent, directory: true);
            foreach (string entry in Directory.EnumerateFileSystemEntries(container))
            {
                token.ThrowIfCancellationRequested();
                if (folders.Count + files.Count >= 128 || depth >= 5 || entry.Length > 240)
                    throw new RejectedRequest("Directory operation exceeds 128 entries or 5 levels.");
                string relative = Path.GetRelativePath(path, entry);
                string leaf = Path.GetFileName(entry);
                FileCreate.ValidateLeaf(leaf);
                AuthorizedWorkspace.CheckProtectedName(leaf);
                using var handle = WindowsEntries.Open(parent, leaf, WindowsEntries.Read, null, share: FileShare.Read)!;
                var info = EntryLease.Check(handle, entry);
                if (info.Directory)
                {
                    folders.Add(relative);
                    Visit(handle, entry, depth + 1);
                }
                else
                {
                    byte[] bytes = EntryContent.Read(handle, remaining, token);
                    remaining -= bytes.Length;
                    files.Add(new(relative, bytes));
                }
            }
        }
    }
}
