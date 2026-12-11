using AiUsageMonitor.TestSupport;
using AiUsageMonitor.Claude.Acquisition;
using AiUsageMonitor.App.UI.Hosting;
using AiUsageMonitor.Core.Settings;
using AiUsageMonitor.Core.WorkStatus;
using AiUsageMonitor.Core.Usage;
using AiUsageMonitor.WorkStatus;
using AiUsageMonitor.Claude.Transport;
using Avalonia.Controls;
using PlacementMode = AiUsageMonitor.Core.Settings.PlacementMode;
using Avalonia.Media.Imaging;
using AiUsageMonitor.Platform;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace AiUsageMonitor.App.UI.Tests;

public sealed class WidgetHostingTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SetupSuccessSurvivesSettingsSaveAndReload(bool keepVisible)
    {
        string root = WorkStatusTestDirectory.Create("setup-save");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings { ShowClaudeUsage = false, ShowCodexUsage = false });
        await using var host = new WidgetHost(SettingsTestServices(paths, root, new SuccessfulSource()), () => { });
        await host.StartAsync();
        host.ShowSettings();
        var dialog = host.OpenSettingsWindow!;
        dialog.RequestClaudeSetup();
        await WaitForAsync(() => host.OpenClaudeSetupWindow is not null);
        Assert.True(dialog.ShowClaudeBox.IsChecked);
        await host.OpenClaudeSetupWindow!.TestConnectionAsync();
        // Saving the editor may overlap the asynchronous connection-success write.
        host.OpenClaudeSetupWindow!.Close();
        dialog.ShowClaudeBox.IsChecked = keepVisible;
        dialog.RefreshBox.Text = "600";
        dialog.Save();
        await WaitForAsync(() => host.Settings.RefreshIntervalSeconds == 600);
        var saved = await store.LoadAsync();
        Assert.True(saved.ClaudeSetupCompleted);
        Assert.Equal(keepVisible, saved.ShowClaudeUsage);
        Assert.Equal(600, saved.RefreshIntervalSeconds);
        await host.DisposeAsync();
        Action? resume = null;
        var restartedSource = new SuccessfulSource();
        await using var restarted = new WidgetHost(SettingsTestServices(paths, root, restartedSource,
            monitor: callback => { resume = callback; return restartedSource; }), () => { });
        await restarted.StartAsync();
        Assert.True(restarted.Settings.ClaudeSetupCompleted);
        Assert.Equal(keepVisible, restarted.ViewModel!.ShowClaude);
        if (keepVisible)
        {
            int before = restartedSource.Attempts;
            resume!();
            await WaitForAsync(() => restartedSource.Attempts == before + 1);
        }
    }

    private static WidgetHostServices SettingsTestServices(TestPaths paths, string root, IClaudeUsageSource source,
        TimeProvider? clock = null, Func<Action, IAsyncDisposable>? monitor = null, Action<string, Exception?>? diagnostic = null,
        FakeListener? listener = null, IClaudeUsageSource? officialSource = null) => new()
        {
            AppPaths = paths,
            Startup = new FakeStartup(),
            ShellOpener = new FakeShell(),
            CreateLayerController = () => new FakeLayer(),
            ClaudeWorkspace = new AppPathClaudeWorkspace(paths),
            ClaudeSourceFactory = config => config.AcquisitionMode == ClaudeUsageAcquisitionMode.OfficialCliOnly
                ? officialSource ?? source : source,
            ClaudeBridgePath = Path.Combine(root, "bridge"),
            ReadmePath = Path.Combine(root, "README.md"),
            UserProfile = root,
            InheritedCodexHome = null,
            CreateClaudeListener = listener is null ? null : () => listener,
            PollTime = clock ?? TimeProvider.System,
            PollRandom = () => 0.5,
            StartPowerResumeMonitor = monitor,
            Diagnostic = diagnostic ?? ((_, _) => { }),
        };

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditorPreservesConcurrentDragUnlessPositionWasEdited(bool reset)
    {
        string root = WorkStatusTestDirectory.Create("editor-drag");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings { ShowCodexUsage = false, ClickThrough = false });
        await using var host = new WidgetHost(SettingsTestServices(paths, root, new SuccessfulSource()), () => { });
        await host.StartAsync();
        var window = host.Window!;
        MainWindowTestSupport.Settle(window);
        host.ShowSettings();
        var dialog = host.OpenSettingsWindow!;
        Assert.True(window.TryBeginUserMove());
        window.Position = new PixelPoint(300, 300);
        window.CompleteUserMove();
        await WaitForAsync(() => host.Settings.PlacementMode == PlacementMode.Custom);
        var moved = host.Settings;
        await host.ApplyDisplayModeAsync(WidgetDisplayMode.Compact);
        if (reset) dialog.ResetPosition();
        dialog.RefreshBox.Text = "600";
        dialog.Save();
        await WaitForAsync(() => host.Settings.RefreshIntervalSeconds == 600);
        var saved = await store.LoadAsync();
        Assert.Equal(WidgetDisplayMode.Compact, saved.DisplayMode);
        Assert.Equal(reset ? PlacementMode.Preset : PlacementMode.Custom, saved.PlacementMode);
        Assert.Equal(reset ? null : moved.CustomLeftFraction, saved.CustomLeftFraction);
        Assert.Equal(reset ? null : moved.CustomTopFraction, saved.CustomTopFraction);
    }

    [AvaloniaFact]
    public async Task DisablingClaudeDuringFirstReadDoesNotCancelStartup()
    {
        string root = WorkStatusTestDirectory.Create("disable-on-start");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings { ShowCodexUsage = false, ShowCodexWorkStatus = true, ShowClaudeUsage = true });
        var source = new CancellableAttempt(1);
        await using var host = new WidgetHost(SettingsTestServices(paths, root, source), () => { });
        bool started = false;
        host.Started += () => started = true;
        Task starting = host.StartAsync();
        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Task saving = host.ApplySavedSettingsAsync(host.Settings with { ShowClaudeUsage = false }, true, false);
        await Task.WhenAll(starting, saving).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(source.Release.Task.IsCanceled);
        Assert.True(started);
        Assert.False(host.ViewModel!.ShowClaude);
    }

    [AvaloniaFact]
    public async Task DisablingClaudeClosesSetupAndCancelsLateTestClicks()
    {
        string root = WorkStatusTestDirectory.Create("disable-setup");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings { ShowCodexUsage = false, ShowClaudeUsage = true });
        var source = new SuccessfulSource();
        await using var host = new WidgetHost(SettingsTestServices(paths, root, source), () => { });
        await host.StartAsync();
        host.ShowClaudeSetup();
        var dialog = host.OpenClaudeSetupWindow!;
        await host.ApplySavedSettingsAsync(host.Settings with { ShowClaudeUsage = false }, true, false);
        Assert.Null(host.OpenClaudeSetupWindow);
        Assert.False(dialog.IsVisible);
        await dialog.TestConnectionAsync();
        Assert.Equal(1, source.Attempts);
        Assert.False(host.Settings.ClaudeSetupCompleted);
    }

    [AvaloniaFact]
    public async Task OfficialOnlyTestFailureCannotUseRetainedSuccessToCompleteSetup()
    {
        string root = WorkStatusTestDirectory.Create("official-setup");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings
        {
            ShowCodexUsage = false,
            ShowClaudeUsage = true,
            ClaudeUsageAcquisitionMode = ClaudeUsageAcquisitionMode.OfficialCliOnly,
        });
        var source = new SuccessfulSource(failAt: 2);
        await using var host = new WidgetHost(SettingsTestServices(paths, root, source), () => { });
        await host.StartAsync();
        host.ShowClaudeSetup();
        var dialog = host.OpenClaudeSetupWindow!;
        bool succeeded = false;
        dialog.SetupSucceeded += () => succeeded = true;
        await dialog.TestConnectionAsync();
        Assert.Equal(2, source.Attempts);
        Assert.Contains("CLI_TIMEOUT", dialog.ActionMessageText.Text);
        Assert.False(succeeded);
        Assert.False((await store.LoadAsync()).ClaudeSetupCompleted);
        Assert.NotEmpty(host.ViewModel!.Claude.Rows);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingNewClaudeModeRefreshesReplacementOnceEvenIfOldReadIsBusy(bool cancel)
    {
        string root = WorkStatusTestDirectory.Create("change-mode");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings { ShowCodexUsage = false, ShowClaudeUsage = true });
        DelayedAttempt old = cancel ? new CancellableAttempt(2) : new DelayedAttempt(2);
        var next = new SuccessfulSource();
        await using var host = new WidgetHost(SettingsTestServices(paths, root, old, officialSource: next), () => { });
        await host.StartAsync();
        Task reading = host.RequestRefreshAsync();
        await old.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Task saving = host.ApplySavedSettingsAsync(host.Settings with
        {
            ClaudeUsageAcquisitionMode = ClaudeUsageAcquisitionMode.OfficialCliOnly,
        }, true, false);
        try { await WaitForAsync(() => host.Settings.ClaudeUsageAcquisitionMode == ClaudeUsageAcquisitionMode.OfficialCliOnly); }
        finally { old.Release.TrySetResult(); }
        await Task.WhenAll(reading, saving);
        Assert.Equal(cancel, old.Release.Task.IsCanceled);
        Assert.Equal(1, next.Attempts);
        Assert.Equal(2, host.ViewModel!.Claude.Rows.Count);
    }

    private sealed class CancellableAttempt(int delayAttempt) : DelayedAttempt(delayAttempt), IClaudeScheduledUsageSource
    {
        public DateTimeOffset? NextAttemptAt => null;
        public event Action<UsageSnapshot>? ProgressChanged { add { } remove { } }
        public void Cancel() => Release.TrySetCanceled();
        public void ResetRetry() { }
        public void Recheck(bool releaseSafety) { }
        public string DescribeStop() => string.Empty;
    }

    [AvaloniaFact]
    public async Task MoneyCardsHideImmediatelyWhenSavingDuringClaudeRead()
    {
        string root = WorkStatusTestDirectory.Create("hide-balance");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings
        {
            ShowClaudeUsage = true,
            ShowCredits = true,
            ShowAdditionalUsage = true,
            CodexMonetarySettingsInitialized = true,
            CodexAccounts = [new() { Id = "a", CodexHomePath = Directory.CreateDirectory(Path.Combine(root, "notification-switch-account-a")).FullName }],
            CodexExecutablePath = FakeExecutableLocator.FindCodexFakeAppServer(),
        });
        var source = new DelayedAttempt(2);
        await using var host = new WidgetHost(SettingsTestServices(paths, root, source), () => { });
        await host.StartAsync();
        var usage = Assert.Single(host.ViewModel!.CodexAccounts).Usage;
        await WaitForAsync(() => usage.Rows.Count == 1);
        Assert.True(usage.CreditBalance.IsVisible);
        Assert.True(usage.AdditionalUsage.IsVisible);
        Task reading = host.RequestRefreshAsync();
        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Task saving = host.ApplySavedSettingsAsync(host.Settings with { ShowCredits = false, ShowAdditionalUsage = false }, true, false);
        try
        {
            await WaitForAsync(() => !usage.ShowCredits);
            Assert.False(usage.CreditBalance.IsVisible);
            Assert.False(usage.AdditionalUsage.IsVisible);
            Assert.Single(usage.Rows);
        }
        finally { source.Release.TrySetResult(); }
        await Task.WhenAll(reading, saving);
    }

    [AvaloniaFact]
    public async Task ChangedCodexHomeClearsOldValueAndRefreshesAfterBusyClaude()
    {
        string root = WorkStatusTestDirectory.Create("switch-home");
        var paths = new TestPaths(root);
        var account = new CodexAccountSettings
        {
            Id = "one",
            DisplayName = "A",
            CodexHomePath = Directory.CreateDirectory(Path.Combine(root, "account-a")).FullName,
        };
        var replacement = account with
        {
            DisplayName = "B",
            CodexHomePath = Directory.CreateDirectory(Path.Combine(root, "account-b")).FullName,
        };
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings
        {
            ShowClaudeUsage = true,
            ClaudeSetupCompleted = true,
            CodexAccounts = [account],
            CodexExecutablePath = FakeExecutableLocator.FindCodexFakeAppServer(),
        });
        var source = new DelayedAttempt(2);
        await using var host = new WidgetHost(SettingsTestServices(paths, root, source), () => { });
        await host.StartAsync();
        var row = Assert.Single(host.ViewModel!.CodexAccounts);
        await WaitForAsync(() => row.Usage.Rows.Count == 1);
        Assert.Equal("75", row.Usage.Rows[0].Value);
        Task manual = host.RequestRefreshAsync();
        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Task save = host.ApplySavedSettingsAsync(host.Settings with { CodexAccounts = [replacement] }, true, false);
        try
        {
            await WaitForAsync(() => row.DisplayName == "B");
            Assert.Empty(row.Usage.Rows);
            Assert.False(row.Usage.IsFreshnessVisible);
        }
        finally { source.Release.TrySetResult(); }
        await Task.WhenAll(manual, save);
        await WaitForAsync(() => row.Usage.Rows.Count == 1);
        Assert.Equal("30", row.Usage.Rows[0].Value);
    }

    [AvaloniaFact]
    public async Task WorkHooksStartWhileInitialUsageReadIsPending()
    {
        string root = WorkStatusTestDirectory.Create("startup-hooks");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings { ShowCodexUsage = false, ShowCodexWorkStatus = true, ShowClaudeUsage = true });
        var source = new DelayedAttempt(1);
        await using var host = new WidgetHost(SettingsTestServices(paths, root, source), () => { });
        Task starting = host.StartAsync();
        try
        {
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            WorkStatusCollector.WriteEvent(((IAppPathProvider)paths).WorkStatusDirectory,
                new(1, "work", WorkProvider.CodexDesktop, "session", "turn", WorkEventKind.Started, DateTimeOffset.UtcNow, true));
            await WaitForAsync(() => host.ViewModel!.WorkStatus.Rows[0].Status == "作業中 1");
            Assert.False(starting.IsCompleted);
        }
        finally { source.Release.TrySetResult(); }
        await starting;
    }

    private class DelayedAttempt(int delayAttempt) : IClaudeUsageSource
    {
        private int _attempts;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ClaudeUsageObservation> RefreshAsync(CancellationToken cancellationToken)
        {
            if (++_attempts == delayAttempt)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return new(ClaudeUsageSourceKind.CliScreen, UsageSnapshot.Loading(UsageProvider.Claude, DateTimeOffset.UtcNow));
        }
    }

    [AvaloniaFact]
    public async Task SetupKeepsPassiveSelectionAndResetExpiresWithoutPolling()
    {
        string root = WorkStatusTestDirectory.Create("passive-expiry");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings
        {
            ShowCodexUsage = false,
            ShowClaudeUsage = true,
            RefreshIntervalSeconds = 900,
            ClaudeUsageAcquisitionMode = ClaudeUsageAcquisitionMode.StatusLineOnly,
        });
        var listener = new FakeListener();
        var clock = new ManualPollClock();
        var source = new SuccessfulSource();
        await using var host = new WidgetHost(SettingsTestServices(paths, root, source, clock, listener: listener), () => { });
        await host.StartAsync();
        host.ShowClaudeSetup();
        await host.OpenClaudeSetupWindow!.TestConnectionAsync();
        host.OpenClaudeSetupWindow.Close();
        await WaitForAsync(() => host.Settings.ClaudeSetupCompleted);
        DateTimeOffset now = clock.GetUtcNow();
        var observation = UsageSnapshot.Loading(UsageProvider.Claude, now) with
        {
            Availability = UsageAvailability.Available,
            LastSuccessfulAt = now,
            Windows = [new(null, null, "five_hour", 50, 300, now.AddSeconds(5), null)],
        };
        listener.Publish(observation);
        var rows = host.ViewModel!.Claude.Rows;
        Assert.Equal("50", Assert.Single(rows).Value);
        clock.Advance(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => rows.Count == 0);

        // A new receipt with no reset still expires at the passive freshness limit.
        now = clock.GetUtcNow();
        listener.Publish(observation with
        {
            ReceivedAt = now,
            TakenAt = now,
            LastSuccessfulAt = now,
            Windows = [observation.Windows[0] with { ResetsAt = null }],
        });
        Assert.Single(rows);
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await WaitForAsync(() => rows.Count == 0);
        Assert.Equal(1, source.Attempts);
    }

    [AvaloniaFact]
    public async Task CancelledEditorAndFailedSavePreserveCommittedSettings()
    {
        string root = WorkStatusTestDirectory.Create("settings-failure");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings { ShowCodexUsage = false });
        var diagnostics = new List<string>();
        await using var host = new WidgetHost(SettingsTestServices(paths, root, new SuccessfulSource(),
            diagnostic: (code, _) => diagnostics.Add(code)), () => { });
        await host.StartAsync();
        var before = host.Settings;
        host.ShowSettings();
        host.OpenSettingsWindow!.RefreshBox.Text = "900";
        host.OpenSettingsWindow.Close();
        Assert.Equal(before.RefreshIntervalSeconds, (await store.LoadAsync()).RefreshIntervalSeconds);

        // Occupy the destination with a directory so the final atomic rename fails.
        File.Move(paths.SettingsFilePath, paths.SettingsFilePath + ".original");
        Directory.CreateDirectory(paths.SettingsFilePath);
        await host.ApplySavedSettingsAsync(before with { RefreshIntervalSeconds = 900 }, false, false);
        Assert.Same(before, host.Settings);
        Assert.Contains("settings-save-failure", diagnostics);
    }

    private sealed class SuccessfulSource(int failAt = 0) : IClaudeUsageSource, IAsyncDisposable
    {
        public int Attempts { get; private set; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<ClaudeUsageObservation> RefreshAsync(CancellationToken token)
        {
            Attempts++;
            var now = DateTimeOffset.UtcNow;
            if (Attempts == failAt)
                return Task.FromResult(new ClaudeUsageObservation(ClaudeUsageSourceKind.CliScreen,
                    UsageSnapshot.Loading(UsageProvider.Claude, now) with { Availability = UsageAvailability.Error, Reason = "CLI_TIMEOUT" }));
            return Task.FromResult(new ClaudeUsageObservation(ClaudeUsageSourceKind.CliScreen,
                UsageSnapshot.Loading(UsageProvider.Claude, now) with
                {
                    Availability = UsageAvailability.Available,
                    LastSuccessfulAt = now,
                    Reason = null,
                    Windows = [new(null, null, "five_hour", 25, 300, now.AddHours(1), null), new(null, null, "seven_day", 30, 10080, now.AddDays(1), null)]
                }));
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualClicksJoinClaudeResumeAndFetchCodexOnce(bool enableOnSave)
    {
        string root = WorkStatusTestDirectory.Create("resume-host");
        try
        {
            var paths = new TestPaths(root);
            string codexHome = Directory.CreateDirectory(Path.Combine(root, ".codex")).FullName;
            using (var store = new FileSystemSettingsStore(paths.SettingsFilePath))
                await store.SaveAsync(new AppSettings
                {
                    ShowCodexUsage = !enableOnSave,
                    CodexExecutablePath = Environment.ProcessPath,
                    ShowClaudeUsage = true,
                    ClaudeSetupCompleted = true,
                });

            Action? resume = null;
            var source = new ResumeHostSource();
            var codex = new CountingCodexLauncher();
            var codes = new List<string>();
            var services = new WidgetHostServices
            {
                AppPaths = paths,
                Startup = new FakeStartup(),
                ShellOpener = new FakeShell(),
                CreateLayerController = () => new FakeLayer(),
                ClaudeSourceFactory = _ => source,
                ClaudeWorkspace = new AppPathClaudeWorkspace(paths),
                ClaudeBridgePath = Path.Combine(root, "bridge"),
                ReadmePath = Path.Combine(root, "README.md"),
                UserProfile = root,
                InheritedCodexHome = codexHome,
                CodexProcessLauncher = codex,
                StartPowerResumeMonitor = request =>
                {
                    resume = request;
                    return source;
                },
                Diagnostic = (code, _) => codes.Add(code),
            };
            await using var host = new WidgetHost(services, () => { });
            await host.StartAsync();
            Assert.Equal(1, source.Attempts);
            Assert.NotNull(source.NextAttemptAt);
            Assert.Equal(!enableOnSave, codex.Starts > 0);
            int initialCodexStarts = codex.Starts;

            Assert.NotNull(resume);
            await Task.Run(resume, TestContext.Current.CancellationToken);
            await WaitForAsync(() => source.Attempts == 2);
            Assert.Equal(initialCodexStarts, codex.Starts);
            Assert.Equal(1, source.Resets);

            resume();
            await WaitForAsync(() => source.Attempts == 3);
            Task save = enableOnSave
                ? host.ApplySavedSettingsAsync(host.Settings with { ShowCodexUsage = true }, true, true)
                : Task.CompletedTask;
            if (enableOnSave) await WaitForAsync(() => host.ViewModel!.ShowCodex);
            Task manual = Task.WhenAll(save, host.RequestRefreshAsync(), host.RequestRefreshAsync());
            Assert.False(manual.IsCompleted);
            source.FinishBusy.TrySetResult();
            await manual;
            Assert.Equal(initialCodexStarts + 1, codex.Starts);
            Assert.Equal(3, source.Attempts);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaTheory]
    [InlineData(900, 60)]
    [InlineData(60, 900)]
    public async Task SavedIntervalControlsTheNextPoll(int initial, int updated)
    {
        string root = WorkStatusTestDirectory.Create("interval-change");
        var paths = new TestPaths(root);
        using var store = new FileSystemSettingsStore(paths.SettingsFilePath);
        await store.SaveAsync(new AppSettings { ShowCodexUsage = false, ShowClaudeUsage = true, RefreshIntervalSeconds = initial });
        var clock = new ManualPollClock();
        var source = new SuccessfulSource();
        await using var host = new WidgetHost(SettingsTestServices(paths, root, source, clock), () => { });
        await host.StartAsync();
        await host.ApplySavedSettingsAsync(host.Settings with { RefreshIntervalSeconds = updated }, true, true);
        int baseline = source.Attempts;
        // The scheduler resumes on a worker. Advancing the fake clock between its
        // deadline calculation and timer registration would move the alarm forward.
        DateTimeOffset due = clock.GetUtcNow().AddSeconds(updated);
        await WaitForAsync(() => clock.HasAlarmAt(due));
        clock.Advance(TimeSpan.FromSeconds(updated - 1));
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.Equal(baseline, source.Attempts);
        clock.Advance(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => source.Attempts == baseline + 1);
    }

    [Theory]
    [InlineData(1d)]
    [InlineData(1.5d)]
    [InlineData(2d)]
    public void PlacementRoundTripsAcrossCoordinateScales(double scale)
    {
        var screen = new ScreenInfo("display", "id", true, new PixelRect(-1800, 100, 1600, 900), scale);
        var geometry = new InformationGeometry(280, 210, 12, 8);
        var settings = new AppSettings { PlacementMode = PlacementMode.Custom, CustomLeftFraction = .3, CustomTopFraction = .7 };
        PixelPoint position = WidgetScreenPlacement.Calculate(screen, geometry, settings);
        AppSettings saved = WidgetScreenPlacement.Capture(settings, screen, geometry, position);
        Assert.InRange(Math.Abs(saved.CustomLeftFraction!.Value - .3), 0, .002);
        Assert.InRange(Math.Abs(saved.CustomTopFraction!.Value - .7), 0, .002);
        Assert.Equal("id", saved.MonitorStableId);
        Assert.Equal(position, WidgetScreenPlacement.Calculate(screen, geometry, saved));
        Assert.Equal(position, WidgetScreenPlacement.ClampCurrent(screen, geometry, position));
    }

    [Fact]
    public void MissingMonitorFallsBackAndStableIdentityOverridesDisplayName()
    {
        ScreenInfo primary = new("primary", "one", true, new PixelRect(0, 0, 1000, 800), 1);
        ScreenInfo other = new("other", "two", false, new PixelRect(1000, 0, 1000, 800), 2);
        ScreenInfo[] screens = [primary, other];
        Assert.Equal(other, WidgetScreenPlacement.SelectScreen(screens, "primary", "two"));
        Assert.Equal(primary, WidgetScreenPlacement.SelectScreen(screens, "other", "missing"));
        Assert.Equal(other, WidgetScreenPlacement.SelectScreen(screens, "other", null));
        Assert.Equal(other, WidgetScreenPlacement.ScreenContaining(screens, new PixelPoint(1900, 400)));
        Assert.Equal(other, WidgetScreenPlacement.ScreenContaining(screens, new PixelPoint(2500, 400)));
        Assert.Null(WidgetScreenPlacement.SelectScreen([], null, null));
        Assert.Null(WidgetScreenPlacement.ScreenContaining([], default));
    }

    [AvaloniaFact]
    public void SplitBackgroundFollowsVisibilityPositionAndSettings()
    {
        var settings = new AppSettings
        {
            BackgroundEnabled = true,
            AlwaysOnTop = true,
            HideBackgroundBehindWindows = true,
            BackgroundFillMode = BackgroundFillMode.EdgeFade,
            BackgroundEdgeFadePercent = 25
        };
        var main = MainWindowTestSupport.ShowLaidOut(MainWindowTestSupport.CreateLoadingViewModel(), settings);
        var layer = new FakeLayer();
        using var coordinator = new BackgroundLayerCoordinator(main, layer, (_, _) => { });
        coordinator.Background.HandleOverrideForTest = 42;
        try
        {
            coordinator.Apply(settings);
            MainWindowTestSupport.Settle(main);
            coordinator.Sync();
            Assert.True(coordinator.Background.IsVisible);
            Assert.Equal(WidgetLayerMode.AlwaysOnBottom, layer.Mode);
            Assert.True(layer.ClickThrough);
            InformationGeometry info = main.GetInformationGeometry();
            Assert.Equal(info.WidthDip * 1.5, coordinator.Background.Width, 2);
            main.Position = new PixelPoint(600, 400);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(600 - (int)Math.Round(info.WidthDip * .25), coordinator.Background.Position.X);
            main.Hide();
            Assert.False(coordinator.Background.IsVisible);
            main.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.True(coordinator.Background.IsVisible);
            coordinator.Apply(settings with { HideBackgroundBehindWindows = false });
            Assert.False(coordinator.Background.IsVisible);
            coordinator.Apply(settings);
            main.Close();
            Assert.True(layer.Disposed);
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public async Task HostPersistsSettingsAndDisposesWindowsWithoutStartingCli()
    {
        string root = Path.Combine(Path.GetTempPath(), "aiusage-host-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TestPaths(root);
            using (var store = new FileSystemSettingsStore(paths.SettingsFilePath))
                await store.SaveAsync(new AppSettings { ShowCodexUsage = false, ShowClaudeUsage = false });
            var startup = new FakeStartup();
            var layers = new List<FakeLayer>();
            var services = new WidgetHostServices
            {
                AppPaths = paths,
                Startup = startup,
                ShellOpener = new FakeShell(),
                CreateLayerController = () => { var layer = new FakeLayer(); layers.Add(layer); return layer; },
                ClaudeSourceFactory = _ => new UnavailableClaudeUsageSource(),
                ClaudeWorkspace = new AppPathClaudeWorkspace(paths),
                ClaudeBridgePath = Path.Combine(root, "bridge"),
                ReadmePath = Path.Combine(root, "README.md"),
                InheritedCodexHome = null,
                UserProfile = root,
            };
            await using var host = new WidgetHost(services, () => { });
            await host.StartAsync();
            Assert.True(host.Window!.IsVisible);
            Assert.False(host.Window.Topmost); // native layer is the sole owner
            Assert.False(host.IsClaudeListening);
            Assert.Equal(WidgetLayerMode.AlwaysOnTop, layers[0].Mode);
            host.ToggleWidgetVisibility();
            Assert.False(host.Window.IsVisible);
            host.ShowWidget();
            Assert.True(host.Window.IsVisible);
            host.ToggleWidgetVisibility();
            host.ShowWidget();
            host.Window.WindowState = WindowState.Minimized;
            host.ShowWidget();
            Assert.Equal(WindowState.Normal, host.Window.WindowState);
            Assert.True(host.Window.IsVisible);
            Assert.Equal(1, layers[0].AttachCalls);
            // WPF版と同じく、常駐アイコンは1回のクリックでは何もせず、ダブルクリックで設定を開く。
            host.OnTrayClicked();
            Assert.Null(host.OpenSettingsWindow);
            host.OnTrayClicked();
            Assert.NotNull(host.OpenSettingsWindow);
            Assert.False(host.OpenSettingsWindow!.ShowInTaskbar);
            Assert.Equal("AI Usage Monitor 設定", host.OpenSettingsWindow.Title);
            Assert.Equal("AI Usage Monitor", host.TrayToolTip());
            host.OpenSettingsWindow.Close();
            Assert.Null(host.OpenSettingsWindow);
            host.ShowSettings();
            Assert.NotNull(host.OpenSettingsWindow);
            host.OpenSettingsWindow!.Close();
            await host.ApplyDisplayModeAsync(WidgetDisplayMode.Compact);
            await host.ApplySavedSettingsAsync(host.Settings with { StartWithWindows = true, AlwaysOnTop = false, ClickThrough = false }, false, false);
            Assert.True(startup.Enabled);
            Assert.Equal(WidgetLayerMode.Normal, layers[0].Mode);
            Assert.False(layers[0].ClickThrough);
            using var stored = new FileSystemSettingsStore(paths.SettingsFilePath);
            AppSettings restored = await stored.LoadAsync();
            Assert.Equal(WidgetDisplayMode.Compact, restored.DisplayMode);
            Assert.True(restored.StartWithWindows);
            await host.RequestRefreshAsync();
            await host.DisposeAsync();
            Assert.All(layers, layer => Assert.True(layer.Disposed));
            Assert.False(host.Window.IsVisible);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClaudeSetupAndPassiveLifecycleRemainIsolatedAndReportFailures(bool failListener)
    {
        string root = Path.Combine(Path.GetTempPath(), "aiusage-claude-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new TestPaths(root);
            using (var store = new FileSystemSettingsStore(paths.SettingsFilePath))
                await store.SaveAsync(new AppSettings { ShowCodexUsage = false, ShowClaudeUsage = true });
            var listener = new FakeListener();
            var diagnostics = new List<string>();
            using var bitmap = new RenderTargetBitmap(new PixelSize(16, 16));
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            stream.Position = 0;
            var services = new WidgetHostServices
            {
                AppPaths = paths,
                Startup = new FailingStartup(),
                ShellOpener = new FakeShell(),
                CreateLayerController = () => new FakeLayer(),
                ClaudeSourceFactory = _ => new UnavailableClaudeUsageSource(),
                CreateClaudeListener = () => failListener ? throw new IOException("fixture") : listener,
                ClaudeWorkspace = new AppPathClaudeWorkspace(paths),
                ClaudeBridgePath = Path.Combine(root, "bridge"),
                ReadmePath = Path.Combine(root, "README.md"),
                ClaudeSetupExample = "{}",
                StatusIcon = new WindowIcon(stream),
                InheritedCodexHome = null,
                UserProfile = root,
                Diagnostic = (code, _) => diagnostics.Add(code),
            };
            await using var host = new WidgetHost(services, () => { });
            await host.StartAsync();
            Assert.Equal(!failListener, host.IsClaudeListening);
            Assert.Contains("startup-apply-failure", diagnostics);
            if (failListener) Assert.Contains("claude-listener-start-failure", diagnostics);
            else listener.Publish(UsageSnapshot.Loading(UsageProvider.Claude, DateTimeOffset.UtcNow));
            host.ShowSettings();
            host.ShowSettings();
            Assert.NotNull(host.OpenSettingsWindow);
            host.OpenSettingsWindow!.Close();
            await host.CompleteWelcomeAsync(true);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(host.OpenClaudeSetupWindow);
            host.ShowClaudeSetup();
            await host.RequestRefreshAsync();
            await host.RequestRefreshAsync();
            // 理由コードは状態が変わったときだけ、列挙値として一度記録する。
            Assert.Single(diagnostics, code => code.StartsWith("claude-status:", StringComparison.Ordinal));
            await host.ApplyDisplayModeAsync(WidgetDisplayMode.Compact);
            await host.ApplyDisplayModeAsync(WidgetDisplayMode.Standard);
            await host.ApplySavedSettingsAsync(host.Settings with { ShowClaudeUsage = false }, true, true);
            Assert.False(host.IsClaudeListening);
            if (!failListener) Assert.True(listener.Disposed);
            await host.CompleteWelcomeAsync(false);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task WorkStatusTrialIsDiscoverableAndClosesWithoutUsageOrStartupChanges()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? Path.GetTempPath();
        string root = Path.Combine(parent, "work-status-trial", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var paths = new TestPaths(root);
        var startup = new FakeStartup();
        bool shutdown = false;
        var services = new WidgetHostServices
        {
            AppPaths = paths,
            WorkStatusOnly = true,
            Startup = startup,
            ShellOpener = new FakeShell(),
            CreateLayerController = () => new FakeLayer(),
            ClaudeSourceFactory = _ => throw new InvalidOperationException("Usage must stay disabled."),
            CreateClaudeListener = () => throw new InvalidOperationException("Usage must stay disabled."),
            ClaudeWorkspace = new AppPathClaudeWorkspace(paths),
            ClaudeBridgePath = Path.Combine(root, "bridge"),
            ReadmePath = Path.Combine(root, "README.md"),
            UserProfile = root,
        };
        await using var host = new WidgetHost(services, () => shutdown = true);
        await host.StartAsync();
        Assert.True(host.Window!.ShowInTaskbar);
        Assert.Equal("AI Usage Monitor（隔離検証）", host.TrayToolTip());
        host.Window.WindowState = WindowState.Minimized;
        host.ShowWidget();
        Assert.Equal(WindowState.Normal, host.Window.WindowState);
        Assert.True(host.Window.IsVisible);
        host.ShowSettings();
        Assert.True(host.OpenSettingsWindow!.ShowInTaskbar);
        Assert.Equal("AI Usage Monitor 設定 - 隔離検証", host.OpenSettingsWindow.Title);
        host.OpenSettingsWindow.Close();
        Assert.Equal(WindowDecorations.Full, host.Window.WindowDecorations);
        Assert.Equal("AI Usage Monitor - 作業状態の隔離検証", host.Window.Title);
        Assert.False(host.Settings.ShowCodexUsage);
        Assert.False(host.Settings.ShowClaudeUsage);
        Assert.True(host.Settings.ShowCodexWorkStatus);
        Assert.True(host.Settings.ShowClaudeWorkStatus);
        Assert.False(host.IsClaudeListening);
        using (var savedSettings = new FileSystemSettingsStore(paths.SettingsFilePath))
            await savedSettings.SaveAsync(host.Settings);
        byte[] beforeSetup = File.ReadAllBytes(paths.SettingsFilePath);
        host.ShowClaudeSetup();
        await WaitForAsync(() => host.OpenClaudeSetupWindow is not null);
        Assert.False(host.Settings.ShowClaudeUsage);
        Assert.False(host.ViewModel!.ShowClaude);
        Assert.Equal("Claude Code連携 - 隔離検証", host.OpenClaudeSetupWindow!.Title);
        Assert.True(host.OpenClaudeSetupWindow.ShowInTaskbar);
        Assert.False(host.OpenClaudeSetupWindow.TestConnectionButton.IsEnabled);
        await host.OpenClaudeSetupWindow.TestConnectionAsync();
        Assert.False(host.IsClaudeListening);
        Assert.Equal(beforeSetup, File.ReadAllBytes(paths.SettingsFilePath));
        host.OpenClaudeSetupWindow.Close();
        await host.RequestRefreshAsync();
        Assert.False(host.ViewModel.ShowClaude);
        await host.ApplySavedSettingsAsync(host.Settings with { StartWithWindows = true }, false, false);
        Assert.False(startup.Enabled);
        host.Window.Close();
        Assert.True(shutdown);
    }

    [AvaloniaFact]
    public async Task TrayAcknowledgesWithoutOpeningAndKeepsAnOlderMenuSnapshot()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string root = Path.Combine(parent, "work-tray", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        IAppPathProvider paths = new TestPaths(root);
        var now = DateTimeOffset.UtcNow;
        var model = new WorkStatusModel();
        model.Apply(new(1, "interrupted", WorkProvider.CodexDesktop, "first", "t", WorkEventKind.Interrupted, now, true));
        model.Sessions.Add(new(WorkProvider.CodexDesktop, "old", "t", WorkSessionState.Unknown, now, 1));
        model.Apply(new(1, "claude", WorkProvider.ClaudeCode, "claude", "t", WorkEventKind.StopCandidate, now, true));
        var codes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var store = new WorkStatusStore(paths.WorkStatusDirectory);
        store.Save(model);
        using var bitmap = new RenderTargetBitmap(new PixelSize(16, 16));
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        WidgetHostServices services = WorkStatusTrayServices(paths, root, new WindowIcon(stream),
            (code, error) => codes.Enqueue(code + ":" + error?.GetType().Name + ":" + error?.HResult));
        await using var host = new WidgetHost(services, () => { });
        await host.StartAsync();
        NativeMenu firstMenu = Assert.IsType<NativeMenu>(host.TrayMenu);
        NativeMenuItem item = Assert.Single(firstMenu.Items.OfType<NativeMenuItem>(), i => i.Header == "Codex Desktopの通知を確認済みにする");
        Assert.Equal(2, Assert.IsAssignableFrom<IReadOnlyList<string>>(item.CommandParameter).Count);
        Assert.True(item.Command!.CanExecute(item.CommandParameter));
        if (OperatingSystem.IsMacOS()) RaiseMenuEvent(firstMenu, "RaiseOpening");
        WorkStatusCollector.WriteEvent(paths.WorkStatusDirectory,
            new(1, "new", WorkProvider.CodexDesktop, "new", "t", WorkEventKind.Interrupted, now.AddMilliseconds(1), true));
        await WaitForAsync(() => host.ViewModel!.WorkStatus.Rows[0].NoticeIds.Count == 3);
        if (OperatingSystem.IsMacOS())
        {
            Assert.Same(firstMenu, host.TrayMenu);
            Assert.Same(item, Assert.Single(firstMenu.Items.OfType<NativeMenuItem>(), i => i.Header == item.Header));
            RaiseMenuEvent(firstMenu, "RaiseNeedsUpdate");
        }
        else Assert.NotSame(firstMenu, host.TrayMenu);
        // The Win32 presenter invokes the command without NativeMenu.Opening.
        Assert.Equal(2, Assert.IsAssignableFrom<IReadOnlyList<string>>(item.CommandParameter).Count);
        bool requested = false;
        host.ViewModel!.WorkStatus.Rows[0].AcknowledgeRequested += _ => requested = true;
        item.Command.Execute(item.CommandParameter);
        Assert.True(requested, "The retained menu command must dispatch acknowledgement.");
        await WaitForAsync(() => store.Load().AcknowledgedIds.Count == 2, () => string.Join(",", codes));
        WorkStatusModel saved = store.Load();
        WorkStatusSummary codex = saved.Summarize(WorkProvider.CodexDesktop, DateTimeOffset.UtcNow, true);
        Assert.Equal(0, codex.Unknown);
        Assert.Equal("new", Assert.Single(codex.Notices).SessionId);
        Assert.Equal(1, saved.Summarize(WorkProvider.ClaudeCode, DateTimeOffset.UtcNow, true).Candidates);
        if (OperatingSystem.IsMacOS())
        {
            await WaitForAsync(() => host.ViewModel!.WorkStatus.Rows[0].NoticeIds.Count == 1);
            RaiseMenuEvent(firstMenu, "RaiseClosed");
            RaiseMenuEvent(firstMenu, "RaiseNeedsUpdate");
            Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<string>>(item.CommandParameter));
            Assert.True(item.IsEnabled);
            ((INativeMenuItemExporterEventsImplBridge)item).RaiseClicked();
            await WaitForAsync(() => host.ViewModel!.WorkStatus.Rows[0].NoticeIds.Count == 0);
            Assert.Same(firstMenu, host.TrayMenu);
            Assert.False(item.IsEnabled);
        }
    }

    [AvaloniaFact]
    public async Task TrayCommandEnabledStateFollowsFirstNoticeAndAcknowledgement()
    {
        string parent = Environment.GetEnvironmentVariable("AI_USAGE_MONITOR_TEST_ARTIFACTS_ROOT") ?? AppContext.BaseDirectory;
        string root = Path.Combine(parent, "work-tray-enabled", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        IAppPathProvider paths = new TestPaths(root);
        var store = new WorkStatusStore(paths.WorkStatusDirectory);
        store.Save(new WorkStatusModel());
        using var bitmap = new RenderTargetBitmap(new PixelSize(16, 16));
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        await using var host = new WidgetHost(WorkStatusTrayServices(paths, root, new WindowIcon(stream)), () => { });
        await host.StartAsync();
        NativeMenuItem FindItem() => Assert.Single(host.TrayMenu!.Items.OfType<NativeMenuItem>(),
            item => item.Header == "Codex Desktopの通知を確認済みにする");

        Assert.False(FindItem().IsEnabled);
        WorkStatusCollector.WriteEvent(paths.WorkStatusDirectory,
            new(1, "first", WorkProvider.CodexDesktop, "first", "t", WorkEventKind.Interrupted, DateTimeOffset.UtcNow, true));
        await WaitForAsync(() => host.ViewModel!.WorkStatus.Rows[0].NoticeIds.Count == 1);
        NativeMenuItem enabledItem = FindItem();
        Assert.True(enabledItem.IsEnabled);
        ((INativeMenuItemExporterEventsImplBridge)enabledItem).RaiseClicked();
        await WaitForAsync(() => host.ViewModel!.WorkStatus.Rows[0].NoticeIds.Count == 0);
        Assert.Single(store.Load().AcknowledgedIds);
        Assert.False(FindItem().IsEnabled);
    }

    [AvaloniaFact]
    public async Task ResumeBypassesTheClaudeScheduleAndCoalescesWhileBusyWithoutRefreshingCodex()
    {
        string root = WorkStatusTestDirectory.Create("resume-host");
        try
        {
            var paths = new TestPaths(root);
            string codexHome = Directory.CreateDirectory(Path.Combine(root, ".codex")).FullName;
            using (var store = new FileSystemSettingsStore(paths.SettingsFilePath))
                await store.SaveAsync(new AppSettings
                {
                    ShowCodexUsage = true,
                    CodexExecutablePath = Environment.ProcessPath,
                    ShowClaudeUsage = true,
                    ClaudeSetupCompleted = true,
                });

            Action? resume = null;
            int monitorStarts = 0;
            var source = new ResumeHostSource();
            var codex = new CountingCodexLauncher();
            var codes = new List<string>();
            var services = new WidgetHostServices
            {
                AppPaths = paths,
                Startup = new FakeStartup(),
                ShellOpener = new FakeShell(),
                CreateLayerController = () => new FakeLayer(),
                ClaudeSourceFactory = _ => source,
                ClaudeWorkspace = new AppPathClaudeWorkspace(paths),
                ClaudeBridgePath = Path.Combine(root, "bridge"),
                ReadmePath = Path.Combine(root, "README.md"),
                UserProfile = root,
                InheritedCodexHome = codexHome,
                CodexProcessLauncher = codex,
                StartPowerResumeMonitor = request =>
                {
                    monitorStarts++;
                    resume = request;
                    return source;
                },
                Diagnostic = (code, _) => codes.Add(code),
            };
            await using var host = new WidgetHost(services, () => { });
            await host.StartAsync();
            Assert.Equal(1, source.Attempts);
            Assert.NotNull(source.NextAttemptAt);
            Assert.True(codex.Starts > 0);
            int initialCodexStarts = codex.Starts;

            Assert.NotNull(resume);
            await Task.Run(resume, TestContext.Current.CancellationToken);
            await WaitForAsync(() => source.Attempts == 2);
            Assert.Equal(initialCodexStarts, codex.Starts);
            Assert.Equal(1, source.Resets);

            Task manual = host.RequestRefreshAsync();
            await WaitForAsync(() => source.Attempts == 3);
            Assert.True(codex.Starts > initialCodexStarts);
            int manualCodexStarts = codex.Starts;
            resume();
            resume();
            Assert.Equal(2, source.Resets);
            source.FinishBusy.TrySetResult();
            await manual;
            await WaitForAsync(() => source.Attempts == 4);
            Assert.Equal(3, source.Resets);
            Assert.Null(source.NextAttemptAt);
            Assert.Equal(manualCodexStarts, codex.Starts);
            Assert.Equal(2, codes.Count(code => code == "claude-resume-refresh"));

            await host.ApplySavedSettingsAsync(host.Settings with { RefreshIntervalSeconds = 600 }, true, true);
            Assert.Equal(1, monitorStarts);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task ExpiredClaudeRetryWaitsForRefreshOwnerWithoutBlockingUiOrLosingTheRetry()
    {
        string root = WorkStatusTestDirectory.Create("poll-gate");
        try
        {
            var paths = new TestPaths(root);
            var source = new ExpiredRetrySource();
            var services = new WidgetHostServices
            {
                AppPaths = paths,
                Startup = new FakeStartup(),
                ShellOpener = new FakeShell(),
                CreateLayerController = () => new FakeLayer(),
                ClaudeSourceFactory = _ => source,
                ClaudeWorkspace = new AppPathClaudeWorkspace(paths),
                ClaudeBridgePath = Path.Combine(root, "bridge"),
                ReadmePath = Path.Combine(root, "README.md"),
                UserProfile = root,
                InheritedCodexHome = null,
            };
            await using var host = new WidgetHost(services, () => { });
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            typeof(WidgetHost).GetField("_viewModel", flags)!.SetValue(host, new AiUsageMonitor.App.UI.ViewModels.UsageViewModel());
            typeof(WidgetHost).GetField("_settings", flags)!.SetValue(host, new AppSettings { ShowCodexUsage = false, ShowClaudeUsage = true });
            var runtime = (AiUsageMonitor.App.UI.Runtime.ClaudeUsageRuntime)typeof(WidgetHost).GetField("_claudeRuntime", flags)!.GetValue(host)!;
            runtime.Configure(new(null, services.ClaudeBridgePath, TimeSpan.FromSeconds(5)), DateTimeOffset.UtcNow);
            var gate = (SemaphoreSlim)typeof(WidgetHost).GetField("_refreshGate", flags)!.GetValue(host)!;
            await gate.WaitAsync(TestContext.Current.CancellationToken);
            // Bound the old implementation's synchronous spin so a regression fails instead of hanging the suite.
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task loop = (Task)typeof(WidgetHost).GetMethod("PollClaudeAsync", flags)!.Invoke(host, [cancel.Token])!;
            bool released = false;
            try
            {
                Assert.False(loop.IsCompleted);
                Assert.False(cancel.IsCancellationRequested);
                Assert.Equal(0, source.Attempts);
                // This continuation runs on the same UI thread that polling must yield to.
                await Dispatcher.UIThread.InvokeAsync(() => { gate.Release(); released = true; });
                await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                Assert.Equal(1, source.Attempts);
                Assert.Equal(0, source.Resets); // Periodic admission must not reset safety/backoff like a manual request.
            }
            finally
            {
                if (!released) gate.Release();
                cancel.Cancel();
                try { await loop; } catch (OperationCanceledException) { }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class ExpiredRetrySource : IClaudeScheduledUsageSource
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts { get; private set; }
        public int Resets { get; private set; }
        public DateTimeOffset? NextAttemptAt { get; private set; } = DateTimeOffset.UtcNow.AddSeconds(-1);
        public event Action<UsageSnapshot>? ProgressChanged { add { } remove { } }
        public Task<ClaudeUsageObservation> RefreshAsync(CancellationToken cancellationToken)
        {
            Attempts++;
            NextAttemptAt = null;
            Started.TrySetResult();
            return Task.FromResult(new ClaudeUsageObservation(ClaudeUsageSourceKind.CliScreen,
                UsageSnapshot.Loading(UsageProvider.Claude, DateTimeOffset.UtcNow) with { Reason = "CLAUDE_NOT_INSTALLED" }));
        }
        public void Cancel() { }
        public void ResetRetry() { Resets++; NextAttemptAt = null; }
        public void Recheck(bool releaseSafety) { }
        public string DescribeStop() => string.Empty;
    }

    private sealed class CountingCodexLauncher : IManagedProcessLauncher
    {
        private int _starts;
        public int Starts => Volatile.Read(ref _starts);

        public Task<IManagedProcessSession> StartAsync(System.Diagnostics.ProcessStartInfo startInfo, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _starts);
            throw new IOException("synthetic app-server failure");
        }
    }

    private sealed class ResumeHostSource : IClaudeScheduledUsageSource, IAsyncDisposable
    {
        public TaskCompletionSource FinishBusy { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts { get; private set; }
        public int Resets { get; private set; }
        public DateTimeOffset? NextAttemptAt { get; private set; }
        public event Action<UsageSnapshot>? ProgressChanged { add { } remove { } }

        public async Task<ClaudeUsageObservation> RefreshAsync(CancellationToken cancellationToken)
        {
            Assert.Null(NextAttemptAt);
            int attempt = ++Attempts;
            if (attempt == 3) await FinishBusy.Task.WaitAsync(cancellationToken);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (attempt is 1 or 3) NextAttemptAt = now.AddMinutes(30);
            return new(ClaudeUsageSourceKind.CliScreen, UsageSnapshot.Loading(UsageProvider.Claude, now) with
            {
                Availability = UsageAvailability.Error,
                Reason = "READY_TIMEOUT",
            });
        }

        public void Cancel() => FinishBusy.TrySetCanceled();
        public void ResetRetry() { Resets++; NextAttemptAt = null; }
        public void Recheck(bool releaseSafety) => throw new InvalidOperationException("Resume must preserve stops.");
        public string DescribeStop() => string.Empty;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static WidgetHostServices WorkStatusTrayServices(IAppPathProvider paths, string root, WindowIcon icon,
        Action<string, Exception?>? diagnostic = null) => new()
        {
            AppPaths = paths,
            WorkStatusOnly = true,
            Startup = new FakeStartup(),
            ShellOpener = new FakeShell(),
            CreateLayerController = () => new FakeLayer(),
            ClaudeSourceFactory = _ => throw new InvalidOperationException("No usage probes."),
            CreateClaudeListener = () => throw new InvalidOperationException("No usage probes."),
            ClaudeWorkspace = new AppPathClaudeWorkspace(paths),
            ClaudeBridgePath = Path.Combine(root, "bridge"),
            ReadmePath = Path.Combine(root, "README.md"),
            UserProfile = root,
            StatusIcon = icon,
            Diagnostic = diagnostic ?? ((_, _) => { }),
        };

    private static void RaiseMenuEvent(NativeMenu menu, string eventMethod) =>
        typeof(NativeMenu).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(method => method.Name.EndsWith("." + eventMethod, StringComparison.Ordinal)).Invoke(menu, null);

    private static async Task WaitForAsync(Func<bool> condition, Func<string>? details = null)
    {
        for (int attempt = 0; attempt < 250; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.True(condition(), "The asynchronous work-state operation did not finish. " + details?.Invoke());
    }

    private sealed class FakeListener : IClaudeUsageListener
    {
        public event Action<UsageSnapshot>? ObservationReceived;
        public bool Disposed { get; private set; }
        public void Start() { }
        public void Publish(UsageSnapshot snapshot) => ObservationReceived?.Invoke(snapshot);
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    private sealed class FailingStartup : IStartupService
    {
        public void Apply(bool startWithSystem) => throw new IOException("fixture");
    }

    private sealed class TestPaths(string root) : IAppPathProvider
    {
        public string SettingsFilePath => Path.Combine(root, "settings.json");
        public string ClaudeWorkspaceDirectory => Path.Combine(root, "workspace");
        public string TemporaryDirectory => root;
        public string UserHomeDirectory => root;
    }
    private sealed class FakeStartup : IStartupService
    {
        public bool Enabled { get; private set; }
        public void Apply(bool startWithSystem) => Enabled = startWithSystem;
    }
    private sealed class FakeShell : IShellOpener
    {
        public void OpenFolder(string path) { }
    }
    private sealed class FakeLayer : IWidgetLayerController
    {
        public WidgetLayerHealth Health => new(false, null, 0);
        public event Action<WidgetLayerHealth>? HealthChanged { add { } remove { } }
        public WidgetLayerMode Mode { get; private set; }
        public bool ClickThrough { get; private set; }
        public bool Disposed { get; private set; }
        public int AttachCalls { get; private set; }
        public void Attach(nint nativeWindowHandle)
        {
            if (++AttachCalls > 1) throw new InvalidOperationException("Already attached to a window handle.");
        }
        public void SetLayerMode(WidgetLayerMode mode) => Mode = mode;
        public void SetClickThrough(bool enabled) => ClickThrough = enabled;
        public bool TryRecoverLayer() => true;
        public void Dispose() => Disposed = true;
    }
}
