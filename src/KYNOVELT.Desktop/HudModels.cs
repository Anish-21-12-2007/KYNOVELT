using System.Collections.ObjectModel;
using System.Windows.Media;
using KYNOVELT.Storage;

namespace KYNOVELT.Desktop;

internal enum HudPerformanceProfile
{
    Lite,
    Balanced,
    Ultra
}

internal enum HudSeverity
{
    Info,
    Success,
    Warning,
    Alert
}

internal sealed record SystemMetricsSnapshot(
    int SystemLoadPercent,
    int CpuPercent,
    int RamPercent,
    string RamUsedText,
    int? GpuPercent,
    string GpuName,
    int DiskPercent,
    string DiskText,
    string NetworkText,
    string PowerText,
    DateTimeOffset SampledAt);

internal sealed class HudNotificationItem : Observable
{
    private bool isUnread = true;

    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public HudSeverity Severity { get; init; } = HudSeverity.Info;
    public string Time { get; init; } = DateTime.Now.ToString("HH:mm:ss");
    public bool IsUnread { get => isUnread; set => Set(ref isUnread, value); }
    public string BadgeText => Severity switch
    {
        HudSeverity.Success => "OK",
        HudSeverity.Warning => "WARN",
        HudSeverity.Alert => "ALERT",
        _ => "INFO"
    };
}

internal sealed record HudLogEntry(
    string Time,
    string Category,
    string Level,
    string Message);

internal sealed class HudAgentCardItem : Observable
{
    private string status = "Idle";
    private string currentTask = "Standby";
    private int progressPercent;
    private bool isPaused;
    private bool isRunning;

    public string AgentId { get; init; } = "";
    public string Role { get; init; } = "Orchestrator";
    public string Description { get; init; } = "";
    public string Status { get => status; set { if (Set(ref status, value)) { Changed(nameof(CanPause)); Changed(nameof(CanResume)); } } }
    public string CurrentTask { get => currentTask; set => Set(ref currentTask, value); }
    public int ProgressPercent { get => progressPercent; set => Set(ref progressPercent, Math.Clamp(value, 0, 100)); }
    public bool IsPaused { get => isPaused; set { if (Set(ref isPaused, value)) { Changed(nameof(CanPause)); Changed(nameof(CanResume)); } } }
    public bool IsRunning { get => isRunning; set { if (Set(ref isRunning, value)) { Changed(nameof(CanPause)); Changed(nameof(CanResume)); Changed(nameof(CanCancel)); } } }
    public bool CanPause => IsRunning && !IsPaused;
    public bool CanResume => IsRunning && IsPaused;
    public bool CanCancel => IsRunning;
}

internal sealed class HudTimelineNode : Observable
{
    private string status = "Pending";
    private string detail = "";
    private ImageSource? thumbnail;

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; init; } = "";
    public string Category { get; init; } = "Action";
    public string Time { get; init; } = DateTime.Now.ToString("HH:mm:ss");
    public string Status { get => status; set { if (Set(ref status, value)) { Changed(nameof(IsActive)); Changed(nameof(IsDone)); Changed(nameof(IsAlert)); } } }
    public string Detail { get => detail; set => Set(ref detail, value); }
    public ImageSource? Thumbnail { get => thumbnail; set { if (Set(ref thumbnail, value)) Changed(nameof(HasThumbnail)); } }
    public bool HasThumbnail => Thumbnail != null;
    public bool IsDone => Status is "Verified" or "Completed" or "Succeeded" or "Approved";
    public bool IsActive => Status is "Running" or "Proposed" or "AwaitingApproval" or "Executing";
    public bool IsAlert => Status is "Failed" or "Denied" or "Rejected" or "Cancelled" or "Blocked";
}

internal sealed class HudTaskQueueItem : Observable
{
    private string status = "Queued";
    private int progress;

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; init; } = "";
    public string ModeLabel { get; init; } = "Ask Me";
    public string Status { get => status; set => Set(ref status, value); }
    public int Progress { get => progress; set => Set(ref progress, Math.Clamp(value, 0, 100)); }
}

internal sealed class HudMemoryEntryView : Observable
{
    private string content = "";
    private string updatedAtText = "";

    public string Id { get; init; } = "";
    public string Category { get; init; } = "Preference";
    public string Key { get; init; } = "";
    public string Content { get => content; set => Set(ref content, value); }
    public string Source { get; init; } = "User";
    public string UpdatedAtText { get => updatedAtText; set => Set(ref updatedAtText, value); }
}

internal sealed class HudSkillEntryView : Observable
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Trigger { get; init; } = "";
    public int StepsCount { get; init; }
    public string LastUsedText { get; init; } = "Never";
}

internal sealed class HudScheduledJobView(SavedScheduledJob definition) : Observable
{
    private string lastRunStatus = "";
    internal SavedScheduledJob Definition { get; private set; } = definition;
    public Guid FullId => Definition.Id;
    public string Name => Definition.Name;
    public string ScheduleText => Definition.ScheduleText;
    public string Goal => Definition.Goal;
    public bool AwaitingPickup => Definition.AwaitingPickup;
    public string DueText => !Enabled ? "Paused" : (AwaitingPickup ? "Due for pickup: " : "Next: ") + Definition.NextDueUtc?.ToLocalTime().ToString("g");
    internal Action<HudScheduledJobView, bool>? EnabledChanged { get; set; }
    public bool Enabled
    {
        get => Definition.Enabled;
        set
        {
            if (value != Enabled) EnabledChanged?.Invoke(this, value);
            Changed();
        }
    }
    public string LastRunStatus { get => lastRunStatus; set => Set(ref lastRunStatus, value); }

    internal void Apply(SavedScheduledJob next)
    {
        Definition = next;
        Changed(nameof(Enabled));
        Changed(nameof(AwaitingPickup));
        Changed(nameof(DueText));
    }
}

internal sealed class HudWaveformBar : Observable
{
    private double height = 6;
    private double opacity = 0.45;

    public int Index { get; init; }
    public double Height { get => height; set => Set(ref height, value); }
    public double Opacity { get => opacity; set => Set(ref opacity, value); }
}

internal sealed record HudDiffLine(string Prefix, string Text, bool IsAdded, bool IsRemoved, bool IsHeader);
