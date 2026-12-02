using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public sealed record TrackedProcessSnapshot(
    Guid AuraProcessId,
    string CommandOrAppId,
    string DisplayName,
    string ExecutablePath,
    string ExecutableSha256,
    string ArgumentsText,
    string WorkingDirectory,
    int ProcessId,
    string LifecycleState,
    int? ExitCode,
    long DurationMs,
    string Stdout,
    string Stderr,
    long StdoutBytes,
    long StderrBytes,
    bool StdoutTruncated,
    bool StderrTruncated,
    bool OutputRedacted,
    bool InJobObject,
    string? WindowTitle,
    string OutcomeDetail,
    bool IsApplication,
    DateTimeOffset CreatedAtUtc);

internal sealed class TrackedProcessRecord : IDisposable
{
    public Guid AuraProcessId { get; }
    public string CommandOrAppId { get; }
    public string DisplayName { get; }
    public string ExecutablePath { get; }
    public string ExecutableSha256 { get; }
    public string ArgumentsText { get; }
    public string WorkingDirectory { get; }
    public int ProcessId { get; }
    public SafeProcessHandle ProcessHandle { get; }
    public DateTime OsCreatedAtUtc { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public bool IsApplication { get; }

    public string LifecycleState { get; set; } = "Running";
    public int? ExitCode { get; set; }
    public long DurationMs { get; set; }
    public string Stdout { get; set; } = "";
    public string Stderr { get; set; } = "";
    public long StdoutBytes { get; set; }
    public long StderrBytes { get; set; }
    public bool StdoutTruncated { get; set; }
    public bool StderrTruncated { get; set; }
    public bool OutputRedacted { get; set; }
    public bool InJobObject { get; set; }
    public string? WindowTitle { get; set; }
    public string OutcomeDetail { get; set; } = "Running";

    public TrackedProcessRecord(
        Guid auraProcessId,
        string commandOrAppId,
        string displayName,
        string executablePath,
        string executableSha256,
        string argumentsText,
        string workingDirectory,
        int processId,
        SafeProcessHandle processHandle,
        DateTime osCreatedAtUtc,
        DateTimeOffset createdAtUtc,
        bool inJobObject,
        bool isApplication)
    {
        AuraProcessId = auraProcessId;
        CommandOrAppId = commandOrAppId;
        DisplayName = displayName;
        ExecutablePath = executablePath;
        ExecutableSha256 = executableSha256;
        ArgumentsText = argumentsText;
        WorkingDirectory = workingDirectory;
        ProcessId = processId;
        ProcessHandle = processHandle;
        OsCreatedAtUtc = osCreatedAtUtc;
        CreatedAtUtc = createdAtUtc;
        InJobObject = inJobObject;
        IsApplication = isApplication;
    }

    public TrackedProcessSnapshot ToSnapshot() => new(
        AuraProcessId,
        CommandOrAppId,
        DisplayName,
        ExecutablePath,
        ExecutableSha256,
        ArgumentsText,
        WorkingDirectory,
        ProcessId,
        LifecycleState,
        ExitCode,
        DurationMs,
        Stdout,
        Stderr,
        StdoutBytes,
        StderrBytes,
        StdoutTruncated,
        StderrTruncated,
        OutputRedacted,
        InJobObject,
        WindowTitle,
        OutcomeDetail,
        IsApplication,
        CreatedAtUtc);

    public void Dispose() => ProcessHandle.Dispose();
}

public sealed class ProcessSessionRegistry : IEmergencyStop, IDisposable
{
    public const int MaxCapturedStreamBytes = 64 * 1024;
    private const int MaxTrackedRecords = 128;

    private readonly object gate = new();
    private readonly List<TrackedProcessRecord> records = [];
    private SafeJobHandle? jobHandle;
    private bool emergencyStopped;
    private bool disposed;

    public event Action? Changed;

    public ProcessSessionRegistry()
    {
        jobHandle = WindowsProcessNative.CreateSessionJobObject(activeProcessLimit: 16);
    }

    public bool IsEmergencyStopped { get { lock (gate) return emergencyStopped; } }
    public bool IsDisposed { get { lock (gate) return disposed; } }

