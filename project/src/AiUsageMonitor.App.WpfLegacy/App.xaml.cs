using System.Diagnostics;
using ClaudePoll = AiUsageMonitor.App.UI.Runtime.ClaudePoll;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Windows;
using AiUsageMonitor.Claude.Acquisition;
using AiUsageMonitor.Claude.Cli;
using AiUsageMonitor.Codex.Client;
using AiUsageMonitor.Codex.Runtime;
using AiUsageMonitor.Claude.Transport;
using AiUsageMonitor.Claude.Windows.Cli;
using AiUsageMonitor.Claude.Windows.Console;
using AiUsageMonitor.Core.Build;
using AiUsageMonitor.Core.Settings;
using AiUsageMonitor.Core.Usage;
using AiUsageMonitor.Platform;
using AiUsageMonitor.Platform.Windows;
using AiUsageMonitor.Platform.Windows.Startup;
using AiUsageMonitor.Platform.Windows.Process;
using ClaudeWorkspaceProvisioner = AiUsageMonitor.Claude.Windows.Process.ClaudeWorkspaceProvisioner;
using ClaudeExecutableLocator = AiUsageMonitor.Claude.Windows.Process.ClaudeExecutableLocator;

namespace AiUsageMonitor.App;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Application disposes owned resources in OnExit.")]
public partial class App : System.Windows.Application
{
    // Preserve pre-rename identifiers so existing settings and a running legacy
    // binary remain compatible with AI Usage Monitor.
    // 設定ディレクトリ名の互換は WindowsAppPathProvider が保持する。
    private const string LegacyMutexName = "Local\\CodexUsageMonitor-5C898151";
    private const string ActivationEventName = "Local\\AiUsageMonitor-Activate-5C898151";
    private readonly CancellationTokenSource _lifetime = new();
    private readonly AiUsageMonitor.App.UI.Runtime.ClaudePollSchedule _claudeSchedule = new();
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ClaudeManualRefreshState _manualRefreshState = new();
    private Mutex? _mutex;
    private WindowsInstanceActivationChannel? _activationChannel;
    private FileSystemSettingsStore? _store;
    private AppSettings _settings = new();
    private MainWindow? _window;
    private BackgroundLayerCoordinator? _backgroundCoordinator;
    private UsageViewModel? _viewModel;
    private TrayController? _tray;
    private CodexAccountsCoordinator? _codexCoordinator;
    private Task? _codexPollTask;
    private Task? _claudePollTask;
    private ClaudeUsagePipeServer? _claudeServer;
    private ClaudeSetupWindow? _claudeSetupWindow;
    // Phase 1時点でこのhostはWindows専用のため具象型で保持する。抽象境界は
    // ClaudeWorkspaceProvisionerがIAppPathProviderを受け取る点で成立している。
    private readonly WindowsDiagnosticLog _diagnostics;
    private readonly WindowsAppPathProvider _appPaths;
    private readonly string _mutexName;
    private readonly string _activationEventName;
    private readonly ClaudeUsageRuntime _claudeRuntime;
    private readonly Func<TrayController> _trayFactory;
    private readonly Action<bool> _applyStartupSetting;
    private readonly bool _startPassiveListener;
    private readonly bool _publishRuntimeIdentity;
    private RuntimeBuildIdentity? _runtimeIdentity;
    internal event Action? StartupCompleted;
    internal event Action<Exception>? StartupFailed;

    public App() : this(new WindowsAppPathProvider(), LegacyMutexName, ActivationEventName, publishRuntimeIdentity: true) { }

