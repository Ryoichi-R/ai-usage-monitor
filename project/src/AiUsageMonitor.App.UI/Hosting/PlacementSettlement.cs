namespace AiUsageMonitor.App.UI.Hosting;

internal enum PlacementSettleResult { Continue, Settled, Unsettled }

/// <summary>
/// 保存した配置を再適用し続ける期間の終了判定（純粋ロジック）。SizeToContentとスクロール案内は
/// 互いのレイアウトを無効化しうるため、同じジオメトリが2回続いたときに確定する。値が往復し続ける
/// レイアウトでは確定しないので、変化の回数に上限を設け、保存位置の再適用を無限に繰り返さない。
/// </summary>
internal sealed class PlacementSettlement
{
    /// <summary>通常は2〜3回の変化で確定する。これを超えて変化し続ける場合は打ち切る。</summary>
    internal const int MaxChanges = 12;

    private InformationGeometry? _last;
    private int _changes;

    public void Reset()
    {
        _last = null;
        _changes = 0;
    }

    public PlacementSettleResult Observe(InformationGeometry geometry)
    {
        if (_last == geometry) return PlacementSettleResult.Settled;
        _last = geometry;
        return ++_changes > MaxChanges ? PlacementSettleResult.Unsettled : PlacementSettleResult.Continue;
    }
}
