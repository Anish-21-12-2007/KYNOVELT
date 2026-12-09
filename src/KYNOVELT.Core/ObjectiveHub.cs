namespace KYNOVELT.Core;

public enum AgentRoleKind { Orchestrator, Code, Browser, System, Research, Voice, ComputerUse }

public enum AgentRunStatus
{
    Queued,
    Running,
    Paused,
    WaitingForApproval,
    Completed,
    PartiallyCompleted,
    Failed,
    Cancelled,
    Stopped
}

public sealed record AgentObjectiveHandle(
    Guid ObjectiveId,
    string Title,
    AgentRoleKind Role,
    DateTimeOffset CreatedAtUtc);

public sealed record AgentStatusSnapshot(
    Guid ObjectiveId,
    string Title,
    AgentRoleKind Role,
    AgentRunStatus Status,
    int CurrentTurn,
    int MaxTurns,
    int VerifiedActions,
    string? LastMessage,
    string? CurrentTool,
    ObjectiveAssessment? Assessment,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    bool IsPaused);

public sealed record HubEvent(
    long Sequence,
    DateTimeOffset Timestamp,
    Guid ObjectiveId,
    AgentRoleKind Role,
    AgentRunStatus Status,
    string Message);

// Coordinates multiple concurrent independent objectives across specialized roles,
// enforcing PerformanceProfile concurrency budgets, individual pause/resume/cancel,
// and a shared authoritative Emergency Stop latch.
public sealed class ObjectiveHub : IEmergencyStop, IDisposable
{
    private const int MaxRetainedRuns = 128;
    private const int MaxRetainedEvents = 500;

    private readonly object gate = new();
    private readonly PerformanceProfileController profiles;
    private readonly TimeProvider clock;
    private readonly Dictionary<Guid, ObjectiveEntry> runs = [];
    private readonly Dictionary<(Guid ObjectiveId, AgentRoleKind Role), RoleActivityState> roleActivities = [];
    private readonly List<Guid> order = [];
    private readonly List<HubEvent> events = [];
    private readonly List<IEmergencyStop> stopSinks = [];
    private int activeSlots;
    private long nextSequence;
    private bool emergencyStopped;
    private bool disposed;

    public ObjectiveHub(PerformanceProfileController? profiles = null, TimeProvider? clock = null)
    {
        this.profiles = profiles ?? new PerformanceProfileController();
        this.clock = clock ?? TimeProvider.System;
    }

    public bool IsEmergencyStopped { get { lock (gate) return emergencyStopped; } }
    public PerformanceProfileController Profiles => profiles;

    public event Action<AgentStatusSnapshot>? SnapshotChanged;
    public event Action<AgentStatusSnapshot>? RoleActivityChanged;
    public event Action<HubEvent>? EventLogged;
    public event Action? EmergencyStopped;

    public static AgentRoleKind ClassifyToolRole(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return AgentRoleKind.Orchestrator;
        string lower = toolName.Trim().ToLowerInvariant();
        if (lower.StartsWith("browser.", StringComparison.Ordinal))
            return AgentRoleKind.Browser;
        if (lower.StartsWith("project.", StringComparison.Ordinal) ||
            lower.StartsWith("filesystem.", StringComparison.Ordinal) ||
            lower.StartsWith("file.", StringComparison.Ordinal))
            return AgentRoleKind.Code;
        if (lower.StartsWith("ui.", StringComparison.Ordinal) ||
            lower.StartsWith("pointer.", StringComparison.Ordinal) ||
            lower.StartsWith("keyboard.", StringComparison.Ordinal) ||
            lower.StartsWith("window.", StringComparison.Ordinal) ||
            lower.StartsWith("desktop.", StringComparison.Ordinal) ||
            lower.StartsWith("screen.", StringComparison.Ordinal) ||
            lower.StartsWith("terminal.", StringComparison.Ordinal) ||
            lower.StartsWith("process.", StringComparison.Ordinal) ||
            lower.StartsWith("application.", StringComparison.Ordinal))
            return AgentRoleKind.System;
        if (lower.StartsWith("memory.", StringComparison.Ordinal) ||
            lower.StartsWith("skill.", StringComparison.Ordinal))
            return AgentRoleKind.Orchestrator;
        return AgentRoleKind.Orchestrator;
    }

