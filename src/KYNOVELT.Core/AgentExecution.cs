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
    internal static ToolFeedback From(ToolResult result) => new(result.Status.ToString(), result.Failure.ToString(),
        result.Status switch
        {
            ExecutionStatus.Verified => "The application independently verified the result.",
            ExecutionStatus.Rejected => "The application rejected the proposal before execution.",
            ExecutionStatus.FileFailed or ExecutionStatus.ExecutionFailed => "The tool reported a definite failure.",
            _ => "The action did not complete with verified evidence."
        }, result.Status == ExecutionStatus.Verified, (result.Evidence as FileReadbackEvidence)?.BytesCompared,
        result.Status == ExecutionStatus.Verified ? result.ModelData : null,
        result.Status == ExecutionStatus.Verified
            ? (result.Evidence as FilesystemEvidence)?.RecoveryId ?? (result.Evidence as ProjectPatchEvidence)?.RecoveryId
            : null);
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
}

public interface IAgentProvider
{
    Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken cancellation);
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
public sealed record AgentProgress(int Turn, string? ModelUpdate, AgentAction? Action = null);
public sealed record AgentOutcome(ExecutionStatus Status, string Summary, string? ModelReply,
    IReadOnlyList<AgentAction> Actions, FailureKind Failure = FailureKind.None);

