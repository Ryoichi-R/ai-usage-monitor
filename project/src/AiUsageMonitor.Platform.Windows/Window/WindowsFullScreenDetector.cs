namespace AiUsageMonitor.Platform.Windows.Window;

/// <summary>全画面判定に使う画面。IDは固有ID（device interface path）、取得できなければGDI device名。</summary>
internal readonly record struct FullScreenMonitorInfo(
    string Id,
    PhysicalPixelRect Bounds,
    PhysicalPixelRect WorkArea,
    bool IsPrimary);

/// <summary>判定に使うuser32／dwmapiの境界。テストでは矩形・状態・クラス名・プロセスID・cloakedを差し替える。</summary>
internal interface IFullScreenWindowApi
{
    bool TryGetMonitors(ICollection<FullScreenMonitorInfo> monitors);

    nint GetForegroundWindow();

    bool IsWindow(nint window);

    bool TryGetProcessId(nint window, out uint processId);

    bool TryGetClassName(nint window, out string className);

    bool IsIconic(nint window);

    bool IsZoomed(nint window);

    bool TryGetCloaked(nint window, out bool cloaked);

    /// <summary>DWMWA_EXTENDED_FRAME_BOUNDS（影を除く可視枠、物理座標）。</summary>
    bool TryGetFrameBounds(nint window, out PhysicalPixelRect bounds);

    bool TryGetStyle(nint window, out long style);
}

/// <summary>
/// ウィジェットと同じ画面の前面ウィンドウが全画面かを判定する。
/// 前面ウィンドウの可視枠と対象画面の全領域を同じ物理座標で比較し、作業領域だけを覆う最大化、
/// 自プロセス、デスクトップ、タスクバー、最小化、cloakedウィンドウを除外する。
/// </summary>
public sealed class WindowsFullScreenDetector : IFullScreenDetector
{
    /// <summary>可視枠と画面全領域の各辺の許容差（物理px）。実機検証前の初期値。</summary>
    internal const int EdgeTolerancePixels = 2;

    internal const long WsCaption = 0x00C00000;
    internal const long WsThickFrame = 0x00040000;

