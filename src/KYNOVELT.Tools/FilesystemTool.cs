using System.Globalization;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public sealed partial class FilesystemTool : ITool
{
    private readonly AuthorizedWorkspace scope;
    private readonly RecoveryJournal? journal;
    private readonly Spec spec;
    private readonly string? recipient;
    private readonly Func<string, bool> knownCredential;

    private FilesystemTool(AuthorizedWorkspace scope, RecoveryJournal? journal, Spec spec, string? recipient,
        Func<string, bool> knownCredential)
        => (this.scope, this.journal, this.spec, this.recipient, this.knownCredential) = (scope, journal, spec, recipient, knownCredential);

    public ToolSchema Schema => spec.Schema;
    public Risk Risk => spec.Risk;
    public static RegisteredTools Register(AuthorizedWorkspace scope, RecoveryJournal? journal = null,
        string? approvedReadDestination = null, Func<string, bool>? knownCredential = null, bool includeArchives = false,
        bool includeManifestValidation = false, bool allowRoutineContentSharing = false)
    {
        if (journal != null && !(scope.IsProfileRoot && AuthorizedWorkspace.Within(journal.Root,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))) &&
            (AuthorizedWorkspace.Within(journal.Root, scope.Root) ||
                                AuthorizedWorkspace.Within(scope.Root, journal.Root)))
            throw new ArgumentException("Recovery storage and the model workspace must be disjoint.", nameof(journal));
        return new(Specs.Where(s => (scope.UserFolder == null && !scope.IsProfileRoot ||
                s.Schema.Name is "directory.create" or "directory.list" or "file.create" or "file.read" or "file.metadata" or "file.search") &&
                (!s.Write || scope.Writable) && (!s.Journal || journal != null) &&
                (s.Schema.Name != "file.read" || approvedReadDestination != null) &&
                (includeManifestValidation || s.Schema.Name != "file.validate_manifest") &&
                (includeArchives || !s.Schema.Name.StartsWith("archive.", StringComparison.Ordinal)))
            .Select(s => (s.Schema, (Func<ITool>)(() => new FilesystemTool(scope, journal,
                allowRoutineContentSharing && s.Schema.Name == "file.read" ? s with { Risk = Risk.Sensitive } : s, approvedReadDestination,
                knownCredential ?? (_ => false))))).ToArray());
    }

    private sealed record Parameter(string Name, string Type = "string", bool Required = true);
    private sealed record Spec(ToolSchema Schema, Risk Risk, bool Write, bool Journal, Parameter[] Parameters);
    private static Spec Declare(string name, string description, Risk risk, bool write, bool journal, params Parameter[] parameters) =>
        new(new(name, name.Replace('.', '_'), description,
            JsonSerializer.Serialize(new
            {
                type = "object",
                properties = parameters.ToDictionary(x => x.Name, x => new { type = x.Type }),
                required = parameters.Where(x => x.Required).Select(x => x.Name),
                additionalProperties = false
            }), FeedbackBytes: name is "file.read" or "directory.list" or "file.search" ? 24 * 1024 : 768),
            risk, write, journal, parameters);

    private static readonly Parameter PathArg = new("path"), To = new("destination"), Content = new("content");
    private static readonly Spec[] Specs =
    [
        Declare("file.create", "Create one new UTF-8 text file. fileName is workspace-relative.", Risk.Routine, true, false, new("fileName"), Content),
        Declare("file.read", "Read a bounded text page. Explicitly asks to share that page with the active provider.", Risk.HighImpact, false, false,
            PathArg, new("startLine", "integer", false), new("lineCount", "integer", false)),
        Declare("file.validate_manifest", "Check JSON or MSBuild XML syntax in a bounded local file. Returns a syntax verdict without evaluating the project or sharing file content.", Risk.Routine, false, false, PathArg),
        Declare("file.metadata", "Inspect an authorized file. Returns byte count, modification time and SHA-256 for bounded plain files.", Risk.Routine, false, false, PathArg),
        Declare("file.search", "Search bounded workspace filenames. Use . for the selected root.", Risk.Routine, false, false,
            PathArg, new("name", Required: false), new("extension", Required: false), new("depth", "integer", false),
            new("limit", "integer", false), new("minBytes", "integer", false), new("maxBytes", "integer", false), new("modifiedAfter", Required: false)),
        Declare("file.edit", "Replace or append bounded text. Supply the exact sha256 reported by file.metadata.", Risk.Sensitive, true, true,
            PathArg, new("sha256"), new("mode"), Content),
        Declare("file.copy", "Copy one file to a new workspace-relative destination.", Risk.Sensitive, true, false, PathArg, To),
        Declare("file.move", "Move one file to a new workspace-relative destination.", Risk.Sensitive, true, true, PathArg, To),
        Declare("file.rename", "Rename one file in its existing parent. Destination is workspace-relative.", Risk.Sensitive, true, true, PathArg, To),
        Declare("file.trash", "Move a file into protected recoverable storage. Requires explicit review.", Risk.HighImpact, true, true, PathArg),
        Declare("directory.create", "Create one new directory whose parent exists.", Risk.Routine, true, false, PathArg),
        Declare("directory.list", "List the immediate entries of an authorized folder. Use . for the selected root. Limit is optional, from 1 to 30 (default 20).", Risk.Routine, false, false,
            PathArg, new("limit", "integer", false)),
        Declare("directory.copy", "Copy a bounded tree to an unoccupied workspace-relative destination.", Risk.Sensitive, true, false, PathArg, To),
        Declare("directory.move", "Move a bounded directory tree within the workspace.", Risk.Sensitive, true, true, PathArg, To),
        Declare("directory.rename", "Rename a bounded directory tree in its existing parent.", Risk.Sensitive, true, true, PathArg, To),
        Declare("directory.trash", "Move a bounded directory tree into protected recovery storage.", Risk.HighImpact, true, true, PathArg),
        Declare("archive.create", "Create a ZIP from a bounded authorized folder at a new workspace-relative destination.", Risk.Sensitive, true, false, PathArg, To),
        Declare("archive.inspect", "Verify and list the entries of a bounded ZIP archive without extracting or reading text.", Risk.Sensitive, false, false, PathArg),
        Declare("archive.extract", "Extract a validated ZIP to a new empty workspace-relative folder.", Risk.Sensitive, true, false, PathArg, To),
        Declare("filesystem.recover", "Restore one available record by its recoveryId. Conflicts stop recovery.", Risk.HighImpact, true, true, new Parameter("recoveryId"))
    ];

    private sealed record Plan(string Source, string ParentIdentity, EntryInfo? Reviewed, string? Fingerprint,
        string? Destination = null, string? DestinationParent = null, string? Content = null, string? EditMode = null,
        int Line = 1, int Count = 30, EntryFilter? Filter = null, RecoveryRecord? Recovery = null);

    public ActionDetails Validate(string arguments) => Validate(arguments, default);
    public ActionDetails Validate(string arguments, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var plan = Parse(arguments, out var preview, deadline.Token);
        return new(scope.Root, EvidenceTarget(plan), JsonSerializer.Serialize(plan), preview);
    }

    private string EvidenceTarget(Plan plan) =>
        Schema.Name is "archive.create" or "archive.extract" ? plan.Destination! : plan.Source;

    private Plan Parse(string arguments, out string preview, CancellationToken token)
    {
        string name = Schema.Name;
        if (Encoding.UTF8.GetByteCount(arguments) > FileCreationSchema.MaxArgumentsBytes || knownCredential(arguments))
            throw new RejectedRequest("Tool arguments exceed the bound or contain a session credential.");
        using var doc = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object) throw new RejectedRequest("Expected object arguments.");
        foreach (var property in args.EnumerateObject())
        {
            var field = spec.Parameters.SingleOrDefault(x => x.Name == property.Name);
            if (field == null || (field.Type == "string" && property.Value.ValueKind != JsonValueKind.String) ||
                (field.Type == "integer" && (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out _))))
                throw new RejectedRequest("Unknown argument or incorrect value type.");
            if (field.Type == "string" && knownCredential(property.Value.GetString()!))
                throw new RejectedRequest("A session credential is outside the workspace tool surface.");
        }
        if (spec.Parameters.Any(x => x.Required && !args.TryGetProperty(x.Name, out _)))
            throw new RejectedRequest("A required filesystem argument is missing.");

        string? Text(string key) => args.TryGetProperty(key, out var v) ? v.GetString() : null;
        int? Number(string key) => args.TryGetProperty(key, out var v) ? v.GetInt32() : null;
        int Bounded(string key, int fallback, int min, int max)
        {
            int value = Number(key) ?? fallback;
            return value >= min && value <= max ? value : throw new RejectedRequest("A numeric limit is out of range.");
        }

        token.ThrowIfCancellationRequested();
        using var lease = new EntryLease();
        bool listing = name is "directory.list" or "file.search";
        bool create = name is "file.create" or "directory.create";
        bool directory = listing || IsDirectorySource(name);
        bool recover = name == "filesystem.recover";
        RecoveryRecord? recovery = null;
        if (recover)
        {
            if (!Guid.TryParse(Text("recoveryId"), out var id)) throw new RejectedRequest("Recovery requires a valid record ID.");
            recovery = journal!.Find(scope, id);
            directory = recovery.Directory;
        }
        string source = scope.Resolve(recovery?.Original ?? Text(name == "file.create" ? "fileName" : "path")!, listing);
        bool root = listing && source == scope.Root;
        var parent = root ? scope.Pin(lease) : scope.Parent(lease, source);
        string parentId = WindowsEntries.Inspect(parent).Identity;
        EntryInfo? sourceInfo = null;
        string? fingerprint = null;
        string? content = Text("content"), editMode = Text("mode");
        if (content != null && (Encoding.UTF8.GetByteCount(content) > FileCreate.MaxContentBytes || EntryContent.LooksSecret(content)))
            throw new RejectedRequest("Text exceeds 16 KiB or appears to contain credentials.");
        preview = "Target: " + Path.GetRelativePath(scope.Root, source);
        if (create || recovery?.Kind is RecoveryKind.Move or RecoveryKind.Trash || recovery?.State == RecoveryState.Pending)
            EnsureMissing(parent, source);
        else
        {
            if (root) sourceInfo = WindowsEntries.Inspect(parent);
            else
            {
                using var entry = Open(parent, source, directory, WindowsEntries.Read, FileShare.Read);
                sourceInfo = EntryLease.Check(entry, source, directory);
                if (name == "file.validate_manifest")
                {
                    WindowsEntries.RequireDefaultStream(entry);
                    ManifestSyntax.RequireSupported(source);
                    if (sourceInfo.Length > EntryContent.MaxTextFile) throw new RejectedRequest("Manifest exceeds the 256 KiB syntax-check limit.");
                    preview += "\nCheck syntax locally without evaluating the project or sharing its contents.";
                }
                if ((name == "file.read" || name == "file.validate_manifest") && sourceInfo.Length <= EntryContent.MaxTextFile)
                    fingerprint = EntryContent.Hash(EntryContent.Read(entry, EntryContent.MaxTextFile, token));
                if (!listing && (spec.Write || name == "archive.inspect"))
                {
                    var shape = Snapshot(entry, source, directory, token);
                    fingerprint = shape.Hash;
                    if (name is "archive.inspect" or "archive.extract")
                    {
                        RequireZipPath(source);
                        var contents = ReadZip(shape.Files.Single().Bytes, token);
                        preview += $"\nZIP entries: {contents.Directories.Count + contents.Files.Count}\nArchive SHA-256: {fingerprint}";
                    }
                    if (name == "file.edit")
                    {
                        if (!fingerprint.Equals(Text("sha256"), StringComparison.OrdinalIgnoreCase))
                            throw new RejectedRequest("Edit hash is stale. Request file.metadata again.");
                        var next = Edit(shape.Files.Single().Bytes, editMode!, content!);
                        var beforeText = EntryContent.Decode(shape.Files.Single().Bytes).Text;
                        var afterText = EntryContent.Decode(next).Text;
                        if (EntryContent.LooksSecret(beforeText) || knownCredential(beforeText))
                            throw new RejectedRequest("Files with suspected credentials are outside the edit surface.");
                        preview += "\nBefore:\n" + ReviewText(beforeText) + "\nAfter:\n" + ReviewText(afterText) +
                            "\nEdit operation: " + editMode + "\nExact input:\n" + content +
                            "\nBefore SHA-256: " + fingerprint + "\nAfter SHA-256: " + EntryContent.Hash(next);
                    }
                }
            }
        }

        string? destination = Text("destination") is { } requested ? scope.Resolve(requested) : null;
        string? destinationParent = null;
        if (destination != null)
        {
            if (AuthorizedWorkspace.Within(destination, source) ||
                (name.EndsWith(".rename", StringComparison.Ordinal) &&
                 !string.Equals(Path.GetDirectoryName(destination), Path.GetDirectoryName(source), StringComparison.OrdinalIgnoreCase)))
                throw new RejectedRequest("Choose a distinct destination. Rename must stay in the same parent.");
            if (name == "archive.create") RequireZipPath(destination);
            var other = scope.Parent(lease, destination);
            EnsureMissing(other, destination);
            destinationParent = WindowsEntries.Inspect(other).Identity;
            preview += "\nDestination: " + Path.GetRelativePath(scope.Root, destination);
        }
        if (name.EndsWith(".trash", StringComparison.Ordinal))
        {
            RequireSameStoreVolume(lease, sourceInfo!);
            preview += "\nRecovery destination: " + journal!.Root + " (new protected record)";
        }
        if (name == "file.edit") RequireSameStoreVolume(lease, sourceInfo!);
        if (recovery != null)
        {
            preview += "\nRecovery source: " + (recovery.Kind == RecoveryKind.Move ?
                scope.Resolve(recovery.Destination) : journal!.ObjectPath(recovery.Id)) +
                "\nRecord: " + recovery.Id + "\nSeparately authorized recovery. Occupied or changed targets are rejected.";
            if (recovery.Kind == RecoveryKind.Edit && recovery.State == RecoveryState.Available &&
                (fingerprint != recovery.Expected || sourceInfo!.Identity != recovery.CurrentIdentity))
                throw new RejectedRequest("The edited file changed since verification.");
        }

        EntryFilter? filter = null;
        if (listing)
        {
            long? min = args.TryGetProperty("minBytes", out _) ? Bounded("minBytes", 0, 0, int.MaxValue) : null;
            long? max = args.TryGetProperty("maxBytes", out _) ? Bounded("maxBytes", 0, 0, int.MaxValue) : null;
            if (min > max) throw new RejectedRequest("The minimum size must not exceed the maximum.");
            DateTimeOffset? since = null;
            if (Text("modifiedAfter") is { } date)
                since = DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant)
                    ? instant : throw new RejectedRequest("Use an ISO 8601 modification time.");
            string? match = Text("name"), extension = Text("extension");
            if (match?.Length > 120 || extension?.Length > 16) throw new RejectedRequest("Search filter is too long.");
            filter = new(Bounded("depth", 1, 1, 5), Bounded("limit", 20, 1, 30), match, extension, min, max, since, name == "file.search");
            preview += $"\nDepth: {filter.Depth} · Results: {filter.Limit}";
            if (match != null) preview += "\nName contains: " + match;
            if (extension != null) preview += "\nExtension: " + extension;
            if (min != null) preview += "\nMinimum bytes: " + min;
            if (max != null) preview += "\nMaximum bytes: " + max;
            if (since != null) preview += "\nModified on or after: " + since.Value.ToString("O", CultureInfo.InvariantCulture);
        }

        int line = Bounded("startLine", 1, 1, 262144), count = Bounded("lineCount", 30, 1, 100);
        if (name == "file.read")
        {
            preview += $"\nShare lines {line}–{line + count - 1} (up to 3,000 characters)\nRecipient: {recipient}";
            if (fingerprint != null) preview += "\nSHA-256: " + fingerprint;
        }
        if (name == "file.create") preview += "\nContent:\n" + content;
        preview += "\nWorkspace: " + scope.Root + "\nAccess: " + (scope.Writable ? "Read/write" : "Read-only");
        return new(source, parentId, sourceInfo, fingerprint, destination, destinationParent, content, editMode, line, count, filter, recovery);
    }

    private string ReviewText(string text) =>
        EntryContent.LooksSecret(text) || knownCredential(text) ? "[Preview withheld: possible credentials]" : EntryContent.Limit(text, 1800);

    private void RequireSameStoreVolume(EntryLease lease, EntryInfo entry)
    {
        if (WindowsEntries.Inspect(journal!.Pin(lease)).Volume != entry.Volume)
            throw new RejectedRequest("Protected recovery is available only on the recovery store's local volume.");
    }

    private static SafeFileHandle Open(SafeFileHandle parent, string path, bool directory, uint access, FileShare share) =>
        WindowsEntries.Open(parent, Path.GetFileName(path), access, directory, share: share)!;

    private static void EnsureMissing(SafeFileHandle parent, string path)
    {
        using var handle = WindowsEntries.Open(parent, Path.GetFileName(path), WindowsEntries.Read, null, optional: true);
        if (handle != null) throw new RejectedRequest("Destination already exists.");
    }

    private static byte[] Edit(byte[] old, string mode, string content)
    {
        var (text, encoding, bom) = EntryContent.Decode(old);
        var revised = mode switch
        {
            "append" => text + content,
            "replace" => content,
            _ => throw new RejectedRequest("Edit mode must be append or replace.")
        };
        var bytes = (bom ? encoding.GetPreamble() : []).Concat(encoding.GetBytes(revised)).ToArray();
        if (bytes.Length > EntryContent.MaxTextFile) throw new RejectedRequest("Edited text exceeds 256 KiB.");
        return bytes;
    }
}
