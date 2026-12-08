using System.Collections.Immutable;
using System.Security.Cryptography;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public sealed record CommandCatalogOptions(
    bool AllowDeveloperToolchain = false,
    bool AllowBuildAndTest = false,
    bool AllowBlender = false);

public sealed record ToolchainPolicyStatus(
    bool DeveloperToolchainAuthorized,
    bool BuildAndTestAuthorized,
    bool BlenderAuthorized,
    bool PythonAvailable,
    bool NodeAvailable,
    bool GitAvailable,
    bool DotnetBuildAvailable,
    bool DotnetTestAvailable,
    bool BlenderAvailable,
    string Summary);

public sealed record CommandCatalogEntry(
    string Id,
    string DisplayName,
    string ExecutablePath,
    string ExpectedOperation,
    bool Enabled,
    string? DisabledReason,
    int DefaultTimeoutSeconds,
    int MaxTimeoutSeconds,
    ImmutableArray<string> FixedPrefixArguments,
    bool AllowExtraArguments,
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
    public CommandCatalogOptions Options { get; }
    public bool AllowDeveloperToolchain => Options.AllowDeveloperToolchain;
    public bool AllowBuildAndTest => Options.AllowBuildAndTest;
    public bool AllowBlender => Options.AllowBlender;
    public bool IsDeveloperToolchainEnabled => AllowDeveloperToolchain &&
        (IsCommandEnabled("python-version") || IsCommandEnabled("node-version") || IsCommandEnabled("git-version"));
    public bool IsBuildAndTestEnabled => AllowBuildAndTest;
    public bool IsBlenderEnabled => AllowBlender && IsCommandEnabled("blender-version");

    internal CommandCatalog(IEnumerable<CommandCatalogEntry> entries) : this(entries, new CommandCatalogOptions()) { }

    private CommandCatalog(IEnumerable<CommandCatalogEntry> entries, CommandCatalogOptions options)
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
        Options = options with { AllowBuildAndTest = false };
    }

    public bool IsCommandEnabled(string id) => Find(id)?.Enabled == true;

    public CommandCatalogEntry? Find(string id) =>
        !string.IsNullOrWhiteSpace(id) && entries.TryGetValue(id.Trim(), out var entry) ? entry : null;

    public ToolchainPolicyStatus GetToolchainPolicyStatus() => new(
        DeveloperToolchainAuthorized: AllowDeveloperToolchain,
        BuildAndTestAuthorized: false,
        BlenderAuthorized: AllowBlender,
        PythonAvailable: IsCommandEnabled("python-version"),
        NodeAvailable: IsCommandEnabled("node-version"),
        GitAvailable: IsCommandEnabled("git-version"),
        DotnetBuildAvailable: false,
        DotnetTestAvailable: false,
        BlenderAvailable: IsBlenderEnabled,
        Summary: "Fixed installation diagnostics only. Project scripts, builds, tests and Blender rendering are disabled.");

    public BuildTestPolicyStatus GetBuildTestPolicyStatus() => ProjectDetector.DefaultBuildTestPolicy;

    public static CommandCatalog CreateDefault() => Create(new CommandCatalogOptions());

    public static CommandCatalog Create(bool allowDeveloperToolchain, bool allowBlender = false, bool allowBuildAndTest = false) =>
        Create(new CommandCatalogOptions(allowDeveloperToolchain, allowBuildAndTest, allowBlender));

    public static CommandCatalog Create(CommandCatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var list = new List<CommandCatalogEntry>();
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string? dotnet = DiscoverExecutable(Path.Combine(programFiles, "dotnet", "dotnet.exe"));
        AddDiagnostic("dotnet-version", ".NET SDK version", dotnet, ["--version"], 15, 30);
        AddDiagnostic("dotnet-sdks", "Installed .NET SDKs", dotnet, ["--list-sdks"], 15, 30);
        AddDiagnostic("dotnet-runtimes", "Installed .NET runtimes", dotnet, ["--list-runtimes"], 15, 30);
        AddDiagnostic("dotnet-info", ".NET environment info", dotnet, ["--info"], 15, 30);

        string? git = DiscoverExecutable(Path.Combine(programFiles, "Git", "cmd", "git.exe"),
            Path.Combine(programFiles, "Git", "bin", "git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "cmd", "git.exe"));
        AddDiagnostic("git-version", "Git version", git, ["--version"], 10, 20);
        AddDiagnostic("node-version", "Node.js version", DiscoverExecutable(Path.Combine(programFiles, "nodejs", "node.exe")),
            ["--version"], 10, 15);
        AddDiagnostic("system-hostname", "System hostname", DiscoverExecutable(Path.Combine(Environment.SystemDirectory, "hostname.exe")),
            [], 10, 15);
        if (options.AllowDeveloperToolchain)
            AddDiagnostic("python-version", "Python version", DiscoverVersionedExecutable(programFiles, "Python*", "python.exe"),
                ["-I", "-S", "--version"], 10, 15);
        if (options.AllowBlender)
            AddDiagnostic("blender-version", "Blender version", DiscoverBlenderExecutable(), ["--version"], 10, 20);

        foreach (var (id, name) in new (string, string)[]
        {
            ("cmd", "Windows Command Prompt"), ("powershell", "Windows PowerShell"), ("pwsh", "PowerShell"),
            ("wscript", "Windows Script Host"), ("cscript", "Windows Console Script Host"),
            ("python", "Python interpreter"), ("node", "Node.js runtime"), ("git", "General Git CLI"),
            ("npm", "npm package manager"), ("dotnet-build", ".NET build"), ("dotnet-test", ".NET test"),
            ("dotnet-run", ".NET run"), ("dotnet-new", ".NET templates"), ("blender", "Blender CLI")
        })
        {
            list.Add(new(id, name, "", name, false,
                "Disabled by policy: the working directory and Windows Job Object do not isolate files, network or credentials.",
                10, 10, [], AllowExtraArguments: false, UseInstallationDirectory: true));
        }

        return new CommandCatalog(list, options);

        void AddDiagnostic(string id, string name, string? executable, ImmutableArray<string> arguments, int timeout, int maxTimeout)
        {
            if (executable != null)
                list.Add(new(id, name, executable, name, true, null, timeout, maxTimeout, arguments,
                    AllowExtraArguments: false, UseInstallationDirectory: true));
        }
    }

    public static string? DiscoverBlenderExecutable() => DiscoverVersionedExecutable(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Blender Foundation"), "Blender*", "blender.exe");

    private static string? DiscoverVersionedExecutable(string installationRoot, string pattern, string fileName)
    {
        if (!Path.IsPathFullyQualified(installationRoot) || !Directory.Exists(installationRoot)) return null;
        try
        {
            EnsureNoReparseSegments(installationRoot);
            var candidates = Directory.EnumerateDirectories(installationRoot, pattern)
                .OrderByDescending(directory => directory, StringComparer.OrdinalIgnoreCase)
                .Select(directory => Path.Combine(directory, fileName));
            return DiscoverExecutable([.. candidates]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or RejectedRequest)
        {
            return null;
        }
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

        return [.. entry.FixedPrefixArguments, .. extra];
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
