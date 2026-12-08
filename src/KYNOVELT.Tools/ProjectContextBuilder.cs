using System.Text;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

/// <summary>
/// Builds bounded, secret-filtered project context snapshots for provider/runner requests
/// strictly through <see cref="AuthorizedWorkspace"/>, <see cref="EntryLease"/>, and <see cref="EntryContent"/>.
/// </summary>
public sealed class ProjectContextBuilder : IProjectWorkspaceContext
{
    public const int MaxAllowedContextBytes = 1024 * 1024;

    private readonly AuthorizedWorkspace scope;
    private readonly ProjectDetectionResult detection;
    private readonly Func<string, bool> knownCredential;

    public ProjectContextBuilder(
        AuthorizedWorkspace scope,
        ProjectDetectionResult? detection = null,
        Func<string, bool>? knownCredential = null)
    {
        this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
        this.detection = detection ?? ProjectDetector.Detect(scope);
        this.knownCredential = knownCredential ?? (_ => false);
    }

    public string WorkspaceRoot => scope.Root;
    public string WorkspaceIdentity => scope.Identity;
    public bool Writable => scope.Writable;
    public string DetectedKind => detection.PrimaryKind;

    /// <summary>
    /// Builds a bounded <see cref="ProjectContextSnapshot"/> from user-selected file line ranges,
    /// withholding secret-looking files into <see cref="ProjectContextSnapshot.ExcludedFiles"/>
    /// and enforcing the UTF-8 <paramref name="maxBytes"/> ceiling.
    /// </summary>
    public Task<ProjectContextSnapshot> BuildBoundedContextAsync(
        IReadOnlyList<(string RelativePath, int StartLine, int EndLine)> selections,
        int maxBytes,
        string? approvedDestination,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(selections);
        cancellation.ThrowIfCancellationRequested();

        if (maxBytes <= 0 || maxBytes > MaxAllowedContextBytes)
            throw new RejectedRequest($"Context byte limit must be between 1 and {MaxAllowedContextBytes}.");

        var items = new List<ProjectContextItem>();
        var excluded = new List<string>();
        long totalBytes = 0;

        foreach (var (rawPath, startLine, endLine) in selections)
        {
            cancellation.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(rawPath))
                throw new RejectedRequest("Context selection path cannot be empty.");

            if (startLine < 1 || endLine < startLine || endLine > 262144)
                throw new RejectedRequest($"Invalid line range {startLine}..{endLine} for '{rawPath}'.");

            if (ProjectIndexer.IsSecretFileName(rawPath))
            {
                AddExcluded(rawPath);
                continue;
            }

            string fullPath;
            try
            {
                fullPath = ProjectIndexer.ResolveProjectPath(scope, rawPath);
            }
            catch (RejectedRequest)
            {
                AddExcluded(rawPath);
                continue;
            }

            string normalizedRelative = Path.GetRelativePath(scope.Root, fullPath);

            byte[] bytes;
            try
            {
                using var lease = new EntryLease();
                var parent = scope.Parent(lease, fullPath);
                using var handle = WindowsEntries.Open(parent, Path.GetFileName(fullPath), WindowsEntries.Read, false, share: FileShare.Read)!;
                EntryLease.Check(handle, fullPath, false);
                bytes = EntryContent.Read(handle, EntryContent.MaxTextFile, cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is RejectedRequest or IOException)
            {
                AddExcluded(normalizedRelative);
                continue;
            }

            string fullText;
            try
            {
                fullText = EntryContent.Decode(bytes).Text;
            }
            catch (RejectedRequest)
            {
                AddExcluded(normalizedRelative);
                continue;
            }

            if (EntryContent.LooksSecret(fullText) || knownCredential(fullText))
            {
                AddExcluded(normalizedRelative);
                continue;
            }

            string[] lines = fullText.Length == 0 ? [] : fullText.ReplaceLineEndings("\n").Split('\n');
            if (lines.Length == 0)
            {
                items.Add(new ProjectContextItem(normalizedRelative, 1, 1, 0, string.Empty));
                continue;
            }

            int actualStart = Math.Min(startLine, lines.Length);
            int actualEnd = Math.Min(endLine, lines.Length);
            string snippet = string.Join('\n', lines.Skip(actualStart - 1).Take(actualEnd - actualStart + 1));

            if (EntryContent.LooksSecret(snippet) || knownCredential(snippet))
            {
                AddExcluded(normalizedRelative);
                continue;
            }

            long itemBytes = Encoding.UTF8.GetByteCount(snippet);
            if (totalBytes + itemBytes > maxBytes)
            {
                AddExcluded(normalizedRelative);
                continue;
            }

            items.Add(new ProjectContextItem(normalizedRelative, actualStart, actualEnd, itemBytes, snippet));
            totalBytes += itemBytes;
        }

        return Task.FromResult(new ProjectContextSnapshot(
            WorkspaceRoot,
            WorkspaceIdentity,
            Writable,
            DetectedKind,
            detection.Frameworks,
            items.AsReadOnly(),
            excluded.AsReadOnly(),
            totalBytes,
            approvedDestination));

        void AddExcluded(string path)
        {
            if (!excluded.Contains(path, StringComparer.OrdinalIgnoreCase))
                excluded.Add(path);
        }
    }
}
