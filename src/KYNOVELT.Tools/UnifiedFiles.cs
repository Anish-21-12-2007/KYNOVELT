using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

internal sealed class UnifiedFiles(ToolSchema schema, DeveloperPaths paths, Func<string, bool> sensitive,
    RecoveryJournal? journal) : DeveloperTool(schema, paths, sensitive)
{
    private static readonly ToolSchema[] Definitions =
    [
        Declare("fs.list", "List a folder. Default path is the workspace or user home. Set recursive for descendants.", "path? recursive?"),
        Declare("fs.glob", "Find matching paths recursively, e.g. **/*.cs. Respects local .gitignore rules.", "pattern path?"),
        Declare("fs.grep", "Search text recursively. Returns file:line:snippet. Set regex for a .NET regular expression.", "pattern path? regex?"),
        Declare("fs.read", "Read numbered lines of a text file (1-based inclusive, up to 250 lines).", "path startLine? endLine?"),
        Declare("fs.write", "Write text, creating parents if needed. Existing files are journaled and verified.", "path content"),
        Declare("fs.patch", "Patch one file with a unique exact oldText and newText, or a single-file unified diff in diff.", "path oldText? newText? diff?"),
        Declare("fs.mkdir", "Create and verify a folder including missing parent directories.", "path"),
        Declare("fs.copy", "Copy a file or bounded directory to an unused destination.", "path destination", false),
        Declare("fs.move", "Move a file or bounded directory to an unused destination.", "path destination", false),
        Declare("fs.delete", "Move an entry to protected recovery storage after review.", "path", false)
    ];

    internal static RegisteredTools Register(DeveloperPaths paths, Func<string, bool> sensitive, RecoveryJournal? journal) =>
        new(Definitions.Where(s => paths.Writable || s.Name is "fs.list" or "fs.glob" or "fs.grep" or "fs.read")
            .Select(s => (s, (Func<ITool>)(() => new UnifiedFiles(s, paths, sensitive, journal)))).ToArray());

    private RecoveryJournal? Recovery => journal ?? Paths.OpenRecovery?.Invoke();
    private AuthorizedWorkspace root = null!;
    private string location = "";
    private string relative = "";
    private string? hash, parentId;
    private EntryInfo? before;
    private byte[]? next;
    private string? changes;
    private ITool? delegated;
    private ActionDetails? nested;
    private bool IsQuery => Schema.Name is "fs.list" or "fs.glob" or "fs.grep";

    protected override ActionDetails Prepare(CancellationToken token)
    {
        (root, relative, location) = Paths.Resolve(Text("path", "."), IsQuery);
        before = null;
        hash = parentId = changes = null;
        next = null;
        delegated = null;
        nested = null;
        Risk = Schema.Name == "fs.delete" ? Risk.HighImpact : Risk.Sensitive;
        if (IsQuery)
        {
            if (Schema.Name != "fs.list" && Text("pattern").Length is not (>= 1 and <= 256))
                throw new RejectedRequest("Use a search pattern between 1 and 256 characters.");
            using var lease = new EntryLease();
            parentId = WindowsEntries.Inspect(root.Directory(lease, location)).Identity;
        }
        else if (Schema.Name is "fs.copy" or "fs.move" or "fs.delete")
        {
            using var lease = new EntryLease();
            using var entry = WindowsEntries.Open(root.Parent(lease, location), Path.GetFileName(location), WindowsEntries.Read, null)!;
            bool directory = EntryLease.Check(entry, location).Directory;
            string operation = Schema.Name == "fs.delete" ? "trash" : Schema.Name[3..];
            var args = new Dictionary<string, string> { ["path"] = relative };
            if (operation != "trash")
            {
                var destination = Paths.Resolve(Text("destination"));
                if (!destination.Root.Root.Equals(root.Root, StringComparison.OrdinalIgnoreCase))
                {
                    root = Paths.CommonHome(location, destination.Absolute);
                    args["path"] = Path.GetRelativePath(root.Root, location);
                }
                args["destination"] = Path.GetRelativePath(root.Root, destination.Absolute);
            }
            delegated = FilesystemTool.Register(root, operation == "copy" ? null : Recovery, knownCredential: Sensitive)
                .Resolve((directory ? "directory." : "file.") + operation);
            nested = delegated.Validate(JsonSerializer.Serialize(args), token);
            return new(Paths.Scope, location, nested.Payload, nested.ReviewPreview);
        }
        else if (Schema.Name != "fs.mkdir")
        {
            bool create = Schema.Name == "fs.write" && !File.Exists(location);
            if (create)
            {
                next = Encoding.UTF8.GetBytes(Text("content"));
            }
            else
            {
                using var lease = new EntryLease();
                var parent = root.Parent(lease, location);
                parentId = WindowsEntries.Inspect(parent).Identity;
                using var entry = WindowsEntries.Open(parent, Path.GetFileName(location), WindowsEntries.Read, false, share: FileShare.Read)!;
                before = EntryLease.Check(entry, location, false);
                var bytes = EntryContent.Read(entry, EntryContent.MaxTextFile, token);
                hash = EntryContent.Hash(bytes);
                var (text, encoding, bom) = EntryContent.Decode(bytes);
                if (Sensitive(text)) throw new RejectedRequest("Content appears to contain protected data.");
                if (Schema.Name != "fs.read")
                {
                    if (Recovery == null) throw new RejectedRequest("Recovery storage must be available to replace an existing file.");
                    string updated = Schema.Name == "fs.patch" ? Patch(text) : Text("content");
                    if (Sensitive(updated)) throw new RejectedRequest("Refusing to write protected content.");
                    next = [.. (bom ? encoding.GetPreamble() : Array.Empty<byte>()), .. encoding.GetBytes(updated)];
                }
            }
            if (next?.Length > EntryContent.MaxTextFile) throw new RejectedRequest("The result exceeds the text-file limit.");
        }
        string payload = JsonSerializer.Serialize(new { Args, hash, parentId, identity = before?.Identity });
        return new(Paths.Scope, location, payload, $"{Schema.Name} · {location}\n{Args.GetRawText()}\n{hash}");
    }

    private string Patch(string text)
    {
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (Args.TryGetProperty("diff", out _))
        {
            if (Args.GetPropertyCount() != 2) throw new RejectedRequest("Use either a unified diff or an exact replacement.");
            return ApplyDiff(text, Text("diff"), newline, out changes);
        }
        string old = Text("oldText").ReplaceLineEndings(newline), replacement = Text("newText").ReplaceLineEndings(newline);
        int index = text.IndexOf(old, StringComparison.Ordinal);
        if (old.Length == 0 || !Args.TryGetProperty("newText", out _) || index < 0 ||
            text.IndexOf(old, index + 1, StringComparison.Ordinal) >= 0)
            throw new RejectedRequest("The patch needs exactly one matching block. Read the file and include more context.");
        changes = $"(+{Lines(replacement)} -{Lines(old)})";
        return string.Concat(text.AsSpan(0, index), replacement, text.AsSpan(index + old.Length));
        static int Lines(string s) => s.Length == 0 ? 0 : s.Count(c => c == '\n') + (s.EndsWith('\n') ? 0 : 1);
    }

    internal static string ApplyDiff(string original, string diff, string newline, out string changes)
    {
        var source = original.ReplaceLineEndings("\n").Split('\n');
        var output = new List<string>();
        var rows = diff.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        int cursor = 0, added = 0, removed = 0, i = 0;
        if (rows.Length >= 2 && rows[0].StartsWith("--- ", StringComparison.Ordinal) && rows[1].StartsWith("+++ ", StringComparison.Ordinal)) i = 2;
        while (i < rows.Length)
        {
            var header = Regex.Match(rows[i++], @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@");
            if (!header.Success) throw BadDiff();
            int Read(int group) => !header.Groups[group].Success ? 1 :
                int.TryParse(header.Groups[group].Value, out var value) && value <= 1_000_000 ? value : throw BadDiff();
            int oldCount = Read(2), newCount = Read(4);
            int index = Read(1) - (oldCount == 0 ? 0 : 1);
            if (index < cursor || index > source.Length) throw BadDiff();
            while (cursor < index) output.Add(source[cursor++]);
            if (Read(3) != output.Count + (newCount == 0 ? 0 : 1)) throw BadDiff();
            int taken = 0, written = 0;
            while (i < rows.Length && !rows[i].StartsWith("@@ ", StringComparison.Ordinal))
            {
                string line = rows[i++];
                if (line == @"\ No newline at end of file") continue;
                if (line.Length == 0 || line[0] is not (' ' or '-' or '+')) throw BadDiff();
                if (line[0] != '+')
                {
                    if (cursor >= source.Length || source[cursor++] != line[1..]) throw BadDiff();
                    taken++;
                }
                if (line[0] != '-') { output.Add(line[1..]); written++; }
                if (line[0] == '+') added++;
                if (line[0] == '-') removed++;
            }
            if (taken != oldCount || written != newCount) throw BadDiff();
        }
        if (added + removed == 0) throw BadDiff();
        output.AddRange(source.Skip(cursor));
        changes = $"(+{added} -{removed})";
        return string.Join(newline, output);
        static RejectedRequest BadDiff() => new("Unified diff context or line counts do not match. Read the file and retry.");
    }

    protected override async Task<ToolResult> RunAsync(ActionExecutionContext context)
    {
        if (delegated != null) return await delegated.ExecuteAsync(nested!, context).ConfigureAwait(false);
        var token = context.Cancellation;
        using var lease = new EntryLease();
        if (IsQuery)
        {
            var folder = root.Directory(lease, location);
            if (WindowsEntries.Inspect(folder).Identity != parentId) throw new RejectedRequest("Directory identity changed.");
            string result = FileDiscovery.Find(root, folder, location, Schema.Name, Text("pattern"), Flag("regex"),
                Flag("recursive"), Sensitive, token);
            return Verified("Scanned accessible entries.", parentId, result);
        }
        if (Schema.Name == "fs.read")
        {
            using var file = WindowsEntries.Open(root.Parent(lease, location), Path.GetFileName(location), WindowsEntries.Read, false, share: FileShare.Read)!;
            var info = EntryLease.Check(file, location, false);
            var bytes = EntryContent.Read(file, EntryContent.MaxTextFile, token);
            if (info.Identity != before!.Identity || EntryContent.Hash(bytes) != hash) throw new RejectedRequest("File changed after review.");
            int start = Number("startLine", 1), end = Number("endLine", start + 249);
            if (start < 1 || end < start || end - start >= 250) throw new RejectedRequest("Read between 1 and 250 lines.");
            string lines = string.Join('\n', EntryContent.Decode(bytes).Text.ReplaceLineEndings("\n").Split('\n')
                .Skip(start - 1).Take(end - start + 1).Select((line, i) => $"{start + i}: {line}"));
            return Verified("Read verified text.", info.Identity, lines, hash);
        }
        if (before != null)
        {
            var result = FilesystemTool.CommitJournaledFileEdit(root, Recovery!, context, location, parentId!, before, hash!, _ => next!, token);
            if (result.Status != ExecutionStatus.Verified || result.Edited == null)
                return new(result.Status, result.Message, Failure: result.Failure);
            return new(result.Status, $"Updated {Path.GetFileName(location)} {changes}".Trim(),
                new FilesystemEvidence(location, "Journaled replacement and SHA-256 read-back", result.Edited.Identity, result.Sha256, result.RecoveryId),
                ModelData: JsonSerializer.Serialize(new { sha256 = result.Sha256, changes }));
        }
        bool mkdir = Schema.Name == "fs.mkdir";
        string parentPath = mkdir ? location : Path.GetDirectoryName(location)!;
        var current = root.Pin(lease);
        string path = root.Root;
        foreach (string part in Path.GetRelativePath(path, parentPath).Split('\\'))
        {
            if (part == ".") continue;
            token.ThrowIfCancellationRequested();
            path = Path.Combine(path, part);
            using var folder = WindowsEntries.Open(current, part, WindowsEntries.Read, true, optional: true) ??
                WindowsEntries.Open(current, part, WindowsEntries.Read, true, create: true)!;
            var identity = EntryLease.Check(folder, path, true).Identity;
            current = lease.ChildDirectory(current, part, path);
            if (WindowsEntries.Inspect(current).Identity != identity) throw new RejectedRequest("Created directory changed.");
        }
        if (mkdir) return Verified("Verified folder " + Path.GetFileName(location), WindowsEntries.Inspect(current).Identity, relative);
        string leaf = Path.GetFileName(location);
        string fileId;
        using (var created = WindowsEntries.Open(current, leaf, WindowsEntries.Write, false, create: true, share: FileShare.Read)!)
        {
            fileId = EntryLease.Check(created, location, false).Identity;
            EntryContent.Write(created, next!, token);
        }
        using var read = WindowsEntries.Open(current, leaf, WindowsEntries.Read, false, share: FileShare.Read)!;
        if (EntryLease.Check(read, location, false).Identity != fileId ||
            !EntryContent.Read(read, EntryContent.MaxTextFile, token).AsSpan().SequenceEqual(next))
            return new(ExecutionStatus.Unverified, "Created file differed on read-back.", Failure: FailureKind.Verification);
        return Verified("Wrote and verified " + leaf, fileId, relative, EntryContent.Hash(next!));
    }

    private ToolResult Verified(string message, string? identity, string text, string? sha = null) =>
        new(ExecutionStatus.Verified, message, new FilesystemEvidence(location, "Checked physical entry and read-back", identity!, sha),
            ModelData: JsonSerializer.Serialize(new { path = relative, text = Sensitive(text) ? "[protected]" : EntryContent.Limit(text, 6000), sha256 = sha }));
}
