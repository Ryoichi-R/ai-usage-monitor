using AiUsageMonitor.App.UI.Hosting;
using AiUsageMonitor.TestSupport;
using AiUsageMonitor.Core.Settings;
using AiUsageMonitor.Platform;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

namespace AiUsageMonitor.App.UI.Tests;

// 偽の時計と判定器をWidgetHostへ接続し、本体と分離背景の表示・復帰を一緒に検証する。
public sealed class WidgetHostFullScreenTests
{
    private static readonly FullScreenSessionKey SessionA = new(0x10, 10, "m1");
    private static readonly FullScreenSessionKey SessionB = new(0x20, 20, "m1");

    private static void MenuEvent(NativeMenu menu, string name) =>
        typeof(NativeMenu).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(method => method.Name.EndsWith("." + name, StringComparison.Ordinal)).Invoke(menu, null);

    private static void ClickToggle(NativeMenu menu)
    {
        var item = Assert.Single(menu.Items.OfType<NativeMenuItem>(), i => i.Header == "表示／非表示");
        ((INativeMenuItemExporterEventsImplBridge)item).RaiseClicked();
    }

    [AvaloniaFact]
    public async Task MinimizedWidgetRestoresFromTrayWithoutPolling()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings());
        fixture.Window.WindowState = WindowState.Minimized;
        var menu = fixture.Host.TrayMenu!;
        MenuEvent(menu, "RaiseOpening");
        ClickToggle(menu);
        MenuEvent(menu, "RaiseClosed");
        Assert.True(fixture.Window.IsVisible);
        Assert.Equal(WindowState.Normal, fixture.Window.WindowState);
        Assert.Equal(0, fixture.Detector.Calls);
    }

    [AvaloniaFact]
    public async Task WindowsTrayPopupFreezesShowAcrossReleaseAndCloseBeforeClick()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        var menu = fixture.Host.TrayMenu!;
        var popup = new Window { Content = new MenuFlyoutPresenter { ItemsSource = menu.Items } };
        popup.Show();
        fixture.Detector.Next = FullScreenDetection.NotFullScreen("m1");
        fixture.Tick();
        Assert.True(fixture.Window.IsVisible);
        popup.Close();
        ClickToggle(menu);
        Dispatcher.UIThread.RunJobs();
        Assert.True(fixture.Window.IsVisible);
        Assert.True(fixture.Host.FullScreenState.UserWantsVisible);
    }

    [AvaloniaFact]
    public async Task MenuHideRemainsHideWhenFullScreenStartsDuringMenu()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        var menu = fixture.Host.TrayMenu!;
        MenuEvent(menu, "RaiseOpening");
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        ClickToggle(menu);
        MenuEvent(menu, "RaiseClosed");
        fixture.Detector.Next = FullScreenDetection.NotFullScreen("m1");
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        Assert.False(fixture.Host.FullScreenState.UserWantsVisible);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrayShowDoesNotExemptAnotherOrRestartedSession(bool restart)
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        var menu = fixture.Host.TrayMenu!;
        MenuEvent(menu, "RaiseOpening");
        if (restart)
        {
            fixture.Detector.Next = FullScreenDetection.NotFullScreen("m1");
            fixture.Tick();
        }
        fixture.Detector.Next = FullScreenDetection.FullScreen(restart ? SessionA : SessionB);
        ClickToggle(menu);
        MenuEvent(menu, "RaiseClosed");
        Assert.False(fixture.Window.IsVisible);
        Assert.Null(fixture.Host.FullScreenState.ExceptedSession);
    }

    [AvaloniaFact]
    public async Task CancelledMenuRechecksImmediatelyWithoutClockAdvance()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        var menu = fixture.Host.TrayMenu!;
        MenuEvent(menu, "RaiseOpening");
        fixture.Tick();
        fixture.Detector.Next = FullScreenDetection.NotFullScreen("m1");
        MenuEvent(menu, "RaiseClosed");
        Dispatcher.UIThread.RunJobs();
        Assert.True(fixture.Window.IsVisible);
        Assert.Null(fixture.Host.FullScreenState.ActiveSession);
    }

    [AvaloniaFact]
    public async Task UnmovedPressKeepsPresetEvenAfterShutdown()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings
        {
            ClickThrough = false,
            HideOnFullscreen = true,
            UiScalePercent = 50,
            DisplayMode = WidgetDisplayMode.Compact,
        });
        var window = fixture.Host.Window!;
        Assert.True(window.TryBeginUserMove());
        window.CompleteUserMove();
        await fixture.Host.DisposeAsync();
        using var store = new FileSystemSettingsStore(fixture.SettingsPath);
        Assert.Equal(Core.Settings.PlacementMode.Preset, (await store.LoadAsync()).PlacementMode);
    }

    [AvaloniaFact]
    public async Task MoveCompletionRechecksNewBoundsImmediatelyAndOnlyOnce()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true, ClickThrough = false });
        var window = fixture.Host.Window!;
        Assert.True(window.TryBeginUserMove());
        window.Position = new PixelPoint(300, 300);
        int calls = fixture.Detector.Calls;
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionB);
        window.CompleteUserMove();
        window.CompleteUserMove();
        Assert.Equal(calls + 1, fixture.Detector.Calls);
        Assert.Equal(300, fixture.Detector.Requests[^1].WidgetBounds.Left);
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task DisabledByDefaultNeverPollsAndKeepsTheExistingToggle()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings());
        Assert.False(fixture.Host.FullScreenState.Enabled);
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        Assert.Equal(0, fixture.Detector.Calls);
        Assert.True(fixture.Window.IsVisible);
        fixture.Host.ToggleWidgetVisibility();
        Assert.False(fixture.Window.IsVisible);
        fixture.Host.ToggleWidgetVisibility();
        Assert.True(fixture.Window.IsVisible);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullScreenHidesWidgetAndBackgroundRegardlessOfTopmost(bool alwaysOnTop)
    {
        await using var fixture = await Fixture.StartAsync(SplitSettings(alwaysOnTop));
        Assert.True(fixture.Window.IsVisible);
        Assert.Equal(alwaysOnTop, fixture.Host.SplitBackground!.IsVisible);

        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        Assert.False(fixture.Host.SplitBackground.IsVisible);
        Assert.EndsWith("（全画面のため一時非表示中）", fixture.Host.TrayToolTip(), StringComparison.Ordinal);
        Assert.Contains(fixture.Diagnostics, code => code.StartsWith("fullscreen-hidden:ms:", StringComparison.Ordinal));

        // 非表示中も判定を続ける。通常アプリへの切替を確認したら待たずに復帰する。
        fixture.Detector.Next = FullScreenDetection.NotFullScreen("m1");
        fixture.Tick();
        Assert.True(fixture.Window.IsVisible);
        Assert.True(fixture.Window.ShowActivated); // 復帰経路だけ一時的に非アクティブ表示にし、元へ戻す。
        Assert.Equal(alwaysOnTop, fixture.Host.SplitBackground.IsVisible);
        Assert.Equal(alwaysOnTop ? WidgetLayerMode.AlwaysOnTop : WidgetLayerMode.Normal, fixture.Layers[0].Mode);
        Assert.Equal("AI Usage Monitor", fixture.Host.TrayToolTip());
        Assert.Contains(fixture.Diagnostics, code => code.StartsWith("fullscreen-restored:ms:", StringComparison.Ordinal));
        Assert.Equal(alwaysOnTop, fixture.Host.Settings.AlwaysOnTop);
    }

    [AvaloniaFact]
    public async Task StartupEvaluatesAfterOpenedAndRecordsTheTiming()
    {
        var detector = new FakeDetector { Next = FullScreenDetection.FullScreen(SessionA) };
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true }, detector);
        Assert.False(fixture.Window.IsVisible);
        Assert.Contains(fixture.Diagnostics, code => code.StartsWith("fullscreen-startup-evaluated:ms:", StringComparison.Ordinal)
            && code.EndsWith(":hidden:1", StringComparison.Ordinal));
        Assert.Contains(fixture.Diagnostics, code => code.StartsWith("placement-startup-open", StringComparison.Ordinal));
        // 隠れた状態でも初期配置の完了は記録される。
        await WaitForAsync(() => fixture.Diagnostics.Any(code => code.StartsWith("placement-startup-settled", StringComparison.Ordinal)));
    }

    [AvaloniaFact]
    public async Task ManualHideSurvivesFullScreenRoundTrip()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Host.ToggleWidgetVisibility();
        Assert.False(fixture.Window.IsVisible);
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        fixture.Detector.Next = FullScreenDetection.NotFullScreen("m1");
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        // トレイの次のコマンドは「表示」で確定している。
        fixture.Host.ToggleWidgetVisibility();
        Assert.True(fixture.Window.IsVisible);
    }

    [AvaloniaFact]
    public async Task MinimizedWidgetIsNotTouchedByFullScreenRoundTrip()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Window.WindowState = WindowState.Minimized;
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        Assert.True(fixture.Window.IsVisible);
        Assert.Equal(WindowState.Minimized, fixture.Window.WindowState);
        fixture.Detector.Next = FullScreenDetection.NotFullScreen("m1");
        fixture.Tick();
        Assert.Equal(WindowState.Minimized, fixture.Window.WindowState);
    }

    [AvaloniaFact]
    public async Task TrayShowDuringSuppressionAllowsOnlyTheCurrentSession()
    {
        await using var fixture = await Fixture.StartAsync(SplitSettings(true) with { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);

        // トレイを判定周期以上開いている間は、トレイが前面でも直前の対象を再確認してセッションを維持する。
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA, transient: true);
        fixture.Tick();
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        fixture.Host.ToggleWidgetVisibility(); // メニューを開いた時点の「表示」
        Assert.True(fixture.Window.IsVisible);
        Assert.True(fixture.Host.SplitBackground!.IsVisible);
        Assert.Equal(SessionA, fixture.Detector.Requests[^1].CurrentSession);

        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        Assert.True(fixture.Window.IsVisible);

        // Aから別の全画面Bへ直接切り替えると、Aの例外は破棄されて再び隠れる。
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionB);
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        Assert.False(fixture.Host.SplitBackground.IsVisible);
    }

    [AvaloniaFact]
    public async Task TrayMenuCancelledWhileOpenKeepsTheSessionAndCommand()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        // メニューを開いている間（自プロセスが前面）に判定が走っても、確定済みのコマンドを書き換えない。
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA, transient: true);
        for (int i = 0; i < 4; i++) fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        // キャンセルして閉じた後の再判定で全画面が続いていれば、隠れたまま。
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        fixture.Host.ToggleWidgetVisibility();
        Assert.True(fixture.Window.IsVisible);
    }

    [AvaloniaFact]
    public async Task SecondLaunchDuringSuppressionShowsAndRestoresMinimized()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        fixture.Host.ShowWidget();
        Assert.True(fixture.Window.IsVisible);
        Assert.Equal(SessionA, fixture.Host.FullScreenState.ExceptedSession);
        fixture.Tick();
        Assert.True(fixture.Window.IsVisible);

        fixture.Window.WindowState = WindowState.Minimized;
        fixture.Host.ShowWidget();
        Assert.Equal(WindowState.Normal, fixture.Window.WindowState);
    }

    [AvaloniaFact]
    public async Task ManualHideAfterManualShowStaysHiddenAfterFullScreenEnds()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        fixture.Host.ToggleWidgetVisibility();
        Assert.True(fixture.Window.IsVisible);
        fixture.Host.ToggleWidgetVisibility();
        Assert.False(fixture.Window.IsVisible);
        fixture.Detector.Next = FullScreenDetection.NotFullScreen("m1");
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
    }

    [AvaloniaFact]
    public async Task DisablingReleasesSuppressionStopsPollingAndReEnablingReevaluates()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        fixture.Host.ToggleWidgetVisibility(); // 手動表示の例外
        Assert.True(fixture.Window.IsVisible);
        fixture.Tick();
        Assert.True(fixture.Window.IsVisible);

        await fixture.Host.ApplySavedSettingsAsync(fixture.Host.Settings with { HideOnFullscreen = false }, false, false);
        Assert.True(fixture.Window.IsVisible);
        Assert.False(fixture.Host.FullScreenState.Enabled);
        int calls = fixture.Detector.Calls;
        fixture.Tick();
        fixture.Tick();
        Assert.Equal(calls, fixture.Detector.Calls);

        // 再度オンにすると現在の前面を再判定し、以前の例外は復元しない。
        await fixture.Host.ApplySavedSettingsAsync(fixture.Host.Settings with { HideOnFullscreen = true }, false, false);
        Assert.False(fixture.Window.IsVisible);
        Assert.Null(fixture.Host.FullScreenState.ExceptedSession);
        Assert.True(fixture.Host.Settings.HideOnFullscreen);
    }

    [AvaloniaFact]
    public async Task DisablingKeepsManualHide()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Host.ToggleWidgetVisibility();
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        await fixture.Host.ApplySavedSettingsAsync(fixture.Host.Settings with { HideOnFullscreen = false }, false, false);
        Assert.False(fixture.Window.IsVisible);
    }

    [AvaloniaFact]
    public async Task TogglingTopmostDoesNotResetMonitoringOrTheException()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true, AlwaysOnTop = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        fixture.Host.ToggleWidgetVisibility();
        Assert.True(fixture.Window.IsVisible);
        await fixture.Host.ApplySavedSettingsAsync(fixture.Host.Settings with { AlwaysOnTop = false }, false, false);
        Assert.True(fixture.Window.IsVisible);
        Assert.Equal(SessionA, fixture.Host.FullScreenState.ExceptedSession);
        Assert.Equal(WidgetLayerMode.Normal, fixture.Layers[0].Mode);
    }

    [AvaloniaFact]
    public async Task UnknownResultsHoldUntilThreeConsecutivePeriodicFailures()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        fixture.Detector.Next = FullScreenDetection.Unknown("m1");
        fixture.Tick();
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible); // 連続2回では解除しない。
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick(); // 成功で連続回数をリセット
        fixture.Detector.Next = FullScreenDetection.Unknown("m1");
        fixture.Tick();
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        fixture.Tick();
        Assert.True(fixture.Window.IsVisible); // 連続3回で一時抑止だけ解除する。
    }

    [AvaloniaFact]
    public async Task DetectorExceptionIsRecordedAndTreatedAsUnknown()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        fixture.Detector.Throw = true;
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        Assert.Contains("fullscreen-detect-failure", fixture.Diagnostics);
    }

    [AvaloniaFact]
    public async Task HiddenWidgetKeepsItsLastPlacementForDetectionAndFollowsDisplayModeChanges()
    {
        await using var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        PhysicalPixelRect hiddenBounds = fixture.Detector.Requests[^1].WidgetBounds;
        Assert.False(hiddenBounds.IsEmpty);
        Assert.Equal("m1", fixture.Detector.Requests[^1].PreviousMonitorId);

        await fixture.Host.ApplyDisplayModeAsync(WidgetDisplayMode.Compact);
        Assert.False(fixture.Window.IsVisible); // 非表示中の標準・縮小切替で再表示しない。
        fixture.Tick();
        Assert.False(fixture.Window.IsVisible);
        Assert.False(fixture.Detector.Requests[^1].WidgetBounds.IsEmpty);
        fixture.Detector.Next = FullScreenDetection.NotFullScreen("m1");
        fixture.Tick();
        Assert.True(fixture.Window.IsVisible);
    }

    [AvaloniaFact]
    public async Task DisposalDiscardsPendingTicks()
    {
        var fixture = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true });
        int calls = fixture.Detector.Calls;
        await fixture.DisposeAsync();
        fixture.Detector.Next = FullScreenDetection.FullScreen(SessionA);
        fixture.Tick();
        Assert.Equal(calls, fixture.Detector.Calls);
    }

    [AvaloniaFact]
    public async Task SettingsWindowOffersTheOptionOnlyWhenADetectorExists()
    {
        await using (var supported = await Fixture.StartAsync(new AppSettings()))
        {
            Assert.True(supported.Host.FullScreenAutoHideSupported);
            supported.Host.ShowSettings();
            Assert.True(supported.Host.OpenSettingsWindow!.HideOnFullscreenBox.IsVisible);
            supported.Host.OpenSettingsWindow.Close();
        }
        await using var unsupported = await Fixture.StartAsync(new AppSettings { HideOnFullscreen = true }, detector: null);
        Assert.False(unsupported.Host.FullScreenAutoHideSupported);
        Assert.False(unsupported.Host.FullScreenState.Enabled);
        unsupported.Host.ShowSettings();
        Assert.False(unsupported.Host.OpenSettingsWindow!.HideOnFullscreenBox.IsVisible);
        var dialog = unsupported.Host.OpenSettingsWindow;
        dialog.Save();
        Assert.True(dialog.Result.HideOnFullscreen); // 非対応環境で保存しても値を保持する。
        await WaitForAsync(() => unsupported.Host.OpenSettingsWindow is null);
    }

    private static AppSettings SplitSettings(bool alwaysOnTop) => new()
    {
        HideOnFullscreen = true,
        AlwaysOnTop = alwaysOnTop,
        BackgroundEnabled = true,
        HideBackgroundBehindWindows = true,
        ShowCodexUsage = false,
        ShowClaudeUsage = false,
    };

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 250; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.True(condition());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _root;
        private bool _disposed;

        private Fixture(string root, WidgetHost host, FakeDetector detector, ManualPollClock clock,
            List<FakeLayer> layers, List<string> diagnostics)
        {
            _root = root;
            Host = host;
            Detector = detector;
            Clock = clock;
            Layers = layers;
            Diagnostics = diagnostics;
        }

        public string SettingsPath => new TestPaths(_root).SettingsFilePath;
        public WidgetHost Host { get; }
        public FakeDetector Detector { get; }
        public ManualPollClock Clock { get; }
        public List<FakeLayer> Layers { get; }
        public List<string> Diagnostics { get; }
        public Avalonia.Controls.Window Window => Host.Window!;

        public static Task<Fixture> StartAsync(AppSettings settings) => StartAsync(settings, new FakeDetector());

        public static async Task<Fixture> StartAsync(AppSettings settings, FakeDetector? detector)
        {
            string root = WorkStatusTestDirectory.Create("fullscreen-host");
            var paths = new TestPaths(root);
            using (var store = new FileSystemSettingsStore(paths.SettingsFilePath))
                await store.SaveAsync(settings with { ShowCodexUsage = false, ShowClaudeUsage = false });
            var clock = new ManualPollClock();
            var layers = new List<FakeLayer>();
            var diagnostics = new List<string>();
            using var bitmap = new RenderTargetBitmap(new PixelSize(16, 16));
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);
            stream.Position = 0;
            var services = new WidgetHostServices
            {
                StatusIcon = new WindowIcon(stream),
                AppPaths = paths,
                Startup = new FakeStartup(),
                ShellOpener = new FakeShell(),
                CreateLayerController = () => { var layer = new FakeLayer(); layers.Add(layer); return layer; },
                ClaudeSourceFactory = _ => new UnavailableClaudeUsageSource(),
                ClaudeWorkspace = new AppPathClaudeWorkspace(paths),
                ClaudeBridgePath = Path.Combine(root, "bridge"),
                ReadmePath = Path.Combine(root, "README.md"),
                InheritedCodexHome = null,
                UserProfile = root,
                FullScreenDetector = detector,
                FullScreenTime = clock,
                Diagnostic = (code, _) => diagnostics.Add(code),
            };
            var host = new WidgetHost(services, () => { });
            await host.StartAsync();
            Dispatcher.UIThread.RunJobs();
            return new Fixture(root, host, detector ?? new FakeDetector(), clock, layers, diagnostics);
        }

        /// <summary>判定周期を1回進め、UI threadへ投稿された判定を実行する。</summary>
        public void Tick()
        {
            Clock.Advance(WidgetHost.FullScreenPollInterval);
            Dispatcher.UIThread.RunJobs();
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await Host.DisposeAsync();
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal sealed class FakeDetector : IFullScreenDetector
    {
        public FullScreenDetection Next { get; set; } = FullScreenDetection.NotFullScreen("m1");
        public bool Throw { get; set; }
        public int Calls { get; private set; }
        public List<FullScreenDetectionRequest> Requests { get; } = [];

        public FullScreenDetection Detect(FullScreenDetectionRequest request)
        {
            Calls++;
            Requests.Add(request);
            if (Throw) throw new InvalidOperationException("synthetic detector failure");
            return Next;
        }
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
        public void Apply(bool startWithSystem) { }
    }

    private sealed class FakeShell : IShellOpener
    {
        public void OpenFolder(string path) { }
    }

    internal sealed class FakeLayer : IWidgetLayerController
    {
        public WidgetLayerHealth Health => new(false, null, 0);
        public event Action<WidgetLayerHealth>? HealthChanged { add { } remove { } }
        public WidgetLayerMode Mode { get; private set; }
        public void Attach(nint nativeWindowHandle) { }
        public void SetLayerMode(WidgetLayerMode mode) => Mode = mode;
        public void SetClickThrough(bool enabled) { }
        public bool TryRecoverLayer() => true;
        public void Dispose() { }
    }
}
