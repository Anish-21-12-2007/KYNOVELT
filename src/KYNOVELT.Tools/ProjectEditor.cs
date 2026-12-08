using System.Text;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public sealed class ProjectEditorDocument
{
    internal ProjectEditorDocument(AuthorizedWorkspace workspace, string path, string parentIdentity, EntryInfo entry,
        byte[] bytes, string text, Encoding encoding, bool bom)
    {
        Workspace = workspace;
        Path = path;
        RelativePath = System.IO.Path.GetRelativePath(workspace.Root, path);
        ParentIdentity = parentIdentity;
        Entry = entry;
        Sha256 = EntryContent.Hash(bytes);
        Bytes = bytes.Length;
        Text = text;
        Encoding = encoding;
        HasBom = bom;
        Newline = ProjectEditor.UniformNewline(text);
    }

    internal AuthorizedWorkspace Workspace { get; }
    internal string Path { get; }
    internal string ParentIdentity { get; }
    internal EntryInfo Entry { get; }
    internal Encoding Encoding { get; }
    internal string? Newline { get; }
    public string RelativePath { get; }
    public string Sha256 { get; }
    public int Bytes { get; }
    public string Text { get; }
    public bool HasBom { get; }
    public bool CanEditFormat => Newline != null;
    public string Format => $"{Encoding.WebName}{(HasBom ? " + BOM" : "")} · " + (Newline switch
    {
        "\r\n" => "CRLF",
        "\r" => "CR",
        "\n" => "LF",
        _ => "mixed or unsupported line endings (read-only)"
    });

    public bool SameVersion(ProjectEditorDocument other) => ReferenceEquals(Workspace, other.Workspace) &&
        Path.Equals(other.Path, StringComparison.OrdinalIgnoreCase) &&
        ParentIdentity == other.ParentIdentity && Entry.Identity == other.Entry.Identity && Sha256 == other.Sha256;

    public bool MatchesWrite(ProjectPatchEvidence evidence) => Path == evidence.Target &&
        Entry.Identity == evidence.Identity && Sha256 == evidence.Sha256;
}

public static class ProjectEditor
{
    public static ProjectEditorDocument Open(AuthorizedWorkspace scope, string path, Func<string, bool>? knownCredential = null,
        CancellationToken token = default)
    {
        string target = ProjectIndexer.ResolveProjectPath(scope, path);
        string relative = Path.GetRelativePath(scope.Root, target);
        if (ProjectIndexer.IsSecretFileName(relative) || knownCredential?.Invoke(relative) == true)
            throw new RejectedRequest("Files with credential-like names are outside the editor.");

        token.ThrowIfCancellationRequested();
        using var lease = new EntryLease();
        var parent = scope.Parent(lease, target);
        using var file = WindowsEntries.Open(parent, Path.GetFileName(target), WindowsEntries.Read, false, share: FileShare.Read)!;
        var entry = EntryLease.Check(file, target, false);
        var bytes = EntryContent.Read(file, EntryContent.MaxTextFile, token);
        var (text, encoding, bom) = EntryContent.Decode(bytes);
        DemandSafeText(text, knownCredential);
        return new(scope, target, WindowsEntries.Inspect(parent).Identity, entry, bytes, text, encoding, bom);
    }

    internal static void DemandSafeText(string text, Func<string, bool>? knownCredential)
    {
        if (EntryContent.LooksSecret(text) || knownCredential?.Invoke(text) == true)
            throw new RejectedRequest("Text appears to contain credentials and is outside the editor.");
        if (text.Any(value => char.IsControl(value) && value is not ('\r' or '\n' or '\t')))
            throw new RejectedRequest("Text contains unsupported control characters.");
    }

    internal static string? UniformNewline(string text)
    {
        string? newline = null;
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] is '\u2028' or '\u2029') return null;
            if (text[index] is not ('\r' or '\n')) continue;
            string current = text[index] == '\n' ? "\n" :
                index + 1 < text.Length && text[index + 1] == '\n' ? "\r\n" : "\r";
            if (newline != null && newline != current) return null;
            newline = current;
            if (current == "\r\n") index++;
        }
        return newline ?? "\n";
    }

    internal static string NormalizeNewline(string text, string newline) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", newline, StringComparison.Ordinal);
}

public sealed class ProjectEditorSave : ITool
{
    public static ToolSchema Definition { get; } = new("editor.save", "editor_save",
        "Save the exact locally reviewed editor draft through the project recovery journal.",
        """{"type":"object","properties":{},"additionalProperties":false}""");

