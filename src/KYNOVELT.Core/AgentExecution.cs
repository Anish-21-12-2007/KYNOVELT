using System.Text.Json;

namespace KYNOVELT.Core;

public enum ConversationRole { User, Assistant }
public sealed record ConversationMessage(ConversationRole Role, string Text);
public sealed record ToolFeedback(string Status, string Failure, string Summary, bool Verified, long? BytesCompared,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Data = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? RecoveryId = null)
{
    public string Recovery { get; init; } = "none";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PointerEffect? PointerEffect { get; init; }

    private static string RecoveryFor(ToolResult result) => result switch
    {
        { Status: ExecutionStatus.Verified, Evidence: ObjectiveEvidence proof } when proof.Requirements.Any(check => check.State == RequirementState.Failed) =>
            "criteria_failed: inspect the failed requirement, repair within the authorized scope, then rerun the same checklist",
        { Status: ExecutionStatus.Verified, Evidence: ObjectiveEvidence proof } when proof.Requirements.Any(check => check.State != RequirementState.Verified) =>
            "criteria_incomplete: report what remains unsupported or unverified; do not claim completion",
        { Status: ExecutionStatus.Verified } => "none",
        { PointerEffect.Outcome: PointerEffectOutcome.Boundary } => "scroll_boundary: reobserve and choose another approach",
        { Message: "Destination already exists." } => "destination_exists: inspect or choose an authorized new name",
        { Evidence: ApplicationLookupEvidence { Candidates.Count: > 0 } } =>
            "ambiguous_app: use the exact catalog ID if the user's intended app is clear; otherwise ask which app they meant",
        { Evidence: ApplicationLookupEvidence } =>
            "app_not_found: use application_list to check alternate installed app names",
        { Evidence: ApplicationLaunchEvidence { Outcome: "Failed" } } =>
            "launch_unverified: use desktop_list_windows to check for the app before issuing any more launch proposals",
        { Failure: FailureKind.DesktopFocusChanged } => "desktop_focus_changed: discard prior window and screen references, obtain a fresh observation and submit a new proposal",
        { Status: ExecutionStatus.Unverified } => "uncertain: inspect effects before retrying",
        { Failure: FailureKind.Validation } => "invalid_request: reobserve and correct arguments",
        { Failure: FailureKind.Execution } => "operation_failed: inspect the current target",
        { Failure: FailureKind.Capability } => "unavailable: report this requirement",
        _ => "stop: review the blocking condition"
    };

    internal static ToolFeedback From(ToolResult result, ToolSchema? schema = null)
    {
        bool failedApplicationLaunch = schema?.Name == "application.launch" &&
            result is { Status: ExecutionStatus.Unverified, Evidence: ApplicationLaunchEvidence { Outcome: "Failed" } };
        bool developerFailure = result.Status == ExecutionStatus.ExecutionFailed && schema != null &&
            (schema.Name.StartsWith("cli.", StringComparison.Ordinal) || schema.Name.StartsWith("fs.", StringComparison.Ordinal));
        string? data = result.Status == ExecutionStatus.Verified || failedApplicationLaunch || developerFailure ? result.ModelData : null;
        if (schema?.Name == "application.launch" && result.Evidence is ApplicationLookupEvidence lookup)
            data = JsonSerializer.Serialize(new { candidates = lookup.Candidates });
        if (data != null)
        {
            // Native exchanges keep text only. Pixels belong exclusively to the current
            // approved attachment and must never be replayed from historical tool data.
            if (schema?.Name is "desktop.capture_screen" or "desktop.capture" or "window.observe" or "screen.observe")
                data = System.Text.RegularExpressions.Regex.Replace(data,
                    @"(?:data:image/(?:png|jpeg);base64,|iVBORw0KGgo|/9j/)[a-zA-Z0-9+/=]+",
                    "[Earlier screen capture omitted to save context; see latest capture]",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            int maxDataBytes = Math.Max(768, schema?.FeedbackBytes ?? 24 * 1024);
            if (System.Text.Encoding.UTF8.GetByteCount(data) > maxDataBytes)
                data = """{"truncated":true,"note":"Output exceeded tool feedback bound"}""";
        }
        return new(result.Status.ToString(), result.Failure.ToString(),
            result.Status switch
            {
                ExecutionStatus.Verified when result.Evidence is ClarificationEvidence => "The user provided an answer for the current task.",
                ExecutionStatus.Verified => "The application independently verified the result.",
                ExecutionStatus.Rejected => "The application rejected the proposal before execution.",
                ExecutionStatus.FileFailed or ExecutionStatus.ExecutionFailed => "The tool reported a definite failure.",
                _ => "The action did not complete with verified evidence."
            }, result.Status == ExecutionStatus.Verified, (result.Evidence as FileReadbackEvidence)?.BytesCompared,
            data,
            result.Status == ExecutionStatus.Verified
                ? (result.Evidence as FilesystemEvidence)?.RecoveryId ?? (result.Evidence as ProjectPatchEvidence)?.RecoveryId
                : null)
        {
            Recovery = RecoveryFor(result),
            PointerEffect = schema?.Name == "pointer.act" ? result.PointerEffect : null
        };
    }
}
public sealed record AgentReply(string Text, IReadOnlyList<ToolRequest> Calls, JsonElement? Native = null);
public sealed record AgentExchange(AgentReply Reply, IReadOnlyList<ToolFeedback> Results);
public sealed record AgentRequest(string Objective, IReadOnlyList<ConversationMessage> History,
    IReadOnlyList<ToolSchema> Tools, IReadOnlyList<AgentExchange> Exchanges, int MaxContextBytes, int MaxOutputBytes)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid TaskId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ApprovedAgentImage? Image { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningEffort { get; init; }
}

public interface IAgentProvider
{
    Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation);
}

