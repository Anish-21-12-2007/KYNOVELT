using System.Security.Cryptography;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public sealed record CommandCatalogEntry(
    string Id,
    string DisplayName,
    string ExecutablePath,
    string ExpectedOperation,
    bool Enabled,
    string? DisabledReason,
    int DefaultTimeoutSeconds,
    int MaxTimeoutSeconds,
    string[] FixedPrefixArguments,
    bool AllowExtraArguments,
    Func<IReadOnlyList<string>, IReadOnlyList<string>>? ArgumentValidator = null,
    bool UseInstallationDirectory = false);

public sealed record PinnedExecutable(
    string Path,
    string Sha256,
    long Length,
    DateTime LastWriteUtc);

public sealed class CommandCatalog
{
    public const int MaxExtraArguments = 16;
    public const int MaxArgumentLength = 1024;

    private static readonly char[] ForbiddenMetacharacters =
        ['&', '|', ';', '>', '<', '`', '$', '%', '\r', '\n', '\0'];

    private readonly Dictionary<string, CommandCatalogEntry> entries;

    public IReadOnlyList<CommandCatalogEntry> Entries { get; }

    public CommandCatalog(IEnumerable<CommandCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var list = entries.ToList();
        var map = new Dictionary<string, CommandCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in list)
        {
            if (string.IsNullOrWhiteSpace(entry.Id))
                throw new ArgumentException("Command ID cannot be empty.", nameof(entries));
            if (entry.DefaultTimeoutSeconds <= 0 || entry.MaxTimeoutSeconds < entry.DefaultTimeoutSeconds)
                throw new ArgumentOutOfRangeException(nameof(entries), $"Invalid timeout bounds for command '{entry.Id}'.");
            if (!map.TryAdd(entry.Id, entry))
                throw new ArgumentException($"Duplicate command catalog ID '{entry.Id}'.", nameof(entries));
        }

