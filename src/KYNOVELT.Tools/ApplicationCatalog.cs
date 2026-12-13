using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public enum ApplicationKind { Desktop, Console, Packaged }

public sealed record ApprovedApplicationEntry(
    string Id,
    string DisplayName,
    string ExecutablePath,
    string Sha256,
    bool ApprovedByUser,
    string Source,
    bool Available,
    bool AllowArguments = false,
    Func<IReadOnlyList<string>, IReadOnlyList<string>>? ArgumentValidator = null,
    ApplicationKind Kind = ApplicationKind.Desktop, string? AppUserModelId = null)
{
    internal Uri? Shortcut { get; init; }
    internal string? ShortcutDirectory { get; init; }
    internal Uri? ChromeDestination { get; init; }
}

public sealed partial class ApplicationCatalog
{
    private static readonly string[] UnsafeProtocolTokens =
    [
        "://", "http:", "https:", "file:", "ms-", "cmd:", "powershell:", "javascript:", "vbscript:"
    ];

    private static readonly HashSet<string> DisguisedScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".hta", ".lnk", ".url", ".msi", ".msp", ".scr", ".pif",
        ".com", ".cpl", ".reg", ".inf"
    };

    private readonly object gate = new();
    private readonly List<ApprovedApplicationEntry> entries;

    public ApplicationCatalog(IEnumerable<ApprovedApplicationEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        this.entries = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Id))
                throw new ArgumentException("Application ID cannot be empty.", nameof(entries));
            if (!seen.Add(entry.Id))
                throw new ArgumentException($"Duplicate application ID '{entry.Id}'.", nameof(entries));

            ValidateCatalogEntryPath(entry);
            this.entries.Add(entry);
        }
    }

    public IReadOnlyList<ApprovedApplicationEntry> Entries
    {
        get { lock (gate) return entries.ToArray(); }
    }

    internal void IncludePathApplication(string query)
    {
        if (ResolveMatches(query).Count != 0 || WindowsAppDiscovery.FromPath(query) is not { } entry) return;
        lock (gate)
        {
            if (!entries.Any(app => app.Id == entry.Id || app.ExecutablePath.Equals(entry.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
                entries.Add(entry);
        }
    }

    public ApprovedApplicationEntry? Find(string appId)
    {
        var matches = ResolveMatches(appId);
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new RejectedRequest("Several installed apps match that name. List the matching apps and use an approved exact ID.")
        };
    }

    internal IReadOnlyList<ApprovedApplicationEntry> ResolveMatches(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return [];
        string trimmed = appId.Trim();
        lock (gate)
        {
            var exact = entries.FirstOrDefault(e => e.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return [exact];
            string name = NormalizeName(trimmed);
            if (name.Length == 0) return [];
            var matches = Search(trimmed).Where(e => e.Available).ToArray();
            string? editor = name switch
            {
                "CODE" or "VISUALSTUDIOCODE" => "Code.exe",
                "ANTIGRAVITY" => "Antigravity.exe",
                _ => null
            };
            if (editor != null)
            {
                var native = entries.Where(e => e.Available && e.Kind == ApplicationKind.Desktop && e.Shortcut == null &&
                    Path.GetFileName(e.ExecutablePath).Equals(editor, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (native.Length != 0) return native;
            }
            var exactDisplay = matches.Where(e => NormalizeName(e.DisplayName) == name).ToArray();
            if (exactDisplay.Length != 0) return exactDisplay;
            var exactFileNames = matches.Where(e => e.Shortcut == null && NormalizeName(Path.GetFileNameWithoutExtension(e.ExecutablePath)) == name).ToArray();
            return exactFileNames.Length == 0 ? matches : exactFileNames;
        }
    }

    public IReadOnlyList<ApprovedApplicationEntry> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Entries;
        string name = NormalizeName(query);
        if (name.Length == 0) return [];
        var entries = Entries;
        var partial = entries.Where(e => NormalizeName(e.DisplayName).Contains(name, StringComparison.Ordinal) ||
                NormalizeName(e.Id).Contains(name, StringComparison.Ordinal) ||
                e.Shortcut == null && NormalizeName(Path.GetFileNameWithoutExtension(e.ExecutablePath)).Contains(name, StringComparison.Ordinal))
            .OrderByDescending(e => e.ApprovedByUser)
            .ThenByDescending(e => NormalizeName(e.DisplayName) == name || NormalizeName(e.Id) == name)
            .ToArray();
        if (partial.Length != 0 || name.Length < 5) return partial;
        return entries.Where(e => WithinOneEdit(NormalizeName(e.DisplayName), name) ||
            WithinOneEdit(NormalizeName(Path.GetFileNameWithoutExtension(e.ExecutablePath)), name)).ToArray();
    }

    private static bool WithinOneEdit(string left, string right)
    {
        if (left.Length > right.Length) (left, right) = (right, left);
        if (right.Length - left.Length > 1) return false;
        int prefix = 0;
        while (prefix < left.Length && left[prefix] == right[prefix]) prefix++;
        if (prefix == left.Length) return true;
        if (left.Length != right.Length) return left.AsSpan(prefix).SequenceEqual(right.AsSpan(prefix + 1));
        if (left.AsSpan(prefix + 1).SequenceEqual(right.AsSpan(prefix + 1))) return true;
        return prefix + 1 < left.Length && left[prefix] == right[prefix + 1] && left[prefix + 1] == right[prefix] &&
            left.AsSpan(prefix + 2).SequenceEqual(right.AsSpan(prefix + 2));
    }

    private static string NormalizeName(string? value)
    {
        if (value?.Equals("ms-settings:", StringComparison.OrdinalIgnoreCase) == true) return "SETTINGS";
        if (value != null && value.IndexOfAny(['/', '\\', ':']) == -1 && value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            value = value[..^4];
        string name = new((value ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return name switch
        {
            "LENOVOLEGIONSPACE" => "LEGIONSPACE",
            "GITHUBAPP" => "GITHUBDESKTOP",
            "VSCODE" or "CODECMD" or "MICROSOFTVISUALSTUDIOCODE" => "VISUALSTUDIOCODE",
            "GOOGLEANTIGRAVITY" or "ANTIGRAVITYCMD" => "ANTIGRAVITY",
            "WINDOWSPOWERSHELL" => "POWERSHELL",
            "WINDOWSTERMINAL" => "TERMINAL",
            "GOOGLECHROME" => "CHROME",
            "MICROSOFTEDGE" => "EDGE",
            "FILEEXPLORER" => "EXPLORER",
            "CALC" => "CALCULATOR",
            "WINDOWSSETTINGS" => "SETTINGS",
            "CLAUDECLI" => "CLAUDECODE",
            _ => name
        };
    }

    public bool SetApproval(string appId, bool approved) => SetApproval(appId, approved, allowArguments: null);

    public bool SetApproval(string appId, bool approved, bool? allowArguments)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        string trimmed = appId.Trim();
        lock (gate)
        {
            int idx = entries.FindIndex(e => e.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            var current = entries[idx];
            if (approved && !current.Available)
                throw new RejectedRequest($"Application '{current.DisplayName}' is not available on this machine.");
            if (approved && allowArguments == true && !current.AllowArguments)
                throw new RejectedRequest("Approving an application cannot grant arguments to a launch-only entry.");
            entries[idx] = current with
            {
                ApprovedByUser = approved,
                AllowArguments = current.AllowArguments && allowArguments != false
            };
            return true;
        }
    }

    public static IReadOnlyList<string> ValidateApplicationArguments(
        ApprovedApplicationEntry app,
        IReadOnlyList<string>? extraArguments)
    {
        ArgumentNullException.ThrowIfNull(app);
        var args = extraArguments ?? [];
        if (args.Count > CommandCatalog.MaxExtraArguments)
            throw new RejectedRequest($"Too many arguments supplied (maximum {CommandCatalog.MaxExtraArguments}).");

        if (!app.AllowArguments && args.Count > 0)
            throw new RejectedRequest("Unexpected executable arguments are not permitted for this application.");

        foreach (string arg in args)
            ValidateSingleApplicationArgument(arg);

        IReadOnlyList<string> validated = app.ArgumentValidator != null
            ? app.ArgumentValidator(args)
            : args;

        foreach (string arg in validated)
            ValidateSingleApplicationArgument(arg);

        return validated;
    }

    internal static void ValidateSingleApplicationArgument(string? argument)
    {
        CommandCatalog.ValidateSingleArgument(argument);

        string trimmed = argument!.Trim();
        if (ContainsUnsafeProtocol(trimmed))
            throw new RejectedRequest("Application arguments cannot contain protocol handlers or URIs.");

        string cleanedForExt = trimmed.Trim('"', '\'', ' ', '.');
        string ext = Path.GetExtension(cleanedForExt);
        if (!string.IsNullOrEmpty(ext) && DisguisedScriptExtensions.Contains(ext))
            throw new RejectedRequest($"Application arguments cannot reference '{ext}' script or shortcut targets.");
    }

    private static void ValidateCatalogEntryPath(ApprovedApplicationEntry entry)
    {
        if (!Enum.IsDefined(entry.Kind)) throw new RejectedRequest("Unknown application type.");
        if (entry.Kind == ApplicationKind.Packaged)
        {
            if (!WindowsAppDiscovery.IsPackageIdentity(entry.AppUserModelId) || entry.ExecutablePath.Length != 0 ||
                entry.AllowArguments || entry.ArgumentValidator != null)
                throw new RejectedRequest("Invalid installed package identity.");
            return;
        }
        if (entry.AppUserModelId != null) throw new RejectedRequest("A direct executable cannot carry a package ID.");
        if (string.IsNullOrWhiteSpace(entry.ExecutablePath))
        {
            if (entry.Available)
                throw new RejectedRequest($"Available application '{entry.Id}' requires an executable path.");
            return;
        }

        if (ContainsUnsafeProtocol(entry.ExecutablePath))
            throw new RejectedRequest("Unsafe protocol strings are not permitted in the application catalog.");

        if (!string.Equals(Path.GetExtension(entry.ExecutablePath.Trim()), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Only direct .exe executables are permitted in the application catalog.");

        if (entry.Available)
        {
            string fullPath = Path.GetFullPath(entry.ExecutablePath.Trim());
            CommandCatalog.EnsureNoReparseSegments(fullPath);
            if (File.Exists(fullPath) &&
                (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new RejectedRequest("Reparse-point executables are not permitted in the application catalog.");
            }
        }
    }

    internal static bool ContainsUnsafeProtocol(string value)
    {
        foreach (string token in UnsafeProtocolTokens)
        {
            if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static ApplicationCatalog DiscoverInstalled(CancellationToken cancellation) => WindowsAppDiscovery.Discover(cancellation);

    public static ApplicationCatalog DiscoverDefault()
    {
        (string Id, string Name, string ExeName)[] probes =
        [
            ("calc", "Calculator", "calc.exe"),
            ("notepad", "Notepad", "notepad.exe"),
            ("mspaint", "Paint", "mspaint.exe"),
            ("charmap", "Character Map", "charmap.exe")
        ];

        string systemDir = Environment.SystemDirectory;
        var discovered = new List<ApprovedApplicationEntry>(probes.Length);
        foreach (var (id, name, exe) in probes)
        {
            string candidate = Path.Combine(systemDir, exe);
            try
            {
                var pinned = CommandCatalog.PinExecutable(candidate);
                discovered.Add(new ApprovedApplicationEntry(
                    Id: id,
                    DisplayName: name,
                    ExecutablePath: pinned.Path,
                    Sha256: pinned.Sha256,
                    ApprovedByUser: false,
                    Source: "Windows System32",
                    Available: true));
            }
            catch
            {
                discovered.Add(new ApprovedApplicationEntry(
                    Id: id,
                    DisplayName: name,
                    ExecutablePath: candidate,
                    Sha256: "",
                    ApprovedByUser: false,
                    Source: "Windows System32",
                    Available: false));
            }
        }

        return new ApplicationCatalog(discovered);
    }
}
