using AiUsageMonitor.Platform.Windows.Window;

namespace AiUsageMonitor.Platform.Windows.Tests;

public sealed class WindowsFullScreenDetectorTests
{
    private const uint OwnPid = 100;
    private const uint AppPid = 200;
    private const nint AppWindow = 0x10;
    private const long Caption = WindowsFullScreenDetector.WsCaption;
    private const long ThickFrame = WindowsFullScreenDetector.WsThickFrame;

    // 主画面：下部にタスクバーがあり、作業領域が全領域より狭い。
    private static readonly FullScreenMonitorInfo Primary =
        new("primary", new(0, 0, 1920, 1080), new(0, 0, 1920, 1040), IsPrimary: true);

    // 副画面：タスクバーがなく（または自動非表示で）、全領域と作業領域が同じ。負座標に置く。
    private static readonly FullScreenMonitorInfo Secondary =
        new("secondary", new(-1600, 0, 0, 900), new(-1600, 0, 0, 900), IsPrimary: false);

    private static readonly PhysicalPixelRect WidgetOnPrimary = new(1600, 20, 1880, 220);
    private static readonly PhysicalPixelRect WidgetOnSecondary = new(-400, 20, -120, 220);

    [Fact]
    public void FrameMatchingFullMonitorOnTheWidgetScreenIsFullScreen()
    {
        var api = new FakeApi { Frame = Primary.Bounds };
        FullScreenDetection result = Detect(api, WidgetOnPrimary);
        Assert.Equal(FullScreenDetectionState.FullScreen, result.State);
        Assert.Equal(new FullScreenSessionKey(AppWindow, AppPid, "primary"), result.Session);
        Assert.Equal("primary", result.WidgetMonitorId);
        Assert.False(result.TransientForeground);
    }

    [Fact]
    public void MaximizedWindowCoveringOnlyTheWorkAreaIsNotFullScreen()
    {
        var api = new FakeApi { Frame = Primary.WorkArea, Zoomed = true, Style = Caption | ThickFrame };
        Assert.Equal(FullScreenDetectionState.NotFullScreen, Detect(api, WidgetOnPrimary).State);
    }

    [Fact]
    public void FullScreenOnAnotherMonitorDoesNotHideTheWidget()
    {
        var api = new FakeApi { Frame = Secondary.Bounds };
        Assert.Equal(FullScreenDetectionState.NotFullScreen, Detect(api, WidgetOnPrimary).State);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(-1, true)]
    [InlineData(-2, true)]
    [InlineData(-3, false)]
    public void EachEdgeHonoursTheTwoPixelTolerance(int delta, bool expectedFullScreen)
    {
        PhysicalPixelRect b = Primary.Bounds;
        PhysicalPixelRect[] frames =
        [
            b with { Left = b.Left + delta },
            b with { Top = b.Top + delta },
            b with { Right = b.Right + delta },
            b with { Bottom = b.Bottom + delta },
        ];
        foreach (PhysicalPixelRect frame in frames)
        {
            var api = new FakeApi { Frame = frame };
            Assert.Equal(
                expectedFullScreen ? FullScreenDetectionState.FullScreen : FullScreenDetectionState.NotFullScreen,
                Detect(api, WidgetOnPrimary).State);
        }
    }

    [Fact]
    public void HugeWindowContainingTheMonitorAndSpanningWindowsAreExcluded()
    {
        Assert.Equal(FullScreenDetectionState.NotFullScreen,
            Detect(new FakeApi { Frame = new(-5000, -5000, 5000, 5000) }, WidgetOnPrimary).State);
        Assert.Equal(FullScreenDetectionState.NotFullScreen,
            Detect(new FakeApi { Frame = new(-1600, 0, 1920, 1080) }, WidgetOnPrimary).State);
    }

    [Theory]
    // タスクバーのない副画面・自動非表示の画面：全領域と作業領域が同一。
    [InlineData(true, Caption | ThickFrame, FullScreenDetectionState.NotFullScreen)] // 枠付きの通常最大化は表示を維持
    [InlineData(true, Caption, FullScreenDetectionState.NotFullScreen)]
    [InlineData(true, ThickFrame, FullScreenDetectionState.NotFullScreen)]
    [InlineData(true, 0L, FullScreenDetectionState.FullScreen)]                   // 最大化フラグが残る枠なし全画面（F11等）
    [InlineData(false, Caption | ThickFrame, FullScreenDetectionState.FullScreen)] // 非最大化の全画面
    [InlineData(false, 0L, FullScreenDetectionState.FullScreen)]
    public void TaskbarlessMonitorUsesZoomAndStyleAsAuxiliaryEvidence(
        bool zoomed, long style, FullScreenDetectionState expected)
    {
        var api = new FakeApi { Frame = Secondary.Bounds, Zoomed = zoomed, Style = style };
        FullScreenDetection result = Detect(api, WidgetOnSecondary);
        Assert.Equal(expected, result.State);
        Assert.Equal("secondary", result.WidgetMonitorId);
    }

