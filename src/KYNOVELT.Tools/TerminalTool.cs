using System.ComponentModel;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public sealed record ApplicationActivation(int? ProcessId, Guid? TrackedId, bool InJobObject, string? Error);

public interface IApplicationWindowHandoff
{
    bool FullLaunchAccess => false;
    bool ElevationRequested => false;
    bool ElevateApplication(ApprovedApplicationEntry app) => ElevationRequested;
    void UseProfilePicker() { }
    Uri? ChromeDestination(ApprovedApplicationEntry app) => null;
    string? ChromeProfileDirectory(ApprovedApplicationEntry app) => null;
    void RequireLaunchAccess();
    Task<ToolResult> LaunchAsync(ActionDetails details, ApprovedApplicationEntry app,
        Func<CancellationToken, Task<ApplicationActivation>> activate, CancellationToken cancellation);
}

public sealed class TerminalTool : ITool
{
    private const string IsolationNotice =
        "Isolation notice: Windows Job Object provides lifecycle and process-count control only, not filesystem, network, or credential isolation.";

    private readonly ProcessSessionRegistry registry;
    private readonly ProcessExecutionService service;
    private readonly CommandCatalog commands;
    private ApplicationCatalog apps;
    private readonly Task<ApplicationCatalog>? applicationDiscovery;
    private readonly Spec spec;
    private readonly string terminalScope;
    private readonly string applicationScope;
    private readonly string? workingDirectoryRoot;
    private readonly bool shareOutputWithProvider;
    private readonly string? approvedOutputDestination;
    private readonly Func<string, bool> knownCredential;
    private readonly IApplicationWindowHandoff? windowHandoff;
    private Risk? validatedRisk;

    private TerminalTool(
        ProcessSessionRegistry registry,
        ProcessExecutionService service,
        CommandCatalog commands,
        ApplicationCatalog apps,
        Spec spec,
        string terminalScope,
        string applicationScope,
        string? workingDirectoryRoot,
        bool shareOutputWithProvider,
        string? approvedOutputDestination,
        Func<string, bool> knownCredential,
        IApplicationWindowHandoff? windowHandoff,
        Task<ApplicationCatalog>? applicationDiscovery)
    {
        this.registry = registry;
        this.service = service;
        this.commands = commands;
        this.apps = apps;
        this.spec = spec;
        this.terminalScope = terminalScope;
        this.applicationScope = applicationScope;
        this.workingDirectoryRoot = workingDirectoryRoot;
        this.shareOutputWithProvider = shareOutputWithProvider;
        this.approvedOutputDestination = approvedOutputDestination;
        this.knownCredential = knownCredential;
        this.windowHandoff = windowHandoff;
        this.applicationDiscovery = applicationDiscovery;
    }

    public ToolSchema Schema => spec.Schema;
    public Risk Risk => validatedRisk ?? spec.Risk;

    public static RegisteredTools Register(
        ProcessSessionRegistry registry,
        CommandCatalog commands,
        ApplicationCatalog apps,
        string terminalScope,
        string applicationScope,
        string? workingDirectoryRoot,
        bool shareOutputWithProvider = false,
        string? approvedOutputDestination = null,
        Func<string, bool>? knownCredential = null,
        bool includeTerminalTools = true,
        bool includeApplicationTools = true,
        IApplicationWindowHandoff? windowHandoff = null,
        bool includeTrackedApplicationControls = true,
        Task<ApplicationCatalog>? applicationDiscovery = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(apps);
        ArgumentException.ThrowIfNullOrWhiteSpace(terminalScope);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationScope);
        if (shareOutputWithProvider && (!Uri.TryCreate(approvedOutputDestination, UriKind.Absolute, out var destination) ||
            destination.Scheme != Uri.UriSchemeHttps || destination.UserInfo.Length != 0 || destination.Fragment.Length != 0))
            throw new ArgumentException("Inline command output requires a bound HTTPS provider destination.", nameof(approvedOutputDestination));

        var credentialCheck = knownCredential ?? (_ => false);
        var service = new ProcessExecutionService(registry, credentialCheck);
        var publicCommands = commands.Entries.Where(c => c.Enabled && c.Id.Length <= 48 &&
            c.Id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-') && !credentialCheck(c.Id)).Take(32).Select(c => c.Id).ToArray();
        bool highImpactCommands = shareOutputWithProvider || commands.AllowDeveloperToolchain || commands.AllowBlender;
        var specs = BuildSpecs(shareOutputWithProvider, highImpactCommands, publicCommands, windowHandoff != null);

        bool IncludeSpec(Spec s) => s.Schema.Name switch
        {
            "terminal.run" => includeTerminalTools && publicCommands.Length > 0,
            "process.output" => includeTerminalTools && approvedOutputDestination != null,
            "process.status" or "process.stop" => includeTerminalTools || includeApplicationTools && includeTrackedApplicationControls,
            "application.list" or "application.launch" => includeApplicationTools,
            "application.focus" or "application.close" => includeApplicationTools && includeTrackedApplicationControls,
            _ => false
        };

        return new RegisteredTools(
            specs.Where(IncludeSpec)
                .Select(s => (s.Schema, (Func<ITool>)(() => new TerminalTool(
                    registry,
                    service,
                    commands,
                    apps,
                    s,
                    terminalScope,
                    applicationScope,
                    workingDirectoryRoot,
                    shareOutputWithProvider,
                    approvedOutputDestination,
                    credentialCheck,
                    windowHandoff,
                    applicationDiscovery))))
                .ToArray());
    }

    private sealed record Parameter(string Name, string Type = "string", bool Required = true, bool IsStringArray = false, string[]? AllowedValues = null);
    private sealed record Spec(ToolSchema Schema, Risk Risk, bool IsApplicationScope, Parameter[] Parameters);

    private static Spec Declare(
        string name,
        string description,
        Risk risk,
        bool isApplicationScope,
        bool allowRepeated,
        int feedbackBytes,
        params Parameter[] parameters)
    {
        var properties = parameters.ToDictionary(
            x => x.Name,
            x => x.IsStringArray
                ? (object)new { type = "array", items = new { type = "string" } }
                : x.AllowedValues != null ? new { type = x.Type, @enum = x.AllowedValues } : new { type = x.Type });

        string parametersJson = JsonSerializer.Serialize(new
        {
            type = "object",
            properties,
            required = parameters.Where(x => x.Required).Select(x => x.Name),
            additionalProperties = false
        });

        var schema = new ToolSchema(
            Name: name,
            WireName: name.Replace('.', '_'),
            Description: description,
            ParametersJson: parametersJson,
            RequiredCapability: "native-functions",
            FeedbackBytes: feedbackBytes,
            AllowRepeatedExecution: allowRepeated);

        return new Spec(schema, risk, isApplicationScope, parameters);
    }

