using AiUsageMonitor.Core.Usage;

namespace AiUsageMonitor.App.UI.Runtime;

// Host calls run on the UI dispatcher. A manual request may arrive after the semaphore
// was awarded to a queued poll but before that poll's dispatcher continuation runs.
internal sealed class ClaudeManualRefreshState
{
    private TaskCompletionSource<DateTimeOffset?>? _completion;
    private bool _codexRequested, _claudeRequested;
    private bool _codexTaken, _claudeTaken;
    public bool Manual { get; private set; }

    public void Request(bool codex, bool claude, bool manual)
    {
        _completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        _codexRequested |= codex;
        _claudeRequested |= claude;
        Manual |= manual;
    }

    public Task<DateTimeOffset?> Join(bool codex, bool claude)
    {
        Request(codex, claude, manual: true);
        return _completion!.Task;
    }

    // A completed read belongs to the previous configuration. Do not let a joined
    // settings save reuse it, even if the owner is still waiting on Claude.
    public void InvalidateCodexRead() => _codexTaken = false;
    public void InvalidateClaudeRead() => _claudeTaken = false;

    public UsageProvider? TakeNext()
    {
        if (_codexRequested && !_codexTaken) { _codexTaken = true; return UsageProvider.Codex; }
        if (_claudeRequested && !_claudeTaken) { _claudeTaken = true; return UsageProvider.Claude; }
        return null;
    }

    public void Complete(DateTimeOffset? claudeFinishedAt)
    {
        _completion?.TrySetResult(claudeFinishedAt);
        _completion = null;
        _codexRequested = _claudeRequested = _codexTaken = _claudeTaken = Manual = false;
    }
}
