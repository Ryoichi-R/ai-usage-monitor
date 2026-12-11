using AiUsageMonitor.App.UI.Runtime;
using AiUsageMonitor.App.UI.Settings;
using AiUsageMonitor.App.UI.ViewModels;
using AiUsageMonitor.App.UI.Views;
using AiUsageMonitor.Claude.Acquisition;
using AiUsageMonitor.Claude.Transport;
using AiUsageMonitor.Claude.Usage;
using AiUsageMonitor.Codex.Runtime;
using AiUsageMonitor.Core.Settings;
using AiUsageMonitor.Core.Usage;
using AiUsageMonitor.Platform;
using PlacementMode = AiUsageMonitor.Core.Settings.PlacementMode;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AiUsageMonitor.App.UI.Hosting;

/// <summary>
/// OS共通のアプリ本体。WPF版<c>App.xaml.cs</c>の起動・定期更新・設定保存・初回案内・常駐アイコン操作を移したもの。
/// OS固有の処理は<see cref="WidgetHostServices"/>から受け取り、OS別thin hostは合成と起動だけを行う（D9）。
/// </summary>
public sealed class WidgetHost : IAsyncDisposable
{
    private readonly WidgetHostServices _services;
    private readonly Action _shutdown;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ClaudeManualRefreshState _manualRefreshState = new();
    private readonly ClaudeUsageRuntime _claudeRuntime;
    private readonly ClaudePollSchedule _claudeSchedule;
    private readonly TrayDoubleClickDetector _trayDoubleClick = new(SystemDoubleClickTime);
    private FileSystemSettingsStore? _store;
    private AppSettings _settings = new AppSettings().Normalized();
    private UsageViewModel? _viewModel;
    private MainWindow? _window;
    private IWidgetLayerController? _layer;
    private BackgroundLayerCoordinator? _background;
    private CodexAccountsCoordinator? _codexCoordinator;
    private long _minimumCodexGeneration;
    private IClaudeUsageListener? _claudeListener;
    private WorkStatusRuntime? _workRuntime;
    private Task? _workPollTask;
    private Task _positionSaveTask = Task.CompletedTask;
    private WorkStatusSetupWindow? _workSetupWindow;
    private Task? _codexPollTask;
    private Task? _claudePollTask;
    private ITimer? _claudeExpiryTimer;
    private IAsyncDisposable? _powerResumeMonitor;
    private TrayIcon? _tray;
    private readonly List<(WorkStatusRowViewModel Row, NativeMenuItem Item)> _workNoticeItems = [];
    private bool _workMenuOpen;
    private NativeMenuItem? _standardModeItem;
    private NativeMenuItem? _compactModeItem;
    private SettingsWindow? _settingsWindow;
    private ClaudeSetupWindow? _claudeSetupWindow;
    private WelcomeWindow? _welcomeWindow;
    private bool _repositioning;
    private bool _layerDegraded;
    private bool _layerAttached;
    private bool _restoringPlacement = true;
    private readonly PlacementSettlement _placementSettlement = new();
    private readonly FullScreenVisibilityState _fullScreen = new();
    private readonly long _startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
    private ITimer? _fullScreenTimer;
    private int _fullScreenGeneration;
    private bool _fullScreenStarted;
    private bool _evaluatingFullScreen;
    private IDisposable? _trayOpenedSubscription;
    private sealed record TrayCommand(bool Show, int SessionGeneration);
    private TrayCommand? _trayCommand;
    private PhysicalPixelRect _lastWidgetBounds;
    private int _disposed;

    /// <summary>自動非表示の有効時だけ動かす判定周期。</summary>
    internal static readonly TimeSpan FullScreenPollInterval = TimeSpan.FromMilliseconds(500);

