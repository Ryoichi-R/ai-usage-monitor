using System.IO;
using AiUsageMonitor.Claude.Acquisition;
using AiUsageMonitor.Claude.Usage;
using AiUsageMonitor.Core.Settings;
using AiUsageMonitor.Core.Usage;

namespace AiUsageMonitor.App.UI.Runtime;

// Phase 2 port of the WPF App's ClaudeUsageRuntime (unchanged behavior). The WPF App keeps its
// own copy until the legacy project is removed after Phase 2 acceptance.

internal sealed class ClaudeUsageRuntime
{
    private readonly Func<ClaudeActiveSourceConfiguration, IClaudeUsageSource> _sourceFactory;
    private readonly ClaudeUsageStateStore _state = new();
    private readonly object _sync = new();
    private ClaudeUsageSourceCoordinator? _coordinator;
    private ClaudeActiveSourceConfiguration? _configuration;
    private ClaudeUsageAcquisitionMode _mode = ClaudeUsageAcquisitionMode.Automatic;
    private ClaudeUsageFreshnessPolicy _policy = new(300);
    private Guid _lastCommittedInvocationId;
    private readonly Action<string>? _diagnostic;
    private string? _lastAcquisitionCode;
    private string? _lastDisplayStatus;
    private ClaudeUsageSourceKind? _currentSource;
    private DateTimeOffset? _statusLineOnlySince;
    private long _generation;
    private readonly List<Task> _retired = [];
    private Action<UsageSnapshot>? _progressHandler;
    public DateTimeOffset? NextAttemptAt => _coordinator?.NextAttemptAt;
    public string DescribeStop() => _coordinator?.ScheduledSource?.DescribeStop() ?? string.Empty;
    public void Recheck(bool safety) => _coordinator?.ScheduledSource?.Recheck(safety);
    public async Task StopAsync()
    {
        Disable();
        await Task.WhenAll(_retired).ConfigureAwait(false);
    }

    public ClaudeUsageRuntime(
        Func<ClaudeActiveSourceConfiguration, IClaudeUsageSource> sourceFactory,
        Action<string>? diagnostic = null)
    {
        _sourceFactory = sourceFactory ?? throw new ArgumentNullException(nameof(sourceFactory));
        _diagnostic = diagnostic;
    }

    public event Action<ClaudeRuntimeSnapshot>? SnapshotChanged;

    public bool HasReceivedObservation => _state.HasAnyObservation;
    public long Generation { get { lock (_sync) return _generation; } }

    public bool IsConfigured
    {
        get
        {
            lock (_sync) return _coordinator is not null;
        }
    }

    public ClaudeUsageSourceKind? CurrentSource
    {
        get
        {
            lock (_sync) return _currentSource;
        }
    }

