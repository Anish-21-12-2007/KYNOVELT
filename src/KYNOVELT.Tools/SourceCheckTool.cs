using System.Text;
using System.Text.Json;
using System.Xml;
using KYNOVELT.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace KYNOVELT.Tools;

internal sealed record SourceIssue(string Code, long Line, long Position, string Hint);

internal sealed record SourceSyntaxReport(string Format, string PositionUnit, SourceIssue[] Issues, bool MoreIssues)
{
    public bool SyntaxValid => Issues.Length == 0;
}

internal static class SourceDiagnostics
{
    internal static void RequireSupported(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".cs" or ".json" or ".csproj" or ".props" or ".targets"))
            throw new RejectedRequest("Choose C# source, JSON, or an MSBuild XML file.");
    }

    internal static SourceSyntaxReport Inspect(ProjectEditorDocument document, CancellationToken token)
    {
        RequireSupported(document.RelativePath);
        if (document.Bytes > 64 * 1024) throw new RejectedRequest("Source syntax checks accept at most 64 KiB per file.");
        token.ThrowIfCancellationRequested();
        string extension = Path.GetExtension(document.RelativePath).ToLowerInvariant();
        if (extension == ".cs")
        {
            var tree = CSharpSyntaxTree.ParseText(document.Text,
                new CSharpParseOptions(LanguageVersion.CSharp14, DocumentationMode.None, SourceCodeKind.Regular), cancellationToken: token);
            var errors = tree.GetDiagnostics(token).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Take(9).ToArray();
            return new("C# 14", "UTF-16 column", errors.Take(8).Select(diagnostic =>
            {
                var point = diagnostic.Location.GetLineSpan().StartLinePosition;
                string hint = diagnostic.Id switch
                {
                    "CS1002" => "Expected semicolon", "CS1513" => "Expected closing brace", "CS1026" => "Expected closing parenthesis",
                    "CS1001" => "Expected identifier", "CS1010" => "Newline in constant", _ => "Inspect the indicated syntax"
                };
                return new SourceIssue(diagnostic.Id, point.Line + 1, point.Character + 1, hint);
            }).ToArray(), errors.Length > 8);
        }
        if (extension == ".json")
        {
            try
            {
                using var json = JsonDocument.Parse(document.Text, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
                return new("JSON", "UTF-8 byte", [], false);
            }
            catch (JsonException error)
            {
                return new("JSON", "UTF-8 byte", [new("JSON001", 1 + (error.LineNumber ?? 0), 1 + (error.BytePositionInLine ?? 0),
                    "Check JSON syntax, unique member names and nesting depth")], false);
            }
        }
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 };
        try
        {
            using var reader = XmlReader.Create(new StringReader(document.Text), settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "Project")
                return new("MSBuild XML", "column", [new("XML002", 1, 1, "Expected a Project root element")], false);
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.Depth > 64)
                {
                    var info = (IXmlLineInfo)reader;
                    return new("MSBuild XML", "column", [new("XML003", info.LineNumber, info.LinePosition, "XML nesting exceeds 64 levels")], false);
                }
            }
            return new("MSBuild XML", "column", [], false);
        }
        catch (XmlException error)
        {
            return new("MSBuild XML", "column", [new("XML001", error.LineNumber, error.LinePosition, "Check XML syntax; DTDs are not supported")], false);
        }
    }
}

internal sealed record SourceCheckEvidence(string Path, string Digest, bool SyntaxValid)
    : VerificationEvidence(SyntaxValid ? "Reopened the reviewed source; syntax passed (not a build or test)" :
        "Reopened the reviewed source; parser found errors", Path);

internal sealed class SourceCheckTool(AuthorizedWorkspace workspace, string destination, Func<string, bool> containsSecret,
    bool allowRoutineFullAccess = false) : ITool
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    public static ToolSchema Definition { get; } = new("project.check_source", "project_check_source",
        "Locate syntax errors in a saved .cs (C# 14), .json or MSBuild XML file up to 64 KiB. Returns reviewed physical line/position and diagnostic codes, not source. Inspect, repair, then recheck. Does not build, execute, resolve dependencies or run tests.",
        """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""",
        FeedbackBytes: 2048, AllowRepeatedExecution: true);
    public ToolSchema Schema => Definition;
    public Risk Risk => allowRoutineFullAccess ? Risk.Sensitive : Risk.HighImpact;

    public ActionDetails Validate(string arguments) => Validate(arguments, CancellationToken.None);

    public ActionDetails Validate(string arguments, CancellationToken token)
    {
        if (Encoding.UTF8.GetByteCount(arguments) > 1200 || containsSecret(arguments)) throw new RejectedRequest("Invalid source check request.");
        using var input = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        if (input.RootElement.ValueKind != JsonValueKind.Object || input.RootElement.EnumerateObject().Count() != 1 ||
            !input.RootElement.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String)
            throw new RejectedRequest("Provide one relative source path.");
        var (document, report) = Read(path.GetString()!, token);
        string payload = Snapshot(document, report);
        return new(workspace.Root, document.Path, payload,
            $"Share these exact syntax diagnostics with {destination}. No source text, build, or execution.\n\n{JsonSerializer.Serialize(report, Wire)}");
    }

    public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        if (details.ResourceScope != workspace.Root) throw new RejectedRequest("Source scope changed.");
        var (document, report) = Read(Path.GetRelativePath(workspace.Root, details.Target), context.Cancellation);
        if (document.Path != details.Target || Snapshot(document, report) != details.Payload)
            throw new RejectedRequest("Source changed after review. Request a fresh check.");
        var evidence = new SourceCheckEvidence(document.Path, document.Sha256, report.SyntaxValid);
        return Task.FromResult(new ToolResult(ExecutionStatus.Verified, evidence.Method, evidence, ModelData: JsonSerializer.Serialize(report, Wire)));
    }

    private (ProjectEditorDocument, SourceSyntaxReport) Read(string relative, CancellationToken token)
    {
        SourceDiagnostics.RequireSupported(relative);
        var document = ProjectEditor.Open(workspace, relative, containsSecret, token);
        return (document, SourceDiagnostics.Inspect(document, token));
    }

    private string Snapshot(ProjectEditorDocument document, SourceSyntaxReport report) =>
        JsonSerializer.Serialize(new { destination, document.ParentIdentity, document.Entry.Identity, document.Sha256, report }, Wire);
}