    internal SafeJobHandle AcquireJobHandle()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (emergencyStopped)
                throw new RejectedRequest("Emergency stop is active. Reset or start a new thread before launching processes.");
            jobHandle ??= WindowsProcessNative.CreateSessionJobObject(activeProcessLimit: 16);
            return jobHandle;
        }
    }

    internal SafeJobHandle? CurrentJobHandle
    {
        get { lock (gate) return disposed ? null : jobHandle; }
    }

    public IReadOnlyList<TrackedProcessSnapshot> Snapshot()
    {
        lock (gate)
            return records.Select(r => r.ToSnapshot()).ToArray();
    }

    public TrackedProcessSnapshot? Find(Guid auraProcessId)
    {
        lock (gate)
            return records.FirstOrDefault(r => r.AuraProcessId == auraProcessId)?.ToSnapshot();
    }

    internal TrackedProcessRecord? GetRecord(Guid auraProcessId)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return records.FirstOrDefault(r => r.AuraProcessId == auraProcessId);
        }
    }

    internal void Add(TrackedProcessRecord record)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (records.Count >= MaxTrackedRecords)
            {
                int evictIdx = records.FindIndex(r => r.LifecycleState != "Running");
                if (evictIdx >= 0)
                {
                    records[evictIdx].Dispose();
                    records.RemoveAt(evictIdx);
                }
            }
            records.Add(record);
        }
        NotifyChanged();
    }

    internal void Update(Guid auraProcessId, Action<TrackedProcessRecord> mutator)
    {
        lock (gate)
        {
            var record = records.FirstOrDefault(r => r.AuraProcessId == auraProcessId);
            if (record == null) return;
            mutator(record);
        }
        NotifyChanged();
    }

    internal T Read<T>(Guid auraProcessId, Func<TrackedProcessRecord, T> reader)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var record = records.FirstOrDefault(r => r.AuraProcessId == auraProcessId)
                ?? throw new RejectedRequest($"Tracked process '{auraProcessId}' was not found in this session.");
            return reader(record);
        }
    }

    internal void NotifyChanged() => Changed?.Invoke();

    public void ResetEmergencyStop()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            emergencyStopped = false;
            if (jobHandle == null || jobHandle.IsInvalid || jobHandle.IsClosed)
                jobHandle = WindowsProcessNative.CreateSessionJobObject(activeProcessLimit: 16);
        }
        NotifyChanged();
    }

    public void EmergencyStop() => Stop();

    public void Stop()
    {
        lock (gate)
        {
            if (disposed) return;
            emergencyStopped = true;
            try
            {
                if (jobHandle != null && !jobHandle.IsInvalid && !jobHandle.IsClosed)
                    WindowsProcessNative.TerminateJob(jobHandle, 1);
            }
            catch { }

            foreach (var record in records)
            {
                if (record.LifecycleState == "Running")
                {
                    try
                    {
                        if (!record.ProcessHandle.IsInvalid && !record.ProcessHandle.IsClosed &&
                            WindowsProcessNative.VerifyProcessIdentity(record.ProcessHandle, record.OsCreatedAtUtc, record.ExecutablePath) &&
                            !WindowsProcessNative.IsProtectedTarget(record.ProcessId, record.ExecutablePath))
                        {
                            WindowsProcessNative.Terminate(record.ProcessHandle, 1);
                        }
                    }
                    catch { }

                    record.LifecycleState = "Stopped";
                    record.ExitCode ??= 1;
                    record.DurationMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - record.CreatedAtUtc).TotalMilliseconds);
                    record.OutcomeDetail = "Terminated by emergency stop.";
                }
            }
        }
        NotifyChanged();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            try
            {
                if (jobHandle != null && !jobHandle.IsInvalid && !jobHandle.IsClosed)
                    WindowsProcessNative.TerminateJob(jobHandle, 1);
            }
            catch { }
            jobHandle?.Dispose();
            jobHandle = null;

            foreach (var record in records)
                record.Dispose();
            records.Clear();
        }
    }
}