    private static Spec[] BuildSpecs(bool shareOutputWithProvider, bool highImpactCommands, string[] commandIds, bool desktopLaunch) =>
    [
        Declare(
            "terminal.run",
            "Run a fixed installation diagnostic, not project code. Omit arguments and workingDirectory. Enabled IDs: " + string.Join(", ", commandIds),
            highImpactCommands ? Risk.HighImpact : Risk.Sensitive,
            isApplicationScope: false,
            allowRepeated: false,
            feedbackBytes: shareOutputWithProvider ? 12 * 1024 : 2048,
            new("commandId", AllowedValues: commandIds),
            new("arguments", "array", Required: false, IsStringArray: true),
            new("workingDirectory", Required: false),
            new("timeoutSeconds", "integer", Required: false)),

        Declare(
            "process.status",
            "Check live OS handle, identity, runtime duration, and captured byte counts for a tracked session process.",
            Risk.Routine,
            isApplicationScope: false,
            allowRepeated: true,
            feedbackBytes: 2048,
            new Parameter("auraProcessId")),

        Declare(
            "process.output",
            "Read a bounded scrubbed stdout or stderr line page from a tracked session process. Explicitly asks to share output with the active destination.",
            Risk.HighImpact,
            isApplicationScope: false,
            allowRepeated: true,
            feedbackBytes: 8192,
            new("auraProcessId"),
            new("stream", Required: false),
            new("startLine", "integer", Required: false),
            new("lineCount", "integer", Required: false)),

        Declare(
            "process.stop",
            "Terminate a running session-tracked process via verified OS handle.",
            Risk.HighImpact,
            isApplicationScope: false,
            allowRepeated: false,
            feedbackBytes: 1024,
            new Parameter("auraProcessId")),

        Declare(
            "application.list",
            "List installed application IDs and current launch availability. The host applies permissions when you call application_launch. Provide a short query for an ordinary app name.",
            Risk.Routine,
            isApplicationScope: true,
            allowRepeated: true,
            feedbackBytes: 4096,
            new Parameter("query", Required: false)),

        desktopLaunch ? Declare(
            "application.launch",
            "Open a graphical Windows app by local catalog ID or unambiguous app name. If a live window is verified, use the returned target with window_observe and then window_enter_text for a requested edit.",
            Risk.Routine,
            isApplicationScope: true,
            allowRepeated: false,
            feedbackBytes: 2048,
            new Parameter("appId"), new Parameter("elevated", "boolean", Required: false),
            new Parameter("arguments", "array", Required: false, IsStringArray: true)) : Declare(
            "application.launch",
            "Open one installed application using its ID or an unambiguous app name. The host resolves and authorizes the launch.",
            Risk.Sensitive,
            isApplicationScope: true,
            allowRepeated: false,
            feedbackBytes: 2048,
            new("appId"),
            new("arguments", "array", Required: false, IsStringArray: true),
            new("workingDirectory", Required: false)),

        Declare(
            "application.focus",
            "Restore and focus a visible window owned by a tracked session application.",
            Risk.Sensitive,
            isApplicationScope: true,
            allowRepeated: true,
            feedbackBytes: 1024,
            new Parameter("auraProcessId")),

        Declare(
            "application.close",
            "Request graceful close (WM_CLOSE) for a tracked session application.",
            Risk.Sensitive,
            isApplicationScope: true,
            allowRepeated: false,
            feedbackBytes: 1024,
            new Parameter("auraProcessId"))
    ];

    private sealed record Plan(
        string ToolName,
        string? CommandOrAppId = null,
        string? ExecutablePath = null,
        string? ExecutableSha256 = null,
        string[]? ExtraArguments = null,
        string[]? FullArguments = null,
        string? WorkingDirectory = null,
        int? TimeoutSeconds = null,
        Guid? AuraProcessId = null,
        string? Stream = null,
        int StartLine = 1,
        int LineCount = 30,
        string? AppUserModelId = null,
        ApplicationKind AppKind = ApplicationKind.Desktop,
        string? AppQuery = null, bool Elevated = false, string? Navigation = null);

    private string ExpectedScope => spec.IsApplicationScope ? applicationScope : terminalScope;

    public ActionDetails Validate(string arguments) => Validate(arguments, CancellationToken.None);

    public ActionDetails Validate(string arguments, CancellationToken token)
    {
        if (applicationDiscovery != null && Schema.Name is "application.list" or "application.launch")
            apps = applicationDiscovery.WaitAsync(token).GetAwaiter().GetResult();
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(arguments) ||
            Encoding.UTF8.GetByteCount(arguments) > FileCreationSchema.MaxArgumentsBytes ||
            knownCredential(arguments))
        {
            throw new RejectedRequest("Tool arguments are empty, exceed the bound, or contain a session credential.");
        }

