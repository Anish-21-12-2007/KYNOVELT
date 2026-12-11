using System.Text;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

/// <summary>
/// Exposes bounded coding-workspace tools (<c>project.overview</c>, <c>project.search_text</c>,
/// <c>project.git_status</c>, <c>project.git_diff</c>, <c>project.patch</c>) routed strictly through
/// <see cref="AuthorizedWorkspace"/>, <see cref="ProjectGitService"/>, and <see cref="FilesystemTool"/>'s
/// journaled no-overwrite edit path.
/// </summary>
public sealed class ProjectTool : ITool
{
    private readonly AuthorizedWorkspace scope;
    private readonly RecoveryJournal? journal;
    private readonly ProcessSessionRegistry registry;
    private readonly CommandCatalog commands;
    private readonly Spec spec;
    private readonly string? approvedReadDestination;
    private readonly bool localInspection;
    private readonly Func<string, bool> knownCredential;
    private readonly ProjectGitService gitService;

    private ProjectTool(
        AuthorizedWorkspace scope,
        RecoveryJournal? journal,
        ProcessSessionRegistry registry,
        CommandCatalog commands,
        Spec spec,
        string? approvedReadDestination,
        Func<string, bool> knownCredential,
        bool localInspection)
    {
        this.scope = scope;
        this.journal = journal;
        this.registry = registry;
        this.commands = commands;
        this.spec = spec;
        this.approvedReadDestination = approvedReadDestination;
        this.knownCredential = knownCredential;
        this.localInspection = localInspection;
        gitService = new ProjectGitService(commands, knownCredential);
    }

    public ToolSchema Schema => spec.Schema;
    public Risk Risk => spec.Risk;

    public static RegisteredTools Register(
        AuthorizedWorkspace scope,
        RecoveryJournal? journal,
        ProcessSessionRegistry registry,
        CommandCatalog commands,
        string? approvedReadDestination = null,
        Func<string, bool>? knownCredential = null, bool allowRoutineContentSharing = false) =>
        RegisterCore(scope, journal, registry, commands, approvedReadDestination, knownCredential,
            localInspection: false, allowRoutineContentSharing);

    internal static RegisteredTools RegisterLocalInspection(AuthorizedWorkspace scope, ProcessSessionRegistry registry,
        CommandCatalog commands, Func<string, bool> knownCredential) =>
        RegisterCore(scope, null, registry, commands, null, knownCredential, localInspection: true);

    private static RegisteredTools RegisterCore(AuthorizedWorkspace scope, RecoveryJournal? journal,
        ProcessSessionRegistry registry, CommandCatalog commands, string? approvedReadDestination,
        Func<string, bool>? knownCredential, bool localInspection, bool allowRoutineContentSharing = false)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(commands);

        if (journal != null && (AuthorizedWorkspace.Within(journal.Root, scope.Root) ||
                                AuthorizedWorkspace.Within(scope.Root, journal.Root)))
        {
            throw new ArgumentException("Recovery storage and the model workspace must be disjoint.", nameof(journal));
        }

