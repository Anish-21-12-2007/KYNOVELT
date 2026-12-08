using KYNOVELT.Core;

namespace KYNOVELT.ExecutionProof.Tests;

public sealed class ScheduledCadenceTests
{
    [Fact]
    public void MissedIntervalsAdvanceToOneFutureUtcSlotWithoutDrift()
    {
        var due = new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero);
        var interval = TimeSpan.FromHours(1);
        Assert.Equal(due, BackgroundScheduler.NextRecurringUtc(due, interval, due.AddTicks(-1)));
        Assert.Equal(due + interval, BackgroundScheduler.NextRecurringUtc(due, interval, due));
        Assert.Equal(due.AddHours(4), BackgroundScheduler.NextRecurringUtc(due, interval, due.AddHours(3).AddMinutes(44)));
    }

    [Fact]
    public async Task PauseResumeCannotDispatchASecondCallbackForAnActiveOccurrence()
    {
        using var scheduler = new BackgroundScheduler();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callbacks = 0;
        Guid id = scheduler.ScheduleRecurring("Offline reminder", TimeSpan.FromHours(1), async token =>
        {
            Interlocked.Increment(ref callbacks);
            await release.Task.WaitAsync(token);
            return "Fixture tick";
        });
        var first = scheduler.TriggerNowAsync(id);
        Assert.True(scheduler.Pause(id));
        Assert.True(scheduler.Resume(id));
        var duplicate = scheduler.TriggerNowAsync(id);
        release.SetResult();
        await Task.WhenAll(first, duplicate);
        Assert.Equal(1, callbacks);
        Assert.Single(scheduler.GetRunHistory(id));
    }
}