    public static AgentRoleKind MapToolToRole(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return AgentRoleKind.Orchestrator;
        string lower = toolName.Trim().ToLowerInvariant();
        if (lower.StartsWith("browser.", StringComparison.Ordinal))
            return AgentRoleKind.Browser;
        if (lower.StartsWith("filesystem.", StringComparison.Ordinal) ||
            lower.StartsWith("file.", StringComparison.Ordinal) ||
            lower.StartsWith("project.", StringComparison.Ordinal) ||
            lower.StartsWith("terminal.", StringComparison.Ordinal) ||
            lower.StartsWith("process.", StringComparison.Ordinal))
            return AgentRoleKind.Code;
        if (lower.StartsWith("window.", StringComparison.Ordinal) ||
            lower.StartsWith("desktop.", StringComparison.Ordinal) ||
            lower.StartsWith("ui.", StringComparison.Ordinal) ||
            lower.StartsWith("screen.", StringComparison.Ordinal) ||
            lower.StartsWith("pointer.", StringComparison.Ordinal) ||
            lower.StartsWith("keyboard.", StringComparison.Ordinal) ||
            lower.StartsWith("application.", StringComparison.Ordinal))
            return AgentRoleKind.ComputerUse;
        return AgentRoleKind.Orchestrator;
    }

    public IProgress<AgentProgress> CreateProgressObserver(
        Guid objectiveId,
        string title,
        AgentRoleKind primaryRole = AgentRoleKind.Orchestrator,
        int maxTurns = 8) =>
        new SynchronousProgress(p => ReportTaskProgress(objectiveId, title, p, primaryRole, maxTurns));

    public void ReportTaskProgress(
        Guid objectiveId,
        string title,
        AgentProgress progress,
        AgentRoleKind primaryRole = AgentRoleKind.Orchestrator,
        int maxTurns = 8)
    {
        ArgumentNullException.ThrowIfNull(progress);
        string safeTitle = string.IsNullOrWhiteSpace(title) ? "Objective" : title.Trim();
        int effectiveMaxTurns = Math.Max(1, maxTurns);
        var toEmit = new List<AgentStatusSnapshot>();

        lock (gate)
        {
            if (disposed) return;
            var primary = GetOrCreateRoleStateLocked(objectiveId, primaryRole, safeTitle, effectiveMaxTurns);
            primary.Status = AgentRunStatus.Running;
            primary.CurrentTurn = Math.Max(primary.CurrentTurn, progress.Turn);

            if (!string.IsNullOrWhiteSpace(progress.ActiveTool))
            {
                string toolName = progress.ActiveTool.Trim();
                var toolRole = MapToolToRole(toolName);
                primary.CurrentTool = toolName;
                if (toolRole == primaryRole)
                {
                    primary.LastMessage = $"Running {toolName}";
                }
                else
                {
                    primary.LastMessage = $"Dispatching {toolName} ({toolRole})";
                    var sub = GetOrCreateRoleStateLocked(objectiveId, toolRole, safeTitle, effectiveMaxTurns);
                    sub.Status = AgentRunStatus.Running;
                    sub.CurrentTurn = Math.Max(sub.CurrentTurn, progress.Turn);
                    sub.CurrentTool = toolName;
                    sub.LastMessage = $"Running {toolName}";
                    toEmit.Add(sub.ToSnapshot());
                }
                toEmit.Add(primary.ToSnapshot());
            }
            else if (progress.Action is { } act)
            {
                var toolRole = MapToolToRole(act.Name);
                bool verified = act.Result.Status == ExecutionStatus.Verified && act.Result.Evidence is not ClarificationEvidence;
                string summary = $"{act.Name}: {act.Result.Status}";
                primary.CurrentTool = act.Name;
                if (verified) primary.VerifiedActions++;
                primary.LastMessage = summary;

                if (toolRole != primaryRole)
                {
                    var sub = GetOrCreateRoleStateLocked(objectiveId, toolRole, safeTitle, effectiveMaxTurns);
                    sub.Status = AgentRunStatus.Running;
                    sub.CurrentTurn = Math.Max(sub.CurrentTurn, progress.Turn);
                    sub.CurrentTool = act.Name;
                    if (verified) sub.VerifiedActions++;
                    sub.LastMessage = summary;
                    toEmit.Add(sub.ToSnapshot());
                }
                toEmit.Add(primary.ToSnapshot());
                AppendEventLocked(objectiveId, toolRole, AgentRunStatus.Running, summary);
            }
            else if (!string.IsNullOrWhiteSpace(progress.ModelUpdate))
            {
                primary.LastMessage = progress.ModelUpdate;
                toEmit.Add(primary.ToSnapshot());
            }
            else if (progress.Turn > 0 && string.IsNullOrWhiteSpace(progress.StreamDelta))
            {
                primary.CurrentTool = null;
                primary.LastMessage = $"Turn {progress.Turn} requesting provider";
                toEmit.Add(primary.ToSnapshot());
            }
        }

        foreach (var snap in toEmit)
            EmitActivitySnapshot(snap);
    }