    // トレイ操作中に一時的に前面になるシェルのウィンドウ。直前の対象を再確認する。
    private static readonly HashSet<string> TransientShellClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
    };

    private static readonly HashSet<string> DesktopClasses = new(StringComparer.Ordinal)
    {
        "Progman",
        "WorkerW",
    };

    private readonly IFullScreenWindowApi _api;
    private readonly uint _ownProcessId;

    public WindowsFullScreenDetector()
        : this(NativeFullScreenWindowApi.Instance, (uint)Environment.ProcessId)
    {
    }

    internal WindowsFullScreenDetector(IFullScreenWindowApi api, uint ownProcessId)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _ownProcessId = ownProcessId;
    }

    public FullScreenDetection Detect(FullScreenDetectionRequest request)
    {
        var monitors = new List<FullScreenMonitorInfo>();
        if (!_api.TryGetMonitors(monitors) || monitors.Count == 0) return FullScreenDetection.Unknown();
        FullScreenMonitorInfo monitor = SelectMonitor(monitors, request.WidgetBounds, request.PreviousMonitorId);

        nint foreground = _api.GetForegroundWindow();
        if (foreground == 0 ||
            !_api.TryGetProcessId(foreground, out uint processId) || processId == 0 ||
            !_api.TryGetClassName(foreground, out string className))
        {
            return FullScreenDetection.Unknown(monitor.Id);
        }

        if (processId == _ownProcessId || TransientShellClasses.Contains(className))
            return RecheckCurrentSession(request.CurrentSession, monitor);
        if (DesktopClasses.Contains(className)) return FullScreenDetection.NotFullScreen(monitor.Id);

        return Evaluate(foreground, monitor) switch
        {
            FullScreenDetectionState.FullScreen =>
                FullScreenDetection.FullScreen(new FullScreenSessionKey(foreground, processId, monitor.Id)),
            FullScreenDetectionState.NotFullScreen => FullScreenDetection.NotFullScreen(monitor.Id),
            _ => FullScreenDetection.Unknown(monitor.Id),
        };
    }

    /// <summary>
    /// 本体の物理矩形との重複面積が最大の画面を選ぶ。同面積なら前回の画面、次に主画面、最後に画面ID順。
    /// </summary>
    internal static FullScreenMonitorInfo SelectMonitor(
        IReadOnlyList<FullScreenMonitorInfo> monitors,
        PhysicalPixelRect widgetBounds,
        string? previousMonitorId)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (monitors.Count == 0) throw new ArgumentException("At least one monitor is required.", nameof(monitors));
        return monitors
            .OrderByDescending(monitor => monitor.Bounds.IntersectionArea(widgetBounds))
            .ThenByDescending(monitor => previousMonitorId is not null &&
                string.Equals(monitor.Id, previousMonitorId, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(monitor => monitor.IsPrimary)
            .ThenBy(monitor => monitor.Id, StringComparer.Ordinal)
            .First();
    }

    /// <summary>各辺の差の絶対値がすべて許容差以内か。</summary>
    internal static bool EdgesMatch(PhysicalPixelRect a, PhysicalPixelRect b) =>
        Math.Abs((long)a.Left - b.Left) <= EdgeTolerancePixels &&
        Math.Abs((long)a.Top - b.Top) <= EdgeTolerancePixels &&
        Math.Abs((long)a.Right - b.Right) <= EdgeTolerancePixels &&
        Math.Abs((long)a.Bottom - b.Bottom) <= EdgeTolerancePixels;

    // トレイや自アプリが一時的に前面になった間は、直前の対象が同じ画面で全画面を維持しているかを確かめる。
    private FullScreenDetection RecheckCurrentSession(FullScreenSessionKey? current, FullScreenMonitorInfo monitor)
    {
        if (current is not { } session ||
            !string.Equals(session.MonitorId, monitor.Id, StringComparison.OrdinalIgnoreCase))
        {
            return FullScreenDetection.NotFullScreen(monitor.Id, transient: true);
        }
        if (!_api.IsWindow(session.WindowHandle))
            return FullScreenDetection.NotFullScreen(monitor.Id, transient: true);
        if (!_api.TryGetProcessId(session.WindowHandle, out uint processId) || processId == 0)
            return FullScreenDetection.Unknown(monitor.Id) with { TransientForeground = true };
        if (processId != session.ProcessId)
        {
            return FullScreenDetection.NotFullScreen(monitor.Id, transient: true);
        }
        return Evaluate(session.WindowHandle, monitor) switch
        {
            FullScreenDetectionState.FullScreen => FullScreenDetection.FullScreen(session, transient: true),
            FullScreenDetectionState.NotFullScreen => FullScreenDetection.NotFullScreen(monitor.Id, transient: true),
            _ => FullScreenDetection.Unknown(monitor.Id) with { TransientForeground = true },
        };
    }

    private FullScreenDetectionState Evaluate(nint window, FullScreenMonitorInfo monitor)
    {
        if (!_api.IsWindow(window) || _api.IsIconic(window)) return FullScreenDetectionState.NotFullScreen;
        if (!_api.TryGetCloaked(window, out bool cloaked)) return FullScreenDetectionState.Unknown;
        if (cloaked) return FullScreenDetectionState.NotFullScreen;
        if (!_api.TryGetFrameBounds(window, out PhysicalPixelRect frame)) return FullScreenDetectionState.Unknown;
        // 全領域に一致しないもの（作業領域だけを覆う最大化、別画面、画面を包含するだけの巨大ウィンドウ）は除外する。
        if (!EdgesMatch(frame, monitor.Bounds)) return FullScreenDetectionState.NotFullScreen;
        // 作業領域が全領域より狭い画面では、通常の最大化は全領域に届かないため矩形だけで全画面と判断できる。
        if (!EdgesMatch(monitor.Bounds, monitor.WorkArea)) return FullScreenDetectionState.FullScreen;

        // タスクバーのない副画面・自動非表示の画面では、最大化状態とウィンドウスタイルで推定する。
        // 非最大化、または枠（WS_CAPTION・WS_THICKFRAME）が両方ない最大化は全画面とみなす。
        if (!_api.IsZoomed(window)) return FullScreenDetectionState.FullScreen;
        if (!_api.TryGetStyle(window, out long style)) return FullScreenDetectionState.Unknown;
        bool hasCaption = (style & WsCaption) == WsCaption;
        bool hasThickFrame = (style & WsThickFrame) != 0;
        return hasCaption || hasThickFrame
            ? FullScreenDetectionState.NotFullScreen
            : FullScreenDetectionState.FullScreen;
    }
}
