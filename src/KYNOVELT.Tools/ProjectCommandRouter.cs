using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public static class ProjectCommandRouter
{
    public const string Help = "Commands: overview | search <literal text> | git-status | git-diff [path] | git-diff-staged [path] | validate <path>";

    public static ProjectCommand Parse(string input, Func<string, bool>? knownCredential = null)
    {
        if (input.Length > 300 || input.Any(char.IsControl) || EntryContent.LooksSecret(input) || knownCredential?.Invoke(input) == true)
            throw new RejectedRequest("Command exceeds the input limit, contains a control character, or appears to contain a credential.");
        string text = input.Trim();
        int separator = text.IndexOf(' ');
        string command = separator < 0 ? text : text[..separator];
        string? argument = separator < 0 ? null : text[(separator + 1)..].Trim();
        return command.ToLowerInvariant() switch
        {
            "overview" when argument == null => new(ProjectCommandKind.Overview),
            "search" when argument is { Length: > 0 and <= 256 } => new(ProjectCommandKind.Search, argument),
            "git-status" when argument == null => new(ProjectCommandKind.GitStatus),
            "git-diff" => new(ProjectCommandKind.GitDiff, argument),
            "git-diff-staged" => new(ProjectCommandKind.GitDiffStaged, argument),
            "validate" when !string.IsNullOrEmpty(argument) => new(ProjectCommandKind.ValidateManifest, argument),
            _ => throw new RejectedRequest(Help)
        };
    }

    public static string Label(ProjectCommandKind kind) => kind switch
    {
        ProjectCommandKind.Overview => "overview",
        ProjectCommandKind.Search => "search",
        ProjectCommandKind.GitStatus => "git-status",
        ProjectCommandKind.GitDiff => "git-diff",
        ProjectCommandKind.GitDiffStaged => "git-diff-staged",
        ProjectCommandKind.ValidateManifest => "validate",
        _ => throw new RejectedRequest("Unsupported typed project operation.")
    };

    public static (ToolRequest Call, RegisteredTools Tools) Prepare(ProjectCommand command, AuthorizedWorkspace scope,
        ProcessSessionRegistry processes, CommandCatalog commands, Func<string, bool> knownCredential)
    {
        string? argument = command.Argument;
        var canonical = Parse(Label(command.Kind) + (argument == null ? "" : " " + argument), knownCredential);
        if (canonical != command) throw new RejectedRequest("Invalid typed project operation.");
        ProjectIndexer.ResolveProjectPath(scope, ".", allowRoot: true);
        if (command.Kind == ProjectCommandKind.ValidateManifest)
        {
            ProjectIndexer.ResolveProjectPath(scope, argument!);
            return Restrict(Call("file.validate_manifest", new { path = argument }),
                FilesystemTool.Register(scope, knownCredential: knownCredential, includeManifestValidation: true));
        }

        var tools = ProjectTool.RegisterLocalInspection(scope, processes, commands, knownCredential);
        return Restrict(command.Kind switch
        {
            ProjectCommandKind.Overview => Call("project.overview", new { }),
            ProjectCommandKind.Search => Call("project.search_text", new { query = argument }),
            ProjectCommandKind.GitStatus => Call("project.git_status", new { }),
            ProjectCommandKind.GitDiff or ProjectCommandKind.GitDiffStaged => argument == null
                ? Call("project.git_diff", new { staged = command.Kind == ProjectCommandKind.GitDiffStaged })
                : Call("project.git_diff", new { path = argument, staged = command.Kind == ProjectCommandKind.GitDiffStaged }),
            _ => throw new RejectedRequest("Unsupported typed project operation.")
        }, tools);
    }

    private static ToolRequest Call(string name, object arguments) => new("project-cli", name, JsonSerializer.Serialize(arguments));

    private static (ToolRequest Call, RegisteredTools Tools) Restrict(ToolRequest call, RegisteredTools tools)
    {
        var schema = tools.Declarations.Single(declaration => declaration.Name == call.Name);
        return (call, new RegisteredTools((schema, () => tools.Resolve(call.Name))));
    }
}
