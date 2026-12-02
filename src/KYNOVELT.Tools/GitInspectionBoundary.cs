using System.Text;
using System.Text.RegularExpressions;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

internal static partial class GitInspectionBoundary
{
    private const int MaxConfigBytes = 64 * 1024;
    private const int MaxMetadataEntries = 16_384;
    private const int MaxMetadataDepth = 12;

    internal static SafeFileHandle PinConfiguration(AuthorizedWorkspace scope, EntryLease lease, CancellationToken token)
    {
        var root = scope.Pin(lease);
        string metadataPath = Path.Combine(scope.Root, ".git");
        var metadata = lease.ChildDirectory(root, ".git", metadataPath);
        var config = WindowsEntries.Open(metadata, "config", WindowsEntries.Read, directory: false, share: FileShare.Read)!;
        try
        {
            var info = EntryLease.Check(config, Path.Combine(metadataPath, "config"), directory: false);
            WindowsEntries.RequireDefaultStream(config);
            if (info.Length > MaxConfigBytes) throw new RejectedRequest("Git configuration exceeds the inspection limit.");
            var bytes = EntryContent.Read(config, MaxConfigBytes, token);
            string content;
            try { content = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { throw new RejectedRequest("Git configuration encoding is unsupported."); }
            ValidateConfiguration(content);
            ValidateMetadataPaths(metadataPath, token);
            return config;
        }
        catch { config.Dispose(); throw; }
    }

    // Accept a strict subset of Git's syntax. Unknown semantics are grounds to keep the native reader closed.
    internal static void ValidateConfiguration(string content)
    {
        string section = "";
        foreach (string source in content.ReplaceLineEndings("\n").Split('\n'))
        {
            string line = source.Trim(' ', '\t');
            if (line.Any(c => c != '\t' && char.IsControl(c)) || line.EndsWith('\\'))
                throw Unsupported();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[')
            {
                var header = Header().Match(line);
                if (!header.Success) throw Unsupported();
                section = header.Groups[1].Value.ToLowerInvariant();
                bool subsection = header.Groups[2].Success;
                if (subsection ? section is not ("remote" or "branch") : section is not ("core" or "user" or "diff"))
                    throw Unsupported();
                continue;
            }
            int separator = line.IndexOf('=');
            if (separator < 1) throw Unsupported();
            string name = line[..separator].TrimEnd(' ', '\t').ToLowerInvariant();
            string value = line[(separator + 1)..].Trim(' ', '\t');
            if (name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw Unsupported();
            bool accepted = (section, name) switch
            {
                ("core", "repositoryformatversion") => value == "0",
                ("core", "bare") => value.Equals("false", StringComparison.OrdinalIgnoreCase),
                ("core", "filemode" or "logallrefupdates" or "symlinks" or "ignorecase" or "autocrlf" or "eol" or "safecrlf" or "fsmonitor" or "hookspath") => true,
                ("user", "name" or "email" or "signingkey") => true,
                ("diff", "external") => true,
                ("remote", "url" or "fetch" or "pushurl") => true,
                ("branch", "remote" or "merge" or "rebase") => true,
                _ => false
            };
            if (!accepted) throw Unsupported();
        }
    }

    private static void ValidateMetadataPaths(string metadataPath, CancellationToken token)
    {
        int inspected = 0;
        Check(metadataPath, 0);

        void Check(string parent, int depth)
        {
            if (depth > MaxMetadataDepth) throw new RejectedRequest("Git metadata exceeds the inspection depth limit.");
            foreach (string path in Directory.EnumerateFileSystemEntries(parent))
            {
                token.ThrowIfCancellationRequested();
                if (++inspected > MaxMetadataEntries) throw new RejectedRequest("Git metadata exceeds the inspection entry limit.");
                string name = Path.GetFileName(path);
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Encrypted)) != 0 ||
                    name.Equals("commondir", StringComparison.OrdinalIgnoreCase) || name.Equals("config.worktree", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("alternates", StringComparison.OrdinalIgnoreCase) || name.Equals("http-alternates", StringComparison.OrdinalIgnoreCase))
                    throw new RejectedRequest("Linked or alternate Git metadata is outside the inspection boundary.");
                if ((attributes & FileAttributes.Directory) != 0) Check(path, depth + 1);
            }
        }
    }

    private static RejectedRequest Unsupported() => new("Git configuration is outside the supported local inspection profile.");

    [GeneratedRegex("^\\[([a-zA-Z][a-zA-Z0-9-]*)([ \\t]+\"[^\"\\\\]*\")?\\]$", RegexOptions.CultureInvariant)]
    private static partial Regex Header();
}
