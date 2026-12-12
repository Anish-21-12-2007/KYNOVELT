using System.Text;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

/// <summary>
/// Hierarchical node representing a bounded workspace tree entry.
/// </summary>
public sealed record ProjectTreeNode(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long Bytes,
    DateTimeOffset Modified,
    IReadOnlyList<ProjectTreeNode> Children);

/// <summary>
/// Metadata for one bounded indexed workspace file.
/// </summary>
public sealed record ProjectIndexedFile(
    string RelativePath,
    long Bytes,
    DateTimeOffset Modified,
    string Extension,
    bool IsTextCandidate);

/// <summary>
/// One scrubbed local text search match within an authorized workspace.
/// </summary>
public sealed record ProjectTextMatch(
    string RelativePath,
    int LineNumber,
    string Preview,
    bool Redacted);

/// <summary>
/// Result of bounded local project indexing.
/// </summary>
public sealed record ProjectIndexSnapshot(
    IReadOnlyList<ProjectIndexedFile> Files,
    IReadOnlyList<string> ExcludedDirectories,
    bool Truncated,
    int SkippedBinaryOrProtected);

/// <summary>
/// Result of bounded local text search.
/// </summary>
public sealed record ProjectSearchResult(
    IReadOnlyList<ProjectTextMatch> Matches,
    int FilesScanned,
    int RedactedCount,
    bool Truncated);

/// <summary>
/// Bounded local file preview with 1-based line numbers, encoding metadata, and secret withholding status.
/// </summary>
public sealed record ProjectFilePreview(
    string RelativePath,
    int StartLine,
    int LineCount,
    int TotalLines,
    long TotalBytes,
    string EncodingName,
    bool HasBom,
    string Content,
    bool Redacted,
    bool SecretWithheld,
    bool Truncated,
    string Sha256);

/// <summary>
/// Performs bounded, handle-verified local indexing, text search, and line-numbered previews
/// strictly through <see cref="AuthorizedWorkspace"/>, <see cref="EntryLease"/>, and <see cref="WindowsEntries"/>.
/// </summary>
public static class ProjectIndexer
{
    public const int MaxFiles = 1000;
    public const int MaxDepth = 6;
    public const int MaxFileBytes = EntryContent.MaxTextFile;
    public const long MaxTotalScannedBytes = 16L * 1024 * 1024;
    public const int MaxMatchPreviewChars = 200;
    public const int DefaultSearchLimit = 30;
    public const int MaxSearchLimit = 50;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(15);

