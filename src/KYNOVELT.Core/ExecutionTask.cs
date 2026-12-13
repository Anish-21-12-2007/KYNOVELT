namespace KYNOVELT.Core;

// One host-owned user task. Multiple submissions share one budget and replay ledger.
// Dispose after active submissions have returned; Stop is safe during execution.
public sealed partial class ExecutionTask : IEmergencyStop, IDisposable
{
    private readonly object gate = new();
    private readonly ExecutionBudget budget;
    private readonly IToolRegistry tools;
    private readonly IActionPolicy policy;
    private readonly IApprovalChannel approval;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource stop = new();
    private readonly CancellationTokenSource deadline;
    private readonly HashSet<string> claims = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, ActionState> actions = [];
    private readonly List<ExecutionEvent> events = [];
    private readonly Dictionary<Guid, (string Tool, PermissionMode Mode, PolicyDecision Decision)> decisions = [];
    private readonly Func<string, CancellationToken, Task>? prepareAuthorizedTool;
    private int pendingTurns;
    private int turns;
    private TaskState state = TaskState.Active;
    public Guid Id { get; }
    public DateTimeOffset Deadline { get; }
    public IReadOnlyList<ExecutionEvent> Events { get { lock (gate) return events.ToArray(); } }
    public TaskState State
    {
        get { lock (gate) return state == TaskState.Active && deadline.IsCancellationRequested ? TaskState.Expired : state; }
    }

    public ExecutionTask(IToolRegistry tools, IActionPolicy policy, IApprovalChannel approval,
        ExecutionBudget budget, TimeProvider? clock = null, Guid? taskId = null,
        Func<string, CancellationToken, Task>? prepareAuthorizedTool = null)
    {
        if (budget.MaxSteps is < 1 or > 10000 || budget.Duration <= TimeSpan.Zero || budget.Duration > TimeSpan.FromDays(1) ||
            budget.ApprovalWindow <= TimeSpan.Zero || budget.ApprovalWindow > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(budget));
        Id = taskId ?? Guid.NewGuid();
        this.tools = tools;
        this.prepareAuthorizedTool = prepareAuthorizedTool;
        this.policy = policy;
        this.approval = approval;
        this.budget = budget;
        this.clock = clock ?? TimeProvider.System;
        Deadline = this.clock.GetUtcNow() + budget.Duration;
        deadline = new CancellationTokenSource(budget.Duration, this.clock);
    }

    public void Complete()
    {
        lock (gate)
        {
            if (State != TaskState.Active || orchestrating || pendingTurns != 0 || actions.Values.Any(s => s is ActionState.Proposed or
                ActionState.AwaitingApproval or ActionState.Approved or ActionState.Running))
                throw new InvalidOperationException("Only an active task without pending actions can complete.");
            state = TaskState.Completed;
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            if (State != TaskState.Active) return;
            state = TaskState.Stopped;
        }
        stop.Cancel();
    }