    public WidgetHost(WidgetHostServices services, Action shutdown)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _claudeSchedule = new(services.PollTime, services.PollRandom);
        _shutdown = shutdown ?? throw new ArgumentNullException(nameof(shutdown));
        _claudeRuntime = new(services.ClaudeSourceFactory, code => _services.Diagnostic(code, null));
    }

    public AppSettings Settings => _settings;

    public MainWindow? Window => _window;

    internal UsageViewModel? ViewModel => _viewModel;

    internal SettingsWindow? OpenSettingsWindow => _settingsWindow;

    internal ClaudeSetupWindow? OpenClaudeSetupWindow => _claudeSetupWindow;

    internal WelcomeWindow? OpenWelcomeWindow => _welcomeWindow;

    internal bool IsClaudeListening => _claudeListener is not null;

    internal NativeMenu? TrayMenu => _tray?.Menu;

    internal FullScreenVisibilityState FullScreenState => _fullScreen;

    internal BackgroundWindow? SplitBackground => _background?.Background;

    /// <summary>判定器があり、隔離検証でない場合だけ全画面自動非表示を提供する。</summary>
    internal bool FullScreenAutoHideSupported => _services.FullScreenDetector is not null && !_services.WorkStatusOnly;

    /// <summary>起動が完了した（初回案内の表示を含む）。</summary>
    public event Action? Started;

    public async Task StartAsync()
    {
        string settingsPath = _services.AppPaths.SettingsFilePath;
        bool isFirstRun = !File.Exists(settingsPath);
        _store = new FileSystemSettingsStore(settingsPath);
        _settings = await _store.LoadAsync(_lifetime.Token);
        if (_services.WorkStatusOnly)
            _settings = _settings with { ShowCodexUsage = false, ShowClaudeUsage = false, ShowCodexWorkStatus = true, ShowClaudeWorkStatus = true, ClickThrough = false };
        _viewModel = new UsageViewModel(() => _claudeSchedule.Now)
        {
            ShowCodex = !_services.WorkStatusOnly && CodexFeaturesEnabled(),
            ShowClaude = _settings.ShowClaudeUsage,
        };
        ConfigureCodexViewModels();
        _workRuntime = new(_services.AppPaths.WorkStatusDirectory, _services.Diagnostic, _services.ReadClaudeBusySince,
            _services.ReadClaudeIdleSince);
        foreach (WorkStatusRowViewModel row in _viewModel.WorkStatus.Rows)
            row.AcknowledgeRequested += ids => _ = AcknowledgeWorkStatusAsync(ids);
        UpdateWorkStatus();

        _window = new MainWindow { DataContext = _viewModel };
        if (_services.WorkStatusOnly)
        {
            _window.Title = "AI Usage Monitor - 作業状態の隔離検証";
            _window.ShowInTaskbar = true;
            _window.WindowDecorations = WindowDecorations.Full;
            _window.Closed += (_, _) => _shutdown();
        }
        _window.ApplySettings(_settings, reposition: false);
        _layer = _services.CreateLayerController();
        _layer.HealthChanged += OnLayerHealthChanged;
        _background = new BackgroundLayerCoordinator(_window, _services.CreateLayerController(), _services.Diagnostic);
        _window.RepositionRequested += Reposition;
        PixelPoint moveOrigin = default;
        _window.UserMoveStarted += () => moveOrigin = _window.Position;
        _window.UserMoveCompleted += () =>
        {
            if (_disposed != 0) return;
            // A press or cancelled drag must not convert a preset into a custom placement.
            if (_window.Position != moveOrigin)
            {
                _restoringPlacement = false;
                _positionSaveTask = Task.WhenAll(_positionSaveTask, SaveUserPositionAsync());
            }
            EvaluateFullScreen(periodic: false);
        };
        _window.Opened += (_, _) =>
        {
            if (!_layerAttached)
            {
                _layer.Attach(_window.TryGetPlatformHandle()?.Handle ?? 0);
                _layerAttached = true;
            }
            ApplyLayer();
            Reposition(true);
            RecordStartupPlacement("placement-startup-open");
            if (!_fullScreenStarted)
            {
                // 初回のOpened後に一度判定する。全画面中の起動では、この判定までの一瞬の表示を許容する。
                _fullScreenStarted = true;
                ApplyFullScreenSetting(startup: true);
            }
        };
        _window.Screens.Changed += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            // 画面切断・回転・DPI変更では既存の配置処理で配置先を解決し直してから再判定する。
            // 消失した画面のセッションはモニターIDが変わるため、例外は新規セッションとして破棄される。
            Reposition(true);
            EvaluateFullScreen(periodic: false);
        });
        _fullScreen.SetEnabled(FullScreenAutoHideSupported && _settings.HideOnFullscreen);
        _window.Show();
        _tray = CreateTray();
        // Win32のトレイはNativeMenu.Opening/Closedを通知せず、Itemsをポップアップに渡す。
        if (_tray is not null && OperatingSystem.IsWindows())
            _trayOpenedSubscription = Avalonia.Controls.Window.WindowOpenedEvent.AddClassHandler<Window>(OnTrayPopupOpened);

        _codexCoordinator = new(_services.InheritedCodexHome, _services.UserProfile);
        _codexCoordinator.SnapshotChanged += DispatchCodexSnapshot;
        await ConfigureCodexAsync();
        _claudeRuntime.SnapshotChanged += DispatchClaudeSnapshot;
        ConfigureClaude();
        ApplyStartupSetting();
        _powerResumeMonitor = _services.StartPowerResumeMonitor?.Invoke(_claudeSchedule.RequestResume);
        // Work hooks are independent of CLI startup and must not wait for the first usage read.
        _workPollTask = PollWorkStatusAsync(_lifetime.Token);
        await RefreshAsync(_lifetime.Token);
        // Opened runs before the initial layout and provider-dependent height settle.
        // Keep applying the saved intent until that first refresh has been laid out.
        Dispatcher.UIThread.Post(() => CompletePlacement(startup: true), DispatcherPriority.Background);
        _codexPollTask = _codexCoordinator.RunPeriodicPollingAsync(_lifetime.Token);
        _claudePollTask = PollClaudeAsync(_lifetime.Token);
        if (isFirstRun && !_services.WorkStatusOnly) ShowWelcome();
        Started?.Invoke();
    }

    /// <summary>常駐中に2つ目の起動が要求されたときなど、ウィジェットを再表示する。</summary>
    public void ShowWidget()
    {
        if (_window is null) return;
        // 抑止中なら現在の全画面セッションだけ表示を許可する。既存どおり最小化も解除する。
        _fullScreen.RequestShow();
        bool minimized = _window.WindowState == WindowState.Minimized;
        if (!_window.IsVisible || minimized)
        {
            if (minimized) _window.WindowState = WindowState.Normal;
            _window.Show();
            ApplyLayer();
            Reposition(true);
        }
        UpdateTrayToolTip();
    }

    private void OnTrayPopupOpened(Window popup, RoutedEventArgs args)
    {
        if (_tray?.Menu is not { } menu || popup.Content is not MenuFlyoutPresenter presenter ||
            !ReferenceEquals(presenter.ItemsSource, menu.Items)) return;
        BeginTrayCommand();
        popup.Closed += OnClosed;
        void OnClosed(object? sender, EventArgs e)
        {
            popup.Closed -= OnClosed;
            EndTrayCommand();
        }
    }

    private TrayCommand CaptureTrayCommand() => new(
        _window is { } window && (!window.IsVisible || window.WindowState == WindowState.Minimized),
        _fullScreen.SessionGeneration);

    private void BeginTrayCommand() => _trayCommand = CaptureTrayCommand();

    private void EndTrayCommand()
    {
        // 閉じる通知がクリックより先でも、同じ入力処理が終わるまでは確定した操作を保持する。
        var command = _trayCommand;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed != 0 || command is null || !ReferenceEquals(command, _trayCommand)) return;
            _trayCommand = null;
            EvaluateFullScreen(periodic: false);
        }, DispatcherPriority.Background);
    }

    internal void ToggleWidgetVisibility()
    {
        if (_window is null) return;
        var command = _trayCommand ?? CaptureTrayCommand();
        _trayCommand = null;
        if (command.Show)
        {
            EvaluateFullScreen(periodic: false);
            // メニューを開いた後の新しい全画面には、古い表示例外を引き継がない。
            if (_fullScreen.Suppressed && command.SessionGeneration != _fullScreen.SessionGeneration)
                _fullScreen.RequestShow(allowCurrentSession: false);
            else ShowWidget();
        }
        else
        {
            _fullScreen.RequestHide();
            _window.Hide();
            UpdateTrayToolTip();
        }
        // メニューを閉じた時点で再判定する。対象が変わっていれば古い例外は引き継がない。
        EvaluateFullScreen(periodic: false);
    }

    // ---- 全画面自動非表示 ----

    /// <summary>設定に合わせて監視を開始・停止し、即時に判定する。</summary>
    private void ApplyFullScreenSetting(bool startup = false)
    {
        if (_window is null || _disposed != 0 || !_fullScreenStarted) return;
        bool enabled = FullScreenAutoHideSupported && _settings.HideOnFullscreen;
        if (_fullScreen.SetEnabled(enabled)) _fullScreenGeneration++;
        StopFullScreenTimer();
        if (enabled)
        {
            EvaluateFullScreen(periodic: false);
            ScheduleFullScreenTick();
            if (startup)
            {
                long elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(_startedTimestamp).TotalMilliseconds;
                _services.Diagnostic(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"fullscreen-startup-evaluated:ms:{elapsed}:hidden:{(_window.IsVisible ? 0 : 1)}"), null);
            }
        }
        else
        {
            // 一時抑止だけを解除する。手動の非表示と最小化は保持する。
            ApplyFullScreenVisibility();
        }
    }

    private void ScheduleFullScreenTick()
    {
        StopFullScreenTimer();
        if (_disposed != 0 || !_fullScreen.Enabled) return;
        int generation = _fullScreenGeneration;
        _fullScreenTimer = _services.FullScreenTime.CreateTimer(
            _ => Dispatcher.UIThread.Post(() => OnFullScreenTick(generation)),
            null,
            FullScreenPollInterval,
            Timeout.InfiniteTimeSpan);
    }

    private void StopFullScreenTimer()
    {
        _fullScreenTimer?.Dispose();
        _fullScreenTimer = null;
    }

    private void OnFullScreenTick(int generation)
    {
        // 無効化・終了後に届いた遅延通知は破棄する。
        if (_disposed != 0 || generation != _fullScreenGeneration || !_fullScreen.Enabled) return;
        EvaluateFullScreen(periodic: true);
        ScheduleFullScreenTick();
    }

    /// <summary>判定と表示変更をUI threadで直列に行う。非表示中も続ける。</summary>
    internal void EvaluateFullScreen(bool periodic)
    {
        if (_window is null || _disposed != 0 || _evaluatingFullScreen || !_fullScreen.Enabled ||
            _services.FullScreenDetector is not { } detector)
        {
            return;
        }
        _evaluatingFullScreen = true;
        try
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            CaptureWidgetBounds();
            FullScreenDetection detection;
            try
            {
                detection = detector.Detect(new(_lastWidgetBounds, _fullScreen.LastMonitorId, _fullScreen.ActiveSession));
            }
            catch (Exception exception)
            {
                _services.Diagnostic("fullscreen-detect-failure", exception);
                detection = FullScreenDetection.Unknown();
            }
            _fullScreen.Observe(detection, periodic);
            bool changed = ApplyFullScreenVisibility();
            if (changed)
            {
                long elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                // 状態変化・所要時間だけを記録し、前面アプリのタイトルや内容は記録しない。
                _services.Diagnostic(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"fullscreen-{(_window.IsVisible ? "restored" : "hidden")}:ms:{elapsed}"), null);
            }
        }
        finally
        {
            _evaluatingFullScreen = false;
        }
    }

    /// <returns>本体の表示を切り替えた場合はtrue。</returns>
    private bool ApplyFullScreenVisibility()
    {
        if (_window is null || _disposed != 0) return false;
        bool changed = false;
        // 最小化中は表示・非表示を変えない。自動復帰は利用者が表示を希望し、最小化されていない場合だけ行う。
        if (_window.WindowState != WindowState.Minimized)
        {
            if (_fullScreen.ShouldBeVisible && !_window.IsVisible)
            {
                ShowWithoutActivation();
                ApplyLayer();
                Reposition(true);
                changed = true;
            }
            else if (!_fullScreen.ShouldBeVisible && _window.IsVisible)
            {
                // 分離背景は本体のIsVisibleに連動して隠れる。
                _window.Hide();
                changed = true;
            }
        }
        UpdateTrayToolTip();
        return changed;
    }

    // 復帰時は前面アプリのフォーカスを奪わない。2つ目の起動・トレイの表示は既存どおりの表示にする。
    private void ShowWithoutActivation()
    {
        MainWindow window = _window!;
        bool previous = window.ShowActivated;
        window.ShowActivated = false;
        try { window.Show(); }
        finally { window.ShowActivated = previous; }
    }

    // 非表示中も最後の有効な配置を基準にする（非表示中の再配置もPositionへ反映される）。
    private void CaptureWidgetBounds()
    {
        if (_window is null) return;
        double scaling = _window.DesktopScaling > 0 ? _window.DesktopScaling : 1d;
        int width = (int)Math.Round(_window.Bounds.Width * scaling);
        int height = (int)Math.Round(_window.Bounds.Height * scaling);
        if (width <= 0 || height <= 0) return;
        PixelPoint position = _window.Position;
        _lastWidgetBounds = new(position.X, position.Y, position.X + width, position.Y + height);
    }

    private void UpdateTrayToolTip()
    {
        if (_tray is not null) _tray.ToolTipText = TrayToolTip();
    }

    internal Task RequestRefreshAsync() => RefreshAsync(_lifetime.Token, manual: true);

    // ---- 配置・層 ----

    private void RestoreCustomPlacementAfterResize()
    {
        if (_settings.PlacementMode != PlacementMode.Custom || _restoringPlacement) return;
        _restoringPlacement = true;
        _placementSettlement.Reset();
        Dispatcher.UIThread.Post(() => CompletePlacement(startup: false), DispatcherPriority.Background);
    }

    private void CompletePlacement(bool startup)
    {
        if (_disposed != 0 || _window is null || !_restoringPlacement) return;
        _window.UpdateLayout();
        Reposition(true);
        // SizeToContent and scroll guidance may invalidate one another's layout.
        // Finish only after the geometry stays unchanged across layout passes, and stop
        // re-applying the saved position if the layout keeps alternating.
        switch (_placementSettlement.Observe(_window.GetInformationGeometry()))
        {
            case PlacementSettleResult.Continue:
                Dispatcher.UIThread.Post(() => CompletePlacement(startup), DispatcherPriority.Background);
                return;
            case PlacementSettleResult.Unsettled:
                _restoringPlacement = false;
                RecordStartupPlacement(startup ? "placement-startup-unsettled" : "placement-resize-unsettled");
                return;
            default:
                _restoringPlacement = false;
                if (startup) RecordStartupPlacement("placement-startup-settled");
                return;
        }
    }

    private void RecordStartupPlacement(string phase)
    {
        if (_window is null) return;
        // Geometry only: never include provider payloads, usage values or account data.
        int height = (int)Math.Round(_window.GetInformationGeometry().HeightDip);
        _services.Diagnostic($"{phase}:height:{height}:y:{_window.Position.Y}", null);
    }

    private void Reposition(bool fullApply)
    {
        if (_window is null || _repositioning || _window.IsUserMoving) return;
        List<ScreenInfo> screens = CollectScreens();
        if (screens.Count == 0) return;
        InformationGeometry information = _window.GetInformationGeometry();
        if (information.WidthDip <= 0) return;
        _repositioning = true;
        try
        {
            ScreenInfo screen;
            PixelPoint position;
            if (fullApply || _restoringPlacement || _settings.PlacementMode == PlacementMode.Preset)
            {
                screen = WidgetScreenPlacement.SelectScreen(screens, _settings.MonitorDeviceName, _settings.MonitorStableId)!.Value;
                _window.SetWorkAreaHeight(screen.DipWorkArea.Height);
                position = WidgetScreenPlacement.Calculate(screen, _window.GetInformationGeometry(), _settings);
            }
            else
            {
                screen = WidgetScreenPlacement.ScreenContaining(screens, WindowCenter())!.Value;
                _window.SetWorkAreaHeight(screen.DipWorkArea.Height);
                position = WidgetScreenPlacement.ClampCurrent(screen, _window.GetInformationGeometry(), _window.Position);
            }
            if (_window.Position != position) _window.Position = position;
        }
        finally
        {
            _repositioning = false;
        }
    }

    private PixelPoint WindowCenter()
    {
        MainWindow window = _window!;
        double scaling = window.DesktopScaling > 0 ? window.DesktopScaling : 1d;
        return new(
            window.Position.X + (int)Math.Round(window.Bounds.Width * scaling / 2d),
            window.Position.Y + (int)Math.Round(window.Bounds.Height * scaling / 2d));
    }

    private List<ScreenInfo> CollectScreens()
    {
        if (_window is null) return [];
        var result = new List<ScreenInfo>();
        int index = 0;
        foreach (Screen screen in _window.Screens.All)
        {
            index++;
            string? stableId = null;
            try { stableId = _services.ResolveScreenStableId?.Invoke(screen); }
            catch (Exception exception) { _services.Diagnostic("screen-stable-id-failure", exception); }
            result.Add(new(
                string.IsNullOrWhiteSpace(screen.DisplayName) ? $"Display {index}" : screen.DisplayName!,
                stableId,
                screen.IsPrimary,
                screen.WorkingArea,
                screen.Scaling));
        }
        return result;
    }

    /// <summary>現在位置を自由配置の設定として取り込む（設定画面の「現在位置を保存」と同じ）。</summary>
    internal AppSettings CaptureCurrentPosition()
    {
        if (_window is null) return _settings;
        List<ScreenInfo> screens = CollectScreens();
        if (WidgetScreenPlacement.ScreenContaining(screens, WindowCenter()) is not { } screen) return _settings;
        return WidgetScreenPlacement.Capture(_settings, screen, _window.GetInformationGeometry(), _window.Position);
    }

    private async Task SaveUserPositionAsync()
    {
        if (_store is null) return;
        AppSettings captured = CaptureCurrentPosition();
        if (captured == _settings) return;
        if (!await UpdateSettingsAsync(latest => PlacementSettingsComposer.UseCapturedPosition(latest, captured))) return;
        if (_disposed != 0) return;
        _window?.ApplySettings(_settings, reposition: false);
        ApplyLayer();
    }

    // nativeの層状態はIWidgetLayerControllerだけが所有する。
    private void ApplyLayer()
    {
        _background?.Apply(_settings);
        if (_layer is null || _window?.IsVisible != true) return;
        try
        {
            _layer.SetLayerMode(_settings.AlwaysOnTop ? WidgetLayerMode.AlwaysOnTop : WidgetLayerMode.Normal);
            _layer.SetClickThrough(_settings.ClickThrough);
        }
        catch (Exception exception)
        {
            _services.Diagnostic("widget-layer-apply-failure", exception);
        }
    }

    private void OnLayerHealthChanged(WidgetLayerHealth health)
    {
        void Apply()
        {
            _layerDegraded = health.IsDegraded;
            if (health.IsDegraded) _services.Diagnostic("widget-layer-degraded:" + health.Operation, null);
            if (_tray is not null) _tray.ToolTipText = TrayToolTip();
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    internal string TrayToolTip()
    {
        string name = _services.WorkStatusOnly ? "AI Usage Monitor（隔離検証）" : "AI Usage Monitor";
        if (_layerDegraded) name += "（層の維持に失敗）";
        return _fullScreen.Suppressed && _window?.IsVisible != true ? name + "（全画面のため一時非表示中）" : name;
    }

    // ---- 常駐アイコン ----

    private TrayIcon? CreateTray()
    {
        if (_services.StatusIcon is null) return null;
        var tray = new TrayIcon
        {
            Icon = _services.StatusIcon,
            ToolTipText = TrayToolTip(),
            Menu = CreateTrayMenu(),
            IsVisible = true,
        };
        if (_services.OpenSettingsOnTrayDoubleClick) tray.Clicked += (_, _) => OnTrayClicked();
        return tray;
    }

    private NativeMenu CreateTrayMenu()
    {
        _standardModeItem = new NativeMenuItem("標準表示") { ToggleType = MenuItemToggleType.Radio };
        _standardModeItem.Click += (_, _) => _ = ApplyDisplayModeAsync(WidgetDisplayMode.Standard);
        _compactModeItem = new NativeMenuItem("縮小表示") { ToggleType = MenuItemToggleType.Radio };
        _compactModeItem.Click += (_, _) => _ = ApplyDisplayModeAsync(WidgetDisplayMode.Compact);
        var displayMode = new NativeMenuItem("表示モード") { Menu = new NativeMenu() };
        displayMode.Menu.Items.Add(_standardModeItem);
        displayMode.Menu.Items.Add(_compactModeItem);

        var menu = new NativeMenu();
        menu.Items.Add(MenuItem("Claude Code連携…", ShowClaudeSetup));
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(MenuItem("設定…", ShowSettings));
        menu.Items.Add(MenuItem("作業状態の接続設定…", ShowWorkStatusSetup));
        foreach (WorkStatusRowViewModel row in _viewModel!.WorkStatus.Rows)
        {
            // Keep the IDs with the displayed command, including on Windows without Opening.
            var item = new NativeMenuItem(row.Name + "の通知を確認済みにする")
            {
                CommandParameter = row.NoticeIds.ToArray(),
                Command = row.AcknowledgeCommand,
            };
            menu.Items.Add(item);
            if (OperatingSystem.IsMacOS()) _workNoticeItems.Add((row, item));
        }
        menu.Items.Add(MenuItem("今すぐ更新", () => _ = RequestRefreshAsync()));
        menu.Items.Add(MenuItem("表示／非表示", ToggleWidgetVisibility));
        menu.Opening += (_, _) => BeginTrayCommand();
        menu.Closed += (_, _) => EndTrayCommand();
        menu.Items.Add(displayMode);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(MenuItem("終了", _shutdown));
        if (OperatingSystem.IsMacOS())
        {
            menu.NeedsUpdate += (_, _) => RefreshWorkNoticeParameters();
            menu.Opening += (_, _) => _workMenuOpen = true;
            menu.Closed += (_, _) => _workMenuOpen = false;
        }
        UpdateDisplayModeChecks();
        return menu;
    }

    private void RefreshWorkNoticeParameters()
    {
        // A menu already on screen must acknowledge only the notices it was opened with.
        if (_workMenuOpen) return;
        foreach (var (row, item) in _workNoticeItems)
        {
            item.CommandParameter = row.NoticeIds.ToArray();
            // Avalonia does not re-evaluate CanExecute when only the parameter changes.
            item.IsEnabled = row.AcknowledgeCommand.CanExecute(item.CommandParameter);
        }
    }

    // WPF版と同じく、常駐アイコンのダブルクリックで設定画面を開く。
    internal void OnTrayClicked()
    {
        if (_trayDoubleClick.RegisterClick()) ShowSettings();
    }

    private static TimeSpan SystemDoubleClickTime() =>
        Application.Current?.PlatformSettings?.GetDoubleTapTime(Avalonia.Input.PointerType.Mouse) ?? TimeSpan.FromMilliseconds(500);

    private static NativeMenuItem MenuItem(string header, Action action)
    {
        var item = new NativeMenuItem(header);
        item.Click += (_, _) => action();
        return item;
    }

    private void UpdateDisplayModeChecks()
    {
        if (_standardModeItem is null || _compactModeItem is null) return;
        bool compact = _settings.DisplayMode == WidgetDisplayMode.Compact;
        _standardModeItem.IsChecked = !compact;
        _compactModeItem.IsChecked = compact;
    }

    internal async Task ApplyDisplayModeAsync(WidgetDisplayMode mode)
    {
        if (_window is null || _store is null || mode == _settings.DisplayMode)
        {
            UpdateDisplayModeChecks();
            return;
        }
        if (!await UpdateSettingsAsync(latest => latest with { DisplayMode = mode }))
        {
            UpdateDisplayModeChecks();
            return;
        }
        _window.ApplySettings(_settings, reposition: true);
        ApplyLayer();
        RestoreCustomPlacementAfterResize();
        UpdateDisplayModeChecks();
    }

    // ---- 画面 ----

    internal void ShowSettings()
    {
        if (_window is null || _store is null) return;
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }
        AppSettings opened = _settings;
        bool wasClaudeEnabled = opened.ShowClaudeUsage;
        bool setupOpenedFromDialog = false;
        MonitorChoice[] monitors = CollectScreens()
            .Select(screen => MonitorChoice.ForScreen(screen.DeviceName, screen.StableId, screen.IsPrimary))
            .ToArray();
        var dialog = new SettingsWindow(
            _settings,
            CaptureCurrentPosition,
            CurrentClaude,
            CurrentClaudeSourceName,
            CurrentClaudeHealth,
            monitors,
            _services.ClaudeSetupExample,
            FullScreenAutoHideSupported);
        if (_services.WorkStatusOnly)
        {
            dialog.Title = "AI Usage Monitor 設定 - 隔離検証";
            dialog.ShowInTaskbar = true;
        }
        dialog.ClaudeCompatibilityRequested += safety =>
        {
            bool Release()
            {
                try { _claudeRuntime.Recheck(safety); _ = RefreshAsync(_lifetime.Token, manual: true, refreshCodex: false); return true; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { ShowNotice(error.Message); return false; }
            }
            if (safety) new ClaudeSafetyReleaseWindow(_claudeRuntime.DescribeStop(), Release,
                () => _services.ShellOpener.OpenFolder(Path.Combine(Path.GetDirectoryName(_services.ReadmePath)!, "docs", "troubleshooting", "README.md"))).Show(dialog);
            else Release();
        };
        dialog.WorkStatusSetupRequested += ShowWorkStatusSetup;
        dialog.ClaudeSetupRequested += () =>
        {
            setupOpenedFromDialog = true;
            ShowClaudeSetup();
        };
        dialog.Closed += (_, _) =>
        {
            _settingsWindow = null;
            if (_disposed == 0 && dialog.Saved)
                _ = ObserveSettingsActionAsync(ApplySavedSettingsAsync(dialog.Result, wasClaudeEnabled, setupOpenedFromDialog,
                    preservePosition: !dialog.PlacementEdited, preserveMode: dialog.Result.DisplayMode == opened.DisplayMode));
        };
        _settingsWindow = dialog;
        dialog.Show();
        dialog.Activate();
    }

    internal async Task ApplySavedSettingsAsync(AppSettings result, bool wasClaudeEnabled, bool setupOpenedFromDialog,
        bool preservePosition = false, bool preserveMode = false)
    {
        if (_window is null || _store is null || _viewModel is null) return;
        AppSettings previous = _settings;
        AppSettings Merge(AppSettings latest)
        {
            // Dragging and tray actions can commit changes while the non-modal editor is open.
            previous = latest;
            var edited = result with
            {
                ClaudeSetupCompleted = latest.ClaudeSetupCompleted,
                DisplayMode = preserveMode ? latest.DisplayMode : result.DisplayMode,
            };
            return preservePosition && latest.PlacementMode == PlacementMode.Custom
                ? PlacementSettingsComposer.UseCapturedPosition(edited, latest)
                : edited;
        }
        long? revision = null;
        DateTimeOffset anchor = default;
        void OnIntervalChanged()
        {
            anchor = _claudeSchedule.Now;
            revision = _claudeSchedule.BeginIntervalChange();
        }
        if (!await UpdateSettingsAsync(Merge, OnIntervalChanged)) return;
        try
        {
            UpdateDisplayModeChecks();
            // 表示切替をViewModelへ先に反映してからApplySettingsを呼ぶ。
            // 逆順だと保存前のセクション高で配置され、直後の高さ変化と競合する。
            _viewModel.ShowCodex = CodexFeaturesEnabled();
            _viewModel.ShowClaude = _settings.ShowClaudeUsage;
            UpdateWorkStatus();
            _window.ApplySettings(_settings, reposition: true);
            ApplyLayer();
            if (previous.UiScalePercent != _settings.UiScalePercent || previous.DisplayMode != _settings.DisplayMode)
                RestoreCustomPlacementAfterResize();
            // 「常に手前」とは独立。保存成功時に監視の開始・停止と判定を行う。
            ApplyFullScreenSetting();
            await ConfigureCodexAsync(previous);
            ConfigureClaude();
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

    private void ShowWelcome()
    {
        if (_welcomeWindow is not null) return;
        var welcome = new WelcomeWindow();
        welcome.Closed += (_, _) =>
        {
            _welcomeWindow = null;
            if (_disposed == 0) _ = ObserveSettingsActionAsync(CompleteWelcomeAsync(welcome.UseClaude));
        };
        _welcomeWindow = welcome;
        welcome.Show();
        welcome.Activate();
    }

    internal async Task CompleteWelcomeAsync(bool useClaude)
    {
        if (_store is null || _viewModel is null) return;
        if (!await UpdateSettingsAsync(latest => latest with { ShowClaudeUsage = useClaude })) return;
        _viewModel.ShowClaude = _settings.ShowClaudeUsage;
        ConfigureClaude();
        _window?.RepositionAfterContentChange();
        if (useClaude) ShowClaudeSetup();
    }

    internal void ShowClaudeSetup() => _ = ObserveSettingsActionAsync(ShowClaudeSetupAsync());

    private async Task ShowClaudeSetupAsync()
    {
        if (_window is null || _store is null || _viewModel is null) return;
        if (_claudeSetupWindow is not null)
        {
            _claudeSetupWindow.Activate();
            return;
        }
        if (!_services.WorkStatusOnly && !_settings.ShowClaudeUsage)
        {
            if (!await UpdateSettingsAsync(latest => latest with { ShowClaudeUsage = true })) return;
            if (_settingsWindow is { } settingsWindow) settingsWindow.ShowClaudeBox.IsChecked = true;
            _viewModel.ShowClaude = true;
            ConfigureClaude();
            if (_claudeSetupWindow is { } existing) { existing.Activate(); return; }
        }

        var window = new ClaudeSetupWindow(
            CurrentClaude,
            _services.WorkStatusOnly ? null : () => _claudeRuntime.TestConnectionAsync(_claudeSchedule.Now, _lifetime.Token),
            _settings.ClaudeExecutablePath,
            _services.ClaudeWorkspace,
            _services.ShellOpener,
            _services.ReadmePath);
        if (_services.WorkStatusOnly)
        {
            window.Title = "Claude Code連携 - 隔離検証";
            window.ShowInTaskbar = true;
            window.TestConnectionButton.IsEnabled = false;
            window.ActionMessageText.Text = "作業状態の隔離検証中は、利用枠の接続テストを実行しません。";
        }
        window.SetupSucceeded += () => _ = ObserveSettingsActionAsync(MarkClaudeSetupCompletedAsync());
        window.Closed += (_, _) => _claudeSetupWindow = null;
        _claudeSetupWindow = window;
        window.Show();
        window.Activate();
    }

    private async Task MarkClaudeSetupCompletedAsync()
    {
        if (_store is null) return;
        await UpdateSettingsAsync(latest => latest with { ClaudeSetupCompleted = true });
    }

    private async Task ObserveSettingsActionAsync(Task action)
    {
        try { await action; }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { _services.Diagnostic("settings-action-failure", error); }
    }

    private static void ShowNotice(string message)
    {
        var notice = new NoticeWindow(message);
        notice.Show();
        notice.Activate();
    }

    private void ApplyStartupSetting()
    {
        if (_services.WorkStatusOnly) return;
        try
        {
            _services.Startup.Apply(_settings.StartWithWindows);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _services.Diagnostic("startup-apply-failure", exception);
        }
    }

    // ---- 取得 ----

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
            _services.Diagnostic("settings-save-failure", error);
            ShowNotice($"設定を保存できませんでした。\n{error.Message}");
            return false;
        }
        finally { _settingsGate.Release(); }
    }

    private async Task PollClaudeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var poll = await _claudeSchedule.WaitForPollAsync(_settings.RefreshIntervalSeconds,
                () => _claudeRuntime.NextAttemptAt, cancellationToken);
            try
            {
                await RefreshAsync(cancellationToken, refreshCodex: false, poll: poll);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                // RefreshAsync内部で拾いきれない想定外の失敗でも、このループ自体は継続する。
                _services.Diagnostic("claude-poll-failure", exception);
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
                    bool attempted = await RefreshClaudeAsync(poll is { Resume: true }, _manualRefreshState.Manual, cancellationToken);
                    if (attempted) claudeFinishedAt = _claudeSchedule.Now;
                }
            }
            return claudeFinishedAt;
        }
        finally
        {
            _manualRefreshState.Complete(claudeFinishedAt);
            _refreshGate.Release();
            _claudeSchedule.Changed();
        }
    }

    private async Task<bool> RefreshClaudeAsync(bool resume, bool manual, CancellationToken cancellationToken)
    {
        long generation = _claudeRuntime.Generation;
        bool enabled = _settings.ShowClaudeUsage && _claudeRuntime.IsConfigured;
        var mode = _settings.ClaudeUsageAcquisitionMode;
        try
        {
            if (resume)
            {
                bool eligible = enabled && _settings.ClaudeSetupCompleted && mode != ClaudeUsageAcquisitionMode.StatusLineOnly;
                await _claudeRuntime.RefreshAfterResumeAsync(ConsumeClaudeResume, cancellationToken);
                return eligible;
            }
            if (!enabled) return false;
            await _claudeRuntime.RefreshAsync(mode, manual, _claudeSchedule.Now, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_claudeRuntime.IsCurrent(generation))
        {
            // Replacing a scheduled source cancels its read, not startup or the other pending providers.
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _services.Diagnostic("claude-refresh-failure", exception);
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
            await _codexCoordinator!.RefreshAsync(CodexRefreshOrigin.Manual, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _services.Diagnostic("codex-refresh-failure", exception);
            _viewModel!.Apply(UsageSnapshot.Loading(UsageProvider.Codex, DateTimeOffset.UtcNow) with
            {
                Availability = UsageAvailability.Error,
                Reason = "CODEX_REFRESH_EXCEPTION",
            });
        }
    }

    private bool ConsumeClaudeResume()
    {
        _claudeSchedule.ConsumeResume();
        return _settings.ShowClaudeUsage && _settings.ClaudeSetupCompleted;
    }

    private bool CodexFeaturesEnabled() =>
        _settings.ShowCodexUsage || _settings.ShowAdditionalUsage || _settings.ShowCredits;

    private async Task ConfigureCodexAsync(AppSettings? previous = null)
    {
        if (_services.WorkStatusOnly) return;
        if (_codexCoordinator is null) return;
        AppSettings runtimeSettings = CodexFeaturesEnabled()
            ? _settings
            : _settings with
            {
                CodexAccounts = _settings.CodexAccounts
                    .Select(account => account with { Enabled = false })
                    .ToArray(),
            };
        // The editor can already show the new name while ConfigureAsync is waiting for
        // a previous publication to release its gate. Reject that publication immediately.
        _minimumCodexGeneration = _codexCoordinator.ConfigurationGeneration + 1;
        bool changed = previous is not null && CodexFeaturesEnabled() && InvalidateChangedCodexRows(previous);
        ConfigureCodexViewModels();
        await _codexCoordinator.ConfigureAsync(runtimeSettings, _services.CodexLifetimeGuardFactory, _services.CodexProcessLauncher, _lifetime.Token);
        if (changed) _manualRefreshState.InvalidateCodexRead();
    }

    private bool InvalidateChangedCodexRows(AppSettings previous)
    {
        bool restart = !(previous.ShowCodexUsage || previous.ShowAdditionalUsage || previous.ShowCredits) ||
            !CodexHomePathResolver.PathComparer.Equals(previous.CodexExecutablePath, _settings.CodexExecutablePath);
        bool changed = false;
        foreach (var account in _settings.CodexAccounts.Where(a => a.Enabled))
        {
            var old = previous.CodexAccounts.FirstOrDefault(a => string.Equals(a.Id, account.Id, StringComparison.OrdinalIgnoreCase));
            if (!restart && old is { Enabled: true } && (!account.ShowInWidget || old.ShowInWidget) &&
                CodexHomePathResolver.PathComparer.Equals(old.CodexHomePath, account.CodexHomePath))
                continue;
            changed = true;
            var row = _viewModel!.CodexAccounts.FirstOrDefault(a => string.Equals(a.Id, account.Id, StringComparison.OrdinalIgnoreCase));
            var usage = row?.Usage;
            if (string.Equals(account.Id, CodexAccountSettings.DefaultAccountId, StringComparison.OrdinalIgnoreCase))
                usage = _viewModel.Codex;
            usage?.Apply(UsageSnapshot.Loading(UsageProvider.Codex, DateTimeOffset.UtcNow));
        }
        return changed;
    }

    private void ConfigureCodexViewModels() =>
        _viewModel?.SynchronizeCodexAccounts(
            _settings.CodexAccounts,
            _settings.ShowCodexUsage,
            _settings.ShowAdditionalUsage,
            _settings.ShowCredits);

    private void DispatchCodexSnapshot(CodexAccountSnapshot snapshot)
    {
        long generation = _codexCoordinator!.ConfigurationGeneration;
        void Apply()
        {
            if (_disposed != 0 || _viewModel is null || generation < _minimumCodexGeneration ||
                generation != _codexCoordinator.ConfigurationGeneration) return;
            _viewModel.Apply(snapshot);
            ConfigureCodexViewModels();
            _window?.RepositionAfterContentChange();
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private void ConfigureClaude()
    {
        if (_services.WorkStatusOnly) return;
        _claudeSchedule.Changed();
        if (_settings.ShowClaudeUsage)
        {
            var configuration = new ClaudeActiveSourceConfiguration(
                _settings.ClaudeExecutablePath,
                _services.ClaudeBridgePath,
                TimeSpan.FromSeconds(_settings.StartupTimeoutSeconds),
                _settings.ClaudeUsageAcquisitionMode);
            long previousGeneration = _claudeRuntime.Generation;
            ClaudeRuntimeSnapshot current = _claudeRuntime.Configure(
                configuration,
                DateTimeOffset.UtcNow,
                _settings.RefreshIntervalSeconds);
            if (previousGeneration != current.Generation) _manualRefreshState.InvalidateClaudeRead();
            ApplyClaudeSnapshot(current);
            if (_claudeListener is null && _services.CreateClaudeListener is { } createListener)
            {
                try
                {
                    IClaudeUsageListener listener = createListener();
                    listener.ObservationReceived += observation =>
                    {
                        if (_settings.ShowClaudeUsage) _claudeRuntime.ObservePassive(observation);
                    };
                    listener.Start();
                    _claudeListener = listener;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    _services.Diagnostic("claude-listener-start-failure", exception);
                }
            }
        }
        else
        {
            _claudeSetupWindow?.Close();
            StopClaudeExpiryTimer();
            _claudeRuntime.Disable();
            if (_claudeListener is { } listener)
            {
                _claudeListener = null;
                _ = listener.DisposeAsync().AsTask();
            }
        }
    }

    private void DispatchClaudeSnapshot(ClaudeRuntimeSnapshot snapshot)
    {
        if (Dispatcher.UIThread.CheckAccess()) ApplyClaudeSnapshot(snapshot);
        else Dispatcher.UIThread.Post(() => ApplyClaudeSnapshot(snapshot));
    }

    private void ApplyClaudeSnapshot(ClaudeRuntimeSnapshot candidate)
    {
        if (_disposed != 0 || _viewModel is null || !_claudeRuntime.IsCurrent(candidate.Generation)) return;
        StopClaudeExpiryTimer();
        DateTimeOffset now = _claudeSchedule.Now;
        if (!candidate.Snapshot.IsStale && (ClaudeExpiry(candidate) < now || candidate.Snapshot.Windows.Any(w => w.ResetsAt <= now)))
            candidate = _claudeRuntime.Current(now);
        ScheduleClaudeExpiry(candidate, now);
        UsageSnapshot display = _claudeRuntime.ForDisplay(candidate.Snapshot, _settings.ClaudeSetupCompleted);
        _viewModel.ApplyClaude(candidate with { Snapshot = display });
        _window?.RepositionAfterContentChange();
    }

    private void StopClaudeExpiryTimer()
    {
        _claudeExpiryTimer?.Dispose();
        _claudeExpiryTimer = null;
    }

    private static DateTimeOffset? ClaudeExpiry(ClaudeRuntimeSnapshot candidate) =>
        candidate.Selection.FreshnessKind == ClaudeUsageFreshnessKind.StatusLineReceipt
            ? candidate.Snapshot.ReceivedAt + ClaudeUsageFreshnessPolicy.PassiveTtl
            : candidate.Selection.CliObservationExpiresAt;

    // Re-evaluate the cached observation at a reset or freshness boundary. This must not
    // start another CLI process, change retry deadlines, or depend on the next receipt.
    private void ScheduleClaudeExpiry(ClaudeRuntimeSnapshot candidate, DateTimeOffset now)
    {
        if (candidate.Snapshot.Windows.Count == 0) return;
        DateTimeOffset? expires = ClaudeExpiry(candidate);
        if (expires < now) return;
        DateTimeOffset? reset = candidate.Snapshot.Windows.Select(w => w.ResetsAt).Where(at => at > now).Min();
        DateTimeOffset? due = expires?.AddMilliseconds(1);
        if (due is null || reset < due) due = reset;
        if (due is null) return;

        ITimer? timer = null;
        timer = _services.PollTime.CreateTimer(_ => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed != 0 || !ReferenceEquals(timer, _claudeExpiryTimer)) return;
            ApplyClaudeSnapshot(_claudeRuntime.Current(_claudeSchedule.Now));
        }), null, due.Value - now, Timeout.InfiniteTimeSpan);
        _claudeExpiryTimer = timer;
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

    private ClaudeRuntimeHealth CurrentClaudeHealth() => _claudeRuntime.CurrentHealth(DateTimeOffset.UtcNow);

    private void UpdateWorkStatus()
    {
        if (_viewModel is null || _workRuntime is null) return;
        string[] previousIds = [.. _viewModel.WorkStatus.Rows.SelectMany(row => row.NoticeIds)];
        var current = _workRuntime.Current;
        _viewModel.WorkStatus.Update(current.Model, _settings.ShowCodexWorkStatus,
            _settings.ShowClaudeWorkStatus, current.Problem, DateTimeOffset.UtcNow, current.UnavailableProviders,
            _workRuntime.ClaudeBusySince);
        if (_tray is not null && !previousIds.SequenceEqual(_viewModel.WorkStatus.Rows.SelectMany(row => row.NoticeIds)))
        {
            // Avalonia.Native cannot replace an exported macOS tray menu.
            if (OperatingSystem.IsMacOS()) RefreshWorkNoticeParameters();
            else _tray.Menu = CreateTrayMenu();
        }
    }

    private async Task PollWorkStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            do
            {
                if (_workRuntime is not null && (_settings.ShowCodexWorkStatus || _settings.ShowClaudeWorkStatus))
                {
                    await _workRuntime.PollAsync(cancellationToken, _settings.ShowClaudeWorkStatus);
                    Dispatcher.UIThread.Post(UpdateWorkStatus);
                }
            } while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task AcknowledgeWorkStatusAsync(IReadOnlyList<string> ids)
    {
        if (_workRuntime is null || _disposed != 0) return;
        await _workRuntime.AcknowledgeAsync(ids);
        UpdateWorkStatus();
    }

    private void ShowWorkStatusSetup()
    {
        if (_workSetupWindow is not null) { _workSetupWindow.Activate(); return; }
        _workSetupWindow = new WorkStatusSetupWindow(_services.AppPaths.WorkStatusDirectory, async path =>
        {
            if (_workRuntime is null || _disposed != 0) return false;
            bool imported = await _workRuntime.ImportLegacyAsync(path);
            UpdateWorkStatus();
            return imported;
        });
        _workSetupWindow.Closed += (_, _) => _workSetupWindow = null;
        _workSetupWindow.Show();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // 終了時は監視を破棄し、遅延通知はgenerationで捨てる。
        _fullScreenGeneration++;
        StopFullScreenTimer();
        _trayOpenedSubscription?.Dispose();
        _trayCommand = null;
        StopClaudeExpiryTimer();
        _lifetime.Cancel();
        if (_powerResumeMonitor is not null) await _powerResumeMonitor.DisposeAsync();
        _claudeRuntime.Disable();
        await _claudeRuntime.StopAsync();
        // 通常はOperationCanceledExceptionだけで終わるが、想定外の例外が残っていても以降の破棄は必ず続ける。
        if (_codexPollTask is not null) try { await _codexPollTask; } catch (Exception) { }
        if (_claudePollTask is not null) try { await _claudePollTask; } catch (Exception) { }
        if (_workPollTask is not null) try { await _workPollTask; } catch (Exception) { }
        if (_workRuntime is not null) await _workRuntime.DisposeAsync();
        _workSetupWindow?.Close();
        if (_codexCoordinator is not null) await _codexCoordinator.DisposeAsync();
        if (_claudeListener is not null) await _claudeListener.DisposeAsync();
        await _positionSaveTask;
        _background?.Dispose();
        _settingsWindow?.Close();
        _claudeSetupWindow?.Close();
        _welcomeWindow?.Close();
        _window?.Close();
        _tray?.Dispose();
        _layer?.Dispose();
        _store?.Dispose();
        _refreshGate.Dispose();
        _lifetime.Dispose();
    }
}
