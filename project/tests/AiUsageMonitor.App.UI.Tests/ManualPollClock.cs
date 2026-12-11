namespace AiUsageMonitor.App.UI.Tests;

// The scheduler only requests one-shot timers. Advance invokes the same timeout callback as the system timer.
internal sealed class ManualPollClock : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<Alarm> _alarms = [];
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() { lock (_sync) return _now; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_sync)
        {
            var alarm = new Alarm(this, callback, state);
            _alarms.Add(alarm);
            alarm.Change(dueTime, period);
            return alarm;
        }
    }

    public bool HasAlarmAt(DateTimeOffset deadline)
    {
        lock (_sync) return _alarms.Any(alarm => alarm.Due == deadline);
    }

    public void Advance(TimeSpan by)
    {
        Alarm[] due;
        lock (_sync)
        {
            _now += by;
            due = _alarms.Where(a => a.Due <= _now).ToArray();
            foreach (var alarm in due) _alarms.Remove(alarm);
        }
        foreach (var alarm in due) alarm.Fire();
    }

    private sealed class Alarm(ManualPollClock owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException();
            lock (owner._sync) Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
            return true;
        }

        public void Fire() => callback(state);
        public void Dispose() { lock (owner._sync) owner._alarms.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