public sealed partial class ExecutionTask
{
    public static ExecutionBudget AgentBudget { get; } = new(16, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2));
    private readonly HashSet<(string Tool, ActionDetails Details)> effects = [];
    private bool orchestrating;
    private int admittedActions;

    public async Task<AgentOutcome> RunAgentAsync(UserInstruction objective, IAgentProvider provider,
        IReadOnlyList<ConversationMessage> history, bool nativeFunctions, TimeSpan requestTimeout,
        AgentLimits limits, CancellationToken cancellation, IProgress<AgentProgress>? progress = null,
        IAgentImageReview? imageReview = null, ToolRequest? hostContextReview = null,
        Func<CancellationToken, Task>? waitToContinue = null)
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

        if (objective.Channel != InteractionChannel.Text || string.IsNullOrWhiteSpace(objective.Text))
            return End(ExecutionStatus.Rejected, "A text objective is required.", FailureKind.Validation);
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
            var names = available.ToDictionary(t => t.Name, StringComparer.Ordinal);
            var exchanges = new List<AgentExchange>();
            var context = history.ToList();
            string currentObjective = objective.Text;
            int failures = 0;
            for (int turn = 1; turn <= Math.Min(limits.MaxTurns, budget.MaxSteps); turn++)
            {
                if (waitToContinue != null) await waitToContinue(token);
                token.ThrowIfCancellationRequested();
                AgentRequest Request() => new(currentObjective, context.ToArray(), available, exchanges.ToArray(),
                    limits.MaxContextBytes, limits.MaxOutputBytes) { TaskId = imageReview == null ? Guid.Empty : Id };
                var request = Request();
                // Trim whole older user/assistant pairs before the first request. Once the
                // provider has seen a prefix, keep it and all tool/result pairs intact.
                while (turn == 1 && context.Count >= 2 && Size(request) > limits.MaxContextBytes)
                {
                    context.RemoveRange(0, 2);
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

                progress?.Report(new(turn, null));
                AgentReply reply;
                using (var network = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    network.CancelAfter(requestTimeout);
                    try { reply = await provider.ContinueAsync(request, network.Token).WaitAsync(network.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    { return End(ExecutionStatus.TimedOut, "Provider request timed out.", FailureKind.Provider); }
                    catch (Exception ex) when (ex is HttpRequestException or IOException)
                    { return End(ExecutionStatus.ProviderFailed, "Provider transport failed.", FailureKind.Network); }
                    if (network.IsCancellationRequested && !token.IsCancellationRequested)
                        return End(ExecutionStatus.TimedOut, "Provider request timed out.", FailureKind.Provider);
                }
                token.ThrowIfCancellationRequested();
                if (Size(reply) > limits.MaxOutputBytes)
                    return Exhausted("Provider output exceeded the task limit.");
                if (reply.Calls.Count == 0)
                {
                    if (string.IsNullOrWhiteSpace(reply.Text))
                        return End(ExecutionStatus.ProviderFailed, "Provider returned no final text or action.", FailureKind.Provider);
                    if (results.Count == 0) return End(ExecutionStatus.ConversationalReply, "Text reply received.", reply: reply.Text);
                    if (failures > 0)
                        return End(ExecutionStatus.CompletedWithFailures, "Task ended with failed or rejected actions. Review each outcome.",
                            results.Last(r => r.Result.Status != ExecutionStatus.Verified).Result.Failure, reply.Text);
                    return End(ExecutionStatus.Verified, $"{results.Count} action(s) independently verified.", reply: reply.Text);
                }
                if (available.Length == 0)
                    return End(ExecutionStatus.ProviderFailed, "The current task exposes no native tools.", FailureKind.Capability);
                if (imageReview != null && reply.Calls.Count != 1)
                    return Exhausted("One reviewed image can ground at most one action.");
                int modelActions = admittedActions - (imageReview == null ? 0 : turn) - (hostContextReview == null ? 0 : 1);
                if (reply.Calls.Count > limits.MaxActions - modelActions || reply.Calls.Count > budget.MaxSteps - claims.Count)
                    return Exhausted("The proposed batch exceeded the remaining action budget.");
                if (reply.Calls.Any(c => string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > 256 || claims.Contains(c.Id)) ||
                    reply.Calls.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != reply.Calls.Count)
                    return End(ExecutionStatus.Duplicate, "Invalid or repeated tool-call correlation. No further actions executed.", FailureKind.Duplicate);

                // Reserve room for the whole response and conservative bounded feedback
                // before doing anything that would require a continuation.
                if (Size(request) + Size(reply) + reply.Calls.Sum(call =>
                        names.TryGetValue(call.Name, out var declaration) ? declaration.FeedbackBytes : 768) > limits.MaxContextBytes)
                    return Exhausted("Insufficient context to continue with the complete proposed batch.");
                if (imageReview == null && turn >= Math.Min(limits.MaxTurns, budget.MaxSteps))
                    return Exhausted("No provider turns remain to return action results.");

                if (!string.IsNullOrWhiteSpace(reply.Text))
                    progress?.Report(new(turn, reply.Text.Length > 800 ? reply.Text[..800] : reply.Text));
                var feedback = new List<ToolFeedback>();
                foreach (var call in reply.Calls)
                {
                    if (waitToContinue != null) await waitToContinue(token);
                    token.ThrowIfCancellationRequested();
                    ToolResult result;
                    if (!names.ContainsKey(call.Name))
                    {
                        claims.Add(call.Id);
                        result = new(ExecutionStatus.Rejected, "Tool unavailable for this task.", Failure: FailureKind.Validation);
                    }
                    else result = await DispatchAsync(call, token, fromAgent: true);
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

                    if (result.Status is not (ExecutionStatus.Verified or ExecutionStatus.Rejected or ExecutionStatus.FileFailed or ExecutionStatus.ExecutionFailed))
                        return End(result.Status, result.Message, result.Failure);
                    if (token.IsCancellationRequested) return Stopped();
                    if (result.Status != ExecutionStatus.Verified && ++failures >= limits.MaxFailures)
                        return Exhausted("Failure budget reached. KYNOVELT stopped further actions.");
                    feedback.Add(ToolFeedback.From(result));
                }
                if (imageReview == null) exchanges.Add(new(reply, feedback.AsReadOnly()));
            }
            return Exhausted("Provider-turn budget reached.");
        }
        catch (OperationCanceledException) { return Stopped(); }
        catch (AgentLimitException ex) { return Exhausted(ex.Message); }
        catch (ProviderFailure ex) { return End(ExecutionStatus.ProviderFailed, ex.Message, ex.Kind); }
        catch (RejectedRequest ex) { return End(ExecutionStatus.Rejected, ex.Message, FailureKind.Validation); }
        finally
        {
            lock (gate)
            {
                orchestrating = false;
                if (State == TaskState.Active) state = TaskState.Completed;
            }
        }
    }

    private static int Size<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value).Length;
}

public sealed class AgentLimitException(string message) : Exception(message);
