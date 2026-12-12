using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public interface IObjectiveControlObserver
{
    string Describe(string reference);
    RequirementState Check(string reference, string expected, CancellationToken token);
}

public interface IDesktopObjectiveObserver
{
    string DescribeCheck(string kind, string reference);
    RequirementState CheckDesktop(string kind, string reference, string? expected, string? observation,
        Guid task, CancellationToken token);
}

public sealed class DesktopObjectiveVerifier(string scope, string objective, IDesktopObjectiveObserver observer,
    Func<string, bool> sensitive, bool allowRoutineFullAccess = false) : ITool
{
    public static ToolSchema Definition { get; } = new("desktop.verify", "desktop_verify",
        "Independently check the whole requested desktop outcome. Include every sub-goal in order. " +
        "Use chromeProfile with the browser target and expected requested name for a selected Chrome profile. Supply observation only when you see the matching profile in the current approved image. Use windowOpen for a currently open window. Use windowOpened and windowClosed with the target from the original launch to verify past events, controlState with a fresh window_observe element and expected state (name=, contains=, text=), " +
        "or titleContains with a target, an expected title substring, and the matching fresh observation from window_observe, screen_observe or the approved monitor frame. " +
        "Use unsupported for a requirement Windows cannot read back. Never use your own written claim as evidence.",
        """{"type":"object","properties":{"checks":{"type":"array","items":{"type":"object","properties":{"kind":{"type":"string","enum":["windowOpen","windowOpened","windowClosed","chromeProfile","controlState","titleContains","unsupported"]},"reference":{"type":"string"},"expected":{"type":"string"},"observation":{"type":"string"}},"required":["kind","reference"],"additionalProperties":false}}},"required":["checks"],"additionalProperties":false}""",
        FeedbackBytes: 2048, AllowRepeatedExecution: true, RequiresExclusiveTurn: true);

    private sealed record Check(string Kind, string Reference, string? Expected, string? Observation, string Label);
    private ActionDetails? accepted;
    private Check[] checks = [];
    public ToolSchema Schema => Definition;
    public Risk Risk => allowRoutineFullAccess && checks.Length > 0 &&
        checks.All(c => c.Kind is "windowOpen" or "windowOpened" or "windowClosed" or "chromeProfile") ? Risk.Sensitive : Risk.HighImpact;

    public ActionDetails Validate(string arguments)
    {
        accepted = null;
        checks = [];
        if (arguments.Length > 10000 || sensitive(arguments))
            throw new RejectedRequest("Desktop completion checks exceed their limit or contain protected information.");
        using var json = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
            !root.TryGetProperty("checks", out var items) || items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() is < 1 or > 12)
            throw new RejectedRequest("Provide one to twelve desktop completion checks.");

        var reviewed = new List<Check>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                item.EnumerateObject().Any(p => p.Name is not ("kind" or "reference" or "expected" or "observation") ||
                    p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not { Length: > 0 and <= 240 } value ||
                    value.Any(char.IsControl) || sensitive(value)))
                throw new RejectedRequest("Invalid desktop completion check.");
            string? Get(string field) => item.TryGetProperty(field, out var value) ? value.GetString() : null;
            string? kind = Get("kind"), reference = Get("reference"), expected = Get("expected"), observation = Get("observation");
            if (reference is null || kind is not ("windowOpen" or "windowOpened" or "windowClosed" or "chromeProfile" or "controlState" or "titleContains" or "unsupported") ||
                (expected != null) != (kind is "controlState" or "titleContains" or "chromeProfile") ||
                (kind != "chromeProfile" && (observation != null) != (kind == "titleContains")) || observation != null && !Guid.TryParse(observation, out _))
                throw new RejectedRequest("The desktop completion check does not match its schema.");
            string label = kind == "unsupported" ? reference : observer.DescribeCheck(kind, reference);
            if (sensitive(label))
                throw new RejectedRequest("Desktop completion checks cannot reference protected text.");
            reviewed.Add(new(kind, reference, expected, observation, label));
        }
        checks = reviewed.Distinct().ToArray();
        string preview = $"Original request\n{objective}\n\nApprove only if the checks cover the whole request.\n" +
            string.Join("\n", checks.Select((check, index) =>
                $"{index + 1}. {check.Label}" + (check.Expected == null ? "" : $" · {check.Expected}")));
        return accepted = new(scope, "Desktop completion checks", JsonSerializer.Serialize(checks), preview);
    }

    public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        if (accepted != details || details.ResourceScope != scope)
            throw new RejectedRequest("The reviewed desktop checks changed.", FailureKind.ScopeOrPermission);
        accepted = null;
        var rows = new List<RequirementResult>(checks.Length);
        foreach (var check in checks)
        {
            context.Cancellation.ThrowIfCancellationRequested();
            // A later requested close supersedes a live-open check for the same task-local
            // target. Only a verified launch can satisfy the earlier step.
            bool historical = check.Kind == "windowOpen" &&
                checks.Skip(rows.Count + 1).Any(c => c.Kind == "windowClosed" && c.Reference == check.Reference);
            string kind = historical ? "windowOpened" : check.Kind;
            var state = kind == "unsupported" ? RequirementState.Unsupported :
                observer.CheckDesktop(kind, check.Reference, check.Expected, check.Observation, context.Identity.TaskId, context.Cancellation);
            rows.Add(new(kind, historical ? observer.DescribeCheck(kind, check.Reference) : check.Label, state));
        }
        return Task.FromResult(new ToolResult(ExecutionStatus.Verified, "Checked the requested desktop outcome.",
            new ObjectiveEvidence(details.Target, rows.AsReadOnly()),
            ModelData: JsonSerializer.Serialize(rows.Select((row, index) => new { index = index + 1, outcome = row.State.ToString() }))));
    }
}

