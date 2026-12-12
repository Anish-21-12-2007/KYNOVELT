using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

// Resolve only the trusted user turn. Neither history nor a provider-supplied path
// can select a different root after the task's grants have been built.
internal static class UserFolderScope
{
    internal static AuthorizedWorkspace? FromInstruction(string instruction, Func<string, string>? knownFolder = null)
    {
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (!Regex.IsMatch(instruction, @"\b(create|make|mkdir|add|put|write|save|read|show|list|find|check|inspect|open|new)\b", flags))
            return null;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var path = Regex.Match(instruction, @"(?<![\w\\/])(?:" + Regex.Escape(home) +
            @"|~|%USERPROFILE%)[\\/](?<relative>[\w.-]+(?:[\\/][\w.-]+)*)", flags);
        if (path.Success)
        {
            var parts = path.Groups["relative"].Value.Split('\\', '/');
            if (!Known(parts[0]))
            {
                if (parts.Any(p => p is "." or "..")) throw new RejectedRequest("Use a direct user folder path.");
                string root = Path.Combine(home, Path.Combine(parts));
                if (!Directory.Exists(root)) root = Path.GetDirectoryName(root)!;
                if (root == home) return null;
                return AuthorizedWorkspace.OpenNamed(root, Path.GetRelativePath(home, root));
            }
        }

        var matches = Regex.Matches(instruction, @"(?<![\w.-])(Desktop|Documents|Pictures|Downloads)\b", flags);
        if (matches.Count == 0) return null;
        if (!path.Success && !Regex.IsMatch(instruction, @"\b(file|files|folders?|director(?:y|ies)|list|mkdir|contents|save|read|write)\b|\b(Desktop|Documents|Pictures|Downloads)[\\/]", flags))
            return null;
        string name = matches[0].Value;
        if (matches.Any(m => !m.Value.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return null; // The unified resolver handles multiple known folders.
        string alias = char.ToUpperInvariant(name[0]) + name[1..].ToLowerInvariant();
        string folder = (knownFolder ?? ResolveKnownFolder)(alias);
        if (!Path.IsPathFullyQualified(folder)) throw new RejectedRequest("Windows could not locate the requested user folder.");
        return AuthorizedWorkspace.OpenNamed(folder, alias);

        static bool Known(string name) => Regex.IsMatch(name, "^(Desktop|Documents|Downloads|Pictures)$", flags);
    }

    internal static string ResolveKnownFolder(string name) => name switch
    {
        "Desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        "Documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        "Downloads" => Downloads(),
        _ => throw new RejectedRequest("Unknown user folder.")
    };

    private static string Downloads()
    {
        Guid downloads = new("374DE290-123F-4565-9164-39C4925E467B");
        int result = SHGetKnownFolderPath(in downloads, 0, 0, out var path);
        try { return result == 0 ? Marshal.PtrToStringUni(path) ?? "" : ""; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out nint path);
}