    public void ReportTaskCompleted(
        Guid objectiveId,
        string title,
        AgentOutcome outcome,
        AgentRoleKind primaryRole = AgentRoleKind.Orchestrator,
        int maxTurns = 8)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        string safeTitle = string.IsNullOrWhiteSpace(title) ? "Objective" : title.Trim();
        int effectiveMaxTurns = Math.Max(1, maxTurns);
        var assessment = ObjectiveAssessment.From(objectiveId, outcome);
        var toEmit = new List<AgentStatusSnapshot>();
        var now = clock.GetUtcNow();

        lock (gate)
        {
            if (disposed) return;
            var terminalStatus = MapOutcomeStatus(outcome, assessment, emergencyStopped);
            var primary = GetOrCreateRoleStateLocked(objectiveId, primaryRole, safeTitle, effectiveMaxTurns);
            primary.Status = terminalStatus;
            primary.Assessment = assessment;
            primary.CurrentTool = null;
            primary.FinishedAtUtc = now;
            primary.LastMessage = string.IsNullOrWhiteSpace(outcome.ModelReply) ? assessment.Summary : outcome.ModelReply;
            toEmit.Add(primary.ToSnapshot());

            var keys = roleActivities.Keys.Where(k => k.ObjectiveId == objectiveId).ToList();
            foreach (var key in keys)
            {
                var state = roleActivities[key];
                roleActivities.Remove(key);
                if (key.Role == primaryRole) continue;
                state.Status = terminalStatus;
                state.Assessment = assessment;
                state.CurrentTool = null;
                state.FinishedAtUtc = now;
                toEmit.Add(state.ToSnapshot());
            }

            AppendEventLocked(objectiveId, primaryRole, terminalStatus, $"Objective ended: {terminalStatus}.");
        }

