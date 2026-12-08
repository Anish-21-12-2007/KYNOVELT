using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private string schedulingNotice = "";
    public string SchedulingNotice { get => schedulingNotice; private set => Set(ref schedulingNotice, value); }

    private void AddScheduledJobEntry()
    {
        ui.VerifyAccess();
        if (!ForegroundGraphics || !Editable || stopped || backgroundScheduler == null) return;
        if (ScheduledJobs.Count >= 64) { SchedulingNotice = "Remove a schedule before adding another (limit: 64)."; return; }
        string name = NewJobName.Trim(), goal = NewJobGoal.Trim();
        string trigger = string.IsNullOrWhiteSpace(NewJobSchedule) ? "Every 30m" : NewJobSchedule.Trim();
        if (name.Length is 0 or > 120 || goal.Length is 0 or > 2000 || trigger.Length > 64 ||
            name.Any(char.IsControl) || goal.Any(char.IsControl) || trigger.Any(char.IsControl))
        {
            SchedulingNotice = "Enter a single-line name (up to 120 characters), interval (64) and goal (2000).";
            return;
        }
        if (ParseScheduleInterval(trigger) is not { } interval)
        {
            SchedulingNotice = "Use a repeat interval such as Every 30m (5 seconds to 30 days).";
            return;
        }
        var definition = new SavedScheduledJob(Guid.NewGuid(), name, trigger, (int)interval.TotalSeconds, goal,
            Enabled: true, NextDueUtc: DateTimeOffset.UtcNow + interval);
        if (!PersistScheduleChange(definition.Id, definition)) return;
        RegisterReminder(definition);
        NewJobName = NewJobGoal = "";
        SchedulingNotice = store == null ? "Local storage is unavailable; due work cannot be queued." : "Schedule added. Nothing runs automatically.";
    }

    private void RestoreScheduledJobs()
    {
        var savedJobs = pendingRestoredJobs ?? [];
        pendingRestoredJobs = null;
        foreach (var saved in savedJobs)
        {
            if (!IsSafeSchedule(saved)) continue;
            var interval = saved.IntervalSeconds <= 0 ? ParseScheduleInterval(saved.ScheduleText) ?? TimeSpan.FromMinutes(30) : TimeSpan.FromSeconds(Math.Max(5, saved.IntervalSeconds));
            RegisterReminder(saved with { IntervalSeconds = (int)interval.TotalSeconds, AutoExecute = false, NextDueUtc = saved.NextDueUtc ?? DateTimeOffset.UtcNow + interval });
        }
        if (store != null && !savedJobs.SequenceEqual(ScheduledJobs.Select(row => row.Definition)) &&
            !WriteLocal(store.State with { ScheduledJobs = SnapshotScheduledJobs() }))
            SchedulingNotice = "The restored reminder times could not be saved. Pickup requires a successful save.";
    }

    private void RegisterReminder(SavedScheduledJob definition)
    {
        var job = new HudScheduledJobView(definition) { EnabledChanged = ChangeScheduleEnabled };
        ScheduledJobs.Add(job);
        var scheduler = backgroundScheduler!;
        scheduler.ScheduleRecurring("Scheduled reminder", TimeSpan.FromSeconds(definition.IntervalSeconds),
            token => ui.InvokeAsync(() => RecordDueReminder(job, token), DispatcherPriority.Normal, token).Task,
            firstRunUtc: definition.NextDueUtc, id: definition.Id, enabled: definition.Enabled);
        if (definition.Enabled && store != null && !stopped) scheduler.Start();
    }

    private string? RecordDueReminder(HudScheduledJobView job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (closing || stopped || !ScheduledJobs.Contains(job) || !job.Enabled) return "Reminder inactive.";
        var current = job.Definition;
        if (current.AwaitingPickup) return "Already awaiting pickup.";
        if (current.NextDueUtc > DateTimeOffset.UtcNow)
            return job.LastRunStatus = $"Not due · Last sampled CPU {metrics.CpuPercent}%";
        var due = current with { AwaitingPickup = true };
        if (store == null || !PersistScheduleChange(job.FullId, due)) return job.LastRunStatus = "Unable to save due reminder.";
        job.Apply(due);
        job.LastRunStatus = "Waiting for foreground pickup.";
        const string title = "Scheduled work is due", message = "Open Agents to review scheduled work.";
        AddHudNotification(title, message, HudSeverity.Info);
        if (!paused && !ForegroundGraphics && behavior.EnableApprovalNotifications) trayHost.ShowGenericNotification(title, message);
        return "Queued for foreground pickup; no work executed.";
    }

    internal bool PickUpScheduledWork(HudScheduledJobView job, Func<SavedScheduledJob, bool> confirm)
    {
        ui.VerifyAccess();
        var reviewed = job.Definition;
        var conversation = thread;
        bool Ready() => InAgents && ForegroundGraphics && ExecutionState == ExecutionLifecycleState.Idle && thread.Session.Active == null &&
            ReferenceEquals(thread, conversation) && CanOpenWorkMode && Input.Length == 0 && store != null && IsSafeSchedule(reviewed) &&
            ScheduledJobs.Contains(job) && ReferenceEquals(job.Definition, reviewed) && reviewed.Enabled && reviewed.AwaitingPickup && reviewed.NextDueUtc <= DateTimeOffset.UtcNow;

        if (!Ready())
        {
            SchedulingNotice = "Pickup needs an idle, unlocked foreground workspace with Work available and an empty composer. No draft was changed.";
            return false;
        }
        if (!confirm(reviewed)) return false;
        if (!Ready()) { SchedulingNotice = "The review is no longer current. Nothing was staged."; return false; }
        if (!ResolveScheduledOccurrence(job)) return false;
        Input = reviewed.Goal;
        Navigate("Work");
        Feedback = "Scheduled work is in the composer. Review it and choose Run task when ready. Nothing has run.";
        return true;
    }

    internal bool DismissScheduledWork(HudScheduledJobView job)
    {
        ui.VerifyAccess();
        if (closing || !ForegroundGraphics || !ScheduledJobs.Contains(job) || !job.AwaitingPickup) return false;
        if (!ResolveScheduledOccurrence(job)) return false;
        SchedulingNotice = "This occurrence was dismissed. The recurring schedule is unchanged.";
        return true;
    }

    private bool ResolveScheduledOccurrence(HudScheduledJobView job)
    {
        var current = job.Definition;
        var next = AdvanceReminder(current, current.Enabled);
        if (store == null || !PersistScheduleChange(current.Id, next)) return false;
        job.Apply(next);
        job.LastRunStatus = "";
        return true;
    }

    private static SavedScheduledJob AdvanceReminder(SavedScheduledJob current, bool enabled)
    {
        var due = current.NextDueUtc!.Value;
        var now = DateTimeOffset.UtcNow;
        if (current.AwaitingPickup && due > now) now = due;
        return current with { Enabled = enabled, AwaitingPickup = false,
            NextDueUtc = BackgroundScheduler.NextRecurringUtc(due, TimeSpan.FromSeconds(current.IntervalSeconds), now) };
    }

    private void ChangeScheduleEnabled(HudScheduledJobView job, bool enabled)
    {
        ui.VerifyAccess();
        if (closing || !ForegroundGraphics || !ScheduledJobs.Contains(job) || backgroundScheduler == null || (enabled && stopped)) return;
        var next = AdvanceReminder(job.Definition, enabled);
        if (!PersistScheduleChange(job.FullId, next)) return;
        job.Apply(next);
        job.LastRunStatus = "";
        if (enabled) { backgroundScheduler.Resume(job.FullId); if (store != null) backgroundScheduler.Start(); }
        else backgroundScheduler.Pause(job.FullId);
    }

    internal void RemoveScheduledJob(HudScheduledJobView? job)
    {
        ui.VerifyAccess();
        if (closing || !ForegroundGraphics || job == null || !ScheduledJobs.Contains(job) || !PersistScheduleChange(job.FullId, null)) return;
        job.EnabledChanged = null;
        ScheduledJobs.Remove(job);
        backgroundScheduler?.Cancel(job.FullId);
        SchedulingNotice = "Schedule and any waiting occurrence removed.";
    }

    private static TimeSpan? ParseScheduleInterval(string text)
    {
        var match = Regex.Match(text, @"\A(?:every +)?([0-9]{1,7}) *(seconds?|secs?|s|minutes?|mins?|m|hours?|hrs?|h)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (!match.Success) return null;
        long amount = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        long seconds = amount * (char.ToLowerInvariant(match.Groups[2].Value[0]) switch { 'h' => 3600, 'm' => 60, _ => 1 });
        return seconds is >= 5 and <= 30 * 86400 ? TimeSpan.FromSeconds(seconds) : null;
    }

    private bool IsSafeSchedule(SavedScheduledJob job) => !job.ContainsCredentialPattern() &&
        !ScheduledTextIsSecret(job.Name) && !ScheduledTextIsSecret(job.ScheduleText) && !ScheduledTextIsSecret(job.Goal);

    private bool ScheduledTextIsSecret(string text) => ContainsSessionSecret(text) || EntryContent.LooksSecret(text);

    private SavedScheduledJob[] SnapshotScheduledJobs() => ScheduledJobs.Select(job => job.Definition).Where(IsSafeSchedule).ToArray();

    private bool PersistScheduleChange(Guid id, SavedScheduledJob? next)
    {
        if (next != null && !IsSafeSchedule(next)) { SchedulingNotice = "Credentials cannot be saved in a schedule."; return false; }
        var jobs = SnapshotScheduledJobs().ToList();
        int index = jobs.FindIndex(job => job.Id == id);
        if (next == null) jobs.RemoveAll(job => job.Id == id);
        else if (index >= 0) jobs[index] = next;
        else jobs.Add(next);
        if (WriteLocal((store?.State ?? LocalState.Empty) with { ScheduledJobs = jobs.ToArray() })) return true;
        SchedulingNotice = "The schedule change could not be saved. Nothing was staged.";
        return false;
    }
}
