using System.Text;
using System.Text.RegularExpressions;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

internal static class FileDiscovery
{
    private sealed record Rule(string Base, Regex Pattern, bool Include, bool Directory);
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", "node_modules", ".git", "AI_REFERENCES", "AI_REFFERENCES" };

    private static Regex Glob(string pattern)
    {
        string expression = Regex.Escape(pattern.Replace('\\', '/')).Replace(@"\*\*/", "(?:.*/)?")
            .Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        return new((pattern.Contains('/') ? "^" : "(?:^|/)") + expression + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(80));
    }

    internal static string Find(AuthorizedWorkspace root, SafeFileHandle folder, string start, string kind, string pattern,
        bool regex, bool recursive, Func<string, bool> sensitive, CancellationToken token)
    {
        Regex? match;
        try
        {
            match = kind switch
            {
                "fs.glob" => Glob(pattern),
                "fs.grep" => new Regex(regex ? pattern : Regex.Escape(pattern), RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(80)),
                _ => null
            };
        }
        catch (ArgumentException) { throw new RejectedRequest("Invalid search expression."); }
        var result = new StringBuilder();
        var rules = new List<Rule>();
        int entries = 0, bytes = 0;
        bool limit = false;
        try { Walk(folder, start, 0); }
        catch (RegexMatchTimeoutException) { throw new RejectedRequest("Search expression took too long. Narrow the pattern."); }
        if (limit) result.AppendLine("[truncated]");
        return result.ToString();

        void Walk(SafeFileHandle parent, string directory, int depth)
        {
            int checkpoint = rules.Count;
            try
            {
                using var ignore = WindowsEntries.Open(parent, ".gitignore", WindowsEntries.Read, false, optional: true);
                if (ignore != null)
                {
                    EntryLease.Check(ignore, Path.Combine(directory, ".gitignore"), false);
                    foreach (string line in EntryContent.Decode(EntryContent.Read(ignore, 65536, token)).Text.Split('\n'))
                    {
                        string raw = line.Trim();
                        if (raw.Length is 0 or > 512 || raw[0] == '#') continue;
                        string glob = raw.TrimStart('!').TrimEnd('/');
                        if (glob.Length == 0) continue;
                        rules.Add(new(directory, Glob(glob), raw.StartsWith('!'), raw.EndsWith('/')));
                    }
                }
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    if (limit || ++entries > 12000 || result.Length >= 5400 || bytes > 24 * 1024 * 1024) { limit = true; break; }
                    string name = Path.GetFileName(path);
                    if (Skip.Contains(name) || name.StartsWith('.') || sensitive(name)) continue;
                    try
                    {
                        string relative = Path.GetRelativePath(root.Root, path);
                        if (root.Resolve(relative) != path) continue;
                        using var child = WindowsEntries.Open(parent, name, WindowsEntries.Read, null)!;
                        var info = EntryLease.Check(child, path);
                        bool excluded = false;
                        foreach (var rule in rules)
                        {
                            if (rule.Directory && !info.Directory) continue;
                            string local = Path.GetRelativePath(rule.Base, path).Replace('\\', '/');
                            if (rule.Pattern.IsMatch(local) || rule.Pattern.IsMatch("/" + local)) excluded = !rule.Include;
                        }
                        if (excluded) continue;
                        string label = Path.GetRelativePath(start, path).Replace('\\', '/');
                        if (kind == "fs.list" || kind == "fs.glob" && match!.IsMatch(label))
                            result.AppendLine(label + (info.Directory ? "/" : ""));
                        if (info.Directory && depth < 11 && (recursive || kind != "fs.list"))
                            Walk(child, path, depth + 1);
                        else if (!info.Directory && kind == "fs.grep" && info.Length <= EntryContent.MaxTextFile)
                        {
                            var data = EntryContent.Read(child, EntryContent.MaxTextFile, token);
                            bytes += data.Length;
                            string content = EntryContent.Decode(data).Text;
                            if (sensitive(content)) continue;
                            int lineNumber = 0;
                            foreach (string line in content.ReplaceLineEndings("\n").Split('\n'))
                            {
                                lineNumber++;
                                if (!match!.IsMatch(line)) continue;
                                result.AppendLine($"{label}:{lineNumber}:{EntryContent.Limit(line.Trim(), 260)}");
                                if (result.Length >= 5400) { limit = true; break; }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is RejectedRequest or IOException or UnauthorizedAccessException) { }
                }
            }
            finally { rules.RemoveRange(checkpoint, rules.Count - checkpoint); }
        }
    }
}
