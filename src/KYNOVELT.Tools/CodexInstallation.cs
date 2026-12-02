using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal sealed class CodexInstallation
{
    internal const string SupportedVersion = "0.172.0";
    // OpenAI Authenticode validated on the Windows x64 npm distribution of rust-v0.172.0.
    internal const string SupportedDigest = "3F42B12274B353ECB3EC555E6C8D0A43F6C6CB29C3A546179BC12DEE4855DEB6";

    internal static (PinnedExecutable? Executable, string? RejectedPath) Discover(string roaming)
    {
        string? rejected = null;
        foreach (string candidate in CandidatePaths(roaming))
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var pinned = CommandCatalog.PinExecutable(candidate);
                RequireSupported(pinned);
                return (pinned, null);
            }
            catch (Exception e) when (e is RejectedRequest or IOException or UnauthorizedAccessException)
            {
                rejected ??= candidate;
            }
        }
        return (null, rejected);
    }

    internal static IEnumerable<string> CandidatePaths(string roaming)
    {
        if (!Path.IsPathFullyQualified(roaming)) yield break;
        string modules = Path.Combine(roaming, "npm", "node_modules", "@openai");
        const string relative = @"codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe";
        yield return Path.Combine(modules, "codex", "node_modules", "@openai", relative);
        yield return Path.Combine(modules, relative);
    }

    internal static void RequireSupported(PinnedExecutable executable)
    {
        if (!executable.Sha256.Equals(SupportedDigest, StringComparison.Ordinal))
            throw new RejectedRequest("This Codex executable does not match the tested OpenAI Windows x64 release.");
    }
}
