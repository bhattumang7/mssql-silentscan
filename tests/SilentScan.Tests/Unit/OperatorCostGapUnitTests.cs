using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Tests.Unit;

public sealed class OperatorCostGapUnitTests
{
    [Fact]
    public void Sort_OfOneRow_HasNoCompareWork()
    {
        var cost = OperatorCostModel.CostSort(OperatorCost.Zero, 1.0, 100, CostModelContext.Serial());

        Assert.Equal(CostConstants.SortIoPerPage, cost.IoCost, 12);
        Assert.Equal(0.0001001, cost.CpuCost, 12);
    }

    [Fact]
    public void Sort_OfTwoRows_ComparesTwice()
    {
        var cost = OperatorCostModel.CostSort(OperatorCost.Zero, 2.0, 100, CostModelContext.Serial());

        Assert.Equal(0.00010322, cost.CpuCost, 12);
    }

    [Fact]
    public void StreamAggregate_OutputsNoMoreGroupsThanInputRows()
    {
        var cost = OperatorCostModel.CostStreamAggregate(OperatorCost.Zero, 10.0, 50.0, false, CostModelContext.Serial());

        Assert.Equal(0.00001, cost.CpuCost, 12);
    }

    [Fact]
    public void HashJoin_AddsThePredicateNodesOnce()
    {
        var serial = CostModelContext.Serial();
        var build = new JoinChildInput(OperatorCost.Zero, 1000.0, 11);
        var probe = new JoinChildInput(OperatorCost.Zero, 2000.0, 11);

        var bare = OperatorCostModel.CostHashJoin(build, probe, 1000.0, serial);
        var predicated = OperatorCostModel.CostHashJoin(build, probe, 1000.0, serial, new HashJoinOptions(PredicateUnits: 3.0));

        Assert.Equal(0.000003, predicated.SubtreeCost - bare.SubtreeCost, 12);
        Assert.Equal(bare.CpuCost, predicated.CpuCost, 12);
    }

    [Fact]
    public void BatchHashJoin_WritesNoSpillIo()
    {
        var serial = CostModelContext.Serial();
        var cost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(OperatorCost.Zero, 1_000_000.0, 100),
            new JoinChildInput(OperatorCost.Zero, 1_000_000.0, 100),
            1_000_000.0,
            serial,
            new HashJoinOptions(BatchMode: true, MemoryGrantOverrideKb: 1024.0));

        Assert.Equal(0.0, cost.SpillIoCost);
        Assert.Equal(0.0, cost.IoCost);
    }

    [Theory]
    [InlineData(null, 50.0)]
    [InlineData(3.0, 0.0)]
    [InlineData(20.0, 50.0)]
    public void LoopJoin_UnboundOuterWithFewerInnerKeysThanExecutions_HasNoInnerRowGoal(double? innerKeyDistinct, double expected)
    {
        var info = LoopJoinCostModel.CalcCachedInfo(
            10.0,
            1000.0,
            JoinKind.Inner,
            1000.0,
            true,
            rowGoal: 5.0,
            context: new LoopJoinContext { Executions = 10.0 },
            outerHasUnboundParameters: true,
            innerKeyDistinct: innerKeyDistinct)!;

        Assert.Equal(expected, info.InnerRowGoal, 9);
    }
}