        foreach (var snap in toEmit)
            EmitActivitySnapshot(snap);
    }

    public void RegisterStopSink(IEmergencyStop sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (gate)
        {
            if (!stopSinks.Contains(sink))
                stopSinks.Add(sink);
        }
    }

    public AgentObjectiveHandle StartObjective(
        string title,
        AgentRoleKind role,
        ExecutionTask task,
        UserInstruction instruction,
        IAgentProvider provider,
        IReadOnlyList<ConversationMessage> history,
        bool nativeFunctions,
        TimeSpan requestTimeout,
        AgentLimits? limits = null,
        IAgentImageReview? imageReview = null,
        ToolRequest? hostContextReview = null,
        Func<AgentRequest, CancellationToken, Task<ApprovedAgentImage?>>? turnImageReview = null,
        Action<ProviderTextDelta>? onStreamDelta = null,
        IProgress<AgentProgress>? extraProgress = null,
        string? reasoningEffort = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(history);

        var budget = profiles.Budget;
        var effectiveLimits = limits ?? budget.ToAgentLimits();
        var now = clock.GetUtcNow();
        var cts = new CancellationTokenSource();
        var entry = new ObjectiveEntry(
            task.Id,
            title.Trim(),
            role,
            task,
            effectiveLimits.MaxTurns,
            now,
            cts);

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (emergencyStopped)
                throw new RejectedRequest("Emergency stop is active. Reset before starting new objectives.", FailureKind.Cancelled);

            EvictCompletedIfNeededLocked();
            runs.Add(entry.Id, entry);
            order.Add(entry.Id);
            AppendEventLocked(entry.Id, role, AgentRunStatus.Queued, $"Objective queued ({role}).");
        }

        SnapshotChanged?.Invoke(entry.ToSnapshot());

        entry.Completion = Task.Run(async () =>
        {
            bool acquiredSlot = false;
            try
            {
                await AcquireSlotAsync(entry, cts.Token).ConfigureAwait(false);
                acquiredSlot = true;

                UpdateEntry(entry, e =>
                {
                    e.Status = e.IsPaused ? AgentRunStatus.Paused : AgentRunStatus.Running;
                    e.LastMessage = "Executing objective.";
                }, "Objective started.");

                var progress = new SynchronousProgress(p =>
                {
                    extraProgress?.Report(p);
                    AgentStatusSnapshot? subRoleSnap = null;
                    UpdateEntry(entry, e =>
                    {
                        e.CurrentTurn = Math.Max(e.CurrentTurn, p.Turn);
                        if (!string.IsNullOrWhiteSpace(p.ActiveTool))
                        {
                            string toolName = p.ActiveTool.Trim();
                            e.CurrentTool = toolName;
                            e.LastMessage = $"Running {toolName}";
                            var toolRole = MapToolToRole(toolName);
                            if (toolRole != e.Role)
                            {
                                var sub = GetOrCreateRoleStateLocked(entry.Id, toolRole, entry.Title, entry.MaxTurns);
                                sub.Status = AgentRunStatus.Running;
                                sub.CurrentTurn = Math.Max(sub.CurrentTurn, p.Turn);
                                sub.CurrentTool = toolName;
                                sub.LastMessage = $"Running {toolName}";
                                subRoleSnap = sub.ToSnapshot();
                            }
                        }
                        else if (p.Action is { } act)
                        {
                            e.CurrentTool = act.Name;
                            bool verified = act.Result.Status == ExecutionStatus.Verified && act.Result.Evidence is not ClarificationEvidence;
                            if (verified) e.VerifiedActions++;
                            e.LastMessage = $"{act.Name}: {act.Result.Status}";
                            var toolRole = MapToolToRole(act.Name);
                            if (toolRole != e.Role)
                            {
                                var sub = GetOrCreateRoleStateLocked(entry.Id, toolRole, entry.Title, entry.MaxTurns);
                                sub.Status = AgentRunStatus.Running;
                                sub.CurrentTurn = Math.Max(sub.CurrentTurn, p.Turn);
                                sub.CurrentTool = act.Name;
                                if (verified) sub.VerifiedActions++;
                                sub.LastMessage = $"{act.Name}: {act.Result.Status}";
                                subRoleSnap = sub.ToSnapshot();
                                AppendEventLocked(entry.Id, toolRole, AgentRunStatus.Running, sub.LastMessage);
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(p.ModelUpdate))
                        {
                            e.LastMessage = p.ModelUpdate;
                        }
                    });
                    if (subRoleSnap != null)
                        EmitActivitySnapshot(subRoleSnap);
                });

                var outcome = await task.RunAgentAsync(
                    instruction,
                    provider,
                    history,
                    nativeFunctions,
                    requestTimeout,
                    effectiveLimits,
                    cts.Token,
                    progress,
                    imageReview,
                    hostContextReview,
                    waitToContinue: token => entry.WaitWhilePausedAsync(token),
                    turnImageReview: turnImageReview,
                    onStreamDelta: onStreamDelta,
                    reasoningEffort: reasoningEffort).ConfigureAwait(false);

                var assessment = ObjectiveAssessment.From(task.Id, outcome);
                var terminalStatus = MapOutcomeStatus(outcome, assessment, entry.WasStoppedByEmergency);
                UpdateEntry(entry, e =>
                {
                    e.Status = terminalStatus;
                    e.Assessment = assessment;
                    e.CurrentTool = null;
                    e.FinishedAtUtc = clock.GetUtcNow();
                    e.LastMessage = string.IsNullOrWhiteSpace(outcome.ModelReply) ? assessment.Summary : outcome.ModelReply;
                }, $"Objective ended: {terminalStatus}.");
                FinishSubRoles(entry.Id, terminalStatus, assessment);
                return outcome;
            }
            catch (OperationCanceledException)
            {
                var outcome = new AgentOutcome(
                    ExecutionStatus.Cancelled,
                    entry.WasStoppedByEmergency ? "Stopped by Emergency Stop." : "Objective cancelled.",
                    null,
                    [],
                    FailureKind.Cancelled);
                var terminalStatus = entry.WasStoppedByEmergency ? AgentRunStatus.Stopped : AgentRunStatus.Cancelled;
                UpdateEntry(entry, e =>
                {
                    e.Status = terminalStatus;
                    e.CurrentTool = null;
                    e.FinishedAtUtc = clock.GetUtcNow();
                    e.LastMessage = outcome.Summary;
                }, outcome.Summary);
                FinishSubRoles(entry.Id, terminalStatus, null);
                return outcome;
            }
            catch (Exception ex)
            {
                var outcome = new AgentOutcome(
                    ExecutionStatus.ExecutionFailed,
                    ex.Message,
                    null,
                    [],
                    FailureKind.Execution);
                UpdateEntry(entry, e =>
                {
                    e.Status = AgentRunStatus.Failed;
                    e.CurrentTool = null;
                    e.FinishedAtUtc = clock.GetUtcNow();
                    e.LastMessage = ex.Message;
                }, $"Objective failed: {ex.Message}");
                FinishSubRoles(entry.Id, AgentRunStatus.Failed, null);
                return outcome;
            }
            finally
            {
                if (acquiredSlot)
                {
                    lock (gate)
                    {
                        activeSlots = Math.Max(0, activeSlots - 1);
                        Monitor.PulseAll(gate);
                    }
                }
                cts.Dispose();
            }
        });

        return new AgentObjectiveHandle(entry.Id, entry.Title, entry.Role, now);
    }

    public Task<AgentOutcome> WaitForObjectiveAsync(Guid objectiveId, CancellationToken cancellation = default)
    {
        ObjectiveEntry? entry;
        lock (gate) runs.TryGetValue(objectiveId, out entry);
        if (entry == null)
            throw new KeyNotFoundException($"Objective '{objectiveId}' was not found.");
        return entry.Completion.WaitAsync(cancellation);
    }

    public bool Pause(Guid objectiveId)
    {
        ObjectiveEntry? entry;
        lock (gate)
        {
            if (!runs.TryGetValue(objectiveId, out entry) || entry.IsTerminal) return false;
            if (!entry.SetPaused(true)) return false;
            entry.Status = AgentRunStatus.Paused;
            entry.LastMessage = "Paused by user.";
            AppendEventLocked(entry.Id, entry.Role, AgentRunStatus.Paused, "Objective paused.");
        }
        SnapshotChanged?.Invoke(entry.ToSnapshot());
        return true;
    }

    public bool Resume(Guid objectiveId)
    {
        ObjectiveEntry? entry;
        lock (gate)
        {
            if (emergencyStopped || !runs.TryGetValue(objectiveId, out entry) || entry.IsTerminal) return false;
            if (!entry.SetPaused(false)) return false;
            entry.Status = entry.HasStarted ? AgentRunStatus.Running : AgentRunStatus.Queued;
            entry.LastMessage = "Resumed by user.";
            AppendEventLocked(entry.Id, entry.Role, entry.Status, "Objective resumed.");
        }
        SnapshotChanged?.Invoke(entry.ToSnapshot());
        return true;
    }

    public bool Cancel(Guid objectiveId)
    {
        ObjectiveEntry? entry;
        lock (gate)
        {
            if (!runs.TryGetValue(objectiveId, out entry) || entry.IsTerminal) return false;
            AppendEventLocked(entry.Id, entry.Role, AgentRunStatus.Cancelled, "Cancellation requested.");
        }
        entry.Cancel(byEmergencyStop: false);
        return true;
    }

    public void Stop()
    {
        List<ObjectiveEntry> active;
        List<IEmergencyStop> sinks;
        lock (gate)
        {
            if (disposed) return;
            emergencyStopped = true;
            active = runs.Values.Where(r => !r.IsTerminal).ToList();
            sinks = stopSinks.ToList();
            foreach (var entry in active)
                AppendEventLocked(entry.Id, entry.Role, AgentRunStatus.Stopped, "Halted by global Emergency Stop.");
            Monitor.PulseAll(gate);
        }

        foreach (var entry in active)
            entry.Cancel(byEmergencyStop: true);

        foreach (var sink in sinks)
        {
            try { sink.Stop(); } catch { }
        }

        EmergencyStopped?.Invoke();
    }

    public void ResetEmergencyStop()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            emergencyStopped = false;
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (gate)
                return runs.Values.Count(r => r.Status is AgentRunStatus.Running or AgentRunStatus.WaitingForApproval or AgentRunStatus.Paused);
        }
    }

    public int QueuedCount
    {
        get
        {
            lock (gate)
                return runs.Values.Count(r => r.Status == AgentRunStatus.Queued);
        }
    }

    public IReadOnlyList<AgentStatusSnapshot> GetSnapshots()
    {
        lock (gate)
            return order.Select(id => runs[id].ToSnapshot()).ToArray();
    }

    public IReadOnlyList<AgentStatusSnapshot> GetActiveSnapshots()
    {
        lock (gate)
            return order.Select(id => runs[id]).Where(r => !r.IsTerminal).Select(r => r.ToSnapshot()).ToArray();
    }

    public IReadOnlyList<AgentStatusSnapshot> GetRoleActivitySnapshots()
    {
        lock (gate)
            return roleActivities.Values.Select(r => r.ToSnapshot()).ToArray();
    }

    public int ClearCompleted()
    {
        lock (gate)
        {
            int removed = 0;
            for (int i = order.Count - 1; i >= 0; i--)
            {
                var id = order[i];
                if (runs.TryGetValue(id, out var entry) && entry.IsTerminal)
                {
                    order.RemoveAt(i);
                    runs.Remove(id);
                    removed++;
                }
            }
            return removed;
        }
    }

    public AgentStatusSnapshot? GetSnapshot(Guid objectiveId)
    {
        lock (gate)
            return runs.TryGetValue(objectiveId, out var entry) ? entry.ToSnapshot() : null;
    }

    public IReadOnlyList<HubEvent> GetEvents(long sinceSequence = 0)
    {
        lock (gate)
            return events.Where(e => e.Sequence > sinceSequence).ToArray();
    }

    private Task AcquireSlotAsync(ObjectiveEntry entry, CancellationToken token)
    {
        return Task.Run(() =>
        {
            lock (gate)
            {
                while (!disposed && !emergencyStopped && !token.IsCancellationRequested &&
                       activeSlots >= profiles.Budget.MaxConcurrentObjectives)
                {
                    Monitor.Wait(gate, 250);
                }
                token.ThrowIfCancellationRequested();
                if (emergencyStopped) throw new OperationCanceledException();
                activeSlots++;
                entry.HasStarted = true;
            }
        }, token);
    }

    private void UpdateEntry(ObjectiveEntry entry, Action<ObjectiveEntry> mutate, string? eventMessage = null)
    {
        AgentStatusSnapshot snapshot;
        lock (gate)
        {
            mutate(entry);
            snapshot = entry.ToSnapshot();
            if (eventMessage != null)
                AppendEventLocked(entry.Id, entry.Role, entry.Status, eventMessage);
        }
        SnapshotChanged?.Invoke(snapshot);
    }

    private void EmitActivitySnapshot(AgentStatusSnapshot snapshot)
    {
        SnapshotChanged?.Invoke(snapshot);
        RoleActivityChanged?.Invoke(snapshot);
    }

    private RoleActivityState GetOrCreateRoleStateLocked(Guid objectiveId, AgentRoleKind role, string title, int maxTurns)
    {
        var key = (objectiveId, role);
        if (!roleActivities.TryGetValue(key, out var state))
        {
            state = new RoleActivityState(objectiveId, title, role, maxTurns, clock.GetUtcNow());
            roleActivities[key] = state;
        }
        return state;
    }

    private void FinishSubRoles(Guid objectiveId, AgentRunStatus terminalStatus, ObjectiveAssessment? assessment)
    {
        var toEmit = new List<AgentStatusSnapshot>();
        var now = clock.GetUtcNow();
        lock (gate)
        {
            var keys = roleActivities.Keys.Where(k => k.ObjectiveId == objectiveId).ToList();
            foreach (var key in keys)
            {
                var state = roleActivities[key];
                roleActivities.Remove(key);
                state.Status = terminalStatus;
                state.Assessment = assessment;
                state.CurrentTool = null;
                state.FinishedAtUtc = now;
                toEmit.Add(state.ToSnapshot());
            }
        }
        foreach (var snap in toEmit)
            EmitActivitySnapshot(snap);
    }

    private sealed class SynchronousProgress(Action<AgentProgress> report) : IProgress<AgentProgress>
    {
        public void Report(AgentProgress value) => report(value);
    }

    private sealed class RoleActivityState(
        Guid objectiveId,
        string title,
        AgentRoleKind role,
        int maxTurns,
        DateTimeOffset startedAtUtc)
    {
        public Guid ObjectiveId { get; } = objectiveId;
        public string Title { get; } = title;
        public AgentRoleKind Role { get; } = role;
        public int MaxTurns { get; } = maxTurns;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public DateTimeOffset? FinishedAtUtc { get; set; }
        public AgentRunStatus Status { get; set; } = AgentRunStatus.Running;
        public int CurrentTurn { get; set; }
        public int VerifiedActions { get; set; }
        public string? LastMessage { get; set; }
        public string? CurrentTool { get; set; }
        public ObjectiveAssessment? Assessment { get; set; }

        public AgentStatusSnapshot ToSnapshot() => new(
            ObjectiveId, Title, Role, Status, CurrentTurn, MaxTurns, VerifiedActions,
            LastMessage, CurrentTool, Assessment, StartedAtUtc, FinishedAtUtc, IsPaused: false);
    }

    private void AppendEventLocked(Guid objectiveId, AgentRoleKind role, AgentRunStatus status, string message)
    {
        var ev = new HubEvent(++nextSequence, clock.GetUtcNow(), objectiveId, role, status, message);
        if (events.Count >= MaxRetainedEvents)
            events.RemoveAt(0);
        events.Add(ev);
        EventLogged?.Invoke(ev);
    }

    private void EvictCompletedIfNeededLocked()
    {
        while (order.Count >= MaxRetainedRuns)
        {
            int idx = order.FindIndex(id => runs[id].IsTerminal);
            if (idx < 0) break;
            var removeId = order[idx];
            order.RemoveAt(idx);
            runs.Remove(removeId);
        }
    }

    private static AgentRunStatus MapOutcomeStatus(AgentOutcome outcome, ObjectiveAssessment assessment, bool emergency)
    {
        if (emergency) return AgentRunStatus.Stopped;
        if (outcome.Status == ExecutionStatus.Cancelled) return AgentRunStatus.Cancelled;
        return assessment.State switch
        {
            ObjectiveState.Completed or ObjectiveState.Answered => AgentRunStatus.Completed,
            ObjectiveState.PartiallyCompleted or ObjectiveState.Unverified => AgentRunStatus.PartiallyCompleted,
            ObjectiveState.Cancelled => AgentRunStatus.Cancelled,
            _ => AgentRunStatus.Failed
        };
    }

    public void Dispose()
    {
        Stop();
        lock (gate) disposed = true;
    }

    private sealed class ObjectiveEntry(
        Guid id,
        string title,
        AgentRoleKind role,
        ExecutionTask task,
        int maxTurns,
        DateTimeOffset startedAtUtc,
        CancellationTokenSource cts)
    {
        private readonly object pauseGate = new();
        private TaskCompletionSource<bool> unpaused = CreateCompletedTcs();

        public Guid Id { get; } = id;
        public string Title { get; } = title;
        public AgentRoleKind Role { get; } = role;
        public ExecutionTask Task { get; } = task;
        public int MaxTurns { get; } = maxTurns;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public DateTimeOffset? FinishedAtUtc { get; set; }
        public AgentRunStatus Status { get; set; } = AgentRunStatus.Queued;
        public int CurrentTurn { get; set; }
        public int VerifiedActions { get; set; }
        public string? LastMessage { get; set; }
        public string? CurrentTool { get; set; }
        public ObjectiveAssessment? Assessment { get; set; }
        public bool IsPaused { get; private set; }
        public bool HasStarted { get; set; }
        public bool WasStoppedByEmergency { get; private set; }
        public Task<AgentOutcome> Completion { get; set; } = System.Threading.Tasks.Task.FromResult(
            new AgentOutcome(ExecutionStatus.Unverified, "Pending", null, []));

        public bool IsTerminal => Status is AgentRunStatus.Completed or AgentRunStatus.PartiallyCompleted or
            AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Stopped;

        public bool SetPaused(bool paused)
        {
            lock (pauseGate)
            {
                if (IsPaused == paused) return false;
                IsPaused = paused;
                if (paused)
                {
                    unpaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                else
                {
                    unpaused.TrySetResult(true);
                }
                return true;
            }
        }

        public Task WaitWhilePausedAsync(CancellationToken token)
        {
            Task waitTask;
            lock (pauseGate)
            {
                if (!IsPaused) return System.Threading.Tasks.Task.CompletedTask;
                waitTask = unpaused.Task;
            }
            return waitTask.WaitAsync(token);
        }

        public void Cancel(bool byEmergencyStop)
        {
            if (byEmergencyStop) WasStoppedByEmergency = true;
            lock (pauseGate)
            {
                IsPaused = false;
                unpaused.TrySetCanceled();
            }
            try { Task.Stop(); } catch { }
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public AgentStatusSnapshot ToSnapshot() => new(
            Id, Title, Role, Status, CurrentTurn, MaxTurns, VerifiedActions,
            LastMessage, CurrentTool, Assessment, StartedAtUtc, FinishedAtUtc, IsPaused);

        private static TaskCompletionSource<bool> CreateCompletedTcs()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.SetResult(true);
            return tcs;
        }
    }
}

