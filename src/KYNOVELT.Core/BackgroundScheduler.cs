namespace KYNOVELT.Core;

public enum ScheduleKind { OneShot, Recurring, EventTriggered }

public enum ScheduledTaskStatus { Pending, Running, Completed, Failed, Paused, Cancelled }

public sealed record ScheduledTaskDefinition(
    Guid Id,
    string Name,
    ScheduleKind Kind,
    DateTimeOffset NextRunUtc,
    TimeSpan? Interval = null,
    string? EventTopic = null,
    string? ObjectivePrompt = null,
    AgentRoleKind Role = AgentRoleKind.Orchestrator,
    bool Enabled = true,
    int MaxRuns = 0);

public sealed record ScheduledTaskState(
    ScheduledTaskDefinition Definition,
    ScheduledTaskStatus Status,
    int RunCount,
    DateTimeOffset? LastRunUtc,
    string? LastSummary,
    string? LastError,
    string? LastOutput = null);

public sealed record ScheduledTaskRunRecord(
    Guid TaskId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    ScheduledTaskStatus Outcome,
    string? Output,
    string? Error);

// Idle-free background scheduler: consumes zero AI tokens while idle and triggers
// callbacks exclusively when a scheduled due time or matching event occurs.
public sealed class BackgroundScheduler : IEmergencyStop, IDisposable
{
    private const int MaxRunHistory = 100;
    private const int MaxOutputChars = 16_384;
    private const int MaxSummaryChars = 512;

    private readonly object gate = new();
    private readonly PerformanceProfileController profiles;
    private readonly TimeProvider clock;
    private readonly Dictionary<Guid, Entry> entries = [];
    private readonly List<ScheduledTaskRunRecord> runHistory = [];
    private CancellationTokenSource? loopCts;
    private Task? loopTask;
    private bool emergencyStopped;
    private bool disposed;

    public BackgroundScheduler(PerformanceProfileController? profiles = null, TimeProvider? clock = null)
    {
        this.profiles = profiles ?? new PerformanceProfileController();
        this.clock = clock ?? TimeProvider.System;
    }

    public bool IsRunning { get { lock (gate) return loopTask is { IsCompleted: false }; } }
    public bool IsEmergencyStopped { get { lock (gate) return emergencyStopped; } }
    public long AiTokenCallsDuringIdle => 0;
    public IReadOnlyList<ScheduledTaskRunRecord> RunHistory { get { lock (gate) return runHistory.ToArray(); } }

    public event Action<ScheduledTaskState>? TaskUpdated;
    public event Action<ScheduledTaskState>? TaskDue;
    public event Action<ScheduledTaskState>? TaskCompleted;