public sealed partial class FilesystemTool
{
    // Shares handle-relative path resolution, content bounds and ZIP parsing with the action tools.
    // This verifier reports only the results of authorized comparisons.
    public sealed class ObjectiveVerifier : ITool
    {
        private const int MaxBaselineFiles = 512;
        private const int MaxBaselineEntries = 1536;
        private const long MaxBaselineTotalBytes = 16 * 1024 * 1024;

        private readonly AuthorizedWorkspace workspace;
        private readonly string objective;
        private readonly Func<string, bool> containsSecret;
        private readonly IObjectiveControlObserver? controls;
        private readonly Dictionary<string, (long Length, string Sha256)> baselineFiles;
        private readonly HashSet<string> baselineDirectories;
        private readonly bool baselineComplete;
        private string? acceptedChecks;
        private readonly bool allowRoutineFullAccess;
        private sealed record Check(string Kind, string Path, string? Expected, string? Source, string? ControlLabel, string? Pointer);

        public ObjectiveVerifier(AuthorizedWorkspace workspace, string objective, Func<string, bool> containsSecret,
            IObjectiveControlObserver? controls = null, bool allowRoutineFullAccess = false)
        {
            this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
            this.objective = objective ?? "";
            this.containsSecret = containsSecret ?? (_ => false);
            this.controls = controls;
            this.allowRoutineFullAccess = allowRoutineFullAccess;
            // A named user folder is not a project. Never walk or hash its contents at startup.
            if (workspace.UserFolder != null || workspace.IsProfileRoot)
            {
                baselineFiles = [];
                baselineDirectories = [];
                baselineComplete = false;
                Schema = Definition with
                {
                    Description = "Check a requested directory or exact text file under the user-selected folder. Use relative paths.",
                    ParametersJson = """{"type":"object","properties":{"checks":{"type":"array","items":{"type":"object","properties":{"kind":{"type":"string","enum":["directory","text","unsupported"]},"path":{"type":"string"},"expected":{"type":"string"}},"required":["kind","path"],"additionalProperties":false}}},"required":["checks"],"additionalProperties":false}"""
                };
                return;
            }
            (baselineFiles, baselineDirectories, baselineComplete) = CaptureBaseline(workspace);

            Schema = controls == null ? Definition : Definition with
            {
                Description = Definition.Description + " For a window control, use controlState with path equal to a fresh window.observe element reference and expected equal to the desired state (or text=<exact>, contains=<substring>, name=<exact>).",
                ParametersJson = Definition.ParametersJson.Replace("\"websiteReferences\",\"unsupported\"", "\"websiteReferences\",\"controlState\",\"unsupported\"", StringComparison.Ordinal)
            };
        }

