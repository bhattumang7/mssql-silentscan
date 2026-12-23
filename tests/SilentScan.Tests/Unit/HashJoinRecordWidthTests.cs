using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class HashJoinRecordWidthTests
{
    [Theory]
    [InlineData(JoinKind.LeftOuter, 1, true, 0.32164699)]
    [InlineData(JoinKind.LeftOuter, 2, true, 0.35928461)]
    [InlineData(JoinKind.RightOuter, 2, false, 0.359052)]
    [InlineData(JoinKind.RightOuter, 3, false, 0.39665201)]
    public void BuildRecordColumnsStepTheBuildCpu(JoinKind kind, int buildColumns, bool buildKeysDistinct, double serverCpu)
    {
        var columns = Enumerable.Repeat(new RecordColumn(4, false, false), buildColumns).ToList();

        var cost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(new OperatorCost(0.0, 0.0, 0.0), 20000.0, 15),
            new JoinChildInput(new OperatorCost(0.0, 0.0, 0.0), 20000.0, 15),
            22000.0,
            CostModelContext.Serial(160),
            new HashJoinOptions(Kind: kind, BuildKeysDistinct: buildKeysDistinct, BuildRecordWidth: HashRecordWidth.Compute(columns)));

        Assert.Equal(serverCpu, cost.CpuCost, 7);
    }

    [Theory]
    [InlineData(new[] { 0, 1 }, 1)]
    [InlineData(new[] { 2 }, 0)]
    [InlineData(new[] { 0, 2 }, 0)]
    public void OnlyTheSideTheMergeProbesCarriesTheProbeColumn(int[] output, int expected)
    {
        var sides = new MergeProbeSides(
            ColRefSet.From([new ColRefId(0), new ColRefId(1)]),
            ColRefSet.From([new ColRefId(2)]),
            ProbesTarget: true,
            ProbesSource: false);

        Assert.Equal(expected, sides.ProbeColumns(ColRefSet.From(output.Select(static id => new ColRefId(id)))));
    }
}
