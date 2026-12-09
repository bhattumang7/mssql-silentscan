using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Tests.Unit;

public sealed class OperatorCostModelUnitTests
{
    [Fact]
    public void RangeSeekAndScan_MatchExactIoAndCpuConstants()
    {
        var serial = CostModelContext.Serial();

        var singleSeek = OperatorCostModel.CostRangeScanOrSeek(1.0, 5000.0, 100.0, isSeek: true, serial);
        Assert.Equal(0.003125, singleSeek.IoCost, 8);
        Assert.Equal(0.0001581, singleSeek.CpuCost, 8);
        Assert.Equal(0.0032831, singleSeek.SubtreeCost, 8);

        var scan100 = OperatorCostModel.CostRangeScanOrSeek(5000.0, 5000.0, 100.0, isSeek: false, serial);
        var expectedIo = 0.003125 + 99.0 / 1350.0;
        var expectedCpu = 0.000157 + 5000.0 * 0.0000011;
        Assert.Equal(expectedIo, scan100.IoCost, 8);
        Assert.Equal(expectedCpu, scan100.CpuCost, 8);
    }

    [Fact]
    public void DopScaling_DividesCpuOnlyNotIo()
    {
        var serial = CostModelContext.Serial();
        var dop4 = serial with { EffectiveDop = 4 };

        var scan1 = OperatorCostModel.CostRangeScanOrSeek(10000.0, 10000.0, 200.0, isSeek: false, serial);
        var scan4 = OperatorCostModel.CostRangeScanOrSeek(10000.0, 10000.0, 200.0, isSeek: false, dop4);

        Assert.Equal(scan1.IoCost, scan4.IoCost, 8);
        Assert.Equal(scan1.CpuCost / 4.0, scan4.CpuCost, 8);
    }

    [Fact]
    public void SortAndHashSpills_TriggerHugeIoPenaltyWhenUnderEstimatedGrantOverflows()
    {
        var serial = CostModelContext.Serial();

        var smallGrant = MemoryGrantCalculator.EstimateSortGrant(1.0, 150);
        var inMemSort = OperatorCostModel.CostSort(OperatorCost.Zero, 50000.0, 150, serial);
        var spilledSort = OperatorCostModel.CostSort(
            OperatorCost.Zero, 50000.0, 150, serial, new SortOptions(MemoryGrantOverrideKb: smallGrant.DesiredKb));

        Assert.Equal(CostConstants.SortIoPerPage, inMemSort.IoCost, 8);
        Assert.True(spilledSort.SpillIoCost > 10.0);
        Assert.True(spilledSort.SubtreeCost > inMemSort.SubtreeCost * 5.0);

        var smallHashGrant = MemoryGrantCalculator.EstimateHashGrant(1.0, 150);
        var inMemHash = OperatorCostModel.CostHashJoin(
            new JoinChildInput(OperatorCost.Zero, 50000.0, 150),
            new JoinChildInput(OperatorCost.Zero, 50000.0, 150),
            50000.0,
            serial);
        var spilledHash = OperatorCostModel.CostHashJoin(
            new JoinChildInput(OperatorCost.Zero, 50000.0, 150),
            new JoinChildInput(OperatorCost.Zero, 50000.0, 150),
            50000.0,
            serial,
            new HashJoinOptions(MemoryGrantOverrideKb: smallHashGrant.DesiredKb));

        Assert.Equal(0.0, inMemHash.SpillIoCost, 8);
        Assert.True(spilledHash.SpillIoCost > 10.0);
        Assert.True(spilledHash.SubtreeCost > inMemHash.SubtreeCost * 3.0);
    }

    [Fact]
    public void MergeJoinAndExchange_ProduceExpectedStartupAndWorktableCosts()
    {
        var serial = CostModelContext.Serial();
        var oneToMany = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero, 100.0, 100),
            new JoinChildInput(OperatorCost.Zero, 5000.0, 100),
            5000.0,
            serial);
        var manyToMany = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero, 100.0, 100),
            new JoinChildInput(OperatorCost.Zero, 5000.0, 100),
            10000.0,
            serial,
            new MergeJoinOptions(IsManyToMany: true, DistinctGroups: 100.0));

        Assert.Equal(0.0, oneToMany.IoCost, 8);
        Assert.True(manyToMany.IoCost > 0.0);
        Assert.True(manyToMany.CpuCost > oneToMany.CpuCost);

        var exchange = OperatorCostModel.CostExchange(OperatorCost.Zero, 1000.0, 64, 4, 4);
        Assert.Equal(0.0, exchange.IoCost, 8);
        Assert.True(exchange.CpuCost > CostConstants.ExchangeStartupCpu);
    }
}
