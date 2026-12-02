using System.Text;

namespace KYNOVELT.Tools;

/// <summary>
/// Kind of line inside a deterministic project diff hunk.
/// </summary>
public enum DiffLineKind
{
    Context,
    Added,
    Removed
}

/// <summary>
/// One line in a deterministic project diff with 1-based old/new line coordinates.
/// </summary>
public sealed record DiffLine(DiffLineKind Kind, int? OldLine, int? NewLine, string Text);

/// <summary>
/// Deterministic line-based LCS diff output bounded for review and UI display.
/// </summary>
public sealed record ProjectDiffResult(
    string RelativePath,
    string? OldSha256,
    string? NewSha256,
    IReadOnlyList<DiffLine> Lines,
    int AddedCount,
    int RemovedCount,
    bool Truncated,
    string UnifiedText);

/// <summary>
/// Computes bounded, deterministic line-based diffs using Hirschberg linear-space LCS.
/// </summary>
public static class ProjectDiff
{
    public const int MaxDiffBytes = EntryContent.MaxTextFile;
    public const int MaxDiffLines = 4096;
    public const int MaxUnifiedTextChars = 32 * 1024;
    public const int MaxOutputLines = 1500;

    /// <summary>
    /// Computes a deterministic unified diff between two UTF-8/text byte buffers.
    /// </summary>
    public static ProjectDiffResult Compute(
        string relativePath,
        byte[] oldBytes,
        byte[] newBytes,
        int contextLines = 3)
    {
        ArgumentNullException.ThrowIfNull(oldBytes);
        ArgumentNullException.ThrowIfNull(newBytes);

        string oldHash = EntryContent.Hash(oldBytes);
        string newHash = EntryContent.Hash(newBytes);
        string oldText = EntryContent.Decode(oldBytes).Text;
        string newText = EntryContent.Decode(newBytes).Text;
        return Compute(relativePath, oldText, newText, oldHash, newHash, contextLines);
    }

    /// <summary>
    /// Computes a deterministic unified diff between two text strings.
    /// </summary>
    public static ProjectDiffResult Compute(
        string relativePath,
        string oldText,
        string newText,
        string? oldSha256 = null,
        string? newSha256 = null,
        int contextLines = 3)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(oldText);
        ArgumentNullException.ThrowIfNull(newText);

        string normalizedPath = relativePath.Replace('\\', '/');
        int clampedContext = Math.Clamp(contextLines, 0, 10);
        bool truncated = false;

        string boundedOld = BoundUtf8(oldText, MaxDiffBytes, ref truncated);
        string boundedNew = BoundUtf8(newText, MaxDiffBytes, ref truncated);

        string[] oldLines = SplitLines(boundedOld, MaxDiffLines, ref truncated);
        string[] newLines = SplitLines(boundedNew, MaxDiffLines, ref truncated);

        int prefix = 0;
        int minLen = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < minLen && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
            prefix++;

