using AiUsageMonitor.App.UI.Runtime;

namespace AiUsageMonitor.App.UI.Tests;

public sealed class ClaudePollScheduleTests
{
    private sealed class ReadClock(Func<DateTimeOffset> read) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => read();
    }

    [Fact]
    public async Task DisabledProviderUsesSaveTimeAndUnrelatedSignalsKeepTheDeadline()
    {
        var clock = new ManualPollClock();
        var schedule = new ClaudePollSchedule(clock, () => 0.5);
        using var cancel = new CancellationTokenSource();
        Task<ClaudePoll> wait = schedule.WaitForPollAsync(900, () => null, cancel.Token);
        var saved = clock.GetUtcNow();
        long revision = schedule.BeginIntervalChange();
        clock.Advance(TimeSpan.FromSeconds(30)); // saving also waited for Codex
        schedule.FinishIntervalChange(revision, 60, saved);
        schedule.Changed();
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.False(wait.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        // A signal causes recalculation even if the timer registration was still in flight.
        schedule.Changed();
        var poll = await wait.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(revision, poll.Revision);
        Assert.False(poll.Resume || poll.Retry);
    }

    [Fact]
    public async Task SupersededIntervalCannotReplaceNewDeadlineAndRetryStillWins()
    {
        var clock = new ManualPollClock();
        var schedule = new ClaudePollSchedule(clock, () => 0.5);
        var saved = clock.GetUtcNow();
        long first = schedule.BeginIntervalChange();
        long second = schedule.BeginIntervalChange();
        schedule.FinishIntervalChange(second, 900, saved);
        schedule.FinishIntervalChange(first, 60, saved);
        Task<ClaudePoll> wait = schedule.WaitForPollAsync(900, () => saved.AddSeconds(120), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.False(wait.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.True((await wait.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)).Retry);
    }

    [Fact]
    public async Task ExpiredRetryIsConsumedOnceAndChangedDeadlineStillWakesThePoll()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset? retry = now.AddSeconds(-1);
        var schedule = new ClaudePollSchedule(new ReadClock(() => now));
        using var cancel = new CancellationTokenSource();
        Assert.False(await schedule.WaitAsync(now.AddMinutes(5), () => retry, cancel.Token));
        schedule.Changed(); // The refresh owner notifies even when its source kept the old deadline.
        Task<bool> next = schedule.WaitAsync(now.AddMinutes(5), () => retry, cancel.Token);
        try
        {
            Assert.False(next.IsCompleted);
            retry = now.AddSeconds(-.5);
            schedule.Changed();
            Assert.False(await next.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        }
        finally { cancel.Cancel(); }
    }

    [Fact]
    public async Task ConsumedRetryFallsBackToInspectionAndStillAllowsResume()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset retry = now.AddSeconds(-1);
        var schedule = new ClaudePollSchedule(new ReadClock(() => now));
        using var cancel = new CancellationTokenSource();
        await schedule.WaitAsync(now.AddMinutes(5), () => retry, cancel.Token);
        Task<bool> inspection = schedule.WaitAsync(now.AddMinutes(5), () => retry, cancel.Token);
        try
        {
            Assert.False(inspection.IsCompleted);
            now = now.AddMinutes(5);
            schedule.Changed();
            Assert.False(await inspection.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
            Task<bool> next = schedule.WaitAsync(now.AddMinutes(5), () => retry, cancel.Token);
            Assert.False(next.IsCompleted);
            schedule.RequestResume();
            Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        }
        finally { cancel.Cancel(); }
    }

    [Fact]
    public async Task ResumeInterruptsAnUnexpiredWaitAndCoalescesUntilConsumed()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var schedule = new ClaudePollSchedule(new ReadClock(() => now));
        using var cancel = new CancellationTokenSource();
        Task<bool> wait = schedule.WaitAsync(now.AddMinutes(5), () => now.AddMinutes(30), cancel.Token);
        Assert.False(wait.IsCompleted);

        schedule.RequestResume();
        schedule.RequestResume();
        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        schedule.ConsumeResume();

        Task<bool> next = schedule.WaitAsync(now.AddMinutes(5), () => null, cancel.Token);
        Assert.False(next.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Fact]
    public async Task ManualFailureWakesFiveMinuteSleepAtNewOneMinuteDeadline()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow, started = now;
        DateTimeOffset? retry = null;
        var schedule = new ClaudePollSchedule(new ReadClock(() => now));
        Task wait = schedule.WaitAsync(started.AddMinutes(5), () => retry, CancellationToken.None);
        retry = started.AddMinutes(1); schedule.Changed();
        Assert.False(wait.IsCompleted);
        now = started.AddMinutes(1); schedule.Changed();
        await wait.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
    }

    [Fact]
    public async Task ManualSuccessRemovesOldRetryWithoutPrematureAcquisition()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow, started = now;
        DateTimeOffset? retry = started.AddMinutes(1);
        var schedule = new ClaudePollSchedule(new ReadClock(() => now));
        Task wait = schedule.WaitAsync(started.AddMinutes(5), () => retry, CancellationToken.None);
        retry = null; now = started.AddMinutes(1); schedule.Changed();
        Assert.False(wait.IsCompleted);
        now = started.AddMinutes(5); schedule.Changed();
        await wait.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
    }
}
