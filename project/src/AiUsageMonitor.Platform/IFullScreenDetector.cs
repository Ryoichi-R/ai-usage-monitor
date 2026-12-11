namespace AiUsageMonitor.Platform;

/// <summary>全画面判定の結果。API失敗や前面なしは<see cref="Unknown"/>とし、呼び出し側は直前の状態を維持する。</summary>
public enum FullScreenDetectionState
{
    NotFullScreen,
    FullScreen,
    Unknown,
}

/// <summary>物理ピクセル座標の矩形（右・下は含まない）。</summary>
public readonly record struct PhysicalPixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public bool IsEmpty => Width == 0 || Height == 0;

    public long IntersectionArea(PhysicalPixelRect other)
    {
        long width = Math.Max(0L, (long)Math.Min(Right, other.Right) - Math.Max(Left, other.Left));
        long height = Math.Max(0L, (long)Math.Min(Bottom, other.Bottom) - Math.Max(Top, other.Top));
        return width * height;
    }
}

/// <summary>
/// 全画面セッションの識別子。対象のウィンドウハンドル・プロセスID・モニターIDの組で識別し、
/// いずれかが変われば別のセッションとして扱う。
/// </summary>
public readonly record struct FullScreenSessionKey(nint WindowHandle, uint ProcessId, string MonitorId);

/// <param name="WidgetBounds">本体の物理矩形。非表示中は最後の有効な配置を渡す。</param>
/// <param name="PreviousMonitorId">前回判定で選んだ画面。重複面積が同じ画面の選択に使う。</param>
/// <param name="CurrentSession">現在の全画面セッション。トレイや自アプリが一時的に前面になった間の再確認に使う。</param>
public readonly record struct FullScreenDetectionRequest(
    PhysicalPixelRect WidgetBounds,
    string? PreviousMonitorId,
    FullScreenSessionKey? CurrentSession);

/// <param name="State">判定結果。</param>
/// <param name="Session"><see cref="FullScreenDetectionState.FullScreen"/>のときの対象。</param>
/// <param name="WidgetMonitorId">判定に使った本体の画面。取得できなければnull。</param>
/// <param name="TransientForeground">トレイ・タスクバー・自プロセスが前面で、直前の対象を再確認した結果。</param>
public readonly record struct FullScreenDetection(
    FullScreenDetectionState State,
    FullScreenSessionKey? Session,
    string? WidgetMonitorId,
    bool TransientForeground = false)
{
    public static FullScreenDetection Unknown(string? monitorId = null) =>
        new(FullScreenDetectionState.Unknown, null, monitorId);

    public static FullScreenDetection NotFullScreen(string? monitorId, bool transient = false) =>
        new(FullScreenDetectionState.NotFullScreen, null, monitorId, transient);

    public static FullScreenDetection FullScreen(FullScreenSessionKey session, bool transient = false) =>
        new(FullScreenDetectionState.FullScreen, session, session.MonitorId, transient);
}

/// <summary>ウィジェットと同じ画面の前面アプリが全画面かを判定する（現行Windows版のみ実装）。</summary>
public interface IFullScreenDetector
{
    FullScreenDetection Detect(FullScreenDetectionRequest request);
}