    public static readonly IReadOnlySet<string> DefaultExcludedDirectories =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules",
            "bin",
            "obj",
            ".venv",
            "venv",
            "__pycache__",
            "dist",
            "build",
            "out",
            "target",
            ".git",
            "TestResults",
            ".vs"
        };

    internal static bool IsResearchPath(string workspaceRelativePath)
    {
        int separator = workspaceRelativePath.IndexOfAny(['\\', '/']);
        var topLevelName = separator < 0 ? workspaceRelativePath.AsSpan() : workspaceRelativePath.AsSpan(0, separator);
        return topLevelName.Equals("AI_REFERENCES", StringComparison.OrdinalIgnoreCase) ||
            topLevelName.Equals("AI_REFFERENCES", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ResolveProjectPath(AuthorizedWorkspace scope, string path, bool allowRoot = false)
    {
        if (IsResearchPath(path) || scope.Root.Split('\\').Contains("AI_REFERENCES", StringComparer.OrdinalIgnoreCase))
            throw new RejectedRequest("The owner's reference collection is outside the project tools.");
        return scope.Resolve(path, allowRoot);
    }

    private static readonly HashSet<string> KnownBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".pdb", ".obj", ".lib", ".so", ".dylib", ".a", ".o",
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".tiff",
        ".zip", ".7z", ".gz", ".tar", ".rar", ".nupkg", ".jar", ".war", ".class",
        ".pdf", ".woff", ".woff2", ".ttf", ".otf", ".eot",
        ".mp3", ".mp4", ".wav", ".avi", ".mov", ".mkv",
        ".bin", ".dat", ".pyc", ".pyo", ".sqlite", ".db", ".mdf", ".ldf",
        ".snk", ".cer", ".crt", ".der"
    };

    /// <summary>
    /// Builds a bounded read-only index of workspace files under <paramref name="scope"/>.
    /// </summary>
    public static ProjectIndexSnapshot BuildIndex(AuthorizedWorkspace scope, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ResolveProjectPath(scope, ".", allowRoot: true);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(OperationTimeout);
        return BuildIndexInternal(scope, scope.Root, deadline.Token);
    }

    /// <summary>
    /// Converts a flat <see cref="ProjectIndexSnapshot"/> into a hierarchical tree for UI rendering.
    /// </summary>
    public static IReadOnlyList<ProjectTreeNode> BuildTree(ProjectIndexSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var rootChildren = new SortedDictionary<string, MutableNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in snapshot.Files)
        {
            string[] parts = file.RelativePath.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            var currentMap = rootChildren;
            string cumulative = "";
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                cumulative = cumulative.Length == 0 ? part : cumulative + "\\" + part;
                bool isLeaf = i == parts.Length - 1;
                if (!currentMap.TryGetValue(part, out var node))
                {
                    node = new MutableNode(
                        part,
                        cumulative,
                        isDirectory: !isLeaf,
                        bytes: isLeaf ? file.Bytes : 0,
                        modified: file.Modified);
                    currentMap[part] = node;
                }
                else if (isLeaf)
                {
                    node.Bytes = file.Bytes;
                    node.Modified = file.Modified;
                }
                currentMap = node.Children;
            }
        }

        return rootChildren.Values
            .OrderByDescending(n => n.IsDirectory)
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .Select(n => n.ToImmutable())
            .ToArray();
    }

    /// <summary>
    /// Searches local workspace text files up to bounded file, byte, depth, and match limits,
    /// withholding secret files and scrubbing matched lines.
    /// </summary>
    public static ProjectSearchResult SearchText(
        AuthorizedWorkspace scope,
        string query,
        string relativePath = ".",
        string? extension = null,
        int limit = DefaultSearchLimit,
        Func<string, bool>? knownCredential = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (string.IsNullOrWhiteSpace(query) || query.Length > 256)
            throw new RejectedRequest("Search query must be between 1 and 256 characters.");

        var credentialFilter = knownCredential ?? (_ => false);
        if (credentialFilter(query) || EntryContent.LooksSecret(query))
            throw new RejectedRequest("Search query appears to contain a credential.");

        int clampedLimit = Math.Clamp(limit, 1, MaxSearchLimit);
        string? normalizedExtension = NormalizeExtension(extension);
        string startTarget = ResolveProjectPath(scope, string.IsNullOrWhiteSpace(relativePath) ? "." : relativePath, allowRoot: true);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(OperationTimeout);
        var linkedToken = deadline.Token;

        var matches = new List<ProjectTextMatch>();
        int filesScanned = 0;
        int redactedCount = 0;
        bool truncated = false;
        long totalScannedBytes = 0;

        bool singleFile = false;
        using (var lease = new EntryLease())
        {
            if (startTarget != scope.Root)
            {
                var parent = scope.Parent(lease, startTarget);
                using var probe = WindowsEntries.Open(parent, Path.GetFileName(startTarget), WindowsEntries.Read, null, optional: true);
                if (probe == null)
                    throw new RejectedRequest("Search target was not found inside the authorized workspace.");
                var info = EntryLease.Check(probe, startTarget);
                singleFile = !info.Directory;
            }
        }

        IReadOnlyList<ProjectIndexedFile> candidates;
        if (singleFile)
        {
            string rel = Path.GetRelativePath(scope.Root, startTarget);
            string ext = Path.GetExtension(startTarget);
            using var lease = new EntryLease();
            var parent = scope.Parent(lease, startTarget);
            using var handle = WindowsEntries.Open(parent, Path.GetFileName(startTarget), WindowsEntries.Read, false, share: FileShare.Read)!;
            var info = EntryLease.Check(handle, startTarget, false);
            var modified = new DateTimeOffset(DateTime.FromFileTimeUtc(info.Written));
            candidates = [new ProjectIndexedFile(rel, info.Length, modified, ext, IsCandidateTextFile(ext, info.Length))];
        }
        else
        {
            var index = BuildIndexInternal(scope, startTarget, linkedToken);
            candidates = index.Files;
            truncated = index.Truncated;
        }

        foreach (var file in candidates)
        {
            linkedToken.ThrowIfCancellationRequested();
            if (matches.Count >= clampedLimit)
            {
                truncated = true;
                break;
            }

            if (!file.IsTextCandidate || file.Bytes > MaxFileBytes)
                continue;

            if (normalizedExtension != null &&
                !file.Extension.Equals(normalizedExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (totalScannedBytes + file.Bytes > MaxTotalScannedBytes)
            {
                truncated = true;
                break;
            }

            if (IsSecretFileName(file.RelativePath))
            {
                redactedCount++;
                continue;
            }

            byte[] bytes;
            string fullPath;
            try
            {
                fullPath = scope.Resolve(file.RelativePath);
                using var lease = new EntryLease();
                var parent = scope.Parent(lease, fullPath);
                using var handle = WindowsEntries.Open(parent, Path.GetFileName(fullPath), WindowsEntries.Read, false, share: FileShare.Read)!;
                EntryLease.Check(handle, fullPath, false);
                bytes = EntryContent.Read(handle, MaxFileBytes, linkedToken);
            }
            catch (OperationCanceledException) when (linkedToken.IsCancellationRequested)
            {
                throw;
            }
            catch (RejectedRequest)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            totalScannedBytes += bytes.Length;
            if (totalScannedBytes > MaxTotalScannedBytes)
            {
                truncated = true;
                break;
            }

            string text;
            try
            {
                text = EntryContent.Decode(bytes).Text;
            }
            catch (RejectedRequest)
            {
                continue;
            }

            filesScanned++;

            if (EntryContent.LooksSecret(text) || credentialFilter(text))
            {
                redactedCount++;
                continue;
            }

            string[] lines = text.ReplaceLineEndings("\n").Split('\n');
            for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
            {
                linkedToken.ThrowIfCancellationRequested();
                string line = lines[lineIdx];
                if (!line.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;

                var (scrubbed, lineRedacted) = ProcessExecutionService.ScrubOutput(line, credentialFilter);
                string preview = CapPreview(scrubbed, MaxMatchPreviewChars);
                matches.Add(new ProjectTextMatch(file.RelativePath, lineIdx + 1, preview, lineRedacted));
                if (matches.Count >= clampedLimit)
                {
                    truncated = true;
                    break;
                }
            }
        }

        return new ProjectSearchResult(matches.AsReadOnly(), filesScanned, redactedCount, truncated);
    }

    /// <summary>
    /// Reads a bounded local preview with 1-based line numbers, encoding/byte metadata, and secret withholding status.
    /// </summary>
    public static ProjectFilePreview ReadPreviewWithLineNumbers(
        AuthorizedWorkspace scope,
        string relativePath,
        int startLine = 1,
        int lineCount = 200,
        Func<string, bool>? knownCredential = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (startLine < 1 || startLine > 262144)
            throw new RejectedRequest("startLine must be between 1 and 262144.");
        if (lineCount < 1 || lineCount > 500)
            throw new RejectedRequest("lineCount must be between 1 and 500.");

        var credentialFilter = knownCredential ?? (_ => false);
        string fullPath = ResolveProjectPath(scope, relativePath);
        string normalizedRelative = Path.GetRelativePath(scope.Root, fullPath);

        using var lease = new EntryLease();
        var parent = scope.Parent(lease, fullPath);
        using var handle = WindowsEntries.Open(parent, Path.GetFileName(fullPath), WindowsEntries.Read, false, share: FileShare.Read)!;
        EntryLease.Check(handle, fullPath, false);

        byte[] bytes = EntryContent.Read(handle, MaxFileBytes, token);
        string sha256 = EntryContent.Hash(bytes);
        var (text, encoding, bom) = EntryContent.Decode(bytes);
        string[] allLines = text.Length == 0 ? [] : text.ReplaceLineEndings("\n").Split('\n');

        bool secret = IsSecretFileName(normalizedRelative) ||
                      EntryContent.LooksSecret(text) ||
                      credentialFilter(text);
        if (secret)
        {
            return new ProjectFilePreview(
                normalizedRelative,
                startLine,
                0,
                allLines.Length,
                bytes.Length,
                encoding.WebName,
                bom,
                "[Preview withheld: suspected credentials or session secret detected.]",
                Redacted: true,
                SecretWithheld: true,
                Truncated: false,
                sha256);
        }

        int actualStart = Math.Min(startLine, Math.Max(1, allLines.Length));
        var selected = allLines.Skip(actualStart - 1).Take(lineCount).ToArray();
        var sb = new StringBuilder();
        bool anyRedacted = false;
        bool truncated = actualStart - 1 + selected.Length < allLines.Length;

        for (int i = 0; i < selected.Length; i++)
        {
            int lineNumber = actualStart + i;
            var (scrubbedLine, lineRedacted) = ProcessExecutionService.ScrubOutput(selected[i], credentialFilter);
            if (lineRedacted) anyRedacted = true;

            string formatted = $"{lineNumber,4} | {scrubbedLine}";
            if (sb.Length + formatted.Length + 1 > 32 * 1024)
            {
                truncated = true;
                break;
            }
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(formatted);
        }

        return new ProjectFilePreview(
            normalizedRelative,
            actualStart,
            selected.Length,
            allLines.Length,
            bytes.Length,
            encoding.WebName,
            bom,
            sb.ToString(),
            Redacted: anyRedacted,
            SecretWithheld: false,
            Truncated: truncated,
            sha256);
    }

    internal static bool IsSecretFileName(string relativePath)
    {
        string fileName = Path.GetFileName(relativePath).ToLowerInvariant();
        if (fileName == ".env" || fileName.StartsWith(".env.", StringComparison.Ordinal))
            return true;

        string ext = Path.GetExtension(fileName);
        if (ext is ".pem" or ".pfx" or ".p12" or ".dpapi" or ".key" or ".kdbx")
            return true;

        return fileName is "secrets.json" or "credentials.json" or "auth.json" or "tokens.json" or
               "secrets.yaml" or "secrets.yml" or "secrets.toml";
    }

    private static ProjectIndexSnapshot BuildIndexInternal(
        AuthorizedWorkspace scope,
        string startDirectory,
        CancellationToken token)
    {
        var files = new List<ProjectIndexedFile>();
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int skipped = 0;
        bool truncated = false;
        int inspected = 0;

        using var lease = new EntryLease();
        var rootHandle = scope.Directory(lease, startDirectory);
        int initialDepth = startDirectory.Equals(scope.Root, StringComparison.OrdinalIgnoreCase)
            ? 1
            : Path.GetRelativePath(scope.Root, startDirectory).Split('\\').Length + 1;

        Walk(rootHandle, startDirectory, initialDepth);

        return new ProjectIndexSnapshot(
            files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray(),
            excluded.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            truncated,
            skipped);

        void Walk(SafeFileHandle parent, string directory, int depth)
        {
            if (depth > MaxDepth)
            {
                truncated = true;
                return;
            }

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(directory);
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            foreach (string entryPath in children)
            {
                token.ThrowIfCancellationRequested();
                if (files.Count >= MaxFiles || ++inspected > MaxFiles * 4)
                {
                    truncated = true;
                    return;
                }

                if (entryPath.Length > 240)
                {
                    skipped++;
                    continue;
                }

                string name = Path.GetFileName(entryPath);
                string relative = Path.GetRelativePath(scope.Root, entryPath);
                if (IsResearchPath(relative))
                {
                    excluded.Add(relative);
                    continue;
                }

                try
                {
                    using var childHandle = WindowsEntries.Open(parent, name, WindowsEntries.Read, null, optional: true);
                    if (childHandle == null) continue;
                    var info = EntryLease.Check(childHandle, entryPath);

                    if (info.Directory && DefaultExcludedDirectories.Contains(name))
                    {
                        excluded.Add(relative);
                        continue;
                    }

                    if (scope.Resolve(relative) != entryPath)
                    {
                        skipped++;
                        continue;
                    }

                    if (info.Directory)
                    {
                        if (depth < MaxDepth)
                        {
                            Walk(childHandle, entryPath, depth + 1);
                        }
                        else
                        {
                            truncated = true;
                        }
                    }
                    else
                    {
                        WindowsEntries.RequireDefaultStream(childHandle);
                        if (IsSecretFileName(relative))
                        {
                            skipped++;
                            continue;
                        }

                        string ext = Path.GetExtension(name);
                        bool textCandidate = IsCandidateTextFile(ext, info.Length);
                        if (!textCandidate && KnownBinaryExtensions.Contains(ext))
                            skipped++;

                        var modified = new DateTimeOffset(DateTime.FromFileTimeUtc(info.Written));
                        files.Add(new ProjectIndexedFile(relative, info.Length, modified, ext, textCandidate));
                    }
                }
                catch (RejectedRequest)
                {
                    skipped++;
                }
                catch (IOException)
                {
                    skipped++;
                }
            }
        }
    }

    private static bool IsCandidateTextFile(string extension, long length) =>
        length >= 0 &&
        length <= MaxFileBytes &&
        !KnownBinaryExtensions.Contains(extension);

    private static string? NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return null;
        string trimmed = extension.Trim();
        if (trimmed.Length > 16 || trimmed.IndexOfAny(['\\', '/', ':', '*']) >= 0)
            throw new RejectedRequest("Search extension filter is invalid.");
        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }

    private static string CapPreview(string text, int maxChars)
    {
        string trimmed = text.Trim();
        if (trimmed.Length <= maxChars) return trimmed;
        return trimmed[..(maxChars - 3)] + "...";
    }

    private sealed class MutableNode(string name, string relativePath, bool isDirectory, long bytes, DateTimeOffset modified)
    {
        public string Name { get; } = name;
        public string RelativePath { get; } = relativePath;
        public bool IsDirectory { get; } = isDirectory;
        public long Bytes { get; set; } = bytes;
        public DateTimeOffset Modified { get; set; } = modified;
        public SortedDictionary<string, MutableNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ProjectTreeNode ToImmutable() => new(
            Name,
            RelativePath,
            IsDirectory,
            Bytes,
            Modified,
            Children.Values
                .OrderByDescending(c => c.IsDirectory)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => c.ToImmutable())
                .ToArray());
    }
}