        public static ToolSchema Definition { get; } = new("objective.verify", "objective_verify",
            "Check the ENTIRE user request at the end of work. List every required outcome and constraint. " +
            "Use directory for an existing folder, text for exact UTF-8 contents, zipMatches for a ZIP matching its source folder, " +
            "preservation to check the pre-task file bytes and entry paths under a file or directory (use '.' for the workspace). " +
            "New entries are allowed. Generated and protected entries are excluded. " +
            "jsonValue with pointer (JSON Pointer, empty for root) and expected (a JSON-encoded value) to compare structured data, " +
            "sourceSyntax for C# 14, JSON or MSBuild XML syntax (not a build or test), websiteReferences for the local references reachable from a static HTML entry, " +
            "and unsupported for anything this verifier cannot establish (including rendering or tests). " +
            "For unsupported use path for a brief description. The user reviews completeness. Do not omit a requirement.",
            """{"type":"object","properties":{"checks":{"type":"array","items":{"type":"object","properties":{"kind":{"type":"string","enum":["directory","text","jsonValue","zipMatches","preservation","sourceSyntax","websiteReferences","unsupported"]},"path":{"type":"string"},"expected":{"type":"string"},"source":{"type":"string"},"pointer":{"type":"string"}},"required":["kind","path"],"additionalProperties":false}}},"required":["checks"],"additionalProperties":false}""",
            FeedbackBytes: 2048, AllowRepeatedExecution: true);

        public ToolSchema Schema { get; }
        public Risk Risk { get; private set; } = Risk.HighImpact;

        public ActionDetails Validate(string arguments)
        {
            if (Encoding.UTF8.GetByteCount(arguments) > 12000 || containsSecret(arguments))
                throw new RejectedRequest("Objective checks exceed the review limit or contain sensitive data.");
            using var json = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.EnumerateObject().Count() != 1 ||
                !json.RootElement.TryGetProperty("checks", out var items) || items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() is < 1 or > 12) throw new RejectedRequest("Provide one to twelve completion checks.");
            var checks = new List<Check>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    item.EnumerateObject().Any(p => p.Name is not ("kind" or "path" or "expected" or "source" or "pointer") ||
                        p.Value.ValueKind != JsonValueKind.String || containsSecret(p.Value.GetString()!)))
                    throw new RejectedRequest("Invalid objective check fields.");
                string? Field(string field) => item.TryGetProperty(field, out var v) ? v.GetString() : null;
                string? kind = Field("kind"), path = Field("path"), expected = Field("expected"), source = Field("source");
                string? pointer = Field("pointer");
                if ((workspace.UserFolder != null || workspace.IsProfileRoot) && kind is not ("directory" or "text" or "unsupported"))
                    throw new RejectedRequest("Only directory and text checks are available for this folder.");
                if (kind is not ("directory" or "text" or "jsonValue" or "zipMatches" or "preservation" or "sourceSyntax" or "websiteReferences" or "unsupported" or "controlState") ||
                    kind == "controlState" && controls == null ||
                    string.IsNullOrWhiteSpace(path) || path.Length > 240 || path.Any(char.IsControl) ||
                    (kind is "text" or "jsonValue" or "controlState") != (expected != null && kind is not "preservation") ||
                    (kind == "jsonValue") != (pointer != null) ||
                    (kind == "zipMatches") != (source != null) ||
                    (kind == "preservation" && source != null))
                    throw new RejectedRequest("The completion check does not match its schema.");
                if (kind == "preservation" && expected != null &&
                    (expected.Length != 64 || !expected.All(Uri.IsHexDigit)))
                    throw new RejectedRequest("Preservation expected hash must be a 64-character SHA-256 hex digest.");

