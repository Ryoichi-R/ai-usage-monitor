using AiUsageMonitor.Core.WorkStatus;
using AiUsageMonitor.WorkStatus;

namespace AiUsageMonitor.App.UI.Runtime;

internal sealed class WorkStatusRuntime : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Action<string, Exception?> _diagnostic;
    private WorkStatusCollector? _collector;
    private const string LoadProblem = "作業状態を読み込めません。元の状態ファイルは保持しています。";
    private readonly string _root;
    private readonly Func<IReadOnlyList<WorkSession>, DateTimeOffset, IReadOnlyDictionary<string, DateTimeOffset>>? _readClaudeBusySince;
    private readonly Func<IReadOnlyList<WorkSession>, IReadOnlyDictionary<string, DateTimeOffset>>? _readClaudeIdleSince;
    private WorkStatusViewSnapshot _current = WorkStatusViewSnapshot.Empty;

    public WorkStatusRuntime(string root, Action<string, Exception?> diagnostic,
        Func<IReadOnlyList<WorkSession>, DateTimeOffset, IReadOnlyDictionary<string, DateTimeOffset>>? readClaudeBusySince = null,
        Func<IReadOnlyList<WorkSession>, IReadOnlyDictionary<string, DateTimeOffset>>? readClaudeIdleSince = null)
    {
        _root = root;
        _diagnostic = diagnostic;
        _readClaudeBusySince = readClaudeBusySince;
        _readClaudeIdleSince = readClaudeIdleSince;
        try { _collector = new(new(root)); _current = _collector.CurrentView; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _current = _current with { Problem = LoadProblem };
            Report("work-status-load-failed", error);
        }
    }

    public WorkStatusViewSnapshot Current => _current;
    public IReadOnlyDictionary<string, DateTimeOffset>? ClaudeBusySince { get; private set; }

    public async Task<WorkStatusViewSnapshot> PollAsync(CancellationToken cancellationToken, bool observeClaude = false)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (_current, ClaudeBusySince) = await Task.Run(() =>
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                _collector ??= new WorkStatusCollector(new(_root));
                WorkStatusViewSnapshot snapshot = _collector.PollView(now, observeClaude ? _readClaudeIdleSince : null);
                return (snapshot, observeClaude ? _readClaudeBusySince?.Invoke(snapshot.Model.Sessions, now) : null);
            }, cancellationToken).ConfigureAwait(false);
            if (_current.Problem is { } reason)
            {
                _diagnostic(reason, null);
                _current = _current with { Problem = "一部の作業記録を取得できません。未確認通知は保持しています。" };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ClaudeBusySince = null;
            // The constructor already reported the failed load. Keep the last
            // snapshot intact and try opening the store again on the next poll.
            if (_collector is null) return _current;
            _current = new(_current.Model, "作業状態の取得・保存に失敗。未確認通知は保持しています。");
            Report("work-status-poll-failed", error);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The host polls in a single loop. An unexpected failure must not end it and freeze
            // the work status until restart; keep the last snapshot and retry on the next poll.
            ClaudeBusySince = null;
            // Before the store has opened, keep the load problem that already describes the state.
            if (_collector is not null)
                _current = new(_current.Model, "作業状態の取得・保存に失敗。未確認通知は保持しています。");
            Report("work-status-poll-unexpected", error);
        }
        finally { _gate.Release(); }
        return _current;
    }

    public async Task<WorkStatusViewSnapshot> AcknowledgeAsync(IReadOnlyList<string> ids)
    {
        if (_collector is null) return _current;
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _current = await Task.Run(() => _collector.AcknowledgeView(ids)).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _current = new(_current.Model, "確認状態を保存できません。未確認通知を残しています。");
            Report("work-status-acknowledge-failed", error);
        }
        finally { _gate.Release(); }
        return _current;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
        _gate.Dispose();
    }

    public async Task<bool> ImportLegacyAsync(string oldRoot)
    {
        if (_collector is null) return false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _current = await Task.Run(() => _collector.ImportLegacyView(oldRoot)).ConfigureAwait(false); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException or FormatException or KeyNotFoundException or OverflowException)
        { Report("work-status-import-failed", error); return false; }
        finally { _gate.Release(); }
    }

    private void Report(string reason, Exception error)
    {
        _diagnostic(reason, error);
        try { WorkStatusErrorLog.Write(_root, error); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        { _diagnostic("work-status-error-log-failed", failure); }
    }
}