        using var doc = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object)
            throw new RejectedRequest("Expected JSON object arguments.");

        foreach (var property in args.EnumerateObject())
        {
            var field = spec.Parameters.SingleOrDefault(x => x.Name == property.Name)
                ?? throw new RejectedRequest($"Unknown argument '{property.Name}'.");

            if (field.IsStringArray)
            {
                if (property.Value.ValueKind != JsonValueKind.Array)
                    throw new RejectedRequest($"Argument '{property.Name}' must be an array of strings.");
                foreach (var item in property.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new RejectedRequest($"Argument '{property.Name}' must contain only strings.");
                    string itemVal = item.GetString()!;
                    if (knownCredential(itemVal))
                        throw new RejectedRequest("Session credentials are outside the process tool surface.");
                }
            }
            else if (field.Type == "string")
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                    throw new RejectedRequest($"Argument '{property.Name}' must be a string.");
                if (field.AllowedValues != null && !field.AllowedValues.Contains(property.Value.GetString(), StringComparer.Ordinal))
                    throw new RejectedRequest("Command ID is not enabled for this session.");
                if (knownCredential(property.Value.GetString()!))
                    throw new RejectedRequest("Session credentials are outside the process tool surface.");
            }
            else if (field.Type == "boolean" && property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new RejectedRequest("Expected a Boolean.");
            else if (field.Type == "integer")
            {
                if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out _))
                    throw new RejectedRequest($"Argument '{property.Name}' must be an integer.");
            }
        }

        foreach (var required in spec.Parameters.Where(p => p.Required))
        {
            if (!args.TryGetProperty(required.Name, out _))
                throw new RejectedRequest($"Required argument '{required.Name}' is missing.");
        }

        string? Text(string key) => args.TryGetProperty(key, out var v) ? v.GetString() : null;
        int? Number(string key) => args.TryGetProperty(key, out var v) ? v.GetInt32() : null;
        string[] ReadStringArray(string key) =>
            args.TryGetProperty(key, out var v)
                ? v.EnumerateArray().Select(x => x.GetString()!).ToArray()
                : [];

        return Schema.Name switch
        {
            "terminal.run" => ValidateTerminalRun(Text("commandId")!, ReadStringArray("arguments"), Text("workingDirectory"), Number("timeoutSeconds")),
            "process.status" => ValidateTrackedProcess("process.status", Text("auraProcessId")!, requireRunningApp: false, isStop: false),
            "process.output" => ValidateProcessOutput(Text("auraProcessId")!, Text("stream") ?? "stdout", Number("startLine") ?? 1, Number("lineCount") ?? 30),
            "process.stop" => ValidateTrackedProcess("process.stop", Text("auraProcessId")!, requireRunningApp: false, isStop: true),
            "application.list" => ValidateApplicationList(Text("query")),
            "application.launch" => ValidateApplicationLaunch(Text("appId")!, ReadStringArray("arguments"), Text("workingDirectory"), args.TryGetProperty("elevated", out var elevated) && elevated.GetBoolean()),
            "application.focus" => ValidateTrackedProcess("application.focus", Text("auraProcessId")!, requireRunningApp: true, isStop: false),
            "application.close" => ValidateTrackedProcess("application.close", Text("auraProcessId")!, requireRunningApp: true, isStop: false),
            _ => throw new RejectedRequest("Unsupported tool.")
        };
    }

    private ActionDetails ValidateTerminalRun(string commandId, string[] extraArgs, string? requestedWorkingDir, int? timeoutSeconds)
    {
        var entry = commands.Find(commandId)
            ?? throw new RejectedRequest($"Command '{commandId}' is not in the vetted command catalog.");
        IReadOnlyList<string> fullArgs = CommandCatalog.ValidateArguments(entry, extraArgs);
        string resolvedWorkingDir = ProcessExecutionService.ResolveCommandDirectory(entry, requestedWorkingDir, workingDirectoryRoot);
        PinnedExecutable pinned = CommandCatalog.PinExecutable(entry.ExecutablePath);

        int effectiveTimeout = timeoutSeconds ?? entry.DefaultTimeoutSeconds;
        if (effectiveTimeout < 1 || effectiveTimeout > entry.MaxTimeoutSeconds)
            throw new RejectedRequest($"Timeout must be between 1 and {entry.MaxTimeoutSeconds} seconds for '{entry.Id}'.");

        string target = $"{entry.Id}:{pinned.Path}";
        var plan = new Plan(
            "terminal.run",
            CommandOrAppId: entry.Id,
            ExecutablePath: pinned.Path,
            ExecutableSha256: pinned.Sha256,
            ExtraArguments: extraArgs,
            FullArguments: fullArgs.ToArray(),
            WorkingDirectory: resolvedWorkingDir,
            TimeoutSeconds: effectiveTimeout);

        string destinationLine = shareOutputWithProvider
            ? $"\nOutput sharing: Enabled — bounded scrubbed output will be returned to {approvedOutputDestination ?? "the active provider"}."
            : "\nOutput sharing: Disabled — output will remain local unless explicitly requested via process.output.";

        string preview =
            $"Command: {entry.Id} ({entry.DisplayName})" +
            $"\nExpected operation: {entry.ExpectedOperation}" +
            $"\nResolved executable: {pinned.Path}" +
            $"\nExecutable SHA-256: {pinned.Sha256}" +
            $"\nArguments: {JsonSerializer.Serialize(fullArgs)}" +
            $"\nWorking directory: {resolvedWorkingDir}" +
            $"\nTimeout: {effectiveTimeout}s (max {entry.MaxTimeoutSeconds}s)" +
            destinationLine +
            $"\n{IsolationNotice}";

        return new ActionDetails(terminalScope, target, JsonSerializer.Serialize(plan), preview);
    }

    private ActionDetails ValidateApplicationLaunch(string appId, string[] extraArgs, string? requestedWorkingDir, bool elevated)
    {
        validatedRisk = null;
        if (windowHandoff?.ElevationRequested == true)
        {
            appId = System.Text.RegularExpressions.Regex.Replace(appId, @"(?i)\s+as (?:an? )?admin(?:istrator)?$", "");
        }
        else if (elevated) throw new RejectedRequest("Administrator launch requires an explicit request from the user.");
        if (appId is not { Length: > 0 and <= 128 } || appId.Any(char.IsControl))
            throw new RejectedRequest("Use a short local application name or catalog ID.");
        if (windowHandoff?.FullLaunchAccess == true) apps.IncludePathApplication(appId);
        var matches = apps.ResolveMatches(appId);
        if (matches.Count != 1)
        {
            var choices = matches.Where(a => a.Kind != ApplicationKind.Console &&
                    !knownCredential(a.DisplayName) && !EntryContent.LooksSecret(a.DisplayName) &&
                    a.Id.Length <= 48 && a.Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && !knownCredential(a.Id))
                .Take(8).Select(a => new ApplicationCandidate(a.Id, a.DisplayName)).ToArray();
            throw new ApplicationLookupRejected(matches.Count == 0 ? "No matching installed application was found." :
                "Several installed applications match. Use an exact catalog ID.", new(choices));
        }
        var app = matches[0];

        if (!app.Available)
            throw new RejectedRequest($"Application '{app.DisplayName}' is not available on this machine.");

        if (windowHandoff == null && !app.ApprovedByUser)
            throw new RejectedRequest($"Application '{app.DisplayName}' requires explicit user approval in the Terminal & Apps view before launching.");

        IReadOnlyList<string> validatedArgs;
        if (windowHandoff == null)
            validatedArgs = ApplicationCatalog.ValidateApplicationArguments(app, extraArgs);
        else
        {
            windowHandoff.RequireLaunchAccess();
            bool requested = windowHandoff.ElevateApplication(app);
            if (elevated && !requested) throw new RejectedRequest("Administrator access was not requested for this application.");
            elevated = requested;
            validatedArgs = [];
            if ((app.Kind == ApplicationKind.Console && !LaunchOnlyShell(app)) || requestedWorkingDir != null)
                throw new RejectedRequest("Desktop application launch supports graphical apps without arguments or a custom working directory.");
            if (elevated && app.Kind == ApplicationKind.Packaged)
                throw new RejectedRequest("Windows controls the privilege level of packaged apps.");
            validatedRisk = !elevated && RoutineLaunch(app) ? Risk.Routine : Risk.HighImpact;
            if (app.Shortcut == null && windowHandoff.FullLaunchAccess && RoutineLaunch(app) &&
                Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) &&
                windowHandoff.ChromeProfileDirectory(app) is { } directory && ChromeProfiles.ValidDirectory(directory))
                validatedArgs = ApplicationCatalog.ValidateApplicationArguments(ChromeProfiles.BindArgument(app, directory),
                    ["--profile-directory=" + directory]);
            if (app.Shortcut == null && RoutineLaunch(app) &&
                Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) &&
                windowHandoff.ChromeDestination(app) is { } uri && !knownCredential(uri.AbsoluteUri))
                app = app with { ChromeDestination = uri };
            // Never forward provider arguments. Accept only an echo of the single
            // host-resolved flag, including quotes around a directory containing spaces.
            if (extraArgs.Length != 0 && !(extraArgs is [var supplied] && validatedArgs is [var expected] &&
                (supplied == expected || supplied == "--profile-directory=\"" + expected.Split('=')[1] + "\"")))
                throw new RejectedRequest("Only the requested local Chrome profile argument is supported.");
        }
        if (app.Kind == ApplicationKind.Packaged)
        {
            if (requestedWorkingDir != null)
                throw new RejectedRequest("Windows package activation does not accept a working directory.");
            var packagePlan = new Plan("application.launch", CommandOrAppId: app.Id,
                AppUserModelId: app.AppUserModelId, AppKind: app.Kind);
            return new(applicationScope, app.AppUserModelId!, JsonSerializer.Serialize(packagePlan),
                $"Application: {app.DisplayName}\nWindows package identity: {app.AppUserModelId}\n" +
                "Launch without arguments. Windows manages this process outside KYNOVELT's session Job Object.");
        }

        string resolvedWorkingDir = ProcessExecutionService.ApplicationDirectory(app, requestedWorkingDir);
        PinnedExecutable pinned = CommandCatalog.PinExecutable(app.ExecutablePath);
        if (!string.IsNullOrWhiteSpace(app.Sha256) &&
            !string.Equals(pinned.Sha256, app.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new RejectedRequest($"Application executable '{pinned.Path}' changed on disk since approval.");
        }

        if (app.Shortcut != null && (elevated || windowHandoff == null || knownCredential(app.Shortcut.AbsoluteUri)))
            throw new RejectedRequest("Use a standard desktop session for this web shortcut.");
        string target = $"{app.Id}:{pinned.Path}";
        var plan = new Plan(
            "application.launch",
            CommandOrAppId: app.Id,
            ExecutablePath: pinned.Path,
            ExecutableSha256: pinned.Sha256,
            ExtraArguments: validatedArgs.ToArray(),
            FullArguments: validatedArgs.ToArray(),
            WorkingDirectory: resolvedWorkingDir,
            AppKind: app.Kind, Elevated: elevated, AppQuery: app.Shortcut?.AbsoluteUri, Navigation: app.ChromeDestination?.AbsoluteUri);

        string preview =
            (elevated ? "Run as administrator. Windows may request UAC approval.\n" : "") +
            ((app.Shortcut ?? app.ChromeDestination) is { } destination ? $"Open {destination.AbsoluteUri}\n" : "") +
            $"Application: {app.Id} ({app.DisplayName})" +
            $"\nExpected operation: {(app.Kind == ApplicationKind.Console ? "Open visible console for installed CLI" : "Launch approved Windows application")}" +
            $"\nResolved executable: {pinned.Path}" +
            $"\nExecutable SHA-256: {pinned.Sha256}" +
            $"\nArguments: {JsonSerializer.Serialize(validatedArgs)}" +
            $"\nWorking directory: {resolvedWorkingDir}" +
            $"\nCatalog source: {app.Source}" +
            $"\n{IsolationNotice}";

        return new ActionDetails(applicationScope, target, JsonSerializer.Serialize(plan), preview);
    }

    internal static bool LaunchOnlyShell(ApprovedApplicationEntry app) =>
        app.AppUserModelId == "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App" ||
        app.Kind == ApplicationKind.Console && app.ExecutablePath.Equals(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), StringComparison.OrdinalIgnoreCase);

    private bool RoutineLaunch(ApprovedApplicationEntry app) =>
        IsRoutineLaunch(app, windowHandoff?.FullLaunchAccess == true);

    internal static bool IsRoutineLaunch(ApprovedApplicationEntry app, bool fullAccess)
    {
        if (!app.Available || InteractiveActionSafety.IsImpactfulControl(app.DisplayName)) return false;
        if (app.Kind == ApplicationKind.Packaged) return true;
        if (app.Kind == ApplicationKind.Console && !LaunchOnlyShell(app)) return false;
        string name = Path.GetFileNameWithoutExtension(app.ExecutablePath).ToLowerInvariant();
        if (name.StartsWith("unins", StringComparison.Ordinal) || name.Contains("setup", StringComparison.Ordinal) ||
            name is "install" or "installer" or "runas" or "regedit" or "msiexec" or "mmc") return false;
        return IsStandardInstallation(app) || (fullAccess && app.Sha256 is { Length: 64 });
    }

    private bool LaunchAllowed(ApprovedApplicationEntry app) => app.Available &&
        (windowHandoff?.FullLaunchAccess == true ? RoutineLaunch(app) : app.ApprovedByUser);

    private static bool IsStandardInstallation(ApprovedApplicationEntry app)
    {
        if (app.Source == "Windows System32" || app.ExecutablePath.Equals(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), StringComparison.OrdinalIgnoreCase))
            return true;
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] roots = [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(local, "Programs"),
            Path.Combine(local, "Google", "Chrome", "Application"),
            Path.Combine(local, "Microsoft", "Edge", "Application")
        ];
        return roots.Any(root => Path.IsPathFullyQualified(root) &&
            app.ExecutablePath.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));
    }

    private ActionDetails ValidateApplicationList(string? query)
    {
        if (query is { Length: > 90 } || query?.Any(char.IsControl) == true)
            throw new RejectedRequest("Enter a brief application name.");
        if (query != null && windowHandoff?.FullLaunchAccess == true) apps.IncludePathApplication(query);
        var entries = apps.Search(query);
        int approvedCount = entries.Count(LaunchAllowed);
        int availableCount = entries.Count(e => e.Available);
        var plan = new Plan("application.list", AppQuery: query);
        string preview =
            $"Expected operation: Inspect trusted local Windows application catalog ({approvedCount} approved of {availableCount} available)" +
            $"\nExecutable: Local catalog only (no process launched)" +
            $"\nArguments: []" +
            $"\nWorking directory: {workingDirectoryRoot ?? Environment.SystemDirectory}" +
            $"\n{IsolationNotice}";

        return new ActionDetails(applicationScope, "catalog:applications", JsonSerializer.Serialize(plan), preview);
    }

    private ActionDetails ValidateProcessOutput(string rawProcessId, string stream, int startLine, int lineCount)
    {
        if (approvedOutputDestination == null)
            throw new RejectedRequest("Sharing process output requires an explicit approved provider destination.");

        if (!Guid.TryParse(rawProcessId, out Guid auraProcessId))
            throw new RejectedRequest("Invalid auraProcessId GUID.");

        string normalizedStream = stream.Trim().ToLowerInvariant();
        if (normalizedStream is not ("stdout" or "stderr"))
            throw new RejectedRequest("Stream must be 'stdout' or 'stderr'.");

        if (startLine < 1 || startLine > 262144 || lineCount < 1 || lineCount > 100)
            throw new RejectedRequest("Line page bounds are out of range (startLine >= 1, lineCount 1..100).");

        var snapshot = registry.Find(auraProcessId)
            ?? throw new RejectedRequest($"Tracked process '{auraProcessId}' was not found in the active session.");

        string target = $"process:{auraProcessId}";
        var plan = new Plan(
            "process.output",
            CommandOrAppId: snapshot.CommandOrAppId,
            ExecutablePath: snapshot.ExecutablePath,
            ExecutableSha256: snapshot.ExecutableSha256,
            WorkingDirectory: snapshot.WorkingDirectory,
            AuraProcessId: auraProcessId,
            Stream: normalizedStream,
            StartLine: startLine,
            LineCount: lineCount);

        string preview =
            $"Process: {snapshot.CommandOrAppId} (PID {snapshot.ProcessId}, Tracked ID {auraProcessId})" +
            $"\nExpected operation: Share bounded {normalizedStream} lines {startLine}-{startLine + lineCount - 1} with {approvedOutputDestination}" +
            $"\nResolved executable: {snapshot.ExecutablePath}" +
            $"\nExecutable SHA-256: {snapshot.ExecutableSha256}" +
            $"\nArguments: {snapshot.ArgumentsText}" +
            $"\nWorking directory: {snapshot.WorkingDirectory}" +
            $"\nOutput destination: {approvedOutputDestination} (best-effort secret scrubbing applied)" +
            $"\n{IsolationNotice}";

        return new ActionDetails(terminalScope, target, JsonSerializer.Serialize(plan), preview);
    }

    private ActionDetails ValidateTrackedProcess(string toolName, string rawProcessId, bool requireRunningApp, bool isStop)
    {
        if (!Guid.TryParse(rawProcessId, out Guid auraProcessId))
            throw new RejectedRequest("Invalid auraProcessId GUID.");

        var snapshot = registry.Find(auraProcessId)
            ?? throw new RejectedRequest($"Tracked process '{auraProcessId}' was not found in the active session.");

        if (requireRunningApp && !snapshot.IsApplication)
            throw new RejectedRequest($"Tracked process '{auraProcessId}' is not a GUI application.");

        if ((isStop || requireRunningApp) && WindowsProcessNative.IsProtectedTarget(snapshot.ProcessId, snapshot.ExecutablePath))
            throw new RejectedRequest("Protected Windows system or security process cannot be targeted.");

        string operation = toolName switch
        {
            "process.status" => "Inspect live OS handle, identity, and lifecycle state",
            "process.stop" => "Terminate running session process via verified OS handle",
            "application.focus" => "Restore and bring tracked application window to foreground",
            "application.close" => "Send graceful WM_CLOSE to tracked application window",
            _ => toolName
        };

        string target = $"process:{auraProcessId}";
        var plan = new Plan(
            toolName,
            CommandOrAppId: snapshot.CommandOrAppId,
            ExecutablePath: snapshot.ExecutablePath,
            ExecutableSha256: snapshot.ExecutableSha256,
            WorkingDirectory: snapshot.WorkingDirectory,
            AuraProcessId: auraProcessId);

        string preview =
            $"Target process: {snapshot.DisplayName} ({snapshot.CommandOrAppId}, PID {snapshot.ProcessId}, Tracked ID {auraProcessId})" +
            $"\nExpected operation: {operation}" +
            $"\nResolved executable: {snapshot.ExecutablePath}" +
            $"\nExecutable SHA-256: {snapshot.ExecutableSha256}" +
            $"\nArguments: {snapshot.ArgumentsText}" +
            $"\nWorking directory: {snapshot.WorkingDirectory}" +
            $"\nCurrent state: {snapshot.LifecycleState}" +
            $"\n{IsolationNotice}";

        return new ActionDetails(ExpectedScope, target, JsonSerializer.Serialize(plan), preview);
    }

    public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        context.Cancellation.ThrowIfCancellationRequested();

        try
        {
            if (details.ResourceScope != ExpectedScope)
                return Fail("Action scope no longer matches the active session grant.");

            var plan = JsonSerializer.Deserialize<Plan>(details.Payload)
                ?? throw new RejectedRequest("Invalid validated execution plan.");

            if (plan.ToolName != Schema.Name)
                return Fail("Execution plan does not match tool.");

            return Schema.Name switch
            {
                "terminal.run" => await ExecuteTerminalRunAsync(details, plan, context.Cancellation).ConfigureAwait(false),
                "process.status" => await ExecuteProcessStatusAsync(details, plan, context.Cancellation).ConfigureAwait(false),
                "process.output" => ExecuteProcessOutput(details, plan),
                "process.stop" => await ExecuteProcessStopAsync(details, plan, context.Cancellation).ConfigureAwait(false),
                "application.list" => ExecuteApplicationList(details, plan),
                "application.launch" => await ExecuteApplicationLaunchAsync(details, plan, context.Cancellation).ConfigureAwait(false),
                "application.focus" => await ExecuteApplicationFocusAsync(details, plan, context.Cancellation).ConfigureAwait(false),
                "application.close" => await ExecuteApplicationCloseAsync(details, plan, context.Cancellation).ConfigureAwait(false),
                _ => Fail("Unsupported tool.")
            };
        }
        catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is RejectedRequest or IOException or UnauthorizedAccessException or Win32Exception or
            InvalidOperationException or JsonException or System.Runtime.InteropServices.COMException)
        {
            string message = ex is RejectedRequest ? ex.Message : $"Process execution failed: {ex.Message}";
            return Fail(message);
        }
    }

    private async Task<ToolResult> ExecuteTerminalRunAsync(ActionDetails details, Plan plan, CancellationToken cancellation)
    {
        var entry = commands.Find(plan.CommandOrAppId!)
            ?? throw new RejectedRequest($"Command '{plan.CommandOrAppId}' is no longer in the catalog.");
        var arguments = CommandCatalog.ValidateArguments(entry, plan.ExtraArguments);
        if (plan.FullArguments == null || !arguments.SequenceEqual(plan.FullArguments, StringComparer.Ordinal))
            throw new RejectedRequest("Command arguments no longer match the reviewed plan.");

        EnsurePinnedIdentityMatchesPlan(entry.ExecutablePath, plan);

        var outcome = await service.RunTerminalCommandAsync(
            entry,
            plan.ExtraArguments,
            plan.WorkingDirectory,
            workingDirectoryRoot,
            plan.TimeoutSeconds,
            cancellation,
            plan.ExecutableSha256).ConfigureAwait(false);

        var evidence = new ProcessExecutionEvidence(
            details.Target,
            entry.Id,
            outcome.ProcessId,
            outcome.ExitCode,
            outcome.DurationMs,
            outcome.StdoutBytes,
            outcome.StderrBytes,
            outcome.StdoutTruncated,
            outcome.StderrTruncated,
            outcome.ExecutableSha256,
            outcome.InJobObject,
            outcome.OutputRedacted);

        if (outcome.TimedOut)
        {
            return new ToolResult(
                ExecutionStatus.ExecutionFailed,
                outcome.OutcomeDetail,
                evidence,
                FailureKind.Execution);
        }

        if (!outcome.InJobObject)
        {
            return new ToolResult(
                ExecutionStatus.Unverified,
                "Process launched without verified Job Object membership.",
                Failure: FailureKind.Verification);
        }

        bool withheld = IsWithheld(outcome.Stdout) || IsWithheld(outcome.Stderr);
        bool shareText = shareOutputWithProvider && !withheld;

        object modelPayload = shareText
            ? new
            {
                auraProcessId = outcome.AuraProcessId,
                commandId = entry.Id,
                processId = outcome.ProcessId,
                exitCode = outcome.ExitCode,
                durationMs = outcome.DurationMs,
                inJobObject = outcome.InJobObject,
                stdoutBytes = outcome.StdoutBytes,
                stderrBytes = outcome.StderrBytes,
                stdoutTruncated = outcome.StdoutTruncated,
                stderrTruncated = outcome.StderrTruncated,
                outputRedacted = outcome.OutputRedacted,
                stdout = CapForModel(outcome.Stdout, 3000),
                stderr = CapForModel(outcome.Stderr, 1500)
            }
            : new
            {
                auraProcessId = outcome.AuraProcessId,
                commandId = entry.Id,
                processId = outcome.ProcessId,
                exitCode = outcome.ExitCode,
                durationMs = outcome.DurationMs,
                inJobObject = outcome.InJobObject,
                stdoutBytes = outcome.StdoutBytes,
                stderrBytes = outcome.StderrBytes,
                stdoutTruncated = outcome.StdoutTruncated,
                stderrTruncated = outcome.StderrTruncated,
                outputRedacted = outcome.OutputRedacted,
                outputHeldLocally = true,
                outputWithheld = withheld
            };

        string serialized = JsonSerializer.Serialize(modelPayload);
        if (knownCredential(serialized) || EntryContent.LooksSecret(serialized))
        {
            serialized = JsonSerializer.Serialize(new
            {
                auraProcessId = outcome.AuraProcessId,
                commandId = entry.Id,
                processId = outcome.ProcessId,
                exitCode = outcome.ExitCode,
                outputHeldLocally = true,
                outputWithheld = true
            });
        }

        string statusMessage = outcome.ExitCode == 0
            ? $"Command '{entry.Id}' completed (exit code 0, PID {outcome.ProcessId})."
            : $"Command '{entry.Id}' exited with code {outcome.ExitCode} (PID {outcome.ProcessId}).";

        return new ToolResult(ExecutionStatus.Verified, statusMessage, evidence, ModelData: serialized);
    }

    private async Task<ToolResult> ExecuteProcessStatusAsync(ActionDetails details, Plan plan, CancellationToken cancellation)
    {
        var outcome = await service.QueryStatusAsync(plan.AuraProcessId!.Value, cancellation).ConfigureAwait(false);
        var evidence = new ProcessStatusEvidence(
            details.Target,
            outcome.AuraProcessId,
            outcome.ProcessId,
            outcome.LifecycleState,
            outcome.ExitCode,
            outcome.DurationMs,
            outcome.StdoutBytes,
            outcome.StderrBytes,
            outcome.InJobObject,
            outcome.WindowTitle);

        string modelData = JsonSerializer.Serialize(new
        {
            auraProcessId = outcome.AuraProcessId,
            processId = outcome.ProcessId,
            lifecycleState = outcome.LifecycleState,
            exitCode = outcome.ExitCode,
            durationMs = outcome.DurationMs,
            stdoutBytes = outcome.StdoutBytes,
            stderrBytes = outcome.StderrBytes,
            inJobObject = outcome.InJobObject,
            windowTitle = outcome.WindowTitle
        });

        return new ToolResult(ExecutionStatus.Verified, outcome.OutcomeDetail, evidence, ModelData: modelData);
    }

    private ToolResult ExecuteProcessOutput(ActionDetails details, Plan plan)
    {
        if (approvedOutputDestination == null)
            return Fail("Process output sharing is not approved for this session.");

        var outcome = service.ReadOutputPage(plan.AuraProcessId!.Value, plan.Stream!, plan.StartLine, plan.LineCount);
        var evidence = new ProcessOutputEvidence(
            details.Target,
            outcome.AuraProcessId,
            outcome.Stream,
            outcome.StartLine,
            outcome.LineCount,
            outcome.ReturnedBytes,
            outcome.Truncated,
            outcome.Redacted);

        string? safeData = IsWithheld(outcome.Content) ? null : outcome.Content;
        string message = safeData != null
            ? $"Shared {outcome.LineCount} line(s) of {outcome.Stream} ({outcome.ReturnedBytes} bytes) with {approvedOutputDestination}."
            : "Output page was withheld because a sensitive credential pattern matched.";

        return new ToolResult(ExecutionStatus.Verified, message, evidence, ModelData: safeData);
    }

    private async Task<ToolResult> ExecuteProcessStopAsync(ActionDetails details, Plan plan, CancellationToken cancellation)
    {
        var outcome = await service.StopProcessAsync(plan.AuraProcessId!.Value, cancellation).ConfigureAwait(false);
        var evidence = new ProcessStopEvidence(
            details.Target,
            outcome.AuraProcessId,
            outcome.ProcessId,
            outcome.Outcome,
            outcome.Terminated);

        string modelData = JsonSerializer.Serialize(new
        {
            auraProcessId = outcome.AuraProcessId,
            processId = outcome.ProcessId,
            outcome = outcome.Outcome,
            terminated = outcome.Terminated
        });

        return new ToolResult(ExecutionStatus.Verified, outcome.Outcome, evidence, ModelData: modelData);
    }

    private ToolResult ExecuteApplicationList(ActionDetails details, Plan plan)
    {
        var entries = apps.Search(plan.AppQuery);
        int approvedCount = entries.Count(LaunchAllowed);
        int availableCount = entries.Count(e => e.Available);
        var evidence = new ApplicationListEvidence(details.Target, approvedCount, availableCount);

        string modelData = JsonSerializer.Serialize(entries.Where(e => !knownCredential(e.DisplayName)).Take(18).Select(e => new
        {
            id = e.Id,
            displayName = e.DisplayName,
            canLaunchWithoutReview = windowHandoff?.FullLaunchAccess == true && LaunchAllowed(e),
            available = e.Available,
            kind = e.Kind.ToString()
        }));

        return new ToolResult(
            ExecutionStatus.Verified,
            windowHandoff != null ? $"Found {availableCount} available apps. Use application_launch to open the requested app." :
                $"Inspected local application catalog: {approvedCount} approved of {availableCount} available.",
            evidence,
            ModelData: modelData);
    }

    private async Task<ToolResult> ExecuteApplicationLaunchAsync(ActionDetails details, Plan plan, CancellationToken cancellation)
    {
        var app = apps.Find(plan.CommandOrAppId!)
            ?? throw new RejectedRequest($"Application '{plan.CommandOrAppId}' is no longer in the catalog.");

        if (!app.Available)
            throw new RejectedRequest($"Application '{app.DisplayName}' is not available on this system.");

        if (windowHandoff == null && !app.ApprovedByUser)
            throw new RejectedRequest($"Application '{app.DisplayName}' has not been approved by the user for launching.");

        if (app.Kind != plan.AppKind || app.AppUserModelId != plan.AppUserModelId || app.Shortcut?.AbsoluteUri != plan.AppQuery)
            throw new RejectedRequest("Application identity changed after review.");
        if (plan.Navigation != null)
        {
            var destination = windowHandoff?.ChromeDestination(app);
            if (destination?.AbsoluteUri != plan.Navigation || knownCredential(plan.Navigation))
                throw new RejectedRequest("Chrome navigation changed after review.");
            app = app with { ChromeDestination = destination };
        }
        if (plan.Elevated && windowHandoff?.ElevateApplication(app) != true)
            throw new RejectedRequest("Missing trusted elevation request.");
        if (windowHandoff != null)
        {
            if (app.Kind != ApplicationKind.Packaged) EnsurePinnedIdentityMatchesPlan(app.ExecutablePath, plan);
            async Task<ApplicationActivation> Activate(ApprovedApplicationEntry entry, string[] args, CancellationToken ct)
            {
                windowHandoff.RequireLaunchAccess();
                if (entry.Kind == ApplicationKind.Packaged)
                    return new(WindowsAppDiscovery.RequestDesktopPackage(entry.AppUserModelId!, ct), null, false, null);
                EnsurePinnedIdentityMatchesPlan(entry.ExecutablePath, plan);
                bool admin = WindowsElevation.IsAdministrator;
                if ((plan.Elevated && !admin) || ExplorerLaunch.Required(entry, plan.Elevated, admin))
                {
                    var pinned = CommandCatalog.PinExecutable(entry.ExecutablePath);
                    if (pinned.Sha256 != plan.ExecutableSha256) throw new RejectedRequest("Application changed.");
                    string directory = ProcessExecutionService.ApplicationDirectory(entry, plan.WorkingDirectory);
                    var launchArgs = ChromeProfiles.Arguments(entry, args);
                    if (entry.Shortcut != null) launchArgs = [entry.Shortcut.AbsoluteUri];
                    if (!plan.Elevated)
                    {
                        ExplorerLaunch.Open(pinned, launchArgs, ct);
                        return new(null, null, false, null);
                    }
                    try
                    {
                        using var process = WindowsElevation.Request(pinned, launchArgs, directory, ct);
                        return new(process.Id, null, false, null);
                    }
                    catch (Win32Exception e) when (e.NativeErrorCode == 1223)
                    {
                        return new(null, null, false, "Windows administrator approval was cancelled.");
                    }
                }
                var started = await service.LaunchApplicationAsync(entry with { ApprovedByUser = true }, args,
                    plan.WorkingDirectory, workingDirectoryRoot, ct, plan.ExecutableSha256).ConfigureAwait(false);
                return new(started.ProcessId, started.AuraProcessId, started.InJobObject,
                    started.ExitCode is not (null or 0) ? started.Outcome : null);
            }

            var ordinary = app with { ChromeDestination = null };
            if (plan.ExtraArguments is [var arg] && windowHandoff.FullLaunchAccess &&
                windowHandoff.ChromeProfileDirectory(app) is { } directory && arg == "--profile-directory=" + directory)
                app = ChromeProfiles.BindArgument(app, directory);
            var attempt = await windowHandoff.LaunchAsync(details, app,
                ct => Activate(app, plan.ExtraArguments ?? [], ct), cancellation).ConfigureAwait(false);
            if (attempt.Status != ExecutionStatus.Unverified || attempt.Failure == FailureKind.DesktopElevationMismatch ||
                plan.Elevated || plan.ExtraArguments is not [var argument] ||
                !argument.StartsWith("--profile-directory=", StringComparison.Ordinal) || !windowHandoff.FullLaunchAccess)
                return attempt;
            cancellation.ThrowIfCancellationRequested();
            windowHandoff.RequireLaunchAccess();
            EnsurePinnedIdentityMatchesPlan(ordinary.ExecutablePath, plan);
            windowHandoff.UseProfilePicker();
            return await windowHandoff.LaunchAsync(details, ordinary, ct => Activate(ordinary, [], ct), cancellation)
                .ConfigureAwait(false);
        }
        if (app.Kind == ApplicationKind.Packaged)
        {
            int? processId = await WindowsAppDiscovery.ActivatePackageAsync(app.AppUserModelId!, cancellation);
            const string verified = "Windows returned a live process with the reviewed package identity.";
            const string unverified = "Windows package activation did not provide a verified target process.";
            var packageEvidence = new ApplicationLaunchEvidence(details.Target, app.Id,
                processId != null ? verified : unverified, processId, null, null, false);
            return processId is int pid
                ? new(ExecutionStatus.Verified, verified, packageEvidence,
                    ModelData: JsonSerializer.Serialize(new { appId = app.Id, processId = pid, inJobObject = false }))
                : new(ExecutionStatus.Unverified, unverified, packageEvidence, FailureKind.Verification);
        }

        EnsurePinnedIdentityMatchesPlan(app.ExecutablePath, plan);

        var outcome = await service.LaunchApplicationAsync(
            app,
            plan.ExtraArguments,
            plan.WorkingDirectory,
            workingDirectoryRoot,
            cancellation,
            plan.ExecutableSha256).ConfigureAwait(false);

        var evidence = new ApplicationLaunchEvidence(
            details.Target,
            outcome.AppId,
            outcome.Outcome,
            outcome.ProcessId,
            outcome.AuraProcessId,
            outcome.WindowTitle,
            outcome.InJobObject);

        if (outcome.ExitCode is not null and not 0)
        {
            return new ToolResult(
                ExecutionStatus.ExecutionFailed,
                outcome.Outcome,
                evidence,
                FailureKind.Execution);
        }

        if (outcome.WindowTitle == null && Path.GetFileName(app.ExecutablePath).ToLowerInvariant() is "code.exe" or "antigravity.exe" or "powershell.exe")
            return new(ExecutionStatus.Unverified, "No visible editor or PowerShell window could be verified.", evidence, FailureKind.Verification);
        if (outcome.ExitedCleanly && outcome.WindowTitle == null)
            return new(ExecutionStatus.Unverified, "The launcher exited before a window or continuing process could be verified.",
                evidence, FailureKind.Verification);

        string modelData = JsonSerializer.Serialize(new
        {
            auraProcessId = outcome.AuraProcessId,
            appId = outcome.AppId,
            processId = outcome.ProcessId,
            windowTitle = outcome.WindowTitle,
            inJobObject = outcome.InJobObject,
            exitedCleanly = outcome.ExitedCleanly,
            exitCode = outcome.ExitCode
        });

        return new ToolResult(ExecutionStatus.Verified, outcome.Outcome, evidence, ModelData: modelData);
    }

    private async Task<ToolResult> ExecuteApplicationFocusAsync(ActionDetails details, Plan plan, CancellationToken cancellation)
    {
        var outcome = await service.FocusApplicationAsync(plan.AuraProcessId!.Value, cancellation).ConfigureAwait(false);
        var evidence = new ApplicationWindowEvidence(
            details.Target,
            outcome.AuraProcessId,
            outcome.ProcessId,
            outcome.Outcome,
            outcome.WindowHandle,
            outcome.ForegroundVerified,
            outcome.WindowTitle);

        string modelData = JsonSerializer.Serialize(new
        {
            auraProcessId = outcome.AuraProcessId,
            processId = outcome.ProcessId,
            windowHandle = outcome.WindowHandle,
            foregroundVerified = outcome.ForegroundVerified,
            windowTitle = outcome.WindowTitle,
            outcome = outcome.Outcome
        });

        return new ToolResult(ExecutionStatus.Verified, outcome.Outcome, evidence, ModelData: modelData);
    }

    private async Task<ToolResult> ExecuteApplicationCloseAsync(ActionDetails details, Plan plan, CancellationToken cancellation)
    {
        var outcome = await service.CloseApplicationAsync(plan.AuraProcessId!.Value, waitMs: 2500, cancellation).ConfigureAwait(false);
        var evidence = new ApplicationCloseEvidence(
            details.Target,
            outcome.AuraProcessId,
            outcome.ProcessId,
            outcome.Outcome,
            outcome.Exited);

        string modelData = JsonSerializer.Serialize(new
        {
            auraProcessId = outcome.AuraProcessId,
            processId = outcome.ProcessId,
            outcome = outcome.Outcome,
            exited = outcome.Exited
        });

        return new ToolResult(ExecutionStatus.Verified, outcome.Outcome, evidence, ModelData: modelData);
    }

    private static void EnsurePinnedIdentityMatchesPlan(string executablePath, Plan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.ExecutableSha256))
            throw new RejectedRequest("Executable identity is missing from the validated execution plan.");

        PinnedExecutable pinned = CommandCatalog.PinExecutable(executablePath);
        CommandCatalog.VerifyPinned(pinned);
        if (!string.Equals(pinned.Sha256, plan.ExecutableSha256, StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Executable identity changed since approval.");
    }

    private bool IsWithheld(string text) =>
        !string.IsNullOrEmpty(text) &&
        (text.StartsWith("[Output withheld:", StringComparison.Ordinal) ||
         knownCredential(text) ||
         EntryContent.LooksSecret(text));

    private static string CapForModel(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars] + "\n[truncated]";

    private static ToolResult Fail(string message) =>
        new(ExecutionStatus.ExecutionFailed, message, Failure: FailureKind.Execution);
}