public sealed class MultiAgentOrchestrator : IEmergencyStop, IDisposable
{
    public ObjectiveHub Hub { get; }

    public MultiAgentOrchestrator(ObjectiveHub hub)
    {
        Hub = hub ?? throw new ArgumentNullException(nameof(hub));
    }

    public MultiAgentOrchestrator(PerformanceProfileController? profiles = null, TimeProvider? clock = null)
        : this(new ObjectiveHub(profiles, clock)) { }

    public static AgentRoleKind ClassifyRole(string objectiveText)
    {
        if (string.IsNullOrWhiteSpace(objectiveText)) return AgentRoleKind.Orchestrator;
        string lower = objectiveText.ToLowerInvariant();
        if (lower.Contains("browser") || lower.Contains("website") || lower.Contains("playwright") ||
            lower.Contains("http") || lower.Contains("url") || lower.Contains("page"))
            return AgentRoleKind.Browser;
        if (lower.Contains("code") || lower.Contains("build") || lower.Contains("test") ||
            lower.Contains("git") || lower.Contains("patch") || lower.Contains("refactor") ||
            lower.Contains("compile"))
            return AgentRoleKind.Code;
        if (lower.Contains("window") || lower.Contains("click") || lower.Contains("terminal") ||
            lower.Contains("cpu") || lower.Contains("ram") || lower.Contains("process") ||
            lower.Contains("blender") || lower.Contains("system"))
            return AgentRoleKind.System;
        if (lower.Contains("research") || lower.Contains("find") || lower.Contains("compare") ||
            lower.Contains("analyze") || lower.Contains("summarize"))
            return AgentRoleKind.Research;
        return AgentRoleKind.Orchestrator;
    }