        var credentialFilter = knownCredential ?? (_ => false);
        return new RegisteredTools(
            Specs.Where(s =>
                    (!s.RequiresWrite || (scope.Writable && journal != null)) &&
                    (!s.RequiresDestination || localInspection || approvedReadDestination != null))
                .Select(s => (s.Schema, (Func<ITool>)(() => new ProjectTool(
                    scope, journal, registry, commands,
                    allowRoutineContentSharing && s.RequiresDestination ? s with { Risk = Risk.Sensitive } : s,
                    approvedReadDestination, credentialFilter, localInspection))))
                .ToArray());
    }

    private sealed record Parameter(string Name, string Type = "string", bool Required = true);
    private sealed record Spec(ToolSchema Schema, Risk Risk, bool RequiresWrite, bool RequiresDestination, Parameter[] Parameters);

    private static Spec Declare(
        string name,
        string description,
        Risk risk,
        bool requiresWrite,
        bool requiresDestination,
        bool allowRepeated,
        int feedbackBytes,
        params Parameter[] parameters)
    {
        string parametersJson = JsonSerializer.Serialize(new
        {
            type = "object",
            properties = parameters.ToDictionary(x => x.Name, x => new { type = x.Type }),
            required = parameters.Where(x => x.Required).Select(x => x.Name),
            additionalProperties = false
        });

        return new Spec(
            new ToolSchema(name, name.Replace('.', '_'), description, parametersJson, "native-functions", feedbackBytes, allowRepeated),
            risk,
            requiresWrite,
            requiresDestination,
            parameters);
    }

    private static readonly Spec[] Specs =
    [
        Declare(
            "project.overview",
            "Detect project language/framework markers, bounded indexed file count, and build/test containment policy.",
            Risk.Routine,
            requiresWrite: false,
            requiresDestination: false,
            allowRepeated: true,
            feedbackBytes: 4096),

        Declare(
            "project.search_text",
            "Search bounded workspace text files and share scrubbed line matches with the approved destination.",
            Risk.HighImpact,
            requiresWrite: false,
            requiresDestination: true,
            allowRepeated: true,
            feedbackBytes: 16 * 1024,
            new("query"),
            new("path", Required: false),
            new("extension", Required: false),
            new("limit", "integer", Required: false)),

        Declare(
            "project.git_status",
            "Inspect local Git branch, changed paths, and recent commit summaries using hardened read-only Git execution.",
            Risk.Routine,
            requiresWrite: false,
            requiresDestination: false,
            allowRepeated: true,
            feedbackBytes: 4096),

        Declare(
            "project.git_diff",
            "Inspect a bounded, scrubbed local Git diff and share it with the approved destination.",
            Risk.HighImpact,
            requiresWrite: false,
            requiresDestination: true,
            allowRepeated: true,
            feedbackBytes: 16 * 1024,
            new("path", Required: false),
            new("staged", "boolean", Required: false)),

        Declare(
            "project.patch",
            "Apply a reviewed bounded line-range or unique oldText patch to an authorized text file via journaled no-overwrite replacement.",
            Risk.Sensitive,
            requiresWrite: true,
            requiresDestination: false,
            allowRepeated: false,
            feedbackBytes: 2048,
            new("path"),
            new("sha256"),
            new("replacement"),
            new("startLine", "integer", Required: false),
            new("endLine", "integer", Required: false),
            new("oldText", Required: false))
    ];

    private sealed record Plan(
        string ToolName,
        string Target,
        string? RelativePath = null,
        string? Query = null,
        string? Extension = null,
        int Limit = ProjectIndexer.DefaultSearchLimit,
        bool Staged = false,
        string? ParentIdentity = null,
        EntryInfo? Reviewed = null,
        string? ExpectedSha256 = null,
        int? StartLine = null,
        int? EndLine = null,
        string? OldText = null,
        string? Replacement = null,
        int LinesReplaced = 0);

    public ActionDetails Validate(string arguments) => Validate(arguments, CancellationToken.None);

    public ActionDetails Validate(string arguments, CancellationToken token)
    {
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

            bool validType = field.Type switch
            {
                "string" => property.Value.ValueKind == JsonValueKind.String,
                "integer" => property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out _),
                "boolean" => property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                _ => false
            };

            if (!validType)
                throw new RejectedRequest($"Argument '{property.Name}' has an invalid value type.");

            if (field.Type == "string" && knownCredential(property.Value.GetString()!))
                throw new RejectedRequest("A session credential is outside the project tool surface.");
        }

        foreach (var required in spec.Parameters.Where(p => p.Required))
        {
            if (!args.TryGetProperty(required.Name, out _))
                throw new RejectedRequest($"Required argument '{required.Name}' is missing.");
        }

        string? Text(string key) => args.TryGetProperty(key, out var v) ? v.GetString() : null;
        int? Number(string key) => args.TryGetProperty(key, out var v) ? v.GetInt32() : null;
        bool? Flag(string key) => args.TryGetProperty(key, out var v) ? v.GetBoolean() : null;

        return Schema.Name switch
        {
            "project.overview" => ValidateOverview(),
            "project.search_text" => ValidateSearchText(Text("query")!, Text("path") ?? ".", Text("extension"), Number("limit") ?? ProjectIndexer.DefaultSearchLimit),
            "project.git_status" => ValidateGitStatus(),
            "project.git_diff" => ValidateGitDiff(Text("path"), Flag("staged") ?? false),
            "project.patch" => ValidatePatch(Text("path")!, Text("sha256")!, Text("replacement")!, Number("startLine"), Number("endLine"), Text("oldText"), token),
            _ => throw new RejectedRequest("Unsupported project tool.")
        };
    }

    private ActionDetails ValidateOverview()
    {
        using var lease = new EntryLease();
        scope.Pin(lease);

        var plan = new Plan("project.overview", scope.Root);
        string preview =
            $"Workspace: {scope.Root}" +
            $"\nExpected operation: Deterministic local project detection and bounded index summary" +
            $"\nAccess: {(scope.Writable ? "Read/write" : "Read-only")}" +
            $"\nBuild/test policy: Disabled (no project scripts or build tools executed)";

        return new ActionDetails(scope.Root, plan.Target, JsonSerializer.Serialize(plan), preview);
    }

    private ActionDetails ValidateSearchText(string query, string relativePath, string? extension, int limit)
    {
        if (!localInspection && approvedReadDestination == null)
            throw new RejectedRequest("Sharing search results requires an explicit approved provider destination.");

        if (string.IsNullOrWhiteSpace(query) || query.Length > 256)
            throw new RejectedRequest("Search query must be between 1 and 256 characters.");

        if (EntryContent.LooksSecret(query) || knownCredential(query))
            throw new RejectedRequest("Search query appears to contain credentials.");

        if (limit < 1 || limit > ProjectIndexer.DefaultSearchLimit)
            throw new RejectedRequest($"Search limit must be between 1 and {ProjectIndexer.DefaultSearchLimit}.");

        if (extension != null && (extension.Trim().Length > 16 || extension.IndexOfAny(['\\', '/', ':', '*']) >= 0))
            throw new RejectedRequest("Search extension filter is invalid.");

        string resolved = ProjectIndexer.ResolveProjectPath(scope, string.IsNullOrWhiteSpace(relativePath) ? "." : relativePath, allowRoot: true);
        string normalizedRel = resolved.Equals(scope.Root, StringComparison.OrdinalIgnoreCase)
            ? "."
            : Path.GetRelativePath(scope.Root, resolved);

        using var lease = new EntryLease();
        if (normalizedRel == ".")
            scope.Pin(lease);
        else
            scope.Parent(lease, resolved);

        var plan = new Plan("project.search_text", resolved, normalizedRel, query, extension?.Trim(), limit);
        string preview =
            $"Target: {normalizedRel}" +
            $"\nExpected operation: Bounded local text search (up to {limit} scrubbed matches, max 16 MiB scanned)" +
            $"\nQuery: {query}" +
            (extension != null ? $"\nExtension filter: {extension.Trim()}" : "") +
            $"\nRecipient: {approvedReadDestination ?? "This local workspace only; nothing is sent to a model"}" +
            $"\nWorkspace: {scope.Root}";

        return new ActionDetails(scope.Root, plan.Target, JsonSerializer.Serialize(plan), preview);
    }

    private ActionDetails ValidateGitStatus()
    {
        using var lease = new EntryLease();
        scope.Pin(lease);

        var plan = new Plan("project.git_status", scope.Root);
        string preview =
            $"Workspace: {scope.Root}" +
            $"\nExpected operation: Hardened read-only Git status and recent commit inspection" +
            $"\nHardening: Strict -c overrides, sanitized environment, non-reparse root verification, Job Object containment";

        return new ActionDetails(scope.Root, plan.Target, JsonSerializer.Serialize(plan), preview);
    }

    private ActionDetails ValidateGitDiff(string? relativePath, bool staged)
    {
        if (!localInspection && approvedReadDestination == null)
            throw new RejectedRequest("Sharing Git diffs requires an explicit approved provider destination.");

        string target = scope.Root;
        string? normalizedRel = null;
        if (!string.IsNullOrWhiteSpace(relativePath) && relativePath.Trim() != ".")
        {
            target = ProjectIndexer.ResolveProjectPath(scope, relativePath.Trim());
            normalizedRel = Path.GetRelativePath(scope.Root, target);
            if (normalizedRel.Replace('\\', '/').Split('/').Any(s => s.StartsWith('-')))
                throw new RejectedRequest("Git diff path segments cannot begin with '-'.");
        }

        using var lease = new EntryLease();
        scope.Pin(lease);

        var plan = new Plan("project.git_diff", target, normalizedRel, Staged: staged);
        string preview =
            $"Target: {normalizedRel ?? "."}" +
            $"\nExpected operation: Hardened read-only Git diff ({(staged ? "staged" : "working tree")})" +
            $"\nRecipient: {approvedReadDestination ?? "This local workspace only; nothing is sent to a model"} (best-effort secret scrubbing applied)" +
            $"\nWorkspace: {scope.Root}";

        return new ActionDetails(scope.Root, plan.Target, JsonSerializer.Serialize(plan), preview);
    }

    private ActionDetails ValidatePatch(
        string path,
        string sha256,
        string replacement,
        int? startLine,
        int? endLine,
        string? oldText,
        CancellationToken token)
    {
        if (!scope.Writable || journal == null)
            throw new RejectedRequest("Patching requires a writable workspace and recovery journal.");

        if (Encoding.UTF8.GetByteCount(replacement) > FileCreate.MaxContentBytes)
            throw new RejectedRequest("Replacement text exceeds 16 KiB.");

        if (EntryContent.LooksSecret(replacement) || knownCredential(replacement))
            throw new RejectedRequest("Replacement text appears to contain credentials.");

        bool hasLineRange = startLine.HasValue || endLine.HasValue;
        bool hasOldText = oldText != null;
        if (hasLineRange == hasOldText)
            throw new RejectedRequest("Provide either (startLine and endLine) OR oldText, not both or neither.");

        if (hasLineRange)
        {
            if (!startLine.HasValue || !endLine.HasValue)
                throw new RejectedRequest("Both startLine and endLine are required for line-range patching.");
            if (startLine.Value < 1 || endLine.Value < startLine.Value || endLine.Value > 262144)
                throw new RejectedRequest("Patch line range is invalid.");
        }
        else
        {
            if (string.IsNullOrEmpty(oldText) || Encoding.UTF8.GetByteCount(oldText) > EntryContent.MaxTextFile)
                throw new RejectedRequest("oldText must be non-empty and within 256 KiB.");
            if (knownCredential(oldText))
                throw new RejectedRequest("oldText cannot contain a session credential.");
        }

        string source = ProjectIndexer.ResolveProjectPath(scope, path);
        string relative = Path.GetRelativePath(scope.Root, source);
        if (ProjectIndexer.IsSecretFileName(relative))
            throw new RejectedRequest("Files with secret-looking names are outside the patch surface.");

        using var lease = new EntryLease();
        var parent = scope.Parent(lease, source);
        string parentIdentity = WindowsEntries.Inspect(parent).Identity;
        using var entry = WindowsEntries.Open(parent, Path.GetFileName(source), WindowsEntries.Read, false, share: FileShare.Read)!;
        var sourceInfo = EntryLease.Check(entry, source, false);

        if (WindowsEntries.Inspect(journal.Pin(lease)).Volume != sourceInfo.Volume)
            throw new RejectedRequest("Protected recovery is available only on the recovery store's local volume.");

        byte[] beforeBytes = EntryContent.Read(entry, EntryContent.MaxTextFile, token);
        string beforeSha = EntryContent.Hash(beforeBytes);
        if (!beforeSha.Equals(sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("File hash is stale. Inspect metadata or preview again.");

        var (beforeText, _, _) = EntryContent.Decode(beforeBytes);
        if (EntryContent.LooksSecret(beforeText) || knownCredential(beforeText))
            throw new RejectedRequest("Files with suspected credentials are outside the patch surface.");

        var (afterText, afterBytes, linesReplaced) = ComputePatchedBytes(beforeBytes, replacement, startLine, endLine, oldText);
        if (EntryContent.LooksSecret(afterText) || knownCredential(afterText))
            throw new RejectedRequest("Patched output appears to contain credentials.");

        string afterSha = EntryContent.Hash(afterBytes);
        var diff = ProjectDiff.Compute(relative, beforeText, afterText, beforeSha, afterSha);
        if (diff.Truncated || diff.UnifiedText.Length == 0 || diff.UnifiedText.Length > ProjectDiff.MaxUnifiedTextChars)
            throw new RejectedRequest("The patch cannot fit a complete diff review. Propose a smaller change with a visible effect.");

        var plan = new Plan(
            "project.patch",
            source,
            relative,
            ParentIdentity: parentIdentity,
            Reviewed: sourceInfo,
            ExpectedSha256: beforeSha,
            StartLine: startLine,
            EndLine: endLine,
            OldText: oldText,
            Replacement: replacement,
            LinesReplaced: linesReplaced);

        string modeLabel = hasLineRange
            ? $"Lines {startLine}-{endLine} ({linesReplaced} line(s))"
            : $"Unique oldText match ({linesReplaced} line(s))";

        string preview =
            $"Target: {relative}" +
            $"\nPatch mode: {modeLabel}" +
            $"\nBefore SHA-256: {beforeSha}" +
            $"\nAfter SHA-256: {afterSha}" +
            $"\nDiff (+{diff.AddedCount} / -{diff.RemovedCount}):\n{diff.UnifiedText}" +
            $"\nExact replacement:\n{replacement}" +
            $"\nWorkspace: {scope.Root}\nAccess: Read/write";

        return new ActionDetails(scope.Root, plan.Target, JsonSerializer.Serialize(plan), preview);
    }

    public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        context.Cancellation.ThrowIfCancellationRequested();

        try
        {
            if (details.ResourceScope != scope.Root)
                return Fail("Action scope no longer matches the trusted workspace.");

            var plan = JsonSerializer.Deserialize<Plan>(details.Payload)
                ?? throw new RejectedRequest("Invalid validated execution plan.");

            if (plan.ToolName != Schema.Name || details.Target != plan.Target)
                return Fail("Execution plan does not match the validated target.");

            return Schema.Name switch
            {
                "project.overview" => ExecuteOverview(details, context.Cancellation),
                "project.search_text" => ExecuteSearchText(details, plan, context.Cancellation),
                "project.git_status" => await ExecuteGitStatusAsync(details, context.Cancellation).ConfigureAwait(false),
                "project.git_diff" => await ExecuteGitDiffAsync(details, plan, context.Cancellation).ConfigureAwait(false),
                "project.patch" => ExecutePatch(details, plan, context),
                _ => Fail("Unsupported project tool.")
            };
        }
        catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is RejectedRequest or IOException or UnauthorizedAccessException or JsonException)
        {
            return Fail(ex is RejectedRequest ? ex.Message : $"Project tool execution failed: {ex.Message}");
        }
    }

    private ToolResult ExecuteOverview(ActionDetails details, CancellationToken cancellation)
    {
        var detection = ProjectDetector.Detect(scope, cancellation);
        var index = ProjectIndexer.BuildIndex(scope, cancellation);

        var evidence = new ProjectOverviewEvidence(
            details.Target,
            detection.PrimaryKind,
            detection.Markers.Count,
            index.Files.Count,
            detection.BuildTestStatus.BuildEnabled);

        string data = JsonSerializer.Serialize(new
        {
            primaryKind = detection.PrimaryKind,
            languages = detection.Languages,
            frameworks = detection.Frameworks,
            markers = detection.Markers,
            warnings = detection.Warnings,
            indexedFileCount = index.Files.Count,
            excludedDirectories = index.ExcludedDirectories,
            truncated = index.Truncated,
            skippedBinaryOrProtected = index.SkippedBinaryOrProtected,
            buildEnabled = detection.BuildTestStatus.BuildEnabled,
            testEnabled = detection.BuildTestStatus.TestEnabled,
            buildTestSummary = detection.BuildTestStatus.Summary,
            sampleFiles = index.Files.Take(40).Select(f => f.RelativePath).ToArray()
        });

        return new ToolResult(
            ExecutionStatus.Verified,
            $"Detected {detection.PrimaryKind} project with {detection.Markers.Count} marker(s) and {index.Files.Count} indexed file(s).",
            evidence,
            ModelData: SafeModelData(data));
    }

    private ToolResult ExecuteSearchText(ActionDetails details, Plan plan, CancellationToken cancellation)
    {
        if (!localInspection && approvedReadDestination == null)
            return Fail("Sharing search results requires an explicit approved provider destination.");

        var search = ProjectIndexer.SearchText(
            scope,
            plan.Query!,
            plan.RelativePath ?? ".",
            plan.Extension,
            plan.Limit,
            knownCredential,
            cancellation);

        string queryHash = EntryContent.Hash(Encoding.UTF8.GetBytes(plan.Query!));
        var evidence = new ProjectSearchEvidence(
            details.Target,
            queryHash,
            search.FilesScanned,
            search.Matches.Count,
            search.RedactedCount);

        var included = new List<ProjectTextMatch>();
        foreach (var match in search.Matches)
        {
            included.Add(match);
            string candidate = JsonSerializer.Serialize(new
            {
                queryHash,
                filesScanned = search.FilesScanned,
                matchCount = search.Matches.Count,
                redactedCount = search.RedactedCount,
                truncated = search.Truncated,
                matches = included
            });
            if (Encoding.UTF8.GetByteCount(candidate) > 12 * 1024)
            {
                included.RemoveAt(included.Count - 1);
                break;
            }
        }

        string data = JsonSerializer.Serialize(new
        {
            queryHash,
            filesScanned = search.FilesScanned,
            matchCount = search.Matches.Count,
            redactedCount = search.RedactedCount,
            truncated = search.Truncated || included.Count < search.Matches.Count,
            matches = included
        });

        return new ToolResult(
            ExecutionStatus.Verified,
            $"Scanned {search.FilesScanned} file(s), found {search.Matches.Count} match(es), withheld {search.RedactedCount} secret file(s).",
            evidence,
            ModelData: SafeModelData(data));
    }

    private async Task<ToolResult> ExecuteGitStatusAsync(ActionDetails details, CancellationToken cancellation)
    {
        var status = await gitService.InspectStatusAsync(scope, registry, cancellation).ConfigureAwait(false);
        var evidence = new ProjectGitStatusEvidence(
            details.Target,
            status.RootVerified,
            status.Branch,
            status.Changes.Count,
            status.InJobObject);

        if (!status.Available || status.IsRepository && status.UnavailableReason != null)
        {
            return new ToolResult(
                ExecutionStatus.ExecutionFailed,
                status.UnavailableReason ?? "Git executable is unavailable.",
                evidence,
                FailureKind.Execution);
        }

        string data = JsonSerializer.Serialize(new
        {
            available = status.Available,
            isRepository = status.IsRepository,
            repoRootVerified = status.RootVerified,
            branch = status.Branch,
            detachedHead = status.DetachedHead,
            changedCount = status.Changes.Count,
            changes = status.Changes.Take(100),
            recentCommits = status.RecentCommits.Take(10),
            inJobObject = status.InJobObject,
            unavailableReason = status.UnavailableReason
        });

        string message = status.IsRepository && status.RootVerified
            ? $"Verified Git status on branch '{status.Branch}' with {status.Changes.Count} change(s)."
            : status.UnavailableReason ?? "Folder is not a verified Git repository.";

        return new ToolResult(ExecutionStatus.Verified, message, evidence, ModelData: SafeModelData(data));
    }

    private async Task<ToolResult> ExecuteGitDiffAsync(ActionDetails details, Plan plan, CancellationToken cancellation)
    {
        if (!localInspection && approvedReadDestination == null)
            return Fail("Sharing Git diffs requires an explicit approved provider destination.");

        var diff = await gitService.InspectDiffAsync(
            scope,
            registry,
            plan.RelativePath,
            plan.Staged,
            knownCredential,
            cancellation).ConfigureAwait(false);

        var evidence = new ProjectGitDiffEvidence(
            details.Target,
            plan.Staged,
            diff.Bytes,
            diff.Truncated,
            diff.InJobObject,
            diff.Redacted);

        if (!diff.Available || !diff.RootVerified || diff.Error != null)
        {
            return new ToolResult(
                ExecutionStatus.ExecutionFailed,
                diff.Error ?? "Git diff inspection failed.",
                evidence,
                FailureKind.Execution);
        }

        string cappedDiff = diff.DiffText.Length <= 12000
            ? diff.DiffText
            : diff.DiffText[..12000] + "\n[diff truncated]";

        string data = JsonSerializer.Serialize(new
        {
            staged = plan.Staged,
            bytes = diff.Bytes,
            truncated = diff.Truncated || cappedDiff.Length < diff.DiffText.Length,
            redacted = diff.Redacted,
            inJobObject = diff.InJobObject,
            diff = cappedDiff
        });

        return new ToolResult(
            ExecutionStatus.Verified,
            $"Inspected Git {(plan.Staged ? "staged" : "working-tree")} diff ({diff.Bytes} bytes).",
            evidence,
            ModelData: SafeModelData(data));
    }

    private ToolResult ExecutePatch(ActionDetails details, Plan plan, ActionExecutionContext context)
    {
        if (!scope.Writable || journal == null)
            return Fail("Patching requires a writable workspace and recovery journal.");

        var outcome = FilesystemTool.CommitJournaledFileEdit(
            scope,
            journal,
            context,
            plan.Target,
            plan.ParentIdentity!,
            plan.Reviewed!,
            plan.ExpectedSha256!,
            oldBytes =>
            {
                var (beforeText, _, _) = EntryContent.Decode(oldBytes);
                if (EntryContent.LooksSecret(beforeText) || knownCredential(beforeText))
                    throw new RejectedRequest("Files with suspected credentials are outside the patch surface.");

                var (afterText, afterBytes, _) = ComputePatchedBytes(
                    oldBytes,
                    plan.Replacement!,
                    plan.StartLine,
                    plan.EndLine,
                    plan.OldText);

                if (EntryContent.LooksSecret(afterText) || knownCredential(afterText))
                    throw new RejectedRequest("Patched output appears to contain credentials.");

                return afterBytes;
            },
            context.Cancellation);

        if (outcome.Status != ExecutionStatus.Verified)
            return new ToolResult(outcome.Status, outcome.Message, Failure: outcome.Failure);

        var evidence = new ProjectPatchEvidence(
            details.Target,
            "Reopened replacement; matched intended bytes and prior-content backup",
            outcome.Edited!.Identity,
            outcome.Sha256!,
            outcome.RecoveryId,
            plan.LinesReplaced);

        string data = JsonSerializer.Serialize(new
        {
            path = plan.RelativePath,
            sha256 = outcome.Sha256,
            identity = outcome.Edited.Identity,
            recoveryId = outcome.RecoveryId,
            linesReplaced = plan.LinesReplaced
        });

        return new ToolResult(
            ExecutionStatus.Verified,
            $"Patched '{plan.RelativePath}' and verified prior-content recovery backup.",
            evidence,
            ModelData: data);
    }

    private static (string AfterText, byte[] AfterBytes, int LinesReplaced) ComputePatchedBytes(
        byte[] beforeBytes,
        string replacement,
        int? startLine,
        int? endLine,
        string? oldText)
    {
        var (beforeText, encoding, bom) = EntryContent.Decode(beforeBytes);
        string? newline = ProjectEditor.UniformNewline(beforeText);

        string afterText;
        int linesReplaced;

        if (startLine.HasValue && endLine.HasValue)
        {
            if (newline == null)
                throw new RejectedRequest("A line-range patch would normalize mixed line endings. Use a unique exact oldText instead.");
            string[] lines = beforeText.Length == 0
                ? [string.Empty]
                : ProjectEditor.NormalizeNewline(beforeText, "\n").Split('\n');

            if (endLine.Value > lines.Length)
                throw new RejectedRequest($"Patch endLine {endLine.Value} exceeds file line count ({lines.Length}).");

            string[] replacementLines = replacement.Length == 0
                ? []
                : ProjectEditor.NormalizeNewline(replacement, "\n").Split('\n');

            var updated = new List<string>(lines.Length - (endLine.Value - startLine.Value + 1) + replacementLines.Length);
            for (int i = 0; i < startLine.Value - 1; i++)
                updated.Add(lines[i]);
            updated.AddRange(replacementLines);
            for (int i = endLine.Value; i < lines.Length; i++)
                updated.Add(lines[i]);

            afterText = string.Join(newline, updated);
            linesReplaced = endLine.Value - startLine.Value + 1;
        }
        else
        {
            string searchTarget = oldText!;
            string effectiveReplacement = newline == null ? replacement : ProjectEditor.NormalizeNewline(replacement, newline);
            int firstIdx = beforeText.IndexOf(searchTarget, StringComparison.Ordinal);
            if (firstIdx < 0 && newline != null)
            {
                searchTarget = ProjectEditor.NormalizeNewline(searchTarget, newline);
                firstIdx = beforeText.IndexOf(searchTarget, StringComparison.Ordinal);
            }

            if (firstIdx < 0)
                throw new RejectedRequest("Target oldText was not found in the file.");

            int secondIdx = beforeText.IndexOf(searchTarget, firstIdx + 1, StringComparison.Ordinal);
            if (secondIdx >= 0)
                throw new RejectedRequest("Target oldText matched multiple locations; provide a unique snippet or line range.");

            afterText = string.Concat(
                beforeText.AsSpan(0, firstIdx),
                effectiveReplacement,
                beforeText.AsSpan(firstIdx + searchTarget.Length));
            linesReplaced = searchTarget.ReplaceLineEndings("\n").Split('\n').Length;
        }

        ProjectEditor.DemandSafeText(afterText, null);
        if (afterText.Contains('\u2028') || afterText.Contains('\u2029'))
            throw new RejectedRequest("Patching does not support Unicode line or paragraph separators.");
        byte[] encoded;
        try { encoded = encoding.GetBytes(afterText); }
        catch (EncoderFallbackException) { throw new RejectedRequest("Patched text contains incomplete Unicode."); }
        byte[] afterBytes = bom ? [.. encoding.GetPreamble(), .. encoded] : encoded;
        if (afterBytes.Length > EntryContent.MaxTextFile)
            throw new RejectedRequest("Patched text exceeds 256 KiB.");
        if (afterBytes.AsSpan().SequenceEqual(beforeBytes))
            throw new RejectedRequest("The patch leaves the file unchanged.");

        return (afterText, afterBytes, linesReplaced);
    }

    private string? SafeModelData(string serialized) =>
        knownCredential(serialized) || EntryContent.LooksSecret(serialized) ? null : serialized;

    private static ToolResult Fail(string message) =>
        new(ExecutionStatus.ExecutionFailed, message, Failure: FailureKind.Execution);
}