    internal App(WindowsAppPathProvider appPaths, string mutexName, string activationEventName, Func<TrayController>? trayFactory = null, Action<bool>? applyStartupSetting = null,
        Func<ClaudeActiveSourceConfiguration, IClaudeUsageSource>? claudeSourceFactory = null,
        bool startPassiveListener = true, bool publishRuntimeIdentity = false)
    {
        _appPaths = appPaths ?? throw new ArgumentNullException(nameof(appPaths));
        _trayFactory = trayFactory ?? (() => new TrayController());
        _applyStartupSetting = applyStartupSetting ?? StartupRegistryService.Apply;
        _startPassiveListener = startPassiveListener;
        _publishRuntimeIdentity = publishRuntimeIdentity;
        _mutexName = !string.IsNullOrWhiteSpace(mutexName) ? mutexName : throw new ArgumentException("Mutex name is required.", nameof(mutexName));
        _activationEventName = !string.IsNullOrWhiteSpace(activationEventName) ? activationEventName : throw new ArgumentException("Activation event name is required.", nameof(activationEventName));
        _diagnostics = new WindowsDiagnosticLog(Path.Combine(Path.GetDirectoryName(_appPaths.SettingsFilePath)!, "diagnostics.log"));
        _claudeRuntime = new(claudeSourceFactory ?? (configuration =>
            new ClaudeCliActiveSource(
                configuration.ExecutablePath,
                configuration.BridgePath,
                configuration.StartupTimeout,
                new ClaudeWorkspaceProvisioner(_appPaths),
                new WindowsClaudeScreenSessionFactory(),
                new ClaudeExecutableLocator())), code => _diagnostics.Write(code, null));
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (ClaudeConsoleHelper.TryHandle(e.Args, System.Console.Out))
        {
            Shutdown(0);
            return;
        }
        _mutex = new Mutex(true, _mutexName, out bool first);
        if (!first)
        {
            // 常駐中のインスタンスへウィジェットの再表示を依頼してから終了する。
            WindowsInstanceActivationChannel.TrySignal(_activationEventName);
            Shutdown();
            return;
        }
        if (_publishRuntimeIdentity)
            _runtimeIdentity = RuntimeBuildIdentity.TryPublish(Path.GetDirectoryName(_appPaths.SettingsFilePath)!);
        _activationChannel = WindowsInstanceActivationChannel.Listen(
            _activationEventName,
            () => Dispatcher.BeginInvoke(OnActivationRequested));
        // 起動処理は多数の外部リソース（設定file、レジストリ、Codex/Claude起動）に触れる。
        // ここで想定外の例外が漏れるとasync void経由で無表示のままクラッシュするため、
        // 致命的な失敗だけは理由を提示してから終了する。
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        try
        {
            string settingsPath = _appPaths.SettingsFilePath;
            bool isFirstRun = !File.Exists(settingsPath);
            _store = new FileSystemSettingsStore(settingsPath);
            _settings = await _store.LoadAsync();
            _viewModel = new UsageViewModel();
            _viewModel.ShowCodex = CodexFeaturesEnabled();
            _viewModel.ShowClaude = _settings.ShowClaudeUsage;
            ConfigureCodexViewModels();
            _window = new MainWindow { DataContext = _viewModel };
            _window.ApplySettings(_settings, false);
            _backgroundCoordinator = new BackgroundLayerCoordinator(_window, Dispatcher);
            _backgroundCoordinator.Apply(_settings);
            _window.UserPositionChanged += async () =>
            {
                AppSettings captured = _window.CaptureCustomPosition();
                if (captured.PlacementMode == PlacementMode.Custom)
                    await UpdateSettingsAsync(latest => PlacementSettingsComposer.UseCapturedPosition(latest, captured));
            };
            _window.Show();
            _tray = _trayFactory();
            _window.TopmostHealthChanged += degraded => _tray?.SetTopmostDegraded(degraded);
            _tray.SetTopmostDegraded(_window.IsTopmostDegraded);
            _tray.SetDisplayMode(_settings.DisplayMode);
            _tray.ClaudeSetupRequested += ShowClaudeSetup;
            _tray.SettingsRequested += ShowSettings;
            _tray.RefreshRequested += () => _ = RefreshAsync(_lifetime.Token, manual: true);
            _tray.ToggleVisibilityRequested += () => _backgroundCoordinator?.SetWidgetVisible(!_window.IsVisible);
            _tray.DisplayModeRequested += mode => _ = ApplyDisplayModeAsync(mode);
            _tray.ExitRequested += Shutdown;
            _codexCoordinator = new(
                Environment.GetEnvironmentVariable("CODEX_HOME"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            _codexCoordinator.SnapshotChanged += DispatchCodexSnapshot;
            await ConfigureCodexAsync();
            _claudeRuntime.SnapshotChanged += DispatchClaudeSnapshot;
            ConfigureClaudeListener();
            await RefreshAsync(_lifetime.Token);
            _codexPollTask = _codexCoordinator.RunPeriodicPollingAsync(_lifetime.Token);
            _claudePollTask = PollClaudeAsync(_lifetime.Token);
            if (isFirstRun) await ShowFirstRunAsync();
            StartupCompleted?.Invoke();
        }
        catch (Exception exception)
        {
            if (StartupFailed is { } onFailed)
            {
                onFailed(exception);
                Shutdown(1);
                return;
            }
            System.Windows.MessageBox.Show(
                $"AI Usage Monitorを起動できませんでした。設定ファイルが壊れているか、必要なリソースにアクセスできない可能性があります。\n\n{exception.GetType().Name}: {exception.Message}",
                "AI Usage Monitor",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void OnDispatcherUnhandledException(
        object sender,
        System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        // UI操作由来のasync void経路（設定保存、位置保存など）で想定外の例外が起きても、
        // 既定動作（無表示のままプロセス終了）にはしない。操作は失敗として扱い続行する。
        System.Windows.MessageBox.Show(
            $"操作に失敗しました。直前の変更は保存されていない可能性があります。\n\n{e.Exception.GetType().Name}: {e.Exception.Message}",
            "AI Usage Monitor",
            System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Warning);
        e.Handled = true;
    }

    private void OnActivationRequested()
    {
        if (_window is null || _backgroundCoordinator is null || _tray is null) return;
        if (!_window.IsVisible) _backgroundCoordinator.SetWidgetVisible(true);
        _tray.ShowInfo("AI Usage Monitorは起動中です。表示先はトレイの「設定…」→「表示位置」で変更できます。");
    }

    private async Task<bool> UpdateSettingsAsync(Func<AppSettings, AppSettings> update, Action? intervalChanged = null)
    {
        await _settingsGate.WaitAsync();
        try
        {
            AppSettings candidate = update(_settings).Normalized();
            await _store!.SaveAsync(candidate);
            bool changed = candidate.RefreshIntervalSeconds != _settings.RefreshIntervalSeconds;
            _settings = candidate;
            if (changed) intervalChanged?.Invoke();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _diagnostics.Write("settings-save-failure", error);
            System.Windows.MessageBox.Show($"設定を保存できませんでした。\n{error.Message}");
            return false;
        }
        finally { _settingsGate.Release(); }
    }

    private async Task PollClaudeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var poll = await _claudeSchedule.WaitForPollAsync(_settings.RefreshIntervalSeconds, () => null, cancellationToken);
            try
            {
                await RefreshAsync(cancellationToken, refreshCodex: false, poll: poll);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // RefreshAsync内部で拾いきれない想定外の失敗でも、このループ自体は継続する。
                // ここで止まるとClaudeの定期更新が無表示のまま恒久停止してしまう。
            }
            _claudeSchedule.PollCompleted(poll.Revision, _settings.RefreshIntervalSeconds);
        }
    }

    private async Task<DateTimeOffset?> RefreshAsync(CancellationToken cancellationToken, bool manual = false,
        bool refreshCodex = true, ClaudePoll? poll = null)
    {
        if (_viewModel is null) return null;
        bool WantsCodex() => refreshCodex && CodexFeaturesEnabled() && _codexCoordinator is not null;
        bool WantsClaude() => _settings.ShowClaudeUsage && _claudeRuntime.IsConfigured;
        if (poll.HasValue) await _refreshGate.WaitAsync(cancellationToken);
        else if (!await _refreshGate.WaitAsync(0, cancellationToken))
        {
            if (!manual) return null;
            return await _manualRefreshState.Join(WantsCodex(), WantsClaude()).WaitAsync(cancellationToken);
        }
        DateTimeOffset? claudeFinishedAt = null;
        try
        {
            // A settings change can supersede a normal poll while it waits behind another owner.
            // Any manual request that joined in the meantime still owns its requested work.
            if (poll is not { Resume: false, Retry: false } normal || normal.Revision == _claudeSchedule.Revision)
                _manualRefreshState.Request(WantsCodex(), WantsClaude() || poll is { Resume: true }, manual);
            while (_manualRefreshState.TakeNext() is { } provider)
            {
                if (provider == UsageProvider.Codex)
                {
                    if (CodexFeaturesEnabled()) await RefreshCodexAsync(cancellationToken);
                }
                else
                {
                    bool attempted = await RefreshClaudeAsync(_manualRefreshState.Manual, cancellationToken);
                    if (attempted) claudeFinishedAt = _claudeSchedule.Now;
                }
            }
            return claudeFinishedAt;
        }
        finally
        {
            _manualRefreshState.Complete(claudeFinishedAt);
            _refreshGate.Release();
        }
    }

    private async Task<bool> RefreshClaudeAsync(bool manual, CancellationToken cancellationToken)
    {
        bool enabled = _settings.ShowClaudeUsage && _claudeRuntime.IsConfigured;
        var mode = _settings.ClaudeUsageAcquisitionMode;
        try
        {
            if (!enabled) return false;
            await _claudeRuntime.RefreshAsync(mode, manual, _claudeSchedule.Now, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _diagnostics.Write("claude-refresh-failure", exception);
            _viewModel!.Apply(UsageSnapshot.Loading(UsageProvider.Claude, _claudeSchedule.Now) with
            {
                Availability = UsageAvailability.Error,
                Reason = "CLAUDE_REFRESH_EXCEPTION",
            });
        }
        return mode != ClaudeUsageAcquisitionMode.StatusLineOnly;
    }

    private async Task RefreshCodexAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _codexCoordinator!.RefreshAsync(
                CodexRefreshOrigin.Manual,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _viewModel!.Apply(UsageSnapshot.Loading(UsageProvider.Codex, DateTimeOffset.UtcNow) with
            {
                Availability = UsageAvailability.Error,
                Reason = "CODEX_REFRESH_EXCEPTION",
            });
        }
    }

    private bool CodexFeaturesEnabled() =>
        _settings.ShowCodexUsage || _settings.ShowAdditionalUsage || _settings.ShowCredits;

    private async Task ConfigureCodexAsync()
    {
        if (_codexCoordinator is null) return;
        AppSettings runtimeSettings = CodexFeaturesEnabled()
            ? _settings
            : _settings with
            {
                CodexAccounts = _settings.CodexAccounts
                    .Select(account => account with { Enabled = false })
                    .ToArray(),
            };
        ConfigureCodexViewModels();
        await _codexCoordinator.ConfigureAsync(
            runtimeSettings,
            ProcessJobObject.Attach,
            _lifetime.Token);
    }

    private void ConfigureCodexViewModels()
    {
        if (_viewModel is null) return;
        _viewModel.SynchronizeCodexAccounts(
            _settings.CodexAccounts,
            _settings.ShowCodexUsage,
            _settings.ShowAdditionalUsage,
            _settings.ShowCredits);
    }

    private void DispatchCodexSnapshot(CodexAccountSnapshot snapshot)
    {
        if (_viewModel is null) return;
        void Apply()
        {
            _viewModel.Apply(snapshot);
            ConfigureCodexViewModels();
            _window?.RepositionAfterContentChange();
        }
        if (Dispatcher.CheckAccess()) Apply();
        else Dispatcher.Invoke(Apply);
    }

    private async void ShowSettings()
    {
        if (_window is null || _store is null) return;
        bool wasClaudeEnabled = _settings.ShowClaudeUsage;
        var dialog = new SettingsWindow(
            _settings,
            _window.CaptureCustomPosition,
            CurrentClaude,
            CurrentClaudeSourceName,
            CurrentClaudeHealth)
        {
            Owner = _window,
        };
        bool setupOpenedFromDialog = false;
        dialog.ClaudeSetupRequested += () =>
        {
            setupOpenedFromDialog = true;
            ShowClaudeSetup();
        };
        if (dialog.ShowDialog() != true) return;
        AppSettings edited = dialog.Result;
        long? revision = null;
        DateTimeOffset anchor = default;
        void OnIntervalChanged()
        {
            anchor = _claudeSchedule.Now;
            revision = _claudeSchedule.BeginIntervalChange();
        }
        if (!await UpdateSettingsAsync(latest => edited with { ClaudeSetupCompleted = latest.ClaudeSetupCompleted }, OnIntervalChanged)) return;
        try
        {
            _tray?.SetDisplayMode(_settings.DisplayMode);
            // 表示切替をViewModelへ先に反映してからApplySettingsを呼ぶ。
            // 逆順だと保存前のセクション高で下端配置され、直後の高さ変化と競合する。
            _viewModel!.ShowCodex = CodexFeaturesEnabled();
            _viewModel!.ShowClaude = _settings.ShowClaudeUsage;
            _window.ApplySettings(_settings, true);
            _backgroundCoordinator?.Apply(_settings);
            await ConfigureCodexAsync();
            ConfigureClaudeListener();
            ApplyStartupSetting();
            anchor = await RefreshAsync(_lifetime.Token, manual: true) ?? anchor;
        }
        finally
        {
            if (revision is { } changed)
                _claudeSchedule.FinishIntervalChange(changed, _settings.RefreshIntervalSeconds, anchor);
        }
        if (!wasClaudeEnabled && _settings.ShowClaudeUsage && !setupOpenedFromDialog) ShowClaudeSetup();
    }

    private async Task ApplyDisplayModeAsync(WidgetDisplayMode mode)
    {
        if (_window is null || _store is null || mode == _settings.DisplayMode) return;
        if (!await UpdateSettingsAsync(latest => latest with { DisplayMode = mode }))
        {
            _tray?.SetDisplayMode(_settings.DisplayMode);
            return;
        }
        _window.ApplySettings(_settings, reposition: true);
        _backgroundCoordinator?.Apply(_settings);
        _tray?.SetDisplayMode(_settings.DisplayMode);
    }

    private async Task ShowFirstRunAsync()
    {
        if (_window is null || _store is null) return;
        var welcome = new WelcomeWindow { Owner = _window };
        welcome.ShowDialog();
        if (!await UpdateSettingsAsync(latest => latest with { ShowClaudeUsage = welcome.UseClaude })) return;
        _viewModel!.ShowClaude = _settings.ShowClaudeUsage;
        ConfigureClaudeListener();
        if (welcome.UseClaude) ShowClaudeSetup();
    }

    private async void ShowClaudeSetup()
    {
        if (_window is null || _store is null) return;
        if (_claudeSetupWindow is not null)
        {
            _claudeSetupWindow.Activate();
            return;
        }
        if (!_settings.ShowClaudeUsage)
        {
            if (!await UpdateSettingsAsync(latest => latest with { ShowClaudeUsage = true })) return;
            _viewModel!.ShowClaude = true;
            ConfigureClaudeListener();
        }

        _claudeSetupWindow = new ClaudeSetupWindow(
            CurrentClaude,
            () => RunClaudeConnectionTestAsync(
                _claudeRuntime,
                DateTimeOffset.UtcNow,
                _lifetime.Token),
            _settings.ClaudeExecutablePath,
            _appPaths)
        {
            Owner = System.Windows.Application.Current.Windows
                .OfType<Window>()
                .FirstOrDefault(candidate => candidate.IsActive) ?? _window,
        };
        _claudeSetupWindow.SetupSucceeded += async () =>
        {
            await UpdateSettingsAsync(latest => latest with { ClaudeSetupCompleted = true });
        };
        try
        {
            _claudeSetupWindow.ShowDialog();
        }
        finally
        {
            _claudeSetupWindow = null;
        }
    }

    private void ApplyStartupSetting()
    {
        _applyStartupSetting(_settings.StartWithWindows);
    }

    private void ConfigureClaudeListener()
    {
        if (_settings.ShowClaudeUsage)
        {
            string bridgePath = Path.Combine(AppContext.BaseDirectory, "claude-statusline-bridge.ps1");
            var configuration = new ClaudeActiveSourceConfiguration(
                _settings.ClaudeExecutablePath,
                bridgePath,
                TimeSpan.FromSeconds(_settings.StartupTimeoutSeconds));
            ClaudeRuntimeSnapshot current = _claudeRuntime.Configure(
                configuration,
                DateTimeOffset.UtcNow,
                _settings.RefreshIntervalSeconds);
            ApplyClaudeSnapshot(current);
            if (_startPassiveListener && _claudeServer is null)
            {
                _claudeServer = new ClaudeUsagePipeServer();
                _claudeServer.ObservationReceived += observation =>
                {
                    if (_settings.ShowClaudeUsage)
                        _claudeRuntime.ObservePassive(observation);
                };
                _claudeServer.Start();
            }
        }
        else
        {
            _claudeRuntime.Disable();
            if (_claudeServer is not null)
            {
                ClaudeUsagePipeServer server = _claudeServer;
                _claudeServer = null;
                _ = DisposeClaudeServerAsync(server);
            }
        }
    }

    internal static Task<UsageSnapshot> RunClaudeConnectionTestAsync(
        ClaudeUsageRuntime runtime,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return runtime.RefreshAsync(
            ClaudeUsageAcquisitionMode.OfficialCliOnly,
            manual: true,
            now,
            cancellationToken);
    }

    private void DispatchClaudeSnapshot(ClaudeRuntimeSnapshot snapshot)
    {
        if (Dispatcher.CheckAccess())
            ApplyClaudeSnapshot(snapshot);
        else
            Dispatcher.Invoke(() => ApplyClaudeSnapshot(snapshot));
    }

    private void ApplyClaudeSnapshot(ClaudeRuntimeSnapshot candidate)
    {
        if (_viewModel is null || !_claudeRuntime.IsCurrent(candidate.Generation)) return;
        UsageSnapshot display = _claudeRuntime.ForDisplay(
            candidate.Snapshot,
            _settings.ClaudeSetupCompleted);
        _viewModel.ApplyClaude(candidate with { Snapshot = display }, _settings.ClaudeSetupCompleted);
    }

    private UsageSnapshot CurrentClaude()
    {
        ClaudeRuntimeSnapshot current = _claudeRuntime.Current(DateTimeOffset.UtcNow);
        return _claudeRuntime.ForDisplay(current.Snapshot, _settings.ClaudeSetupCompleted);
    }

    private string? CurrentClaudeSourceName() => _claudeRuntime.CurrentSource switch
    {
        ClaudeUsageSourceKind.StatusLinePassive => "Claude Code statusLine（常駐セッション）",
        ClaudeUsageSourceKind.StatusLineActive => "Claude Code statusLine（監視アプリ起動セッション）",
        ClaudeUsageSourceKind.CliScreen => "Claude Code CLI /usage 画面",
        _ => null,
    };

    private ClaudeRuntimeHealth CurrentClaudeHealth() =>
        _claudeRuntime.CurrentHealth(DateTimeOffset.UtcNow);

    private static async Task DisposeClaudeServerAsync(ClaudeUsagePipeServer server) => await server.DisposeAsync();

    protected override async void OnExit(ExitEventArgs e)
    {
        _runtimeIdentity?.Dispose();
        _lifetime.Cancel();
        _activationChannel?.Dispose();
        _backgroundCoordinator?.Dispose();
        _claudeRuntime.Disable();
        // 通常はOperationCanceledExceptionだけで終わるが、pollループ内で拾いきれない
        // 想定外の例外が残っていた場合でも、以降の破棄処理とアプリ終了は必ず継続する。
        if (_codexPollTask is not null) try { await _codexPollTask; } catch (Exception) { }
        if (_claudePollTask is not null) try { await _claudePollTask; } catch (Exception) { }
        if (_codexCoordinator is not null) await _codexCoordinator.DisposeAsync();
        if (_claudeServer is not null) await _claudeServer.DisposeAsync();
        _tray?.Dispose(); _mutex?.Dispose(); _store?.Dispose(); _refreshGate.Dispose(); _lifetime.Dispose();
        base.OnExit(e);
    }
}