    public AgentObjectiveHandle DispatchObjective(
        string title,
        AgentRoleKind role,
        ExecutionTask task,
        UserInstruction instruction,
        IAgentProvider provider,
        IReadOnlyList<ConversationMessage> history,
        bool nativeFunctions,
        TimeSpan requestTimeout,
        AgentLimits? limits = null,
        Action<ProviderTextDelta>? onStreamDelta = null,
        string? reasoningEffort = null) =>
        Hub.StartObjective(title, role, task, instruction, provider, history, nativeFunctions, requestTimeout, limits,
            onStreamDelta: onStreamDelta, reasoningEffort: reasoningEffort);

    public async Task<IReadOnlyList<AgentOutcome>> RunParallelObjectivesAsync(
        IEnumerable<(string Title, AgentRoleKind Role, ExecutionTask Task, UserInstruction Instruction, IAgentProvider Provider, IReadOnlyList<ConversationMessage> History, bool NativeFunctions, TimeSpan Timeout)> workItems,
        CancellationToken cancellation = default)
    {
        var handles = workItems.Select(w => Hub.StartObjective(
            w.Title, w.Role, w.Task, w.Instruction, w.Provider, w.History, w.NativeFunctions, w.Timeout)).ToArray();
        var outcomes = await Task.WhenAll(handles.Select(h => Hub.WaitForObjectiveAsync(h.ObjectiveId, cancellation))).ConfigureAwait(false);
        return outcomes;
    }

    public bool Pause(Guid objectiveId) => Hub.Pause(objectiveId);
    public bool Resume(Guid objectiveId) => Hub.Resume(objectiveId);
    public bool Cancel(Guid objectiveId) => Hub.Cancel(objectiveId);
    public void Stop() => Hub.Stop();
    public void ResetEmergencyStop() => Hub.ResetEmergencyStop();
    public void Dispose() => Hub.Dispose();
}
