using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Rules;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class HashJoinRowGoalTests
{
    private static OperatorCost Build() => new(0.0, 1.0, 1.0);

    private static OperatorCost Probe() => new(
        0.0,
        2.0,
        2.0,
        Lines: OptCostLines.FromTotals(0.5, 2.0, 0.5, 2.0, 0.5, 2.0, 10000.0, CpuIo.Zero));

    private static OperatorCost Join(HashJoinRowGoal? rowGoal) => OperatorCostModel.CostHashJoin(
        new JoinChildInput(Build(), 1000.0, 16),
        new JoinChildInput(Probe(), 10000.0, 16),
        10000.0,
        CostModelContext.Serial(170),
        new HashJoinOptions(BuildRecordWidth: 19.0, ProbeRecordWidth: 19.0, RowGoal: rowGoal));

    [Theory]
    [InlineData(1.0, 1.527505341)]
    [InlineData(101.0, 1.543040941)]
    [InlineData(10000.0, 3.08091)]
    public void SubtreeUnderARowGoalRunsFromTheFirstRowLineToTheLastRowLine(double goal, double expected)
    {
        var cost = Join(EngineAccessHelper.ResolveHashJoinRowGoal(JoinKind.Inner, 10000.0, 10000.0, goal));

        Assert.Equal(expected, cost.SubtreeCost, 8);
        Assert.Equal(1.527505341, cost.Lines!.InitialAtGoal(1.0), 8);
        Assert.Equal(3.08091, cost.Lines.InitialAtGoal(0.0), 8);
    }

    [Fact]
    public void WithoutARowGoalTheCostHasNoLines()
    {
        var cost = Join(null);

        Assert.Null(cost.Lines);
        Assert.Equal(3.08091, cost.SubtreeCost, 8);
    }

    [Theory]
    [InlineData(JoinKind.Inner, 10.0, 1000.0)]
    [InlineData(JoinKind.LeftSemi, 0.0, 1000.0)]
    [InlineData(JoinKind.LeftAntiSemi, 0.0, 1000.0)]
    public void ProbeRowsForTheFirstRowFollowTheJoinType(JoinKind kind, double rowsPerOutput, double needed)
    {
        var goal = EngineAccessHelper.ResolveHashJoinRowGoal(kind, 10000.0, 1000.0, 5.0);

        Assert.Equal(rowsPerOutput, goal.RowsPerOutput, 9);
        Assert.Equal(needed, goal.NeededCard, 9);
    }
}
