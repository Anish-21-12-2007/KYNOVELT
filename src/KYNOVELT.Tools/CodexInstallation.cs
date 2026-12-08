using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal sealed record CodexDiscoveryResult(
    PinnedExecutable? Executable,
    string? Version,
    string? RejectedPath,
    string? Diagnostic);

internal sealed class CodexInstallation
{
    internal const string SupportedVersion = "0.174.0";
    // OpenAI Authenticode validated on Windows x64 npm distribution of rust-v0.174.0.
    internal const string SupportedDigest = "943AD74573CE3D54E8D052600CE1A43E2AEEBA8B9622743915EC4505C94409C4";

    internal static readonly IReadOnlyDictionary<string, string> PinnedReleases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["3F42B12274B353ECB3EC555E6C8D0A43F6C6CB29C3A546179BC12DEE4855DEB6"] = "0.172.0",
            ["943AD74573CE3D54E8D052600CE1A43E2AEEBA8B9622743915EC4505C94409C4"] = "0.174.0"
        };

    internal static (PinnedExecutable? Executable, string? RejectedPath) Discover(string roaming)
    {
        var result = DiscoverWithDetails(roaming);
        return (result.Executable, result.RejectedPath);
    }

    internal static CodexDiscoveryResult DiscoverWithDetails(string roaming)
    {
        string? rejected = null;
        string? diagnostic = null;
        foreach (string candidate in CandidatePaths(roaming))
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var pinned = CommandCatalog.PinExecutable(candidate);
                string version = RequireSupported(pinned);
                return new(pinned, version, null, $"Verified official Codex {version} (SHA-256 {pinned.Sha256[..12]}...).");
            }
            catch (Exception e) when (e is RejectedRequest or IOException or UnauthorizedAccessException)
            {
                rejected ??= candidate;
                diagnostic ??= e.Message;
            }
        }
        return new(null, null, rejected, diagnostic ?? (rejected == null
            ? "No official @openai/codex Windows x64 executable was found under npm AppData."
            : "Found Codex executable failed OpenAI verification."));
    }

    internal static IEnumerable<string> CandidatePaths(string roaming)
    {
        if (!Path.IsPathFullyQualified(roaming)) yield break;
        string modules = Path.Combine(roaming, "npm", "node_modules", "@openai");
        const string relative = @"codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe";
        yield return Path.Combine(modules, "codex", "node_modules", "@openai", relative);
        yield return Path.Combine(modules, relative);
    }

    internal static string? ResolveVersion(PinnedExecutable executable)
    {
        if (PinnedReleases.TryGetValue(executable.Sha256, out var version))
            return version;
        return VerifyOpenAiAuthenticode(executable.Path) ? ReadNpmPackageVersion(executable.Path) ?? "signed-openai" : null;
    }

    internal static string RequireSupported(PinnedExecutable executable)
    {
        ArgumentNullException.ThrowIfNull(executable);
        if (PinnedReleases.TryGetValue(executable.Sha256, out var pinnedVersion))
            return pinnedVersion;

        if (VerifyOpenAiAuthenticode(executable.Path))
            return ReadNpmPackageVersion(executable.Path) ?? SupportedVersion;

        throw new RejectedRequest(
            $"This Codex executable (SHA-256 {executable.Sha256}) does not match tested OpenAI Windows x64 releases ({string.Join(", ", PinnedReleases.Values.Distinct())}) or a valid OpenAI Authenticode signature.");
    }

    private static string? ReadNpmPackageVersion(string exePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(exePath);
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                string pkg = Path.Combine(dir, "package.json");
                if (File.Exists(pkg))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(pkg));
                    if (doc.RootElement.TryGetProperty("name", out var nameProp) &&
                        nameProp.GetString() is "@openai/codex" or "@openai/codex-win32-x64" &&
                        doc.RootElement.TryGetProperty("version", out var verProp) &&
                        verProp.GetString() is { Length: > 0 and <= 32 } v)
                    {
                        return v;
                    }
                }
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { }
        return null;
    }

    private static bool VerifyOpenAiAuthenticode(string filePath)
    {
        try
        {
            if (!VerifyWinTrust(filePath)) return false;
            using var cert = X509CertificateLoader.LoadCertificateFromFile(filePath);
            return cert.Subject.Contains("OpenAI OpCo, LLC", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool VerifyWinTrust(string filePath)
    {
        var fileInfo = new WinTrustFileInfo
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            pcwszFilePath = Marshal.StringToCoTaskMemUni(filePath),
            hFile = 0,
            pgKnownSubject = 0
        };
        var trustData = new WinTrustData
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
            pPolicyCallbackData = 0,
            pSIPClientData = 0,
            dwUIChoice = 2, // WTD_UI_NONE
            fdwRevocationChecks = 0, // WTD_REVOKE_NONE (fast local chain validation)
            dwUnionChoice = 1, // WTD_CHOICE_FILE
            pFile = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>()),
            dwStateAction = 1, // WTD_STATEACTION_VERIFY
            hWVTStateData = 0,
            pwszURLReference = 0,
            dwProvFlags = 0x00000080, // WTD_CACHE_ONLY_URL_RETRIEVAL
            dwUIContext = 0
        };
        try
        {
            Marshal.StructureToPtr(fileInfo, trustData.pFile, false);
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            int hr = WinVerifyTrust(0, ref action, ref trustData);
            return hr == 0;
        }
        finally
        {
            trustData.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            var closeAction = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            _ = WinVerifyTrust(0, ref closeAction, ref trustData);
            if (trustData.pFile != 0) Marshal.FreeCoTaskMem(trustData.pFile);
            if (fileInfo.pcwszFilePath != 0) Marshal.FreeCoTaskMem(fileInfo.pcwszFilePath);
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(nint hwnd, ref Guid pgActionID, ref WinTrustData pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public nint pcwszFilePath;
        public nint hFile;
        public nint pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public nint pPolicyCallbackData;
        public nint pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public nint pFile;
        public uint dwStateAction;
        public nint hWVTStateData;
        public nint pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
    }
}