    public async Task<ToolResult> RunTurnAsync(UserInstruction instruction, IAiProvider provider,
        TimeSpan networkTimeout, CancellationToken cancellation)
    {
        if (networkTimeout <= TimeSpan.Zero || networkTimeout > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(networkTimeout));
        lock (gate)
        {
            if (State == TaskState.Expired) return Limit("Task time budget exhausted.");
            if (State != TaskState.Active || cancellation.IsCancellationRequested) return Cancelled();
            if (orchestrating) return Limit("A multi-step objective is already active.");
            if (turns >= budget.MaxSteps || claims.Count >= budget.MaxSteps) return Limit("Task step limit reached.");
            turns++;
            pendingTurns++;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, deadline.Token, cancellation);
            var result = await Interaction.RunAsync(instruction, provider, networkTimeout, DispatchAsync, linked.Token);
            return result.Status == ExecutionStatus.Cancelled && deadline.IsCancellationRequested
                ? Limit("Task time budget exhausted.") : result;
        }
        finally { lock (gate) pendingTurns--; }
    }

    public Task<ToolResult> DispatchAsync(ToolRequest call, CancellationToken cancellation)
        => DispatchAsync(call, cancellation, fromAgent: false);

    private async Task<ToolResult> DispatchAsync(ToolRequest call, CancellationToken cancellation, bool fromAgent)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stop.Token, deadline.Token);
        Guid id = Guid.NewGuid();
        lock (gate)
        {
            if (State == TaskState.Expired) return Limit("Task time budget exhausted.");
            if (State != TaskState.Active || run.IsCancellationRequested) return Cancelled();
            if (orchestrating && !fromAgent) return Limit("The active objective owns action scheduling.");
            if (string.IsNullOrWhiteSpace(call.Id) || call.Id.Length > 256)
                return new(ExecutionStatus.Rejected, "Invalid tool-call identifier.", Failure: FailureKind.Validation);
            if (claims.Contains(call.Id))
                return new(ExecutionStatus.Duplicate, "Tool request already processed.", Failure: FailureKind.Duplicate);
            if (claims.Count >= budget.MaxSteps) return Limit("Task step limit reached.");
            claims.Add(call.Id);
            actions.Add(id, ActionState.Proposed);
            Log(id, ActionState.Proposed, FailureKind.None);
        }

        ApprovalRequest? request = null;
        ToolResult Finish(ActionState next, ToolResult result)
        {
            Transition(id, next, result.Failure);
            return result with { Identity = new(Id, id) };
        }
        bool running = false;
        try
        {
            if (fromAgent)
            {
                using var json = System.Text.Json.JsonDocument.Parse(call.Arguments, FileCreationSchema.JsonOptions);
                if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                    throw new RejectedRequest("Expected a JSON object for tool arguments.");
            }
            var tool = tools.Resolve(call.Name);
            var details = tool.Validate(call.Arguments, run.Token);
            if (fromAgent && !tool.Schema.AllowRepeatedExecution && !effects.Add((call.Name, details)))
                return Finish(ActionState.Failed, new(ExecutionStatus.Duplicate, "Repeated action suppressed.", Failure: FailureKind.Duplicate));
            var action = new ActionBinding(Id, id, call.Name, tool.Risk, details);
            run.Token.ThrowIfCancellationRequested();
            request = policy.Evaluate(action, budget.ApprovalWindow);
            lock (gate) decisions.Add(id, (tool.Schema.Name, request.Mode, request.Decision));
            ApprovalResponse? receipt = null;
            if (request.Decision == PolicyDecision.Review)
            {
                Transition(id, ActionState.AwaitingApproval);
                using var timer = new CancellationTokenSource(budget.ApprovalWindow, clock);
                using var review = CancellationTokenSource.CreateLinkedTokenSource(run.Token, timer.Token);
                try
                {
                    receipt = await approval.ReviewAsync(request, review.Token).WaitAsync(review.Token);
                    review.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (!run.IsCancellationRequested && timer.IsCancellationRequested)
                {
                    return Finish(ActionState.Denied, new(ExecutionStatus.ApprovalTimedOut, "User approval timed out.", Failure: FailureKind.ApprovalExpired));
                }
            }

            run.Token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (State != TaskState.Active) throw new OperationCanceledException();
                if (request.Decision == PolicyDecision.Review && request.ExpiresAt <= clock.GetUtcNow())
                    return Finish(ActionState.Denied, new(ExecutionStatus.ApprovalTimedOut, "User approval timed out.", Failure: FailureKind.ApprovalExpired));
                if (request.Decision == PolicyDecision.Review && receipt == null)
                    return Finish(ActionState.Denied, new(ExecutionStatus.Denied, "User denied the action.", Failure: FailureKind.UserDenied));
                if (request.Decision == PolicyDecision.Deny || !policy.Consume(request, action, receipt))
                    return Finish(ActionState.Denied, new(ExecutionStatus.Denied, "Permission denied. No action executed.", Failure: FailureKind.ScopeOrPermission));
                Transition(id, ActionState.Approved);
                run.Token.ThrowIfCancellationRequested();
                Transition(id, ActionState.Running);
                running = true;
            }
            if (prepareAuthorizedTool != null)
            {
                await prepareAuthorizedTool(call.Name, run.Token);
                run.Token.ThrowIfCancellationRequested();
            }
            var result = await tool.ExecuteAsync(details, new(new(Id, id), Deadline, run.Token));
            if (result.Status == ExecutionStatus.Verified && result.Evidence is { } evidence &&
                evidence.Target == details.Target && !string.IsNullOrWhiteSpace(evidence.Method))
                return Finish(ActionState.Verified, result);
            // A trusted tool can explicitly report that its final identity or cancellation check
            // blocked the effect. Thrown failures after dispatch still leave the effect uncertain.
            if (result.Status == ExecutionStatus.Rejected && result.Failure is FailureKind.Validation or FailureKind.ScopeOrPermission or
                FailureKind.DesktopFocusChanged or FailureKind.DesktopFocusUnavailable or FailureKind.DesktopElevationMismatch)
                return Finish(ActionState.Failed, result);
            if (result.Status == ExecutionStatus.Cancelled && result.Failure == FailureKind.Cancelled)
                return Finish(ActionState.Cancelled, result);
            if (result.Status is ExecutionStatus.FileFailed or ExecutionStatus.ExecutionFailed)
                return Finish(ActionState.Failed, result with { Failure = FailureKind.Execution });
            if (tool.Schema.Name == "application.launch" && result is
                { Status: ExecutionStatus.Unverified, Evidence: ApplicationLaunchEvidence { Outcome: "Failed" } launch } &&
                launch.Target == details.Target)
                return Finish(ActionState.Unverified, result);
            return Finish(ActionState.Unverified, new(ExecutionStatus.Unverified,
                result.Status == ExecutionStatus.Unverified ? result.Message : "Independent verification evidence is missing.",
                Failure: FailureKind.Verification)
            {
                PointerEffect = result.Status == ExecutionStatus.Unverified && tool.Schema.Name == "pointer.act"
                    ? result.PointerEffect : null
            });
        }
        catch (OperationCanceledException)
        {
            if (running) return Finish(ActionState.Unverified, Interrupted());
            if (deadline.IsCancellationRequested) return Finish(ActionState.Cancelled, Limit("Task time budget exhausted."));
            return Finish(ActionState.Cancelled, Cancelled());
        }
        catch (RejectedRequest ex)
        {
            if (fromAgent && running) return Finish(ActionState.Unverified, Interrupted());
            var lookup = !running && call.Name == "application.launch" ? (ex as ApplicationLookupRejected)?.Lookup : null;
            return Finish(ActionState.Failed, new(ExecutionStatus.Rejected, ex.Message, lookup, Failure: ex.Failure));
        }
        catch (System.Text.Json.JsonException) when (!running)
        {
            return Finish(ActionState.Failed, new(ExecutionStatus.Rejected, "Malformed tool arguments.", Failure: FailureKind.Validation));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Finish(running ? ActionState.Unverified : ActionState.Failed, running ? Interrupted() :
                new(ExecutionStatus.FileFailed, "Windows file access failed.", Failure: FailureKind.Execution));
        }
        catch (Exception)
        {
            return Finish(running ? ActionState.Unverified : ActionState.Failed, running ? Interrupted() :
                new(ExecutionStatus.Rejected, "Local validation or authorization failed.", Failure: FailureKind.Execution));
        }
        finally { if (request != null) policy.Close(request); }
    }

    private static ToolResult Interrupted() => new(ExecutionStatus.Unverified,
        "Action interrupted after dispatch. Inspect the target.", Failure: FailureKind.Verification);
    private static ToolResult Cancelled() => new(ExecutionStatus.Cancelled, "Task cancelled before execution.", Failure: FailureKind.Cancelled);
    private static ToolResult Limit(string message) => new(ExecutionStatus.LimitReached, message, Failure: FailureKind.Budget);

    private void Transition(Guid id, ActionState next, FailureKind failure = FailureKind.None)
    {
        lock (gate)
        {
            bool allowed = actions[id] switch
            {
                ActionState.Proposed => next is ActionState.AwaitingApproval or ActionState.Approved or ActionState.Failed or ActionState.Denied or ActionState.Cancelled,
                ActionState.AwaitingApproval => next is ActionState.Approved or ActionState.Denied or ActionState.Failed or ActionState.Cancelled,
                ActionState.Approved => next is ActionState.Running or ActionState.Cancelled,
                ActionState.Running => next is ActionState.Verified or ActionState.Failed or ActionState.Cancelled or ActionState.Unverified,
                _ => false
            };
            if (!allowed) throw new InvalidOperationException("Invalid action state transition.");
            actions[id] = next;
            Log(id, next, failure);
        }
    }

    private void Log(Guid id, ActionState next, FailureKind failure)
    {
        bool known = decisions.TryGetValue(id, out var decision);
        events.Add(new(events.Count + 1, clock.GetUtcNow(), Id, id, next, failure, known ? decision.Tool : null,
            known ? decision.Mode : null, known ? decision.Decision : null));
    }

    public void Dispose() { Stop(); deadline.Dispose(); stop.Dispose(); }
}
