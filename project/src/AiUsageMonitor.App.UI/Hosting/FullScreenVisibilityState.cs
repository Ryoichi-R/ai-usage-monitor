using AiUsageMonitor.Platform;

namespace AiUsageMonitor.App.UI.Hosting;

/// <summary>
/// 全画面自動非表示の表示状態（純粋ロジック）。利用者の表示希望、全画面による一時抑止、
/// 手動表示を許可したセッションを別々に持ち、本体の表示可否だけを返す。最小化はhostが扱う。
/// 「常に手前」とは独立しており、最前面の切替で監視や例外をリセットしない。
/// </summary>
internal sealed class FullScreenVisibilityState
{
    /// <summary>定期判定がこの回数連続で判定不能なら、一時抑止だけを解除する（約1.5秒）。</summary>
    internal const int UnknownReleaseThreshold = 3;

    public int SessionGeneration { get; private set; }

    public bool Enabled { get; private set; }

    /// <summary>利用者の表示希望。トレイの「非表示」でfalse、「表示」や2つ目の起動でtrue。</summary>
    public bool UserWantsVisible { get; private set; } = true;

    /// <summary>現在の全画面セッション。</summary>
    public FullScreenSessionKey? ActiveSession { get; private set; }

    /// <summary>抑止中に手動表示を許可したセッション。そのセッションの間だけ有効。</summary>
    public FullScreenSessionKey? ExceptedSession { get; private set; }

    public int ConsecutiveUnknown { get; private set; }

    /// <summary>最後に判定で選ばれた本体の画面。重複面積が同じ画面の選択に使う。</summary>
    public string? LastMonitorId { get; private set; }

    public bool Suppressed => Enabled && ActiveSession is { } session && ExceptedSession != session;

    public bool ShouldBeVisible => UserWantsVisible && !Suppressed;

    /// <summary>
    /// 自動非表示の有効・無効を切り替える。無効化では監視と例外を終了し一時抑止だけを解除する。
    /// 再度有効化しても以前の例外は復元しない。手動の非表示は保持する。
    /// </summary>
    public bool SetEnabled(bool enabled)
    {
        if (Enabled == enabled) return false;
        Enabled = enabled;
        ClearSession();
        return true;
    }

    /// <param name="periodic">定期判定ならtrue。臨時判定の判定不能は連続回数に加算しない。</param>
    public void Observe(FullScreenDetection detection, bool periodic)
    {
        if (detection.WidgetMonitorId is { } monitorId) LastMonitorId = monitorId;
        if (!Enabled) return;
        switch (detection.State)
        {
            case FullScreenDetectionState.Unknown:
                if (!periodic) return;
                ConsecutiveUnknown++;
                if (ConsecutiveUnknown >= UnknownReleaseThreshold) ClearSession();
                return;
            case FullScreenDetectionState.NotFullScreen:
                // 通常アプリへの切替・全画面解除・対象の消失。待たずに復帰し、例外も失効する。
                ClearSession();
                return;
            case FullScreenDetectionState.FullScreen:
                ConsecutiveUnknown = 0;
                if (detection.Session != ActiveSession)
                {
                    // 別の全画面への直接切替や、解除後に同じウィンドウが再び全画面になった場合は新規セッション。
                    SessionGeneration++;
                    ActiveSession = detection.Session;
                    ExceptedSession = null;
                }
                return;
        }
    }

    /// <summary>トレイの「表示」または2つ目の起動。抑止中なら現在の全画面だけ表示を許可する。</summary>
    public void RequestShow(bool allowCurrentSession = true)
    {
        UserWantsVisible = true;
        if (allowCurrentSession && Enabled && ActiveSession is { } session) ExceptedSession = session;
    }

    /// <summary>トレイの「非表示」。例外を破棄し、全画面終了後も隠したままにする。</summary>
    public void RequestHide()
    {
        UserWantsVisible = false;
        ExceptedSession = null;
    }

    private void ClearSession()
    {
        ActiveSession = null;
        ExceptedSession = null;
        ConsecutiveUnknown = 0;
    }
}
