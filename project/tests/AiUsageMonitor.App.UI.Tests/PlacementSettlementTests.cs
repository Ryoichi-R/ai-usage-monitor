using AiUsageMonitor.App.UI.Hosting;

namespace AiUsageMonitor.App.UI.Tests;

public sealed class PlacementSettlementTests
{
    private static readonly InformationGeometry A = new(200, 100, 0, 0);
    private static readonly InformationGeometry B = new(200, 120, 0, 0);

    [Fact]
    public void SettlesWhenGeometryRepeats()
    {
        var settlement = new PlacementSettlement();
        Assert.Equal(PlacementSettleResult.Continue, settlement.Observe(A));
        Assert.Equal(PlacementSettleResult.Continue, settlement.Observe(B));
        Assert.Equal(PlacementSettleResult.Settled, settlement.Observe(B));
    }

    [Fact]
    public void AlternatingLayoutStopsAfterTheLimit()
    {
        var settlement = new PlacementSettlement();
        for (int change = 0; change < PlacementSettlement.MaxChanges; change++)
            Assert.Equal(PlacementSettleResult.Continue, settlement.Observe(change % 2 == 0 ? A : B));
        Assert.Equal(PlacementSettleResult.Unsettled, settlement.Observe(PlacementSettlement.MaxChanges % 2 == 0 ? A : B));
    }

    [Fact]
    public void ResetStartsANewRestore()
    {
        var settlement = new PlacementSettlement();
        for (int change = 0; change <= PlacementSettlement.MaxChanges; change++)
            settlement.Observe(change % 2 == 0 ? A : B);
        settlement.Reset();
        // The first observation after a reset never settles against the previous restore.
        Assert.Equal(PlacementSettleResult.Continue, settlement.Observe(A));
        Assert.Equal(PlacementSettleResult.Settled, settlement.Observe(A));
    }
}