    public Guid ScheduleOnce(
        string name,
        TimeSpan delay,
        Func<CancellationToken, Task<string?>>? action = null,
        string? objectivePrompt = null,
        AgentRoleKind role = AgentRoleKind.Orchestrator,
        Guid? id = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay), "Delay cannot be negative.");

        string trimmedName = name.Trim();
        var effectiveAction = action ?? (_ => Task.FromResult<string?>(
            string.IsNullOrWhiteSpace(objectivePrompt) ? $"Due: {trimmedName}" : $"Due: {objectivePrompt.Trim()}"));
        return ScheduleOneShot(trimmedName, clock.GetUtcNow() + delay, effectiveAction, objectivePrompt, role, id);
    }

    public Guid ScheduleOneShot(
        string name,
        DateTimeOffset runAtUtc,
        Func<CancellationToken, Task<string?>> action,
        string? objectivePrompt = null,
        AgentRoleKind role = AgentRoleKind.Orchestrator,
        Guid? id = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(action);

        var def = new ScheduledTaskDefinition(
            id ?? Guid.NewGuid(),
            name.Trim(),
            ScheduleKind.OneShot,
            runAtUtc,
            ObjectivePrompt: objectivePrompt,
            Role: role,
            MaxRuns: 1);
        var entry = new Entry(def, (_, ct) => action(ct));
        AddEntry(entry);
        return def.Id;
    }

    public Guid ScheduleRecurring(
        string name,
        TimeSpan interval,
        Func<CancellationToken, Task<string?>> action,
        DateTimeOffset? firstRunUtc = null,
        int maxRuns = 0,
        string? objectivePrompt = null,
        AgentRoleKind role = AgentRoleKind.Orchestrator,
        Guid? id = null,
        bool enabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(action);
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval), "Interval must be positive.");
        if (maxRuns < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRuns));

        var def = new ScheduledTaskDefinition(
            id ?? Guid.NewGuid(),
            name.Trim(),
            ScheduleKind.Recurring,
            firstRunUtc ?? clock.GetUtcNow() + interval,
            Interval: interval,
            ObjectivePrompt: objectivePrompt,
            Role: role,
            Enabled: enabled,
            MaxRuns: maxRuns);
        var entry = new Entry(def, (_, ct) => action(ct))
        {
            Status = enabled ? ScheduledTaskStatus.Pending : ScheduledTaskStatus.Paused
        };
        AddEntry(entry);
        return def.Id;
    }

    public Guid ScheduleOnEvent(
        string name,
        string eventTopic,
        Func<string?, CancellationToken, Task<string?>> action,
        string? objectivePrompt = null,
        AgentRoleKind role = AgentRoleKind.Orchestrator,
        Guid? id = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventTopic);
        ArgumentNullException.ThrowIfNull(action);

        var def = new ScheduledTaskDefinition(
            id ?? Guid.NewGuid(),
            name.Trim(),
            ScheduleKind.EventTriggered,
            DateTimeOffset.MaxValue,
            EventTopic: eventTopic.Trim(),
            ObjectivePrompt: objectivePrompt,
            Role: role);
        var entry = new Entry(def, action);
        AddEntry(entry);
        return def.Id;
    }

    public int TriggerEvent(string eventTopic, string? payload = null)
    {
        if (string.IsNullOrWhiteSpace(eventTopic)) return 0;
        string normalized = eventTopic.Trim();
        List<Entry> matches;
        lock (gate)
        {
            if (disposed || emergencyStopped) return 0;
            matches = entries.Values
                .Where(e => e.Definition.Kind == ScheduleKind.EventTriggered &&
                            e.Definition.Enabled &&
                            e.Status is ScheduledTaskStatus.Pending or ScheduledTaskStatus.Completed &&
                            string.Equals(e.Definition.EventTopic, normalized, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        foreach (var entry in matches)
            _ = ExecuteEntryAsync(entry, payload, CancellationToken.None);

        return matches.Count;
    }

    public async Task<ScheduledTaskState?> TriggerNowAsync(
        Guid id,
        string? payload = null,
        CancellationToken cancellation = default)
    {
        Entry? entry;
        ScheduledTaskState? current;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (emergencyStopped)
                throw new RejectedRequest("Emergency stop is active. Reset before triggering tasks.", FailureKind.Cancelled);
            if (!entries.TryGetValue(id, out entry) || entry.Status == ScheduledTaskStatus.Cancelled)
                return null;
            if (entry.Status == ScheduledTaskStatus.Running)
                return entry.ToState();
            current = entry.ToState();
        }

        var result = await ExecuteEntryAsync(entry, payload, cancellation, force: true).ConfigureAwait(false);
        return result ?? current;
    }

    public void Start(CancellationToken cancellation = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (emergencyStopped)
                throw new RejectedRequest("Emergency stop is active. Reset before starting scheduler.", FailureKind.Cancelled);
            if (loopTask is { IsCompleted: false }) return;
            loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var token = loopCts.Token;
            loopTask = Task.Run(() => RunLoopAsync(token), token);
        }
    }

    public bool Pause(Guid id)
    {
        ScheduledTaskState? updated = null;
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var entry) || entry.Status is ScheduledTaskStatus.Cancelled or ScheduledTaskStatus.Completed)
                return false;
            entry.Definition = entry.Definition with { Enabled = false };
            entry.Status = ScheduledTaskStatus.Paused;
            updated = entry.ToState();
        }
        TaskUpdated?.Invoke(updated);
        return true;
    }

    public bool Resume(Guid id)
    {
        ScheduledTaskState? updated = null;
        lock (gate)
        {
            if (emergencyStopped || !entries.TryGetValue(id, out var entry) || entry.Status == ScheduledTaskStatus.Cancelled)
                return false;
            var nextRun = entry.Definition.Kind == ScheduleKind.Recurring
                ? NextRecurringUtc(entry.Definition.NextRunUtc, entry.Definition.Interval!.Value, clock.GetUtcNow())
                : entry.Definition.NextRunUtc;
            entry.Definition = entry.Definition with { Enabled = true, NextRunUtc = nextRun };
            entry.Status = ScheduledTaskStatus.Pending;
            updated = entry.ToState();
        }
        TaskUpdated?.Invoke(updated);
        return true;
    }

    public bool Cancel(Guid id)
    {
        Entry? entry;
        ScheduledTaskState state;
        lock (gate)
        {
            if (!entries.TryGetValue(id, out entry)) return false;
            entry.Definition = entry.Definition with { Enabled = false };
            entry.Status = ScheduledTaskStatus.Cancelled;
            state = entry.ToState();
        }
        entry.CancelActive();
        TaskUpdated?.Invoke(state);
        return true;
    }

    public ScheduledTaskState? GetState(Guid id)
    {
        lock (gate)
            return entries.TryGetValue(id, out var entry) ? entry.ToState() : null;
    }

    public IReadOnlyList<ScheduledTaskState> Snapshot()
    {
        lock (gate)
            return entries.Values.Select(e => e.ToState()).ToArray();
    }

    public IReadOnlyList<ScheduledTaskRunRecord> GetRunHistory(Guid? taskId = null)
    {
        lock (gate)
        {
            return taskId is { } id
                ? runHistory.Where(r => r.TaskId == id).ToArray()
                : runHistory.ToArray();
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        List<Entry> active;
        lock (gate)
        {
            if (disposed) return;
            emergencyStopped = true;
            cts = loopCts;
            loopCts = null;
            active = entries.Values.ToList();
        }
        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
        foreach (var entry in active)
            entry.CancelActive();
    }

    public void ResetEmergencyStop()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            emergencyStopped = false;
        }
    }

    private void AddEntry(Entry entry)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            entries.Add(entry.Definition.Id, entry);
        }
        TaskUpdated?.Invoke(entry.ToState());
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var poll = profiles.Budget.SchedulerPollInterval;
            var now = clock.GetUtcNow();
            List<Entry> due;
            lock (gate)
            {
                if (disposed || emergencyStopped) break;
                due = entries.Values
                    .Where(e => e.Definition.Enabled &&
                                e.Definition.Kind is ScheduleKind.OneShot or ScheduleKind.Recurring &&
                                e.Status == ScheduledTaskStatus.Pending &&
                                e.Definition.NextRunUtc <= now)
                    .ToList();
            }

            foreach (var entry in due)
                _ = ExecuteEntryAsync(entry, null, token);

            try
            {
                await Task.Delay(poll, clock, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<ScheduledTaskState?> ExecuteEntryAsync(
        Entry entry,
        string? payload,
        CancellationToken loopToken,
        bool force = false)
    {
        CancellationTokenSource runCts;
        ScheduledTaskState runningState;
        DateTimeOffset startedAt;
        bool wasEnabled;
        lock (gate)
        {
            if (disposed || emergencyStopped || entry.Status == ScheduledTaskStatus.Cancelled)
                return null;
            if (!force && !entry.Definition.Enabled)
                return null;
            if (entry.ActiveRun != null || entry.Status == ScheduledTaskStatus.Running)
                return null;

            wasEnabled = entry.Definition.Enabled;
            startedAt = clock.GetUtcNow();
            entry.Status = ScheduledTaskStatus.Running;
            runCts = CancellationTokenSource.CreateLinkedTokenSource(loopToken);
            entry.ActiveRun = runCts;
            runningState = entry.ToState();
        }
        TaskUpdated?.Invoke(runningState);
        TaskDue?.Invoke(runningState);

        ScheduledTaskState finalState;
        try
        {
            string? output = await entry.Action(payload, runCts.Token).ConfigureAwait(false);
            string? boundedOutput = Truncate(output, MaxOutputChars);
            string? summary = Truncate(output, MaxSummaryChars);
            lock (gate)
            {
                var finishedAt = clock.GetUtcNow();
                entry.RunCount++;
                entry.LastRunUtc = finishedAt;
                entry.LastOutput = boundedOutput;
                entry.LastSummary = summary;
                entry.LastError = null;

                if (entry.Status == ScheduledTaskStatus.Cancelled)
                {
                    finalState = entry.ToState();
                }
                else if (entry.Definition.Kind == ScheduleKind.OneShot ||
                         (entry.Definition.MaxRuns > 0 && entry.RunCount >= entry.Definition.MaxRuns))
                {
                    entry.Status = ScheduledTaskStatus.Completed;
                    entry.Definition = entry.Definition with { Enabled = false };
                    finalState = entry.ToState();
                }
                else if (!wasEnabled)
                {
                    entry.Status = ScheduledTaskStatus.Paused;
                    finalState = entry.ToState();
                }
                else if (entry.Definition.Kind == ScheduleKind.Recurring)
                {
                    entry.Definition = entry.Definition with
                    {
                        NextRunUtc = NextRecurringUtc(entry.Definition.NextRunUtc, entry.Definition.Interval!.Value, finishedAt)
                    };
                    entry.Status = entry.Definition.Enabled ? ScheduledTaskStatus.Pending : ScheduledTaskStatus.Paused;
                    finalState = entry.ToState();
                }
                else
                {
                    entry.Status = entry.Definition.Enabled ? ScheduledTaskStatus.Pending : ScheduledTaskStatus.Paused;
                    finalState = entry.ToState();
                }

                AppendRunRecordLocked(new ScheduledTaskRunRecord(
                    entry.Definition.Id, startedAt, finishedAt, finalState.Status, boundedOutput, null));
            }
        }
        catch (OperationCanceledException)
        {
            lock (gate)
            {
                var finishedAt = clock.GetUtcNow();
                if (entry.Status != ScheduledTaskStatus.Cancelled)
                    entry.Status = ScheduledTaskStatus.Paused;
                entry.LastError = "Cancelled or stopped.";
                finalState = entry.ToState();
                AppendRunRecordLocked(new ScheduledTaskRunRecord(
                    entry.Definition.Id, startedAt, finishedAt, finalState.Status, entry.LastOutput, entry.LastError));
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                var finishedAt = clock.GetUtcNow();
                entry.RunCount++;
                entry.LastRunUtc = finishedAt;
                entry.LastError = ex.Message;
                entry.Status = wasEnabled && entry.Definition.Kind == ScheduleKind.Recurring && entry.Definition.Enabled
                    ? ScheduledTaskStatus.Pending
                    : !wasEnabled
                        ? ScheduledTaskStatus.Paused
                        : ScheduledTaskStatus.Failed;
                if (wasEnabled && entry.Definition.Kind == ScheduleKind.Recurring && entry.Definition.Interval is { } interval)
                    entry.Definition = entry.Definition with { NextRunUtc = NextRecurringUtc(entry.Definition.NextRunUtc, interval, finishedAt) };
                finalState = entry.ToState();
                AppendRunRecordLocked(new ScheduledTaskRunRecord(
                    entry.Definition.Id, startedAt, finishedAt, finalState.Status, entry.LastOutput, entry.LastError));
            }
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(entry.ActiveRun, runCts))
                    entry.ActiveRun = null;
            }
            runCts.Dispose();
        }
        TaskUpdated?.Invoke(finalState);
        TaskCompleted?.Invoke(finalState);
        return finalState;
    }

    public static DateTimeOffset NextRecurringUtc(DateTimeOffset dueUtc, TimeSpan interval, DateTimeOffset nowUtc)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        return dueUtc > nowUtc ? dueUtc : nowUtc.AddTicks(interval.Ticks - (nowUtc - dueUtc).Ticks % interval.Ticks);
    }

    private void AppendRunRecordLocked(ScheduledTaskRunRecord record)
    {
        if (runHistory.Count >= MaxRunHistory)
            runHistory.RemoveAt(0);
        runHistory.Add(record);
    }

    private static string? Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;
        return text[..maxChars];
    }

    public void Dispose()
    {
        Stop();
        lock (gate) disposed = true;
    }

    private sealed class Entry(ScheduledTaskDefinition definition, Func<string?, CancellationToken, Task<string?>> action)
    {
        public ScheduledTaskDefinition Definition { get; set; } = definition;
        public Func<string?, CancellationToken, Task<string?>> Action { get; } = action;
        public ScheduledTaskStatus Status { get; set; } = ScheduledTaskStatus.Pending;
        public int RunCount { get; set; }
        public DateTimeOffset? LastRunUtc { get; set; }
        public string? LastSummary { get; set; }
        public string? LastError { get; set; }
        public string? LastOutput { get; set; }
        public CancellationTokenSource? ActiveRun { get; set; }

        public void CancelActive()
        {
            try { ActiveRun?.Cancel(); } catch (ObjectDisposedException) { }
        }

        public ScheduledTaskState ToState() =>
            new(Definition, Status, RunCount, LastRunUtc, LastSummary, LastError, LastOutput);
    }
}