    private readonly ProjectEditorDocument original;
    private readonly RecoveryJournal journal;
    private readonly Func<string, bool>? knownCredential;
    private readonly byte[] updated;
    private readonly ActionDetails details;

    public ProjectDiffResult Diff { get; }
    public ToolSchema Schema => Definition;
    public Risk Risk => Risk.HighImpact;

    public ProjectEditorSave(AuthorizedWorkspace scope, RecoveryJournal journal, ProjectEditorDocument original,
        string draft, Func<string, bool>? knownCredential = null, CancellationToken token = default)
    {
        if (!ReferenceEquals(scope, original.Workspace) || !scope.Writable || original.Newline == null)
            throw new RejectedRequest("Saving requires the original writable workspace grant and a supported text format.");
        if (AuthorizedWorkspace.Within(journal.Root, scope.Root) || AuthorizedWorkspace.Within(scope.Root, journal.Root))
            throw new RejectedRequest("The recovery store must be outside the project workspace.");
        if (draft.Length > EntryContent.MaxTextFile || draft.Contains('\u2028') || draft.Contains('\u2029'))
            throw new RejectedRequest("Draft exceeds the editor limit or contains unsupported line separators.");
        token.ThrowIfCancellationRequested();
        ProjectEditor.DemandSafeText(original.Text, knownCredential);
        ProjectEditor.DemandSafeText(draft, knownCredential);
        string normalized = ProjectEditor.NormalizeNewline(draft, original.Newline);
        byte[] encoded;
        try { encoded = original.Encoding.GetBytes(normalized); }
        catch (EncoderFallbackException) { throw new RejectedRequest("Draft contains incomplete Unicode text."); }
        updated = original.HasBom ? [.. original.Encoding.GetPreamble(), .. encoded] : encoded;
        if (updated.Length > EntryContent.MaxTextFile)
            throw new RejectedRequest("Encoded draft exceeds 256 KiB.");
        string digest = EntryContent.Hash(updated);
        if (digest == original.Sha256) throw new RejectedRequest("There are no byte changes to save.");
        Diff = ProjectDiff.Compute(original.RelativePath, original.Text, normalized, original.Sha256, digest, contextLines: 2);
        token.ThrowIfCancellationRequested();
        if (Diff.Truncated || Diff.UnifiedText.Length == 0 || Diff.UnifiedText.Length > ProjectDiff.MaxUnifiedTextChars)
            throw new RejectedRequest("This change cannot fit an exact review. Make smaller edits or edit the file outside KYNOVELT.");

        this.original = original;
        this.journal = journal;
        this.knownCredential = knownCredential;
        details = new(scope.Root, original.Path, $"{original.ParentIdentity}:{original.Entry.Identity}:{original.Sha256}:{digest}",
            $"Save {original.RelativePath} in {scope.Root} (local only)\nFormat: {original.Format}" +
            $"\nBefore SHA-256: {original.Sha256}\nAfter SHA-256: {digest}\n{Diff.UnifiedText}");
    }

    public ActionDetails Validate(string arguments) => Validate(arguments, CancellationToken.None);

    public ActionDetails Validate(string arguments, CancellationToken token)
    {
        if (arguments != "{}") throw new RejectedRequest("Editor saves accept only the frozen local draft.");
        var current = ProjectEditor.Open(original.Workspace, original.RelativePath, knownCredential, token);
        if (!original.SameVersion(current))
            throw new RejectedRequest("The file changed since it was opened. Check disk and reload or retain your draft.");
        return details;
    }

    public Task<ToolResult> ExecuteAsync(ActionDetails action, ActionExecutionContext context)
    {
        if (action != details)
            return Task.FromResult(new ToolResult(ExecutionStatus.Rejected, "The editor proposal changed.", Failure: FailureKind.Validation));
        var outcome = FilesystemTool.CommitJournaledFileEdit(original.Workspace, journal, context, original.Path,
            original.ParentIdentity, original.Entry, original.Sha256, _ => updated, context.Cancellation);
        if (outcome.Status != ExecutionStatus.Verified)
            return Task.FromResult(new ToolResult(outcome.Status, outcome.Message, Failure: outcome.Failure));
        var evidence = new ProjectPatchEvidence(original.Path, "Reopened replacement and verified intended bytes and prior-content backup",
            outcome.Edited!.Identity, outcome.Sha256!, outcome.RecoveryId, Diff.RemovedCount);
        return Task.FromResult(new ToolResult(ExecutionStatus.Verified, "Saved and independently verified the file and recovery backup.", evidence));
    }
}
