namespace AiUsageMonitor.App.UI.Runtime;

/// <summary>Recomputes a sleeping poll when a manual attempt or settings change moves its retry deadline.</summary>
internal sealed class ClaudePollSchedule(TimeProvider? time = null, Func<double>? random = null)
{
    private readonly object _sync = new();
    private TaskCompletionSource _changed = NewSignal();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public DateTimeOffset Now => _time.GetUtcNow();
    private DateTimeOffset Deadline(DateTimeOffset anchor, int seconds) => anchor.AddSeconds(seconds * (0.9 + 0.2 * _random()));

    private DateTimeOffset? _inspection;
    private long _revision;
    private bool _changingInterval;

    public long Revision { get { lock (_sync) return _revision; } }

    public long BeginIntervalChange()
    {
        lock (_sync)
        {
            _changingInterval = true;
            _inspection = null;
            Changed();
            return ++_revision;
        }
    }

    public void FinishIntervalChange(long revision, int seconds, DateTimeOffset anchor)
    {
        lock (_sync)
        {
            if (revision != _revision) return;
            _changingInterval = false;
            _inspection = Deadline(anchor, seconds);
            Changed();
        }
    }

    public void PollCompleted(long revision, int seconds)
    {
        lock (_sync)
        {
            if (revision == _revision && !_changingInterval) _inspection = Deadline(Now, seconds);
        }
    }

    public Task<ClaudePoll> WaitForPollAsync(int seconds, Func<DateTimeOffset?> retry, CancellationToken token)
    {
        lock (_sync)
        {
            if (!_changingInterval) _inspection ??= Deadline(Now, seconds);
        }
        return WaitAsync(() => _inspection, retry, token);
    }

    private int _resumePending;
    private DateTimeOffset? _consumedRetry;

    public void RequestResume()
    {
        Interlocked.Exchange(ref _resumePending, 1);
        Changed();
    }

    public void ConsumeResume() => Interlocked.Exchange(ref _resumePending, 0);

    public void Changed()
    {
        lock (_sync)
        {
            _changed.TrySetResult();
            _changed = NewSignal();
        }
    }

    public async Task<bool> WaitAsync(DateTimeOffset inspectionAt, Func<DateTimeOffset?> nextAttempt, CancellationToken cancellationToken) =>
        (await WaitAsync(() => inspectionAt, nextAttempt, cancellationToken).ConfigureAwait(false)).Resume;

    private async Task<ClaudePoll> WaitAsync(Func<DateTimeOffset?> inspection, Func<DateTimeOffset?> nextAttempt, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            DateTimeOffset? inspectionAt;
            long revision;
            lock (_sync)
            {
                changed = _changed.Task;
                inspectionAt = inspection();
                revision = _revision;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _resumePending) != 0) return new(revision, Resume: true, Retry: false);
            DateTimeOffset? retry = nextAttempt();
            if (retry is null) _consumedRetry = null;
            DateTimeOffset? due = retry is { } attempt && attempt != _consumedRetry && (inspectionAt is null || attempt < inspectionAt)
                ? attempt : inspectionAt;
            if (due is null)
            {
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            DateTimeOffset now = Now;
            TimeSpan remaining = due.Value - now;
            if (remaining <= TimeSpan.Zero)
            {
                // A source may fail before replacing its deadline. Dispatch that deadline only once;
                // subsequent polls still inspect on the normal interval or a new retry/resume request.
                if (retry <= now) _consumedRetry = retry;
                return new(revision, Resume: false, Retry: due == retry);
            }
            try { await changed.WaitAsync(remaining, _time, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }
}

internal readonly record struct ClaudePoll(long Revision, bool Resume, bool Retry);