        int suffix = 0;
        int maxSuffix = minLen - prefix;
        while (suffix < maxSuffix &&
               string.Equals(oldLines[oldLines.Length - 1 - suffix], newLines[newLines.Length - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        var rawOps = new List<DiffLine>(oldLines.Length + newLines.Length);
        for (int i = 0; i < prefix; i++)
            rawOps.Add(new DiffLine(DiffLineKind.Context, i + 1, i + 1, oldLines[i]));

        var oldMid = oldLines.AsSpan(prefix, oldLines.Length - prefix - suffix);
        var newMid = newLines.AsSpan(prefix, newLines.Length - prefix - suffix);

        int oldCursor = prefix + 1;
        int newCursor = prefix + 1;
        EmitMiddleLcs(oldMid, newMid, ref oldCursor, ref newCursor, rawOps);

        for (int i = 0; i < suffix; i++)
        {
            int oldIdx = oldLines.Length - suffix + i;
            rawOps.Add(new DiffLine(DiffLineKind.Context, oldCursor + i, newCursor + i, oldLines[oldIdx]));
        }

        int addedCount = 0;
        int removedCount = 0;
        foreach (var op in rawOps)
        {
            if (op.Kind == DiffLineKind.Added) addedCount++;
            else if (op.Kind == DiffLineKind.Removed) removedCount++;
        }

        if (addedCount == 0 && removedCount == 0)
        {
            string unchangedText = truncated ? "[Diff truncated before any differences were found]" : string.Empty;
            return new ProjectDiffResult(normalizedPath, oldSha256, newSha256, [], 0, 0, truncated, unchangedText);
        }

        var hunkLines = new List<DiffLine>();
        var unified = new StringBuilder();
        unified.Append("--- a/").Append(normalizedPath).Append('\n');
        unified.Append("+++ b/").Append(normalizedPath).Append('\n');

        var changeIndices = new List<int>();
        for (int i = 0; i < rawOps.Count; i++)
        {
            if (rawOps[i].Kind != DiffLineKind.Context)
                changeIndices.Add(i);
        }

        int idx = 0;
        while (idx < changeIndices.Count)
        {
            int hunkStart = Math.Max(0, changeIndices[idx] - clampedContext);
            int hunkEnd = Math.Min(rawOps.Count - 1, changeIndices[idx] + clampedContext);
            idx++;

            while (idx < changeIndices.Count && changeIndices[idx] - clampedContext <= hunkEnd + 1)
            {
                hunkEnd = Math.Min(rawOps.Count - 1, changeIndices[idx] + clampedContext);
                idx++;
            }

            int oldStart = rawOps[hunkStart].OldLine ?? FirstLineNumber(rawOps, hunkStart, hunkEnd, isOld: true);
            int newStart = rawOps[hunkStart].NewLine ?? FirstLineNumber(rawOps, hunkStart, hunkEnd, isOld: false);
            int oldCount = 0;
            int newCount = 0;

            for (int k = hunkStart; k <= hunkEnd; k++)
            {
                if (rawOps[k].Kind != DiffLineKind.Added) oldCount++;
                if (rawOps[k].Kind != DiffLineKind.Removed) newCount++;
            }

            unified.Append($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@\n");

            for (int k = hunkStart; k <= hunkEnd; k++)
            {
                if (hunkLines.Count >= MaxOutputLines || unified.Length >= MaxUnifiedTextChars)
                {
                    truncated = true;
                    break;
                }

                var line = rawOps[k];
                hunkLines.Add(line);
                char marker = line.Kind switch
                {
                    DiffLineKind.Added => '+',
                    DiffLineKind.Removed => '-',
                    _ => ' '
                };
                unified.Append(marker).Append(line.Text).Append('\n');
            }

            if (truncated && (hunkLines.Count >= MaxOutputLines || unified.Length >= MaxUnifiedTextChars))
                break;
        }

        if (truncated)
            unified.Append("[diff truncated]\n");

        return new ProjectDiffResult(
            normalizedPath,
            oldSha256,
            newSha256,
            hunkLines.AsReadOnly(),
            addedCount,
            removedCount,
            truncated,
            unified.ToString().TrimEnd('\n'));
    }

    private static int FirstLineNumber(List<DiffLine> ops, int start, int end, bool isOld)
    {
        for (int i = start; i <= end; i++)
        {
            int? num = isOld ? ops[i].OldLine : ops[i].NewLine;
            if (num.HasValue) return num.Value;
        }
        return 1;
    }

    private static string BoundUtf8(string text, int maxBytes, ref bool truncated)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return text;

        truncated = true;
        int len = Math.Min(text.Length, maxBytes);
        while (len > 0 && Encoding.UTF8.GetByteCount(text.AsSpan(0, len)) > maxBytes)
            len = Math.Min(len - 1, len * maxBytes / Math.Max(1, Encoding.UTF8.GetByteCount(text.AsSpan(0, len))));
        if (len > 0 && char.IsHighSurrogate(text[len - 1]))
            len--;
        return text[..len];
    }

    private static string[] SplitLines(string text, int maxLines, ref bool truncated)
    {
        if (text.Length == 0)
            return [];

        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length <= maxLines)
            return lines;

        truncated = true;
        return lines[..maxLines];
    }

    private static void EmitMiddleLcs(
        ReadOnlySpan<string> a,
        ReadOnlySpan<string> b,
        ref int oldLine,
        ref int newLine,
        List<DiffLine> output)
    {
        if (a.Length == 0)
        {
            for (int j = 0; j < b.Length; j++)
                output.Add(new DiffLine(DiffLineKind.Added, null, newLine++, b[j]));
            return;
        }

        if (b.Length == 0)
        {
            for (int i = 0; i < a.Length; i++)
                output.Add(new DiffLine(DiffLineKind.Removed, oldLine++, null, a[i]));
            return;
        }

        if (a.Length == 1)
        {
            int match = -1;
            for (int j = 0; j < b.Length; j++)
            {
                if (string.Equals(a[0], b[j], StringComparison.Ordinal))
                {
                    match = j;
                    break;
                }
            }

            if (match < 0)
            {
                output.Add(new DiffLine(DiffLineKind.Removed, oldLine++, null, a[0]));
                for (int j = 0; j < b.Length; j++)
                    output.Add(new DiffLine(DiffLineKind.Added, null, newLine++, b[j]));
            }
            else
            {
                for (int j = 0; j < match; j++)
                    output.Add(new DiffLine(DiffLineKind.Added, null, newLine++, b[j]));
                output.Add(new DiffLine(DiffLineKind.Context, oldLine++, newLine++, a[0]));
                for (int j = match + 1; j < b.Length; j++)
                    output.Add(new DiffLine(DiffLineKind.Added, null, newLine++, b[j]));
            }
            return;
        }

        int mid = a.Length / 2;
        int[] forward = LcsRowForward(a[..mid], b);
        int[] backward = LcsRowBackward(a[mid..], b);

        int split = 0;
        int best = -1;
        for (int j = 0; j <= b.Length; j++)
        {
            int score = forward[j] + backward[b.Length - j];
            if (score > best)
            {
                best = score;
                split = j;
            }
        }

        EmitMiddleLcs(a[..mid], b[..split], ref oldLine, ref newLine, output);
        EmitMiddleLcs(a[mid..], b[split..], ref oldLine, ref newLine, output);
    }

    private static int[] LcsRowForward(ReadOnlySpan<string> a, ReadOnlySpan<string> b)
    {
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int i = 0; i < a.Length; i++)
        {
            for (int j = 0; j < b.Length; j++)
            {
                curr[j + 1] = string.Equals(a[i], b[j], StringComparison.Ordinal)
                    ? prev[j] + 1
                    : Math.Max(curr[j], prev[j + 1]);
            }
            (prev, curr) = (curr, prev);
            Array.Clear(curr);
        }
        return prev;
    }

    private static int[] LcsRowBackward(ReadOnlySpan<string> a, ReadOnlySpan<string> b)
    {
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int i = a.Length - 1; i >= 0; i--)
        {
            for (int j = 0; j < b.Length; j++)
            {
                string bj = b[b.Length - 1 - j];
                curr[j + 1] = string.Equals(a[i], bj, StringComparison.Ordinal)
                    ? prev[j] + 1
                    : Math.Max(curr[j], prev[j + 1]);
            }
            (prev, curr) = (curr, prev);
            Array.Clear(curr);
        }
        return prev;
    }
}