        Entries = list.AsReadOnly();
        this.entries = map;
    }

    public CommandCatalogEntry? Find(string id) =>
        !string.IsNullOrWhiteSpace(id) && entries.TryGetValue(id.Trim(), out var entry) ? entry : null;

    public static CommandCatalog CreateDefault()
    {
        var list = new List<CommandCatalogEntry>();

        string? dotnetPath = DiscoverExecutable(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"));
        if (dotnetPath != null)
        {
            list.Add(new CommandCatalogEntry(
                Id: "dotnet-version",
                DisplayName: ".NET SDK Version",
                ExecutablePath: dotnetPath,
                ExpectedOperation: "Query installed .NET SDK version (--version)",
                Enabled: true,
                DisabledReason: null,
                DefaultTimeoutSeconds: 15,
                MaxTimeoutSeconds: 30,
                FixedPrefixArguments: ["--version"],
                AllowExtraArguments: false));

            list.Add(new CommandCatalogEntry(
                Id: "dotnet-sdks",
                DisplayName: ".NET Installed SDKs",
                ExecutablePath: dotnetPath,
                ExpectedOperation: "List installed .NET SDKs (--list-sdks)",
                Enabled: true,
                DisabledReason: null,
                DefaultTimeoutSeconds: 15,
                MaxTimeoutSeconds: 30,
                FixedPrefixArguments: ["--list-sdks"],
                AllowExtraArguments: false));

            list.Add(new CommandCatalogEntry(
                Id: "dotnet-runtimes",
                DisplayName: ".NET Installed Runtimes",
                ExecutablePath: dotnetPath,
                ExpectedOperation: "List installed .NET runtimes (--list-runtimes)",
                Enabled: true,
                DisabledReason: null,
                DefaultTimeoutSeconds: 15,
                MaxTimeoutSeconds: 30,
                FixedPrefixArguments: ["--list-runtimes"],
                AllowExtraArguments: false));

            list.Add(new CommandCatalogEntry(
                Id: "dotnet-info",
                DisplayName: ".NET Environment Info",
                ExecutablePath: dotnetPath,
                ExpectedOperation: "Inspect .NET runtime and SDK environment (--info)",
                Enabled: true,
                DisabledReason: null,
                DefaultTimeoutSeconds: 15,
                MaxTimeoutSeconds: 30,
                FixedPrefixArguments: ["--info"],
                AllowExtraArguments: false));
        }

        string? gitPath = DiscoverExecutable(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "cmd", "git.exe"));
        if (gitPath != null)
        {
            list.Add(new CommandCatalogEntry(
                Id: "git-version",
                DisplayName: "Git Version",
                ExecutablePath: gitPath,
                ExpectedOperation: "Query installed Git version (--version)",
                Enabled: true,
                DisabledReason: null,
                DefaultTimeoutSeconds: 10,
                MaxTimeoutSeconds: 20,
                FixedPrefixArguments: ["--version"],
                AllowExtraArguments: false));
        }

        string? hostnamePath = DiscoverExecutable(
            Path.Combine(Environment.SystemDirectory, "hostname.exe"));
        if (hostnamePath != null)
        {
            list.Add(new CommandCatalogEntry(
                Id: "system-hostname",
                DisplayName: "System Hostname",
                ExecutablePath: hostnamePath,
                ExpectedOperation: "Read the local Windows computer hostname",
                Enabled: true,
                DisabledReason: null,
                DefaultTimeoutSeconds: 10,
                MaxTimeoutSeconds: 15,
                FixedPrefixArguments: [],
                AllowExtraArguments: false));
        }

        const string shellDisabledReason =
            "Disabled by policy: interactive shells and script interpreters allow arbitrary code execution without stronger OS isolation.";
        const string buildDisabledReason =
            "Disabled by policy: build, run, and test commands execute arbitrary project targets or scripts without stronger OS isolation.";

        AddDisabled("cmd", "Windows Command Prompt (cmd.exe)", "Arbitrary shell command execution", shellDisabledReason);
        AddDisabled("powershell", "Windows PowerShell (powershell.exe)", "Arbitrary PowerShell script execution", shellDisabledReason);
        AddDisabled("pwsh", "PowerShell 7 (pwsh.exe)", "Arbitrary PowerShell script execution", shellDisabledReason);
        AddDisabled("python", "Python Interpreter", "Arbitrary Python code execution", shellDisabledReason);
        AddDisabled("node", "Node.js Runtime", "Arbitrary JavaScript execution", shellDisabledReason);
        AddDisabled("npm", "npm Package Manager", "Arbitrary package scripts and network/code execution", buildDisabledReason);
        AddDisabled("dotnet-build", ".NET Build", "MSBuild targets can execute arbitrary commands", buildDisabledReason);
        AddDisabled("dotnet-run", ".NET Run", "Executes unvetted target binaries", buildDisabledReason);
        AddDisabled("dotnet-test", ".NET Test", "Executes test assemblies and build targets", buildDisabledReason);
        AddDisabled("wscript", "Windows Script Host (wscript.exe)", "Arbitrary VBScript/JScript execution", shellDisabledReason);
        AddDisabled("cscript", "Windows Console Script Host (cscript.exe)", "Arbitrary VBScript/JScript execution", shellDisabledReason);

        return new CommandCatalog(list.Select(entry => entry with { UseInstallationDirectory = true }));

        void AddDisabled(string id, string displayName, string operation, string reason) =>
            list.Add(new CommandCatalogEntry(
                Id: id,
                DisplayName: displayName,
                ExecutablePath: "",
                ExpectedOperation: operation,
                Enabled: false,
                DisabledReason: reason,
                DefaultTimeoutSeconds: 10,
                MaxTimeoutSeconds: 10,
                FixedPrefixArguments: [],
                AllowExtraArguments: false));
    }

    public static PinnedExecutable PinExecutable(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new RejectedRequest("Executable path is required.");

        string trimmed = path.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
            throw new RejectedRequest("Executable path must be fully qualified.");

        string fullPath = Path.GetFullPath(trimmed);
        if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Only PE .exe executables are permitted.");

        if (fullPath.Length > 260)
            throw new RejectedRequest("Executable path exceeds supported length.");

        EnsureNoReparseSegments(fullPath);

        if (!File.Exists(fullPath))
            throw new RejectedRequest($"Executable was not found at '{fullPath}'.");

        var attrs = File.GetAttributes(fullPath);
        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Offline)) != 0)
            throw new RejectedRequest("Executable cannot be a directory, offline file, or reparse point.");

        using var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        string canonical = WindowsEntries.Canonical(handle);
        if (!canonical.Equals(fullPath, StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Executable resolved to a different canonical path.");

        using var stream = new FileStream(handle, FileAccess.Read, 65536, isAsync: false);
        if (stream.Length < 2)
            throw new RejectedRequest("Executable is empty or invalid.");

        Span<byte> header = stackalloc byte[2];
        int read = stream.Read(header);
        if (read != 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
            throw new RejectedRequest("Executable does not have a valid PE MZ header.");

        stream.Position = 0;
        string sha256 = Convert.ToHexString(SHA256.HashData(stream));
        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);
        return new PinnedExecutable(fullPath, sha256, stream.Length, lastWriteUtc);
    }

    public static void VerifyPinned(PinnedExecutable pinned)
    {
        ArgumentNullException.ThrowIfNull(pinned);
        var current = PinExecutable(pinned.Path);
        if (!string.Equals(current.Sha256, pinned.Sha256, StringComparison.OrdinalIgnoreCase) ||
            current.Length != pinned.Length ||
            current.LastWriteUtc != pinned.LastWriteUtc)
        {
            throw new RejectedRequest($"Executable '{pinned.Path}' changed on disk after validation.");
        }
    }

    public static IReadOnlyList<string> ValidateArguments(CommandCatalogEntry entry, IReadOnlyList<string>? extraArguments)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.Enabled)
            throw new RejectedRequest(entry.DisabledReason ?? $"Command '{entry.Id}' is disabled.");

        var extra = extraArguments ?? [];
        if (extra.Count > MaxExtraArguments)
            throw new RejectedRequest($"Too many arguments supplied (maximum {MaxExtraArguments}).");

        if (!entry.AllowExtraArguments && extra.Count > 0)
            throw new RejectedRequest($"Command '{entry.Id}' does not permit additional arguments.");

        foreach (string arg in entry.FixedPrefixArguments)
            ValidateSingleArgument(arg);

        foreach (string arg in extra)
            ValidateSingleArgument(arg);

        IReadOnlyList<string> validatedExtra = entry.ArgumentValidator != null
            ? entry.ArgumentValidator(extra)
            : extra;

        foreach (string arg in validatedExtra)
            ValidateSingleArgument(arg);

        var combined = new List<string>(entry.FixedPrefixArguments.Length + validatedExtra.Count);
        combined.AddRange(entry.FixedPrefixArguments);
        combined.AddRange(validatedExtra);
        return combined;
    }

    public static void ValidateSingleArgument(string? argument)
    {
        if (argument is null)
            throw new RejectedRequest("Arguments cannot be null.");

        if (argument.Length > MaxArgumentLength)
            throw new RejectedRequest($"Argument exceeds the {MaxArgumentLength}-character limit.");

        if (argument.IndexOfAny(ForbiddenMetacharacters) >= 0 || argument.Any(char.IsControl))
            throw new RejectedRequest("Argument contains disallowed shell metacharacters or control characters.");
    }

    internal static void EnsureNoReparseSegments(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
            throw new RejectedRequest("Path must include a drive root.");

        string current = root;
        string relative = fullPath[root.Length..];
        string[] segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i] is "." or "..")
                throw new RejectedRequest("Relative navigation segments are not permitted.");

            current = Path.Combine(current, segments[i]);
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new RejectedRequest($"Reparse point rejected in path: '{current}'.");
            }
        }
    }

    private static string? DiscoverExecutable(params string[] installedPaths)
    {
        foreach (string candidate in installedPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var pinned = PinExecutable(candidate);
                return pinned.Path;
            }
            catch { }
        }

        return null;
    }
}
