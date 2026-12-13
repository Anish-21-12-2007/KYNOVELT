using System.Text;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

// Session capability with task-local immutable roots. The dispatcher still binds
// each exact resolved path/command and its preview before the tool can act.
internal sealed class DeveloperPaths
{
    private readonly AuthorizedWorkspace primary;
    private readonly AuthorizedWorkspace? home;
    private readonly Dictionary<string, string> folders = new(StringComparer.OrdinalIgnoreCase);
    internal string Scope { get; } = "developer://" + Guid.NewGuid().ToString("N");
    internal bool IsHome(string path) => string.Equals(path, home?.Root, StringComparison.OrdinalIgnoreCase);
    internal bool Writable => primary.Writable;
    internal bool FullAccess { get; }
    internal bool ElevationRequested { get; init; }
    internal Action<Guid, string>? ReportOutput { get; init; }
    internal Func<RecoveryJournal?>? OpenRecovery { get; init; }

    internal DeveloperPaths(AuthorizedWorkspace? workspace, bool full, AuthorizedWorkspace? testHome = null,
        Func<string, string>? resolve = null)
    {
        FullAccess = full;
        if (full && workspace is not { Writable: false })
        {
            home = testHome ?? AuthorizedWorkspace.OpenProfile();
            foreach (string name in new[] { "Desktop", "Documents", "Downloads", "Pictures" })
                folders[name] = (resolve ?? UserFolderScope.ResolveKnownFolder)(name);
        }
        primary = workspace ?? home ?? throw new RejectedRequest("Select a workspace first.");
    }

    internal AuthorizedWorkspace CommonHome(string source, string destination)
    {
        if (home == null || !AuthorizedWorkspace.Within(source, home.Root) || !AuthorizedWorkspace.Within(destination, home.Root))
            throw new RejectedRequest("Both entries must be within one granted filesystem root.");
        return home;
    }

    internal (AuthorizedWorkspace Root, string Relative, string Absolute) Resolve(string input, bool rootAllowed = false)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Any(char.IsControl))
            throw new RejectedRequest("Specify a local path.");
        string path = input.Replace('/', '\\');
        if (path.StartsWith(@"\\") || path.Split('\\').Contains("..") ||
            (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)))
            throw new RejectedRequest("Use a direct local path without parent traversal.");
        if (home != null)
        {
            if (path is "~" or "%USERPROFILE%") path = home.Root;
            else if (path.StartsWith("~\\", StringComparison.Ordinal)) path = Path.Combine(home.Root, path[2..]);
            else if (path.StartsWith("%USERPROFILE%\\", StringComparison.OrdinalIgnoreCase))
                path = Path.Combine(home.Root, path[14..]);
            foreach (var (name, folder) in folders)
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                foreach (string alias in new[] { name, Path.Combine(home.Root, name) })
                {
                    if (AuthorizedWorkspace.Within(path, alias))
                    {
                        path = Path.Combine(folder, path[alias.Length..].TrimStart('\\'));
                        break;
                    }
                }
            }
        }
        string absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, primary.Root));
        AuthorizedWorkspace grant;
        if (AuthorizedWorkspace.Within(absolute, primary.Root)) grant = primary;
        else if (home != null && AuthorizedWorkspace.Within(absolute, home.Root)) grant = home;
        else if (folders.Values.FirstOrDefault(p => p.Length > 3 && AuthorizedWorkspace.Within(absolute, p)) is { } known)
            grant = AuthorizedWorkspace.Open(known, true);
        else throw new RejectedRequest("The path is outside the user profile and active workspace.");
        string relative = Path.GetRelativePath(grant.Root, absolute);
        if (relative.Split('\\').Any(AuthorizedWorkspace.IsReferenceDirectory))
            throw new RejectedRequest("Owner reference folders are excluded.");
        return (grant, relative, grant.Resolve(relative, rootAllowed));
    }
}

internal abstract class DeveloperTool(ToolSchema schema, DeveloperPaths paths, Func<string, bool> sensitive) : ITool
{
    protected readonly DeveloperPaths Paths = paths;
    protected bool Sensitive(string value) => sensitive(value) || EntryContent.LooksSecret(value);
    public ToolSchema Schema => schema;
    public Risk Risk { get; protected set; } = Risk.Sensitive;
    protected ActionDetails? Accepted;
    protected JsonElement Args;

    internal static ToolSchema Declare(string name, string description, string fields, bool repeat = true)
    {
        string[] keys = fields.Split(' ');
        var parameters = new
        {
            type = "object",
            properties = keys.ToDictionary(k => k.TrimEnd('?'), k => new
            {
                type = k.TrimEnd('?') switch
                {
                    "startLine" or "endLine" or "timeoutSeconds" => "integer",
                    "recursive" or "regex" or "elevated" => "boolean",
                    _ => "string"
                }
            }),
            required = keys.Where(k => !k.EndsWith('?')).ToArray(), additionalProperties = false
        };
        return new(name, name.Replace('.', '_'), description, JsonSerializer.Serialize(parameters),
            FeedbackBytes: 24576, AllowRepeatedExecution: repeat);
    }

    public ActionDetails Validate(string arguments) => Validate(arguments, default);
    public ActionDetails Validate(string arguments, CancellationToken token)
    {
        Accepted = null;
        token.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(arguments) > FileCreationSchema.MaxArgumentsBytes || Sensitive(arguments))
            throw new RejectedRequest("Tool input is too large or contains protected data.");
        using var contract = JsonDocument.Parse(Schema.ParametersJson);
        var properties = contract.RootElement.GetProperty("properties");
        using var doc = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        Args = doc.RootElement.Clone();
        if (Args.ValueKind != JsonValueKind.Object ||
            contract.RootElement.GetProperty("required").EnumerateArray().Any(k => !Args.TryGetProperty(k.GetString()!, out _)))
            throw new RejectedRequest("Required tool arguments are missing.");
        foreach (var item in Args.EnumerateObject())
        {
            if (!properties.TryGetProperty(item.Name, out var field) || !(field.GetProperty("type").GetString() switch
            {
                "integer" => item.Value.ValueKind == JsonValueKind.Number && item.Value.TryGetInt32(out _),
                "boolean" => item.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                _ => item.Value.ValueKind == JsonValueKind.String && !Sensitive(item.Value.GetString()!)
            })) throw new RejectedRequest("Unexpected argument or invalid data type.");
        }
        return Accepted = Prepare(token);
    }
    protected string Text(string name, string fallback = "") => Args.TryGetProperty(name, out var v) ? v.GetString()! : fallback;
    protected int Number(string name, int fallback) => Args.TryGetProperty(name, out var v) ? v.GetInt32() : fallback;
    protected bool Flag(string name) => Args.TryGetProperty(name, out var v) && v.GetBoolean();
    protected abstract ActionDetails Prepare(CancellationToken token);
    protected abstract Task<ToolResult> RunAsync(ActionExecutionContext context);

    public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        if (details != Accepted || details.ResourceScope != Paths.Scope)
            throw new RejectedRequest("The reviewed operation changed.");
        Accepted = null;
        context.Cancellation.ThrowIfCancellationRequested();
        try { return await RunAsync(context).ConfigureAwait(false); }
        catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested)
        {
            return new(ExecutionStatus.Cancelled, "Operation cancelled. Check for partial changes.", Failure: FailureKind.Cancelled);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return new(ExecutionStatus.ExecutionFailed, "Windows could not complete the operation. Check the path, permissions and any partial changes.",
                Failure: FailureKind.Execution, ModelData: JsonSerializer.Serialize(new { error = e.GetType().Name, code = e.HResult }));
        }
    }
}