                string? controlLabel = kind == "controlState" ? controls!.Describe(path) : null;
                if (kind == "sourceSyntax") SourceDiagnostics.RequireSupported(path);
                if (kind == "jsonValue") JsonValueCheck.Validate(path, pointer, expected);
                if (kind == "websiteReferences") ProjectWebsite.ResolveEntry(workspace, path, containsSecret);
                else if (kind == "preservation") workspace.Resolve(path, allowRoot: true);
                else if (controlLabel == null && kind != "unsupported") workspace.Resolve(path);
                if (source != null) { workspace.Resolve(source); RequireZipPath(path); }
                checks.Add(new(kind, path, expected, source, controlLabel, pointer));
            }
            string payload = JsonSerializer.Serialize(checks);
            if (acceptedChecks != null && acceptedChecks != payload)
                throw new RejectedRequest("The reviewed requirements are fixed for this objective.");
            Risk = allowRoutineFullAccess && !checks.Any(check => check.Kind == "unsupported") ? Risk.Sensitive : Risk.HighImpact;
            string preview = $"Original request\n{objective}\n\nWorkspace\n{workspace.Root}\n\n" +
                "Approve only if these checks cover the entire requested outcome and constraints. " +
                "Their pass/fail results will return to the selected model.\n" +
                (checks.Any(v => v.Kind == "preservation")
                    ? "Preservation compares eligible pre-task paths and file bytes. It allows new entries and excludes generated and protected paths.\n"
                    : "") +
                string.Join("\n", checks.Select((v, i) => $"{i + 1}. {v.Kind}: {JsonSerializer.Serialize(v.ControlLabel ?? v.Path)}" +
                    (v.Pointer == null ? "" : $" at JSON Pointer {JsonSerializer.Serialize(v.Pointer)}") +
                    (v.Expected == null ? "" : $" equals {JsonSerializer.Serialize(v.Expected)}") +
                    (v.Source == null ? "" : $" matches source {JsonSerializer.Serialize(v.Source)}")));
            return new(workspace.Root, workspace.Root, payload, preview);
        }

        public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            if (details.Target != workspace.Root || details.ResourceScope != workspace.Root)
                throw new RejectedRequest("Verification scope changed.");
            acceptedChecks ??= details.Payload;
            if (acceptedChecks != details.Payload) throw new RejectedRequest("Completion criteria changed.");
            var checks = JsonSerializer.Deserialize<Check[]>(details.Payload)!;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.Cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var rows = new List<RequirementResult>();
            foreach (var check in checks)
            {
                deadline.Token.ThrowIfCancellationRequested();
                RequirementState state;
                try { state = Observe(check, deadline.Token); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or RejectedRequest or InvalidDataException)
                { state = RequirementState.Unverifiable; }
                rows.Add(new(check.Kind, check.ControlLabel ?? (check.Pointer == null ? check.Path : $"{check.Path}#{check.Pointer}"), state));
            }
            var proof = new ObjectiveEvidence(workspace.Root, rows.AsReadOnly());
            return Task.FromResult(new ToolResult(ExecutionStatus.Verified, "Completion checks independently evaluated.", proof,
                ModelData: JsonSerializer.Serialize(rows.Select((r, i) => new { index = i + 1, outcome = r.State.ToString() }))));
        }

        private RequirementState Observe(Check check, CancellationToken token)
        {
            if (check.Kind == "controlState") return controls!.Check(check.Path, check.Expected!, token);
            if (check.Kind == "unsupported") return RequirementState.Unsupported;
            if (check.Kind == "jsonValue")
                return JsonValueCheck.Observe(ProjectEditor.Open(workspace, check.Path, containsSecret, token).Text, check.Pointer!, check.Expected!);
            if (check.Kind == "sourceSyntax")
                return SourceDiagnostics.Inspect(ProjectEditor.Open(workspace, check.Path, containsSecret, token), token).SyntaxValid
                    ? RequirementState.Verified : RequirementState.Failed;
            if (check.Kind == "websiteReferences")
                return ProjectWebsite.Check(workspace, check.Path, containsSecret, token).Ready
                    ? RequirementState.Verified : RequirementState.Failed;
            if (check.Kind == "preservation")
                return ObservePreservation(check.Path, check.Expected, token);

            using var lease = new EntryLease();
            string path = workspace.Resolve(check.Path);
            var parent = workspace.Parent(lease, path);
            bool directory = check.Kind == "directory";
            using var handle = Open(parent, path, directory, WindowsEntries.Read, FileShare.Read);
            EntryLease.Check(handle, path, directory);
            WindowsEntries.RequireDefaultStream(handle, directory);
            if (directory) return RequirementState.Verified;
            var bytes = EntryContent.Read(handle, EntryContent.MaxFile, token);
            if (check.Kind == "text")
                return bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(check.Expected!)) ? RequirementState.Verified : RequirementState.Failed;
            string source = workspace.Resolve(check.Source!);
            var sourceParent = workspace.Parent(lease, source);
            using var sourceHandle = Open(sourceParent, source, true, WindowsEntries.Read, FileShare.Read);
            EntryLease.Check(sourceHandle, source, true);
            return ReadZip(bytes, token).Hash == Snapshot(sourceHandle, source, true, token).Hash ?
                RequirementState.Verified : RequirementState.Failed;
        }

        private RequirementState ObservePreservation(string rawPath, string? expectedSha256, CancellationToken token)
        {
            string resolved = workspace.Resolve(rawPath, allowRoot: true);
            string relative = NormalizeRelative(Path.GetRelativePath(workspace.Root, resolved));
            if (baselineFiles.TryGetValue(relative, out var saved))
            {
                if (expectedSha256 != null && !saved.Sha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                    return RequirementState.Failed;
                return MatchesBaseline(resolved, saved, token) ? RequirementState.Verified : RequirementState.Failed;
            }

            if (!baselineDirectories.Contains(relative))
                return baselineComplete ? RequirementState.Failed : RequirementState.Unverifiable;
            if (expectedSha256 != null) return RequirementState.Failed;

            string prefix = relative == "." ? "" : relative + "/";
            foreach (string directory in baselineDirectories)
            {
                token.ThrowIfCancellationRequested();
                if (!directory.Equals(relative, StringComparison.OrdinalIgnoreCase) &&
                    !directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string path = workspace.Resolve(directory, allowRoot: true);
                if (!Directory.Exists(path)) return RequirementState.Failed;
                using var lease = new EntryLease();
                if (directory == ".") workspace.Pin(lease);
                else
                {
                    using var handle = Open(workspace.Parent(lease, path), path, true, WindowsEntries.Read, FileShare.Read);
                    EntryLease.Check(handle, path, true);
                }
            }

            foreach (var (path, expected) in baselineFiles)
            {
                token.ThrowIfCancellationRequested();
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    !MatchesBaseline(workspace.Resolve(path), expected, token))
                    return RequirementState.Failed;
            }
            return baselineComplete ? RequirementState.Verified : RequirementState.Unverifiable;
        }

        private bool MatchesBaseline(string resolvedPath, (long Length, string Sha256) expected, CancellationToken token)
        {
            if (!File.Exists(resolvedPath)) return false;
            using var lease = new EntryLease();
            var parent = workspace.Parent(lease, resolvedPath);
            using var handle = Open(parent, resolvedPath, false, WindowsEntries.Read, FileShare.Read);
            EntryLease.Check(handle, resolvedPath, false);
            WindowsEntries.RequireDefaultStream(handle, false);
            var bytes = EntryContent.Read(handle, EntryContent.MaxFile, token);
            return bytes.Length == expected.Length && Convert.ToHexString(SHA256.HashData(bytes)) == expected.Sha256;
        }

        private static (Dictionary<string, (long Length, string Sha256)> Files, HashSet<string> Directories, bool Complete)
            CaptureBaseline(AuthorizedWorkspace workspace)
        {
            var files = new Dictionary<string, (long Length, string Sha256)>(StringComparer.OrdinalIgnoreCase);
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long remainingBytes = MaxBaselineTotalBytes;
            int entries = 0;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                using var lease = new EntryLease();
                Visit(workspace.Pin(lease), workspace.Root, ".");
                return (files, directories, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RejectedRequest or OperationCanceledException)
            {
                return (files, directories, false);
            }

            void Visit(Microsoft.Win32.SafeHandles.SafeFileHandle folder, string container, string relative)
            {
                WindowsEntries.RequireDefaultStream(folder, directory: true);
                directories.Add(relative);
                foreach (string entry in Directory.EnumerateFileSystemEntries(container))
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (++entries > MaxBaselineEntries) throw new RejectedRequest("The preservation baseline exceeds its entry limit.");
                    string leaf = Path.GetFileName(entry);
                    string rel = NormalizeRelative(Path.GetRelativePath(workspace.Root, entry));
                    if (ProjectIndexer.IsResearchPath(rel) || ProjectIndexer.DefaultExcludedDirectories.Contains(leaf)) continue;
                    try { AuthorizedWorkspace.CheckProtectedName(leaf); }
                    catch (RejectedRequest) { continue; }
                    workspace.Resolve(rel);
                    using var handle = WindowsEntries.Open(folder, leaf, WindowsEntries.Read, null, share: FileShare.Read)!;
                    var info = EntryLease.Check(handle, entry);
                    if (info.Directory)
                    {
                        Visit(handle, entry, rel);
                        continue;
                    }
                    if (files.Count >= MaxBaselineFiles) throw new RejectedRequest("The preservation baseline exceeds its file limit.");
                    WindowsEntries.RequireDefaultStream(handle, directory: false);
                    var bytes = EntryContent.Read(handle, (int)Math.Min(remainingBytes, EntryContent.MaxFile), deadline.Token);
                    remainingBytes -= bytes.Length;
                    files[rel] = (bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
                }
            }
        }

        private static string NormalizeRelative(string relative) => relative.Replace('\\', '/');
    }
}