    public ClaudeRuntimeSnapshot Configure(
        ClaudeActiveSourceConfiguration configuration,
        DateTimeOffset now,
        int refreshIntervalSeconds = 300)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        lock (_sync)
        {
            _policy = new(refreshIntervalSeconds);
            if (_coordinator is not null &&
                _configuration is not null &&
                _configuration.IsEquivalentTo(configuration))
            {
            }
            else
            {
                DetachCoordinator();
                _generation++;
                IClaudeUsageSource source = _sourceFactory(configuration);
                _coordinator = CreateCoordinator(source);
                if (source is IClaudeScheduledUsageSource scheduled)
                {
                    long sourceGeneration = _generation;
                    _progressHandler = progress =>
                    {
                        if (configuration.AcquisitionMode != ClaudeUsageAcquisitionMode.StatusLineOnly && IsCurrent(sourceGeneration))
                            Publish(new(sourceGeneration, progress));
                    };
                    scheduled.ProgressChanged += _progressHandler;
                }
                _configuration = configuration;
                SetDisplayMode(configuration.AcquisitionMode, now);
                _lastCommittedInvocationId = Guid.Empty;
                _lastAcquisitionCode = null;
                _lastDisplayStatus = null;
                _state.InvalidateActive();
            }
            return SnapshotLocked(now);
        }
    }

    public void Disable()
    {
        lock (_sync)
        {
            DetachCoordinator();
            _configuration = null;
            _statusLineOnlySince = null;
            _lastCommittedInvocationId = Guid.Empty;
            _generation++;
        }
    }

    public ClaudeRuntimeSnapshot Current(DateTimeOffset now)
    {
        lock (_sync) return SnapshotLocked(now);
    }

    public ClaudeRuntimeHealth CurrentHealth(DateTimeOffset now)
    {
        lock (_sync)
        {
            ClaudeRuntimeSnapshot current = SnapshotLocked(now);
            return new(
                current.Selection.Source,
                current.Selection.ActiveLastAttemptAt,
                current.Selection.ActiveFailureReason,
                current.Selection.PassiveLastReceivedAt, NextAttemptAt)
            {
                UsesCliSnapshot = current.Selection.UsesCliSnapshot,
            };
        }
    }

    public bool IsCurrent(long generation)
    {
        lock (_sync) return generation == _generation;
    }

    public UsageSnapshot ForDisplay(UsageSnapshot snapshot, bool setupCompleted)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!setupCompleted ||
            HasReceivedObservation ||
            snapshot.Availability != UsageAvailability.Setup)
        {
            return snapshot;
        }

        return snapshot with
        {
            Availability = UsageAvailability.Waiting,
            Reason = "CLAUDE_WAITING_FOR_FIRST_OBSERVATION",
            IsStale = false,
        };
    }

    public async Task RefreshAfterResumeAsync(Func<bool> consumeRequest, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task attempt;
            bool started;
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_coordinator is null || _configuration is not { } configuration ||
                    configuration.AcquisitionMode == ClaudeUsageAcquisitionMode.StatusLineOnly)
                {
                    consumeRequest();
                    return;
                }

                // Setup can run outside the host refresh gate. Wait for it to settle before resetting backoff.
                if (_coordinator.PendingRefresh is { } pending)
                {
                    attempt = pending;
                    started = false;
                }
                else
                {
                    if (!consumeRequest()) return;
                    _diagnostic?.Invoke("claude-resume-refresh");
                    attempt = RefreshAsync(configuration.AcquisitionMode, manual: true, DateTimeOffset.UtcNow, cancellationToken);
                    started = true;
                }
            }
            try { await attempt.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (!started && !cancellationToken.IsCancellationRequested)
            {
                // A settings change can retire the setup attempt while the request is pending.
            }
            if (started) return;
        }
    }

    private void SetDisplayMode(ClaudeUsageAcquisitionMode mode, DateTimeOffset now)
    {
        if (mode == ClaudeUsageAcquisitionMode.StatusLineOnly) _statusLineOnlySince ??= now;
        else _statusLineOnlySince = null;
        _mode = mode;
    }

    public Task<UsageSnapshot> TestConnectionAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        RefreshCoreAsync(ClaudeUsageAcquisitionMode.OfficialCliOnly, true, now, connectionTest: true, cancellationToken);

    public Task<UsageSnapshot> RefreshAsync(
        ClaudeUsageAcquisitionMode mode,
        bool manual,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        RefreshCoreAsync(mode, manual, now, connectionTest: false, cancellationToken);

    private async Task<UsageSnapshot> RefreshCoreAsync(
        ClaudeUsageAcquisitionMode mode, bool manual, DateTimeOffset now,
        bool connectionTest, CancellationToken cancellationToken)
    {
        ClaudeUsageSourceCoordinator coordinator;
        long generation;
        Task<ClaudeActiveRefreshOutcome> activeTask;
        bool requestedCli = manual && mode == ClaudeUsageAcquisitionMode.OfficialCliOnly;
        lock (_sync)
        {
            if (connectionTest && _coordinator is null) throw new OperationCanceledException();
            coordinator = _coordinator ??
                throw new InvalidOperationException("Claude usage coordinator is unavailable.");
            generation = _generation;
            // Setup requests a CLI result even when the widget is displaying statusLine.
            // Keep the configured selection throughout the request, including concurrent receipts.
            SetDisplayMode(requestedCli ? _configuration!.AcquisitionMode : mode, now);
            if (mode == ClaudeUsageAcquisitionMode.StatusLineOnly)
            {
                ClaudeRuntimeSnapshot passive = SnapshotLocked(now);
                Publish(passive);
                return passive.Snapshot;
            }
            activeTask = coordinator.RefreshAsync(mode, manual, now, cancellationToken);
        }

        ClaudeActiveRefreshOutcome outcome = await activeTask.ConfigureAwait(false);

        ClaudeRuntimeSnapshot? current = null;
        lock (_sync)
        {
            if (generation == _generation &&
                ReferenceEquals(coordinator, _coordinator) &&
                outcome.WasInvoked &&
                outcome.Observation is { } observation &&
                outcome.InvocationId != _lastCommittedInvocationId)
            {
                _state.CommitActive(observation, outcome.RequestedAt, _policy, out string? diagnosticCode);
                _lastCommittedInvocationId = outcome.InvocationId;
                ClaudeRuntimeSnapshot committedSnapshot = SnapshotLocked(observation.ReceivedAt);
                current = committedSnapshot;
                if (diagnosticCode is not null)
                    ReportAcquisition(diagnosticCode, committedSnapshot.Snapshot);
            }
            else if (generation == _generation &&
                ReferenceEquals(coordinator, _coordinator))
            {
                current = SnapshotLocked(now);
            }
        }
        if (current is { } committed) Publish(committed);
        // A retained display value must never turn a failed, skipped or superseded test into success.
        if (connectionTest && !current.HasValue) throw new OperationCanceledException();
        if (requestedCli && current.HasValue)
        {
            if (outcome.Observation is { Source: ClaudeUsageSourceKind.CliScreen } cliResult)
                return cliResult.Snapshot;
            return UsageSnapshot.Loading(UsageProvider.Claude, now) with
            {
                Availability = UsageAvailability.Error,
                Reason = outcome.SkipReason ?? "ACTIVE_SOURCE_NOT_CLI_SCREEN",
            };
        }
        return current?.Snapshot ?? Current(DateTimeOffset.UtcNow).Snapshot;
    }

    public bool ObservePassive(UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ClaudeRuntimeSnapshot? changed = null;
        lock (_sync)
        {
            if (_coordinator is null) return false;
            ClaudeRuntimeSnapshot before = SnapshotLocked(snapshot.ReceivedAt);
            _state.CommitPassive(snapshot);
            ClaudeRuntimeSnapshot after = SnapshotLocked(snapshot.ReceivedAt);
            if (before.Selection != after.Selection) changed = after;
        }
        if (changed is { } candidate) Publish(candidate);
        return true;
    }

    private static ClaudeUsageSourceCoordinator CreateCoordinator(IClaudeUsageSource source) =>
        new ClaudeUsageSourceCoordinator(source);

    private ClaudeRuntimeSnapshot SnapshotLocked(DateTimeOffset now)
    {
        (ClaudeUsageChannelState active, ClaudeUsageChannelState passive) = _state.Read(now, _policy);
        ClaudeUsageSelection selection = ClaudeUsageSourceSelector.Select(
            _mode,
            active,
            passive,
            now,
            _policy,
            _coordinator?.IsRefreshInFlight == true);
        if (_mode == ClaudeUsageAcquisitionMode.StatusLineOnly &&
            !_state.HasPassiveObservation &&
            _statusLineOnlySince is { } since)
        {
            int elapsedMinutes = Math.Max(0, (int)(now - since).TotalMinutes);
            selection = selection with
            {
                Snapshot = selection.Snapshot with
                {
                    Availability = UsageAvailability.Waiting,
                    Reason = elapsedMinutes < 2
                        ? "STATUSLINE_WAITING"
                        : $"STATUSLINE_NOT_RECEIVED:{elapsedMinutes}",
                    Windows = [],
                    LastSuccessfulAt = null,
                },
                FreshnessKind = ClaudeUsageFreshnessKind.None,
            };
        }
        _currentSource = selection.Source;
        return new(_generation, selection.Snapshot, selection);
    }

    private void ReportAcquisition(string code, UsageSnapshot snapshot)
    {
        if (_diagnostic is null) return;
        if (!string.Equals(code, _lastAcquisitionCode, StringComparison.Ordinal))
        {
            _lastAcquisitionCode = code;
            _diagnostic($"claude-acquisition:{code}");
        }

        string displayStatus = $"claude-status:{snapshot.Availability}:{snapshot.Reason ?? "-"}";
        if (!string.Equals(displayStatus, _lastDisplayStatus, StringComparison.Ordinal))
        {
            _lastDisplayStatus = displayStatus;
            _diagnostic(displayStatus);
        }
    }

    private void Publish(ClaudeRuntimeSnapshot snapshot)
    {
        try { SnapshotChanged?.Invoke(snapshot); }
        catch (Exception) { }
    }

    private void DetachCoordinator()
    {
        if (_coordinator is { } coordinator && coordinator.ScheduledSource is { } scheduled)
        {
            if (_progressHandler is not null) scheduled.ProgressChanged -= _progressHandler;
            coordinator.Cancel();
            _retired.Add(coordinator.DisposeAsync().AsTask());
        }
        _progressHandler = null;
        _coordinator = null;
    }
}