    [Fact]
    public void WorkAreaWithinToleranceOfTheFullAreaStillUsesAuxiliaryEvidence()
    {
        // 自動非表示のタスクバーが1～2pxだけ作業領域を削る場合も、作業領域との一致だけで除外しない。
        var nearlyFull = new FullScreenMonitorInfo("near", new(0, 0, 1920, 1080), new(0, 0, 1920, 1078), true);
        var maximized = new FakeApi { Monitors = [nearlyFull], Frame = nearlyFull.Bounds, Zoomed = true, Style = Caption | ThickFrame };
        Assert.Equal(FullScreenDetectionState.NotFullScreen, Detect(maximized, WidgetOnPrimary).State);
        var borderless = new FakeApi { Monitors = [nearlyFull], Frame = nearlyFull.Bounds, Zoomed = true, Style = 0 };
        Assert.Equal(FullScreenDetectionState.FullScreen, Detect(borderless, WidgetOnPrimary).State);
    }

    [Fact]
    public void StyleFailureOnTaskbarlessMaximizedCandidateIsUnknown()
    {
        var api = new FakeApi { Frame = Secondary.Bounds, Zoomed = true, StyleSucceeds = false };
        Assert.Equal(FullScreenDetectionState.Unknown, Detect(api, WidgetOnSecondary).State);
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    public void DesktopWindowsAreNotFullScreen(string className)
    {
        var api = new FakeApi { Frame = Primary.Bounds, ClassName = className };
        Assert.Equal(FullScreenDetectionState.NotFullScreen, Detect(api, WidgetOnPrimary).State);
    }

    [Fact]
    public void MinimizedAndCloakedWindowsAreNotFullScreen()
    {
        Assert.Equal(FullScreenDetectionState.NotFullScreen,
            Detect(new FakeApi { Frame = Primary.Bounds, Iconic = true }, WidgetOnPrimary).State);
        Assert.Equal(FullScreenDetectionState.NotFullScreen,
            Detect(new FakeApi { Frame = Primary.Bounds, Cloaked = true }, WidgetOnPrimary).State);
    }

    [Fact]
    public void ApiFailuresAndMissingForegroundAreUnknown()
    {
        Assert.Equal(FullScreenDetectionState.Unknown, Detect(new FakeApi { Foreground = 0 }, WidgetOnPrimary).State);
        Assert.Equal(FullScreenDetectionState.Unknown, Detect(new FakeApi { MonitorsSucceed = false }, WidgetOnPrimary).State);
        Assert.Equal(FullScreenDetectionState.Unknown, Detect(new FakeApi { ProcessSucceeds = false }, WidgetOnPrimary).State);
        Assert.Equal(FullScreenDetectionState.Unknown, Detect(new FakeApi { ClassSucceeds = false }, WidgetOnPrimary).State);
        Assert.Equal(FullScreenDetectionState.Unknown, Detect(new FakeApi { FrameSucceeds = false }, WidgetOnPrimary).State);
        Assert.Equal(FullScreenDetectionState.Unknown, Detect(new FakeApi { CloakSucceeds = false }, WidgetOnPrimary).State);
    }

    [Theory]
    [InlineData("Shell_TrayWnd", AppPid + 1)]
    [InlineData("NotifyIconOverflowWindow", AppPid + 1)]
    [InlineData("AvaloniaWindow", OwnPid)]
    public void TransientForegroundRechecksTheCurrentSession(string className, uint foregroundPid)
    {
        var session = new FullScreenSessionKey(AppWindow, AppPid, "primary");
        var api = new FakeApi
        {
            Foreground = 0x99,
            ClassName = className,
            Frame = Primary.Bounds,
        };
        api.ProcessIds[0x99] = foregroundPid;
        FullScreenDetection kept = Detect(api, WidgetOnPrimary, session: session);
        Assert.Equal(FullScreenDetectionState.FullScreen, kept.State);
        Assert.Equal(session, kept.Session);
        Assert.True(kept.TransientForeground);

        // 直前の対象が全画面を解除していれば、セッションを終了させる。
        api.Frame = Primary.WorkArea;
        api.Zoomed = true;
        FullScreenDetection ended = Detect(api, WidgetOnPrimary, session: session);
        Assert.Equal(FullScreenDetectionState.NotFullScreen, ended.State);
        Assert.True(ended.TransientForeground);

        // セッションがなければ自プロセスやタスクバーは全画面ではない。
        Assert.Equal(FullScreenDetectionState.NotFullScreen, Detect(api, WidgetOnPrimary).State);
    }

    [Fact]
    public void TransientRecheckWithLiveHandleAndMissingPidIsUnknown()
    {
        var session = new FullScreenSessionKey(AppWindow, AppPid, "primary");
        var api = new FakeApi { Foreground = 0x99, ClassName = "Shell_TrayWnd", Frame = Primary.Bounds };
        api.ProcessIds[0x99] = 4;
        api.ProcessIds.Remove(AppWindow);
        var result = Detect(api, WidgetOnPrimary, session: session);
        Assert.Equal(FullScreenDetectionState.Unknown, result.State);
        Assert.True(result.TransientForeground);
    }

    [Fact]
    public void TransientRecheckRejectsVanishedOrReusedTargetHandles()
    {
        var session = new FullScreenSessionKey(AppWindow, AppPid, "primary");
        var api = new FakeApi { Foreground = 0x99, ClassName = "Shell_TrayWnd", Frame = Primary.Bounds };
        api.ProcessIds[0x99] = 4;
        api.ProcessIds[AppWindow] = AppPid + 7;
        Assert.Equal(FullScreenDetectionState.NotFullScreen, Detect(api, WidgetOnPrimary, session: session).State);
        api.ProcessIds[AppWindow] = AppPid;
        api.Alive = false;
        Assert.Equal(FullScreenDetectionState.NotFullScreen, Detect(api, WidgetOnPrimary, session: session).State);
        // 別の画面のセッションは再確認しない。
        api.Alive = true;
        Assert.Equal(FullScreenDetectionState.NotFullScreen,
            Detect(api, WidgetOnPrimary, session: session with { MonitorId = "secondary" }).State);
    }

    [Fact]
    public void MonitorSelectionPrefersLargestOverlapThenPreviousThenPrimaryThenId()
    {
        FullScreenMonitorInfo[] monitors = [Secondary, Primary];
        // 重複面積最大。
        Assert.Equal("secondary", WindowsFullScreenDetector.SelectMonitor(monitors, WidgetOnSecondary, "primary").Id);
        // 画面境界をまたいで同面積なら前回の画面、次に主画面。
        var straddling = new PhysicalPixelRect(-100, 0, 100, 100);
        Assert.Equal("secondary", WindowsFullScreenDetector.SelectMonitor(monitors, straddling, "secondary").Id);
        Assert.Equal("primary", WindowsFullScreenDetector.SelectMonitor(monitors, straddling, null).Id);
        // 主画面がなければ安定した画面ID順。
        FullScreenMonitorInfo[] noPrimary = [Primary with { Id = "b", IsPrimary = false }, Secondary with { Id = "a" }];
        Assert.Equal("a", WindowsFullScreenDetector.SelectMonitor(noPrimary, straddling, null).Id);
        // 非表示中で配置が空でも選択できる。
        Assert.Equal("primary", WindowsFullScreenDetector.SelectMonitor(monitors, default, null).Id);
    }

    [Fact]
    public void LayerRepairDoesNotShowAWidgetHiddenForFullScreen()
    {
        // 全画面中に隠した本体を層の修復が再表示しないこと（SWP_SHOWWINDOWを使わない）。
        const uint swpShowWindow = 0x0040;
        Assert.Equal(0u, TopmostWindowController.RecoveryFlags & swpShowWindow);
    }

    private static FullScreenDetection Detect(FakeApi api, PhysicalPixelRect widget,
        string? previous = null, FullScreenSessionKey? session = null) =>
        new WindowsFullScreenDetector(api, OwnPid).Detect(new(widget, previous, session));

    private sealed class FakeApi : IFullScreenWindowApi
    {
        public List<FullScreenMonitorInfo> Monitors { get; set; } = [Primary, Secondary];
        public bool MonitorsSucceed { get; set; } = true;
        public nint Foreground { get; set; } = AppWindow;
        public Dictionary<nint, uint> ProcessIds { get; } = new() { [AppWindow] = AppPid };
        public bool ProcessSucceeds { get; set; } = true;
        public string ClassName { get; set; } = "AppWindowClass";
        public bool ClassSucceeds { get; set; } = true;
        public bool Alive { get; set; } = true;
        public bool Iconic { get; set; }
        public bool Zoomed { get; set; }
        public bool Cloaked { get; set; }
        public bool CloakSucceeds { get; set; } = true;
        public PhysicalPixelRect Frame { get; set; }
        public bool FrameSucceeds { get; set; } = true;
        public long Style { get; set; } = Caption | ThickFrame;
        public bool StyleSucceeds { get; set; } = true;

        public bool TryGetMonitors(ICollection<FullScreenMonitorInfo> monitors)
        {
            if (!MonitorsSucceed) return false;
            foreach (FullScreenMonitorInfo monitor in Monitors) monitors.Add(monitor);
            return true;
        }

        public nint GetForegroundWindow() => Foreground;
        public bool IsWindow(nint window) => Alive && window != 0;
        public bool TryGetProcessId(nint window, out uint processId)
        {
            processId = ProcessIds.GetValueOrDefault(window);
            return ProcessSucceeds && processId != 0;
        }
        public bool TryGetClassName(nint window, out string className)
        {
            className = window == AppWindow ? "AppWindowClass" : ClassName;
            if (window == Foreground) className = ClassName;
            return ClassSucceeds;
        }
        public bool IsIconic(nint window) => Iconic;
        public bool IsZoomed(nint window) => Zoomed;
        public bool TryGetCloaked(nint window, out bool cloaked)
        {
            cloaked = Cloaked;
            return CloakSucceeds;
        }
        public bool TryGetFrameBounds(nint window, out PhysicalPixelRect bounds)
        {
            bounds = Frame;
            return FrameSucceeds;
        }
        public bool TryGetStyle(nint window, out long style)
        {
            style = Style;
            return StyleSucceeds;
        }
    }
}
