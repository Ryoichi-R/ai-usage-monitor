using AiUsageMonitor.Claude.Acquisition;
using AiUsageMonitor.Core.Settings;
using AiUsageMonitor.Core.Usage;

using AiUsageMonitor.App.UI.Runtime;

namespace AiUsageMonitor.App.UI.Tests;

public sealed class ClaudeUsageRuntimeTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 7, 25, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SameConfigurationReusesCoordinatorAndStatusLineOnlyDoesNotStartCli()
    {
        var source = new FixedSource(Snapshot(25, Now));
        int factoryCalls = 0;
        var runtime = new ClaudeUsageRuntime(_ =>
        {
            factoryCalls++;
            return source;
        });
        ClaudeActiveSourceConfiguration configuration = Configuration("claude-a");

        runtime.Configure(configuration, Now);
        await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.OfficialCliOnly,
            true,
            Now,
            CancellationToken.None);
        ClaudeRuntimeSnapshot configuredAgain = runtime.Configure(
            Configuration("CLAUDE-A"),
            Now.AddMinutes(1));
        await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.StatusLineOnly,
            false,
            Now.AddMinutes(1),
            CancellationToken.None);

        Assert.Equal(1, factoryCalls);
        Assert.Equal(1, source.CallCount);
        Assert.Equal(UsageAvailability.Available, configuredAgain.Snapshot.Availability);
        Assert.Equal(25, configuredAgain.Snapshot.Windows.Single().UsedPercent);
    }

    [Theory]
    [InlineData(ClaudeUsageAcquisitionMode.StatusLineOnly)]
    [InlineData(ClaudeUsageAcquisitionMode.Automatic)]
    public async Task FailedSetupReportsCliErrorAndKeepsConfiguredPassiveSelection(ClaudeUsageAcquisitionMode mode)
    {
        var runtime = new ClaudeUsageRuntime(_ => new ThrowingSource());
        runtime.Configure(new("claude", "bridge", TimeSpan.FromSeconds(30), mode), Now);
        runtime.ObservePassive(Snapshot(35, Now));
        var result = await runtime.RefreshAsync(ClaudeUsageAcquisitionMode.OfficialCliOnly, true,
            Now.AddSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(UsageAvailability.Error, result.Availability);
        runtime.ObservePassive(Snapshot(45, Now.AddSeconds(2)));
        var current = runtime.Current(Now.AddSeconds(3));
        Assert.Equal(ClaudeUsageSourceKind.StatusLinePassive, current.Selection.Source);
        Assert.Equal(45, Assert.Single(current.Snapshot.Windows).UsedPercent);
        await runtime.StopAsync();
    }

    [Fact]
    public void ReconfiguredCoordinatorExposesExistingObservationWithoutRefreshingFreshness()
    {
        int factoryCalls = 0;
        var runtime = new ClaudeUsageRuntime(_ =>
        {
            factoryCalls++;
            return new FixedSource(Snapshot(10, Now));
        });
        runtime.Configure(Configuration("claude-a"), Now);
        UsageSnapshot observed = Snapshot(35, Now);
        Assert.True(runtime.ObservePassive(observed));
        ClaudeRuntimeSnapshot before = runtime.Current(Now);

        ClaudeRuntimeSnapshot after = runtime.Configure(
            Configuration("claude-b"),
            Now.AddMinutes(1));

        Assert.Equal(2, factoryCalls);
        Assert.Equal(before.Snapshot.TakenAt, after.Snapshot.TakenAt);
        Assert.Equal(before.Snapshot.ReceivedAt, after.Snapshot.ReceivedAt);
        Assert.Equal(before.Snapshot.LastSuccessfulAt, after.Snapshot.LastSuccessfulAt);
        Assert.Equal(35, after.Snapshot.Windows.Single().UsedPercent);
    }

    [Fact]
    public void PassiveObservationPublishesExactlyOnceThroughCoordinator()
    {
        var runtime = new ClaudeUsageRuntime(_ =>
            new FixedSource(Snapshot(10, Now)));
        runtime.Configure(Configuration("claude-a"), Now);
        var published = new List<ClaudeRuntimeSnapshot>();
        runtime.SnapshotChanged += published.Add;

        Assert.True(runtime.ObservePassive(Snapshot(30, Now)));

        ClaudeRuntimeSnapshot item = Assert.Single(published);
        Assert.Equal(30, item.Snapshot.Windows.Single().UsedPercent);
        Assert.Equal(ClaudeUsageSourceKind.StatusLinePassive, runtime.CurrentSource);
    }

    [Fact]
    public async Task InitialCurrentDoesNotCountAsObservationButFirstErrorDoes()
    {
        var source = new ThrowingSource();
        var runtime = new ClaudeUsageRuntime(_ => source);
        runtime.Configure(Configuration("claude-a"), Now);

        ClaudeRuntimeSnapshot initial = runtime.Current(Now);
        UsageSnapshot setup = runtime.ForDisplay(initial.Snapshot, setupCompleted: false);
        UsageSnapshot waiting = runtime.ForDisplay(initial.Snapshot, setupCompleted: true);
        await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.StatusLineOnly,
            false,
            Now,
            CancellationToken.None);

        Assert.False(runtime.HasReceivedObservation);
        Assert.Equal(UsageAvailability.Setup, setup.Availability);
        Assert.Equal(UsageAvailability.Waiting, waiting.Availability);
        Assert.Equal(0, source.CallCount);

        UsageSnapshot error = await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.OfficialCliOnly,
            true,
            Now.AddSeconds(1),
            CancellationToken.None);

        Assert.True(runtime.HasReceivedObservation);
        Assert.Equal(1, source.CallCount);
        Assert.Equal(UsageAvailability.Error, error.Availability);
        Assert.Equal(
            UsageAvailability.Error,
            runtime.ForDisplay(error, setupCompleted: true).Availability);
    }

    [Fact]
    public async Task OldCoordinatorDelayedCompletionDoesNotRollBackUiOrSharedState()
    {
        var oldSource = new ControlledSource();
        var newSource = new FixedSource(Snapshot(20, Now.AddSeconds(10)));
        var runtime = new ClaudeUsageRuntime(configuration =>
            configuration.ExecutablePath.Equals("claude-a", StringComparison.OrdinalIgnoreCase)
                ? oldSource
                : newSource);
        runtime.Configure(Configuration("claude-a"), Now);
        var published = new List<ClaudeRuntimeSnapshot>();
        runtime.SnapshotChanged += published.Add;

        Task<UsageSnapshot> oldRefresh = runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.OfficialCliOnly,
            true,
            Now,
            CancellationToken.None);
        Assert.Equal(1, oldSource.CallCount);

        runtime.Configure(Configuration("claude-b"), Now.AddSeconds(5));
        await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.OfficialCliOnly,
            true,
            Now.AddSeconds(10),
            CancellationToken.None);
        oldSource.Complete(Snapshot(90, Now));
        await oldRefresh;

        ClaudeRuntimeSnapshot current = runtime.Current(Now.AddSeconds(11));
        ClaudeRuntimeSnapshot applied = Assert.Single(published);
        Assert.Equal(20, applied.Snapshot.Windows.Single().UsedPercent);
        Assert.Equal(20, current.Snapshot.Windows.Single().UsedPercent);
        Assert.Equal(Now.AddSeconds(10), current.Snapshot.TakenAt);
    }

    [Fact]
    public async Task OldCoordinatorDelayedErrorDoesNotInvalidateNewSuccess()
    {
        var oldSource = new ControlledSource();
        var newSource = new FixedSource(Snapshot(20, Now.AddSeconds(10)));
        var runtime = new ClaudeUsageRuntime(configuration =>
            configuration.ExecutablePath.Equals("claude-a", StringComparison.OrdinalIgnoreCase)
                ? oldSource
                : newSource);
        runtime.Configure(Configuration("claude-a"), Now);

        Task<UsageSnapshot> oldRefresh = runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.OfficialCliOnly,
            true,
            Now,
            CancellationToken.None);
        runtime.Configure(Configuration("claude-b"), Now.AddSeconds(5));
        await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.OfficialCliOnly,
            true,
            Now.AddSeconds(10),
            CancellationToken.None);
        oldSource.Complete(UsageSnapshot.Loading(UsageProvider.Claude, Now) with
        {
            Availability = UsageAvailability.Setup,
            Reason = "CLAUDE_TRUST_REQUIRED",
        });
        await oldRefresh;

        ClaudeRuntimeSnapshot current = runtime.Current(Now.AddSeconds(11));
        Assert.Equal(UsageAvailability.Available, current.Snapshot.Availability);
        Assert.Equal(20, current.Snapshot.Windows.Single().UsedPercent);
        Assert.Equal(Now.AddSeconds(10), current.Snapshot.TakenAt);
    }

    [Fact]
    public async Task AutomaticProductionPathInvokesCliWhenPassiveIsFresh()
    {
        var source = new FixedSource(Snapshot(12, Now.AddMinutes(1)));
        var runtime = new ClaudeUsageRuntime(_ => source);
        runtime.Configure(Configuration("claude-a"), Now);
        runtime.ObservePassive(Snapshot(80, Now));

        await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.Automatic,
            false,
            Now.AddMinutes(1),
            CancellationToken.None);
        ClaudeRuntimeSnapshot current = runtime.Current(Now.AddMinutes(1));

        Assert.Equal(1, source.CallCount);
        Assert.Equal(ClaudeUsageSourceKind.CliScreen, current.Selection.Source);
        Assert.Equal(12, current.Snapshot.Windows.Single().UsedPercent);
        Assert.False(current.Selection.IsReference);
    }

    [Fact]
    public async Task InitialActiveInFlightDoesNotPublishPassiveReference()
    {
        var source = new ControlledSource();
        var runtime = new ClaudeUsageRuntime(_ => source);
        runtime.Configure(Configuration("claude-a"), Now);
        var published = new List<ClaudeRuntimeSnapshot>();
        runtime.SnapshotChanged += published.Add;

        Task<UsageSnapshot> refresh = runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.Automatic,
            false,
            Now,
            CancellationToken.None);
        Assert.True(runtime.ObservePassive(Snapshot(75, Now.AddSeconds(1))));
        ClaudeRuntimeSnapshot healthOnly = Assert.Single(published);
        Assert.False(healthOnly.Selection.IsReference);
        Assert.Null(healthOnly.Selection.Source);
        Assert.Empty(healthOnly.Snapshot.Windows);

        source.Complete(Snapshot(15, Now.AddSeconds(2)));
        await refresh;

        ClaudeRuntimeSnapshot result = published[^1];
        Assert.Equal(2, published.Count);
        Assert.Equal(ClaudeUsageSourceKind.CliScreen, result.Selection.Source);
        Assert.Equal(15, result.Snapshot.Windows.Single().UsedPercent);
    }

    [Fact]
    public async Task OldGenerationInFlightCannotSuppressStatusLineOnlyPassiveSelection()
    {
        var oldSource = new ControlledSource();
        var runtime = new ClaudeUsageRuntime(configuration =>
            configuration.ExecutablePath.Equals("claude-a", StringComparison.OrdinalIgnoreCase)
                ? oldSource
                : new FixedSource(Snapshot(10, Now)));
        runtime.Configure(Configuration("claude-a"), Now);
        runtime.ObservePassive(Snapshot(40, Now));
        Task<UsageSnapshot> oldRefresh = runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.Automatic,
            false,
            Now,
            CancellationToken.None);

        runtime.Configure(Configuration("claude-b"), Now.AddSeconds(1));
        UsageSnapshot statusLine = await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.StatusLineOnly,
            false,
            Now.AddSeconds(1),
            CancellationToken.None);

        Assert.Equal(40, statusLine.Windows.Single().UsedPercent);
        Assert.Equal(ClaudeUsageSourceKind.StatusLinePassive, runtime.CurrentSource);

        oldSource.Complete(Snapshot(90, Now.AddSeconds(2)));
        await oldRefresh;
        Assert.Equal(40, runtime.Current(Now.AddSeconds(3)).Snapshot.Windows.Single().UsedPercent);
    }

    [Fact]
    public async Task PeriodicBackoffSkipDoesNotAdvanceActiveAttemptMetadata()
    {
        UsageSnapshot failure = UsageSnapshot.Loading(UsageProvider.Claude, Now) with
        {
            Availability = UsageAvailability.Error,
            Reason = "TIMEOUT",
        };
        var source = new FixedSource(failure);
        var runtime = new ClaudeUsageRuntime(_ => source);
        runtime.Configure(Configuration("claude-a"), Now);

        await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.Automatic,
            false,
            Now,
            CancellationToken.None);
        ClaudeRuntimeHealth first = runtime.CurrentHealth(Now);
        await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.Automatic,
            false,
            Now.AddSeconds(10),
            CancellationToken.None);
        ClaudeRuntimeHealth skipped = runtime.CurrentHealth(Now.AddSeconds(10));

        Assert.Equal(1, source.CallCount);
        Assert.Equal(Now, first.ActiveLastAttemptAt);
        Assert.Equal(first.ActiveLastAttemptAt, skipped.ActiveLastAttemptAt);
        Assert.Equal(first.ActiveFailureReason, skipped.ActiveFailureReason);
    }

    [Fact]
    public async Task SourceHealthAndGenerationFollowConfigurationAndRefresh()
    {
        var runtime = new ClaudeUsageRuntime(_ => new FixedSource(Snapshot(40, Now)));
        Assert.False(runtime.ObservePassive(Snapshot(10, Now)));
        Assert.False(runtime.IsConfigured);

        ClaudeRuntimeSnapshot configured = runtime.Configure(Configuration("claude-a"), Now);
        Assert.True(runtime.IsConfigured);
        Assert.True(runtime.IsCurrent(configured.Generation));

        await runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.OfficialCliOnly,
            true,
            Now,
            CancellationToken.None);
        Assert.Equal(ClaudeUsageSourceKind.CliScreen, runtime.CurrentSource);
        ClaudeRuntimeHealth health = runtime.CurrentHealth(Now);
        Assert.Equal(ClaudeUsageSourceKind.CliScreen, health.SelectedSource);
        Assert.NotNull(health.ActiveLastAttemptAt);
        Assert.Null(health.ActiveFailureReason);

        runtime.Configure(Configuration("claude-b"), Now);
        Assert.False(runtime.IsCurrent(configured.Generation));
        runtime.Disable();
        Assert.False(runtime.IsConfigured);
    }

    [Fact]
    public void ThrowingSubscriberDoesNotBreakPassivePublication()
    {
        var runtime = new ClaudeUsageRuntime(_ => new FixedSource(Snapshot(40, Now)));
        runtime.Configure(Configuration("claude-a"), Now);
        int calls = 0;
        runtime.SnapshotChanged += _ =>
        {
            calls++;
            throw new InvalidOperationException("subscriber failure");
        };

        Assert.True(runtime.ObservePassive(Snapshot(10, Now)));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void RootedExecutablePathIsNormalizedAndComparedCaseInsensitively()
    {
        string root = Path.GetTempPath();
        var rooted = new ClaudeActiveSourceConfiguration(
            Path.Combine(root, "x", "..", "claude"),
            Path.Combine(root, "bridge"),
            TimeSpan.FromSeconds(30));
        var relative = new ClaudeActiveSourceConfiguration(
            "  claude  ",
            Path.Combine(root, "bridge"),
            TimeSpan.FromSeconds(30));

        Assert.Equal(Path.GetFullPath(Path.Combine(root, "claude")), rooted.ExecutablePath);
        Assert.Equal("claude", relative.ExecutablePath);
        Assert.True(relative.IsEquivalentTo(new ClaudeActiveSourceConfiguration(
            "CLAUDE",
            Path.Combine(root, "BRIDGE"),
            TimeSpan.FromSeconds(30))));
        Assert.False(relative.IsEquivalentTo(new ClaudeActiveSourceConfiguration(
            "claude",
            Path.Combine(root, "bridge"),
            TimeSpan.FromSeconds(31))));
    }

    [Fact]
    public async Task ScheduledSourceIsCancelledOnModeChangeAndShutdownWaitsForCleanup()
    {
        var old = new ScheduledSource(); var next = new ScheduledSource(); int factories = 0;
        var runtime = new ClaudeUsageRuntime(_ => ++factories == 1 ? old : next);
        runtime.Configure(Configuration("claude-a"), Now);
        Task<UsageSnapshot> flight = runtime.RefreshAsync(ClaudeUsageAcquisitionMode.Automatic, false, Now, CancellationToken.None);
        old.Progress();
        runtime.Configure(new("claude-a", Configuration("claude-a").BridgePath, TimeSpan.FromSeconds(30), ClaudeUsageAcquisitionMode.StatusLineOnly), Now);
        Assert.True(old.Cancelled);
        var stop = runtime.StopAsync();
        Assert.False(stop.IsCompleted);
        old.Complete();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flight);
        await stop;
        Assert.True(old.Disposed); Assert.True(next.Disposed);
        Assert.Null(runtime.NextAttemptAt);
    }

    [Fact]
    public async Task ResumeWaitsForSetupAttemptToFailBeforeResettingBackoff()
    {
        var source = new ResumeSource();
        var codes = new List<string>();
        var runtime = new ClaudeUsageRuntime(_ => source, codes.Add);
        runtime.Configure(Configuration("claude-a"), Now);
        CancellationToken cancellation = TestContext.Current.CancellationToken;

        Task<UsageSnapshot> setup = runtime.RefreshAsync(ClaudeUsageAcquisitionMode.OfficialCliOnly, true, Now, cancellation);
        int consumed = 0;
        Task resume = runtime.RefreshAfterResumeAsync(() => { consumed++; return true; }, cancellation);
        Assert.False(resume.IsCompleted);
        Assert.Equal(0, consumed);
        Assert.Equal(1, source.Resets);

        source.FinishFirst.TrySetResult();
        await setup;
        await resume.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
        Assert.Equal(2, source.Resets);
        Assert.Equal(2, source.Attempts);
        Assert.Null(source.NextAttemptAt);
        Assert.Equal(1, consumed);
        Assert.Single(codes, code => code == "claude-resume-refresh");
        Assert.Equal(UsageAvailability.Available, runtime.Current(DateTimeOffset.UtcNow).Snapshot.Availability);
        await runtime.StopAsync();
    }

    [Theory]
    [InlineData(false, true, ClaudeUsageAcquisitionMode.Automatic)]
    [InlineData(true, false, ClaudeUsageAcquisitionMode.Automatic)]
    [InlineData(true, true, ClaudeUsageAcquisitionMode.StatusLineOnly)]
    public async Task ResumeConsumesIneligibleRequestWithoutStartingCli(bool configured, bool enabled,
        ClaudeUsageAcquisitionMode mode)
    {
        var source = new ResumeSource();
        var runtime = new ClaudeUsageRuntime(_ => source);
        if (configured) runtime.Configure(new("claude-a", "bridge", TimeSpan.FromSeconds(30), mode), Now);
        int consumed = 0;

        await runtime.RefreshAfterResumeAsync(() => { consumed++; return enabled; }, TestContext.Current.CancellationToken);

        Assert.Equal(1, consumed);
        Assert.Equal(0, source.Resets);
        Assert.Equal(0, source.Attempts);
        await runtime.StopAsync();
    }

    private sealed class ResumeSource : IClaudeScheduledUsageSource
    {
        internal TaskCompletionSource FinishFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Resets { get; private set; }
        internal int Attempts { get; private set; }
        public DateTimeOffset? NextAttemptAt { get; private set; }
        public event Action<UsageSnapshot>? ProgressChanged { add { } remove { } }

        public async Task<ClaudeUsageObservation> RefreshAsync(CancellationToken cancellationToken)
        {
            Assert.Null(NextAttemptAt);
            if (++Attempts == 1)
            {
                await FinishFirst.Task.WaitAsync(cancellationToken);
                NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(30);
                return new(ClaudeUsageSourceKind.CliScreen, UsageSnapshot.Loading(UsageProvider.Claude, Now) with
                {
                    Availability = UsageAvailability.Error,
                    Reason = "READY_TIMEOUT",
                });
            }
            return new(ClaudeUsageSourceKind.CliScreen, Snapshot(40, DateTimeOffset.UtcNow));
        }

        public void Cancel() => FinishFirst.TrySetCanceled();
        public void ResetRetry() { Resets++; NextAttemptAt = null; }
        public void Recheck(bool releaseSafety) => throw new InvalidOperationException("Resume must preserve stops.");
        public string DescribeStop() => string.Empty;
    }

    private sealed class ScheduledSource : IClaudeScheduledUsageSource, IDisposable
    {
        private readonly TaskCompletionSource<ClaudeUsageObservation> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled { get; private set; }
        internal bool Disposed { get; private set; }
        public DateTimeOffset? NextAttemptAt => Now.AddMinutes(5);
        public event Action<UsageSnapshot>? ProgressChanged;
        public Task<ClaudeUsageObservation> RefreshAsync(CancellationToken token) => _completion.Task;
        public void Cancel() => Cancelled = true;
        public void ResetRetry() { }
        public void Recheck(bool safety) { }
        public string DescribeStop() => "synthetic";
        public void Dispose() => Disposed = true;
        internal void Progress() => ProgressChanged?.Invoke(UsageSnapshot.Loading(UsageProvider.Claude, Now));
        internal void Complete() => _completion.SetCanceled();
    }

    private static ClaudeActiveSourceConfiguration Configuration(string executable) =>
        new(executable, @"C:\app\claude-statusline-bridge.ps1", TimeSpan.FromSeconds(30));

    private static UsageSnapshot Snapshot(double used, DateTimeOffset observedAt) =>
        new(
            UsageProvider.Claude,
            observedAt,
            observedAt,
            UsageAvailability.Available,
            null,
            null,
            [new(null, null, "five_hour", used, 300, observedAt.AddHours(1), null)],
            null,
            false,
            observedAt,
            "test");

    [Fact]
    public async Task SkippedPollRetainsAcquisitionDiagnosticAndRecoveryClearsIt()
    {
        UsageSnapshot failure = UsageSnapshot.Loading(UsageProvider.Claude, Now) with
        {
            Availability = UsageAvailability.Error,
            Reason = ClaudeUsageFailure.ScreenParseFailed,
        };
        var source = new FixedSource(failure);
        var diagnostics = new List<string>();
        var runtime = new ClaudeUsageRuntime(_ => source, diagnostics.Add);
        runtime.Configure(Configuration("claude-a"), Now);

        await runtime.RefreshAsync(ClaudeUsageAcquisitionMode.OfficialCliOnly, false, Now, TestContext.Current.CancellationToken);
        int logged = diagnostics.Count;
        DateTimeOffset deferredAt = Now.AddSeconds(20);
        await runtime.RefreshAsync(ClaudeUsageAcquisitionMode.OfficialCliOnly, false, deferredAt, TestContext.Current.CancellationToken);
        Assert.Equal(1, source.CallCount);
        Assert.Equal(logged, diagnostics.Count);
        Assert.Equal(Now, runtime.CurrentHealth(deferredAt).ActiveLastAttemptAt);
        Assert.Equal(ClaudeUsageFailure.ScreenParseFailed, runtime.CurrentHealth(deferredAt).ActiveFailureReason);

        DateTimeOffset recoveredAt = Now.AddMinutes(2);
        source.Next = Snapshot(40, recoveredAt);
        await runtime.RefreshAsync(ClaudeUsageAcquisitionMode.OfficialCliOnly, false, recoveredAt, TestContext.Current.CancellationToken);
        Assert.Null(runtime.CurrentHealth(recoveredAt).ActiveFailureReason);
        Assert.Equal(recoveredAt, runtime.Current(recoveredAt).Snapshot.LastSuccessfulAt);
        Assert.Equal(
            ["claude-acquisition:USAGE_SCREEN_PARSE_FAILED", "claude-acquisition:AVAILABLE"],
            diagnostics.Where(code => code.StartsWith("claude-acquisition:", StringComparison.Ordinal)));
    }

    private sealed class FixedSource(UsageSnapshot snapshot) : IClaudeUsageSource
    {
        internal UsageSnapshot Next { get; set; } = snapshot;
        public int CallCount { get; private set; }

        public Task<ClaudeUsageObservation> RefreshAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new ClaudeUsageObservation(
                ClaudeUsageSourceKind.CliScreen,
                Next));
        }
    }

    private sealed class ThrowingSource : IClaudeUsageSource
    {
        public int CallCount { get; private set; }

        public Task<ClaudeUsageObservation> RefreshAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException("test");
        }
    }

    private sealed class ControlledSource : IClaudeUsageSource
    {
        private readonly TaskCompletionSource<ClaudeUsageObservation> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CallCount { get; private set; }

        public Task<ClaudeUsageObservation> RefreshAsync(CancellationToken cancellationToken)
        {
            CallCount++;
            return _completion.Task.WaitAsync(cancellationToken);
        }

        public void Complete(UsageSnapshot snapshot) =>
            _completion.SetResult(new ClaudeUsageObservation(
                ClaudeUsageSourceKind.CliScreen,
                snapshot));
    }
}
