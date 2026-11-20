using AiUsageMonitor.Core.Usage;
using AiUsageMonitor.App.UI.Runtime;

namespace AiUsageMonitor.App.UI.Tests;

public sealed class ClaudeManualRefreshStateTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task JoinedRequestsShareCompletionAndRetainRequestedProviders(bool ownerCodex, bool manualCodex, bool expected)
    {
        var state = new ClaudeManualRefreshState();
        state.Request(ownerCodex, claude: true, manual: false);
        Task first = state.Join(manualCodex, claude: true);
        Task second = state.Join(false, claude: true);
        Assert.Same(first, second);
        Assert.False(first.IsCompleted);
        if (expected) Assert.Equal(UsageProvider.Codex, state.TakeNext());
        Assert.Equal(UsageProvider.Claude, state.TakeNext());
        Assert.Null(state.TakeNext());
        state.Complete(null);
        await first;
        Assert.Null(state.TakeNext());
    }
}