public interface IStreamingAgentProvider : IAgentProvider
{
    Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken cancellation);
}

public sealed record AgentLimits(int MaxTurns = 8, int MaxActions = 8, int MaxFailures = 2,
    int MaxContextBytes = 192 * 1024, int MaxOutputBytes = 96 * 1024)
{
    public static AgentLimits Default { get; } = new();
}

public sealed record AgentAction(string Name, ToolResult Result)
{
    public Guid Id { get; } = Result.Identity?.ActionId ?? Guid.NewGuid();
}
public sealed record AgentProgress(int Turn, string? ModelUpdate, AgentAction? Action = null)
{
    public string? StreamDelta { get; init; }
    public string? ActiveTool { get; init; }
}
public sealed record AgentOutcome(ExecutionStatus Status, string Summary, string? ModelReply,
    IReadOnlyList<AgentAction> Actions, FailureKind Failure = FailureKind.None);

public sealed partial class ExecutionTask
{
    public static ExecutionBudget AgentBudget { get; } = new(16, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2));
    private readonly HashSet<(string Tool, ActionDetails Details)> effects = [];
    private bool orchestrating;

    internal static bool FileOnlyObjective(string text)
    {
        bool Match(string pattern) => System.Text.RegularExpressions.Regex.IsMatch(text, pattern,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return Match(@"\b(?:list|find|delete|remove|move|rename|copy|show|clean up)\b") &&
            Match(@"\b(?:downloads|files?|folders?|directories|duplicates?|zips?)\b") &&
            !Match(@"\b(?:then|launch|open|start|close|click|browser|screen|screenshot|record|capture|run|switch|focus|press|type)\b");
    }

    public async Task<AgentOutcome> RunAgentAsync(UserInstruction objective, IAgentProvider provider,
        IReadOnlyList<ConversationMessage> history, bool nativeFunctions, TimeSpan requestTimeout,
        AgentLimits limits, CancellationToken cancellation, IProgress<AgentProgress>? progress = null,
        IAgentImageReview? imageReview = null, ToolRequest? hostContextReview = null,
        Func<CancellationToken, Task>? waitToContinue = null,
        Func<AgentRequest, CancellationToken, Task<ApprovedAgentImage?>>? turnImageReview = null,
        Action<ProviderTextDelta>? onStreamDelta = null,
        string? reasoningEffort = null, bool requireScreenshot = false, Func<bool>? profileStillPending = null)
    {
        if (limits.MaxTurns is < 1 or > 100 || limits.MaxActions is < 1 or > 100 || limits.MaxFailures is < 1 or > 20 ||
            limits.MaxContextBytes is < 256 or > 1024 * 1024 || limits.MaxOutputBytes is < 128 or > 256 * 1024 ||
            requestTimeout <= TimeSpan.Zero || requestTimeout > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(limits));

        var results = new List<AgentAction>();
        AgentOutcome End(ExecutionStatus status, string summary, FailureKind failure = FailureKind.None, string? reply = null) =>
            new(status, summary, reply, results.AsReadOnly(), failure);
        AgentOutcome Exhausted(string reason) => End(ExecutionStatus.LimitReached, reason, FailureKind.Budget);
        AgentOutcome Stopped() => deadline.IsCancellationRequested
            ? Exhausted("Task time budget exhausted.")
            : End(ExecutionStatus.Cancelled, "Task stopped. Previously verified actions remain recorded.", FailureKind.Cancelled);

        if (objective.Channel is not (InteractionChannel.Text or InteractionChannel.Voice) || string.IsNullOrWhiteSpace(objective.Text))
            return End(ExecutionStatus.Rejected, "A text or voice objective is required.", FailureKind.Validation);
        if (imageReview != null && turnImageReview != null)
            return End(ExecutionStatus.Rejected, "Host image review is unavailable.", FailureKind.ScopeOrPermission);
        lock (gate)
        {
            if (State != TaskState.Active || cancellation.IsCancellationRequested) return Stopped();
            if (orchestrating || pendingTurns != 0 || turns != 0 || claims.Count != 0)
                return Exhausted("Start the objective in a fresh execution task.");
            orchestrating = true;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, deadline.Token, cancellation);
            var token = linked.Token;
            var available = nativeFunctions
                ? tools.Declarations.Where(t => t.RequiredCapability == "native-functions").ToArray() : [];
            // File-only turns should never acquire GUI routes just to manipulate paths.
            if (available.Any(t => t.Name == "fs.glob") && FileOnlyObjective(objective.Text))
                available = available.Where(t => !t.Name.StartsWith("desktop.", StringComparison.Ordinal) &&
                    !t.Name.StartsWith("window.", StringComparison.Ordinal) && !t.Name.StartsWith("application.", StringComparison.Ordinal) &&
                    !t.Name.StartsWith("ui.", StringComparison.Ordinal) &&
                    t.Name is not ("screen.observe" or "pointer.act" or "keyboard.act")).ToArray();
            var names = available.ToDictionary(t => t.Name, StringComparer.Ordinal);
            var exchanges = new List<AgentExchange>();
            var context = history.ToList();
            string currentObjective = objective.Text;
            string? normalizedEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim();
            int failures = 0, attemptedCalls = 0;
            int completionReminders = 0, monitorReviewRetries = 0;
            bool monitorRecovery = names.ContainsKey("desktop.capture_screen");
            bool unified = names.ContainsKey("cli.run") && names.ContainsKey("fs.patch");
            bool compoundDesktop = names.ContainsKey("desktop.verify") &&
                (objective.Text.Contains(" then ", StringComparison.OrdinalIgnoreCase) ||
                 objective.Text.Contains(" followed by ", StringComparison.OrdinalIgnoreCase));
            var desktopRetries = new Dictionary<string, int>(StringComparer.Ordinal);
            var ineffective = new HashSet<(string, string)>();
            for (int turn = 1; turn <= Math.Min(limits.MaxTurns, budget.MaxSteps); turn++)
            {
                if (waitToContinue != null) await waitToContinue(token);
                token.ThrowIfCancellationRequested();
                AgentRequest Request() => new(currentObjective, context.ToArray(), available, exchanges.ToArray(),
                    limits.MaxContextBytes, limits.MaxOutputBytes) { TaskId = Id, ReasoningEffort = normalizedEffort };
                var request = Request();
                // Trim whole older user/assistant pairs before the first request. Once the
                // provider has seen a prefix, keep it and all tool/result pairs intact.
                while (turn == 1 && context.Count >= 2 && Size(request) > limits.MaxContextBytes)
                {
                    context.RemoveRange(0, 2);
                    request = Request();
                }
                if (Size(request) > limits.MaxContextBytes * 3 / 4 &&
                    CompactSupersededObservations(exchanges, () => Size(Request()) <= limits.MaxContextBytes * 3 / 4))
                {
                    request = Request();
                }
                if (Size(request) > limits.MaxContextBytes)
                    return Exhausted("Context limit reached. The objective and tool/result pairs were preserved.");

                if (turn == 1 && hostContextReview != null)
                {
                    if (imageReview != null || tools.Resolve(hostContextReview.Name).Schema.RequiredCapability != "host-context-review")
                        return End(ExecutionStatus.Rejected, "Host project context review is unavailable.", FailureKind.ScopeOrPermission);
                    var review = await DispatchAsync(hostContextReview, token, fromAgent: true);
                    progress?.Report(new(turn, null, new AgentAction(hostContextReview.Name, review)));
                    if (review.Status != ExecutionStatus.Verified)
                        return End(review.Status, review.Message, review.Failure);
                }

                if (imageReview != null)
                {
                    var call = imageReview.Prepare(request);
                    if (tools.Resolve(call.Name).Schema.RequiredCapability != "host-image-review")
                        return End(ExecutionStatus.Rejected, "Host image review is unavailable.", FailureKind.ScopeOrPermission);
                    var approvalResult = await DispatchAsync(call, token, fromAgent: true);
                    progress?.Report(new(turn, null, new AgentAction(call.Name, approvalResult)));
                    if (approvalResult.Status != ExecutionStatus.Verified)
                        return End(approvalResult.Status, approvalResult.Message, approvalResult.Failure);
                    request = request with { Image = await imageReview.TakeAsync(request, token) };
                }
                else if (turnImageReview != null)
                {
                    try
                    {
                        var reviewedImage = await turnImageReview(request, token);
                        if (reviewedImage != null)
                            request = request with { Image = reviewedImage };
                    }
                    catch (RejectedRequest ex) when (monitorRecovery && ex.Failure == FailureKind.DesktopFocusChanged &&
                        monitorReviewRetries++ < 2 && turn < limits.MaxTurns)
                    {
                        currentObjective = objective.Text + "\n\nExecution update: The monitor geometry changed during image review. Capture a fresh monitor image before using image coordinates.";
                        request = Request();
                    }
                }

                progress?.Report(new(turn, null));
                AgentReply reply;
                bool emittedDeltaThisTurn = false;
                using (var network = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    network.CancelAfter(requestTimeout);
                    try
                    {
                        reply = provider is IStreamingAgentProvider streaming && onStreamDelta != null
                            ? await streaming.ContinueStreamingAsync(request, delta =>
                            {
                                if (string.IsNullOrEmpty(delta.TextDelta)) return;
                                emittedDeltaThisTurn = true;
                                var stamped = delta with { Turn = turn };
                                onStreamDelta(stamped);
                                progress?.Report(new(turn, null) { StreamDelta = stamped.TextDelta });
                            }, network.Token).WaitAsync(network.Token)
                            : await provider.ContinueAsync(request, network.Token).WaitAsync(network.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    { return End(ExecutionStatus.TimedOut, "Provider request timed out.", FailureKind.Provider); }
                    catch (Exception ex) when (ex is HttpRequestException or IOException)
                    { return End(ExecutionStatus.ProviderFailed, "Provider transport failed.", FailureKind.Network); }
                    if (network.IsCancellationRequested && !token.IsCancellationRequested)
                        return End(ExecutionStatus.TimedOut, "Provider request timed out.", FailureKind.Provider);
                }
                token.ThrowIfCancellationRequested();
                if (monitorRecovery && request.Image != null && imageReview == null) currentObjective = objective.Text;
                if (Size(reply) > limits.MaxOutputBytes)
                    return Exhausted("Provider output exceeded the task limit.");
                if (onStreamDelta != null && !emittedDeltaThisTurn && !string.IsNullOrEmpty(reply.Text))
                {
                    var fallback = new ProviderTextDelta(reply.Text, IsReasoning: reply.Calls.Count > 0, Turn: turn);
                    onStreamDelta(fallback);
                    progress?.Report(new(turn, null) { StreamDelta = fallback.TextDelta });
                }
                if (reply.Calls.Count == 0)
                {
                    // A model may describe an explicit screenshot request without invoking capture.
                    // Only the trusted host can request this one fallback, through normal authorization.
                    if (requireScreenshot && monitorRecovery && turnImageReview != null &&
                        turn < limits.MaxTurns && attemptedCalls < limits.MaxActions && claims.Count < budget.MaxSteps &&
                        results.All(a => a.Name != "desktop.capture_screen"))
                    {
                        const string capture = "desktop.capture_screen";
                        attemptedCalls++;
                        progress?.Report(new(turn, null) { ActiveTool = capture });
                        var frame = await DispatchAsync(new($"host-screenshot-{Guid.NewGuid():N}", capture, "{}"), token, fromAgent: true);
                        var action = new AgentAction(capture, frame);
                        results.Add(action);
                        progress?.Report(new(turn, null, action));
                        if (frame.Status != ExecutionStatus.Verified) return End(frame.Status, frame.Message, frame.Failure);
                        currentObjective = objective.Text + "\n\nThe requested screenshot was saved. Describe the attached frame. Monitor metadata: " + frame.ModelData;
                        continue;
                    }
                    if (profileStillPending?.Invoke() == true && monitorRecovery && turnImageReview != null &&
                        turn < limits.MaxTurns && attemptedCalls < limits.MaxActions && completionReminders < 2 &&
                        results.Any(a => a.Name == "application.launch" && a.Result.Status == ExecutionStatus.Verified) &&
                        ObjectiveAssessment.From(Id, End(ExecutionStatus.Verified, "")).State != ObjectiveState.Completed)
                    {
                        completionReminders++;
                        currentObjective = objective.Text + "\n\nThe requested Chrome profile still needs verification. Capture the monitor, select the matching visible profile card or use Chrome's profile switcher, then verify the new browser window. Never guess a card or repeat a verified action.";
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(reply.Text))
                        return End(ExecutionStatus.ProviderFailed, "Provider returned no final text or action.", FailureKind.Provider);
                    if (unified && turn < limits.MaxTurns && attemptedCalls < limits.MaxActions && completionReminders < 2 &&
                        results.LastOrDefault() is { Name: "cli.run", Result.Status: ExecutionStatus.ExecutionFailed })
                    {
                        completionReminders++;
                        currentObjective = objective.Text + "\n\nThe last command failed. Inspect the returned diagnostics, correct the underlying error within scope with fs_patch, then rerun the check. If blocked, explain the remaining error.";
                        continue;
                    }
                    if (compoundDesktop && !results.Any(a => a.Name.StartsWith("cli.", StringComparison.Ordinal) ||
                        a.Name.StartsWith("fs.", StringComparison.Ordinal)) && turn < limits.MaxTurns && attemptedCalls < limits.MaxActions && completionReminders < 2 &&
                        results.Any(action => action.Result.Status == ExecutionStatus.Verified &&
                            (action.Name == "application.launch" || IsDesktopInput(action.Name))) &&
                        ObjectiveAssessment.From(Id, End(ExecutionStatus.Verified, "")).State != ObjectiveState.Completed)
                    {
                        completionReminders++;
                        currentObjective = objective.Text + "\n\nExecution update: Continue the original ordered request. Check the tool results, finish any remaining sub-goals, and call desktop_verify with evidence for every requested outcome. Do not repeat an action whose effect is already verified.";
                        continue;
                    }
                    if (results.All(a => a.Result.Evidence is ClarificationEvidence))
                        return End(ExecutionStatus.ConversationalReply, "Text reply received.", reply: reply.Text);
                    if (failures > 0)
                        return End(ExecutionStatus.CompletedWithFailures, "Task ended with failed or rejected actions. Review each outcome.",
                            results.Last(r => r.Result.Status != ExecutionStatus.Verified).Result.Failure, reply.Text);
                    int checkedActions = results.Count(a => a.Result.Evidence is not ClarificationEvidence);
                    return End(ExecutionStatus.Verified, $"{checkedActions} action(s) independently verified.", reply: reply.Text);
                }
                if (available.Length == 0)
                    return End(ExecutionStatus.ProviderFailed, "The current task exposes no native tools.", FailureKind.Capability);
                if (imageReview != null && reply.Calls.Count != 1)
                    return Exhausted("One reviewed image can ground at most one action.");
                int modelActions = attemptedCalls;
                if (reply.Calls.Count > limits.MaxActions - modelActions || reply.Calls.Count > budget.MaxSteps - claims.Count)
                    return Exhausted("The proposed batch exceeded the remaining action budget.");
                if (reply.Calls.Any(c => string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > 256 || claims.Contains(c.Id)) ||
                    reply.Calls.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != reply.Calls.Count)
                    return End(ExecutionStatus.Duplicate, "Invalid or repeated tool-call correlation. No further actions executed.", FailureKind.Duplicate);

                // Reserve room for the whole response and conservative bounded feedback
                // before doing anything that would require a continuation.
                int reserve = Size(reply) + reply.Calls.Sum(call =>
                    names.TryGetValue(call.Name, out var declaration) ? declaration.FeedbackBytes : 768);
                if (Size(request) + reserve > limits.MaxContextBytes &&
                    CompactSupersededObservations(exchanges, () => Size(Request()) + reserve <= limits.MaxContextBytes))
                {
                    request = Request() with { Image = request.Image };
                }
                if (Size(request) + reserve > limits.MaxContextBytes)
                    return Exhausted("Insufficient context to continue with the complete proposed batch.");
                if (imageReview == null && turn >= Math.Min(limits.MaxTurns, budget.MaxSteps))
                    return Exhausted("No provider turns remain to return action results.");

                if (reply.Calls.Count > 1 && reply.Calls.Any(call =>
                    names.TryGetValue(call.Name, out var schema) && schema.RequiresExclusiveTurn))
                {
                    bool clarification = reply.Calls.Any(call => call.Name == "work.ask_user");
                    var rejection = new ToolResult(ExecutionStatus.Rejected, clarification
                        ? "A clarification must be requested by itself. No tools from this batch ran."
                        : "A capture, image-based action or completion check must be requested by itself. Nothing in this batch ran.",
                        Failure: FailureKind.Validation);
                    foreach (var call in reply.Calls)
                    {
                        claims.Add(call.Id);
                        var action = new AgentAction(names.ContainsKey(call.Name) ? call.Name : "Unavailable tool", rejection);
                        results.Add(action);
                        progress?.Report(new(turn, null, action));
                    }
                    attemptedCalls += reply.Calls.Count;
                    if (++failures >= limits.MaxFailures)
                        return Exhausted("The model repeatedly combined an exclusive tool with other actions.");
                    var retry = ToolFeedback.From(rejection) with
                    {
                        Summary = rejection.Message, Recovery = clarification ? "ask_user_alone: request the clarification in a separate turn" :
                            "single_tool_required: request the exclusive tool by itself"
                    };
                    exchanges.Add(new(reply, Enumerable.Repeat(retry, reply.Calls.Count).ToArray()));
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(reply.Text))
                    progress?.Report(new(turn, reply.Text.Length > 800 ? reply.Text[..800] : reply.Text));
                var feedback = new List<ToolFeedback>();
                FailureKind? reobserveDesktop = null;
                bool captureForRecovery = false, captureForHandoff = false;
                foreach (var call in reply.Calls)
                {
                    if (reobserveDesktop is { } reason)
                    {
                        // Keep a complete correlated result set for the provider, without dispatching stale proposals.
                        claims.Add(call.Id);
                        feedback.Add(ToolFeedback.From(new(ExecutionStatus.Rejected,
                            "The earlier observation is no longer current.", Failure: reason)));
                        continue;
                    }
                    if (waitToContinue != null) await waitToContinue(token);
                    token.ThrowIfCancellationRequested();
                    attemptedCalls++;
                    if (ineffective.Contains((call.Name, call.Arguments)))
                        return Exhausted("The model repeated an ineffective proposal without changing it.");
                    ToolResult result;
                    if (!names.ContainsKey(call.Name))
                    {
                        claims.Add(call.Id);
                        result = new(ExecutionStatus.Rejected, "Tool unavailable for this task.", Failure: FailureKind.Validation);
                    }
                    else
                    {
                        progress?.Report(new(turn, null) { ActiveTool = call.Name });
                        result = await DispatchAsync(call, token, fromAgent: true);
                    }
                    var action = new AgentAction(names.ContainsKey(call.Name) ? call.Name : "Unavailable tool", result);
                    results.Add(action);
                    progress?.Report(new(turn, null, action));

                    if (imageReview != null)
                    {
                        if (result.Status == ExecutionStatus.Verified && turn < limits.MaxTurns && modelActions + 1 < limits.MaxActions)
                        {
                            token.ThrowIfCancellationRequested();
                            var next = await imageReview.AdvanceAsync(action.Name, token).ConfigureAwait(false);
                            if (next != null) { currentObjective = next; break; }
                        }
                        return End(result.Status, result.Message, result.Failure, reply.Text);
                    }

                    if (result.Status == ExecutionStatus.Verified)
                    {
                        desktopRetries.Remove(call.Name);
                        if (call.Name == "desktop.capture_screen") captureForHandoff = false;
                        else captureForHandoff |= monitorRecovery && result.RefreshMonitor && turnImageReview != null;
                    }
                    if (result.Failure == FailureKind.DesktopElevationMismatch)
                        return End(result.Status, result.Message, result.Failure);
                    bool recoverDesktop = monitorRecovery &&
                        result.Status is (ExecutionStatus.Rejected or ExecutionStatus.Unverified or ExecutionStatus.ExecutionFailed) &&
                        (result.Failure is FailureKind.DesktopFocusUnavailable or FailureKind.DesktopFocusChanged ||
                         IsDesktopInput(call.Name) && !IsWindowClose(call.Name) && result.Failure == FailureKind.Verification);
                    if (recoverDesktop)
                    {
                        int retries = desktopRetries.GetValueOrDefault(call.Name) + 1;
                        desktopRetries[call.Name] = retries;
                        if (retries > 2) return End(result.Status, result.Message, result.Failure);
                        reobserveDesktop = FailureKind.DesktopFocusChanged;
                        if (IsDesktopInput(call.Name)) ineffective.Add((call.Name, call.Arguments));
                        captureForRecovery = call.Name != "desktop.capture_screen";
                        feedback.Add(ToolFeedback.From(result) with
                        {
                            Summary = result.Message,
                            Recovery = "recapture_desktop: inspect the recovery monitor frame or call desktop_capture_screen alone if none is available. Check whether the action already took effect before retrying."
                        });
                        continue;
                    }
                    if (result.Failure == FailureKind.DesktopFocusUnavailable)
                        return End(result.Status, result.Message, result.Failure);
                    if (result.Failure == FailureKind.DesktopFocusChanged)
                    {
                        reobserveDesktop = FailureKind.DesktopFocusChanged;
                        ineffective.Add((call.Name, call.Arguments));
                        feedback.Add(ToolFeedback.From(result));
                        continue;
                    }

                    bool scrollBoundary = call.Name == "pointer.act" && result.Status == ExecutionStatus.Unverified &&
                        result.PointerEffect is { Delivery: PointerDelivery.Submitted, Outcome: PointerEffectOutcome.Boundary };
                    bool rediscoverAfterLaunch = call.Name == "application.launch" && names.ContainsKey("desktop.list_windows") &&
                        result is { Status: ExecutionStatus.Unverified, Evidence: ApplicationLaunchEvidence { Outcome: "Failed" } };
                    bool closeNeedsAttention = IsWindowClose(call.Name) && result is
                        { Status: ExecutionStatus.Unverified, Failure: FailureKind.Verification };
                    if (!scrollBoundary && !rediscoverAfterLaunch && !closeNeedsAttention &&
                        result.Status is not (ExecutionStatus.Verified or ExecutionStatus.Rejected or ExecutionStatus.FileFailed or ExecutionStatus.ExecutionFailed))
                        return End(result.Status, result.Message, result.Failure);
                    if (token.IsCancellationRequested) return Stopped();
                    if (result.Status != ExecutionStatus.Verified && ++failures >= limits.MaxFailures)
                        return Exhausted("Failure budget reached. KYNOVELT stopped further actions.");
                    if (scrollBoundary || rediscoverAfterLaunch || closeNeedsAttention) reobserveDesktop = FailureKind.Validation;
                    if (scrollBoundary || rediscoverAfterLaunch || closeNeedsAttention || result.Status == ExecutionStatus.Rejected) ineffective.Add((call.Name, call.Arguments));
                    names.TryGetValue(call.Name, out var callSchema);
                    var returned = ToolFeedback.From(result, callSchema);
                    if (unified && result.Status == ExecutionStatus.ExecutionFailed && call.Name == "cli.run")
                        returned = returned with { Recovery = "Inspect stdout and stderr, correct the source, then rerun the command. Do not retry unchanged failures." };
                    feedback.Add(returned);
                }
                if (imageReview == null) exchanges.Add(new(reply, feedback.AsReadOnly()));
                if ((captureForRecovery || captureForHandoff) && turn < limits.MaxTurns && attemptedCalls < limits.MaxActions &&
                    claims.Count < budget.MaxSteps)
                {
                    if (waitToContinue != null) await waitToContinue(token);
                    attemptedCalls++;
                    const string capture = "desktop.capture_screen";
                    progress?.Report(new(turn, null) { ActiveTool = capture });
                    if (captureForHandoff) await Task.Delay(300, token);
                    var recovered = await DispatchAsync(new($"host-monitor-{Guid.NewGuid():N}", capture, "{}"), token, fromAgent: true);
                    var action = new AgentAction(capture, recovered);
                    results.Add(action);
                    progress?.Report(new(turn, null, action));
                    currentObjective = recovered is { Status: ExecutionStatus.Verified, ModelData.Length: > 0 and <= 2048 }
                        ? objective.Text + (captureForHandoff
                            ? "\n\nExecution update: Inspect the attached monitor frame and verify the last action. If the requested profile picker is visible, click the matching card. If navigationRequested is true, verify the resulting page before doing anything else. For a pending search once the correct browser is ready, use its target and obs for Ctrl+L, type the query and press Enter. Monitor metadata: "
                            : "\n\nExecution update: Inspect the fresh recovery monitor frame if available and verify the previous action before choosing the next step. Recovery monitor metadata: ") + recovered.ModelData
                        : objective.Text + "\n\nExecution update: The automatic recovery capture did not succeed. Rediscover or focus the target and capture again before retrying input.";
                }
            }
            return Exhausted("Provider-turn budget reached.");
        }
        catch (OperationCanceledException) { return Stopped(); }
        catch (AgentLimitException ex) { return Exhausted(ex.Message); }
        catch (ProviderFailure ex) { return End(ExecutionStatus.ProviderFailed, ex.Message, ex.Kind); }
        catch (RejectedRequest ex) { return End(ExecutionStatus.Rejected, ex.Message, ex.Failure); }
        finally
        {
            lock (gate)
            {
                orchestrating = false;
                if (State == TaskState.Active) state = TaskState.Completed;
            }
        }
    }

    private const string SupersededObservationJson = """{"superseded":true}""";

    private static bool IsWindowClose(string name) => name is "desktop.close_window" or "desktop.close_app";

    private static bool IsDesktopInput(string name) => name is "pointer.act" or "keyboard.act" or "window.invoke" or
        "window.click" or "window.enter_text" or "window.set_state" or "desktop.click" or "desktop.double_click" or
        "desktop.move" or "desktop.scroll" or "desktop.drag" or "desktop.right_click" or
        "desktop.switch_window" or "desktop.close_window" or "desktop.close_app";

    private static bool CompactSupersededObservations(List<AgentExchange> exchanges, Func<bool> withinBudget)
    {
        if (exchanges.Count == 0) return false;
        (int Exchange, int Call)? latestList = null;
        (int Exchange, int Call)? latestUi = null;
        for (int ei = 0; ei < exchanges.Count; ei++)
        {
            var exchange = exchanges[ei];
            int count = Math.Min(exchange.Reply.Calls.Count, exchange.Results.Count);
            for (int ci = 0; ci < count; ci++)
            {
                if (!exchange.Results[ci].Verified) continue;
                string name = exchange.Reply.Calls[ci].Name;
                if (name == "window.list") latestList = (ei, ci);
                else if (name is "window.observe" or "ui.tree" or "screen.observe" or "desktop.capture_screen") latestUi = (ei, ci);
            }
        }

        bool changed = false;
        for (int ei = 0; ei < exchanges.Count; ei++)
        {
            var exchange = exchanges[ei];
            int count = Math.Min(exchange.Reply.Calls.Count, exchange.Results.Count);
            for (int ci = 0; ci < count; ci++)
            {
                var result = exchange.Results[ci];
                if (!result.Verified || string.IsNullOrEmpty(result.Data) || result.Data == SupersededObservationJson) continue;
                string name = exchange.Reply.Calls[ci].Name;
                bool superseded = (name == "window.list" && latestList is { } l && (ei, ci) != l) ||
                                  (name is "window.observe" or "ui.tree" or "screen.observe" or "desktop.capture_screen" && latestUi is { } u && (ei, ci) != u);
                if (!superseded) continue;
                if (System.Text.Encoding.UTF8.GetByteCount(result.Data) <= System.Text.Encoding.UTF8.GetByteCount(SupersededObservationJson))
                    continue;
                var updatedResults = exchange.Results.ToArray();
                updatedResults[ci] = result with { Data = SupersededObservationJson };
                exchange = exchange with { Results = Array.AsReadOnly(updatedResults) };
                exchanges[ei] = exchange;
                changed = true;
                if (withinBudget()) return true;
            }
        }
        return changed;
    }

    private static int Size<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value).Length;
}

public sealed class AgentLimitException(string message) : Exception(message);