public sealed class ClaudeActiveSourceConfiguration
{
    public ClaudeActiveSourceConfiguration(
        string? executablePath,
        string bridgePath,
        TimeSpan startupTimeout,
        ClaudeUsageAcquisitionMode acquisitionMode = ClaudeUsageAcquisitionMode.Automatic)
    {
        ExecutablePath = NormalizeExecutable(executablePath);
        BridgePath = Path.GetFullPath(
            bridgePath ?? throw new ArgumentNullException(nameof(bridgePath)));
        StartupTimeout = startupTimeout;
        AcquisitionMode = acquisitionMode;
    }

    public string ExecutablePath { get; }

    public string BridgePath { get; }

    public TimeSpan StartupTimeout { get; }
    public ClaudeUsageAcquisitionMode AcquisitionMode { get; }

    public bool IsEquivalentTo(ClaudeActiveSourceConfiguration other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return
            string.Equals(ExecutablePath, other.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(BridgePath, other.BridgePath, StringComparison.OrdinalIgnoreCase) &&
            StartupTimeout == other.StartupTimeout && AcquisitionMode == other.AcquisitionMode;
    }

    private static string NormalizeExecutable(string? executablePath)
    {
        string value = executablePath?.Trim() ?? string.Empty;
        return value.Length > 0 && Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : value;
    }
}

public readonly record struct ClaudeRuntimeHealth(
    ClaudeUsageSourceKind? SelectedSource,
    DateTimeOffset? ActiveLastAttemptAt,
    string? ActiveFailureReason,
    DateTimeOffset? PassiveLastReceivedAt, DateTimeOffset? NextAttemptAt = null)
{
    public bool UsesCliSnapshot { get; init; }
}
