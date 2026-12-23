using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class LoopJoinChildContextTests
{
    private static readonly CorrelatedRewindsAndRebinds ThreeKeys = new(2.0, 2.0 / 3.0, 0.0, 0.0);

    private static LoopJoinCachedInfo Apply(LoopJoinContext parent, double outerRows = 3.0) =>
        LoopJoinCostModel.CalcCachedInfo(outerRows, 1.0, JoinKind.Inner, outerRows, false, ThreeKeys, 0.0, parent, 3.0)!;

    [Theory]
    [InlineData(9.0, 0.0, 9.0)]
    [InlineData(4.0, 5.0, 9.0)]
    public void OuterChildWithoutParametersTurnsRebindsIntoRewinds(double rewinds, double rebinds, double expected)
    {
        var parent = new LoopJoinContext { GoalRewinds = rewinds, GoalRebinds = rebinds, Executions = 7.0, ExecutionRows = 8.0, Ordered = true };

        var child = LoopJoinChildContext.Outer(parent, Apply(parent));

        Assert.Equal(expected, child.GoalRewinds);
        Assert.Equal(0.0, child.GoalRebinds);
        Assert.Equal(0.0, child.Executions);
        Assert.Equal(8.0, child.ExecutionRows);
        Assert.False(child.Ordered);
    }

    [Fact]
    public void InnerChildOfAnUncorrelatedLoopJoinIsRewoundAndKeepsParentExecutions()
    {
        var parent = new LoopJoinContext();
        var info = LoopJoinCostModel.CalcCachedInfo(10.0, 3.0, JoinKind.Inner, 30.0, false)!;

        var child = LoopJoinChildContext.Inner(parent, info, isApply: false);

        Assert.Equal(9.0, child.GoalRewinds);
        Assert.Equal(0.0, child.GoalRebinds);
        Assert.Equal(0.0, child.Executions);
        Assert.Equal(0.0, child.ExecutionRows);
    }

    [Fact]
    public void InnerChildOfARepeatedCorrelatedJoinIsReboundForEveryExecution()
    {
        var parent = new LoopJoinContext { GoalRewinds = 9.0 };

        var child = LoopJoinChildContext.Inner(parent, Apply(parent), isApply: true);

        Assert.Equal(0.0, child.GoalRewinds);
        Assert.Equal(29.0, child.GoalRebinds);
        Assert.Equal(3.0, child.Executions);
        Assert.Equal(3.0, child.ExecutionRows);
    }

    [Theory]
    [InlineData(0.0, 5.0, 3.0, 3.0, 15.0)]
    [InlineData(4.0, 5.0, 3.0, 12.0, 15.0)]
    [InlineData(10.0, 2.0, 3.0, 6.0, 6.0)]
    [InlineData(0.0, 5.0, 1.0, 1.0, 5.0)]
    public void ApplyInnerExecutionsFollowTheOuterCardAndAreCapped(double parentExecutions, double parentRows, double outerRows, double executions, double rows)
    {
        var parent = new LoopJoinContext { Executions = parentExecutions, ExecutionRows = parentRows };

        var child = LoopJoinChildContext.Inner(parent, Apply(parent, outerRows), isApply: true);

        Assert.Equal(executions, child.Executions);
        Assert.Equal(rows, child.ExecutionRows);
    }

    [Fact]
    public void SpoolChildIsExecutedOnceAndInheritsExecutions()
    {
        var parent = new LoopJoinContext { GoalRewinds = 9.0, GoalRebinds = 2.0, Executions = 3.0, ExecutionRows = 4.0, Ordered = true };

        var child = LoopJoinChildContext.Spool(parent);

        Assert.Equal(new LoopJoinContext { Executions = 3.0, ExecutionRows = 4.0, Ordered = true }, child);
    }

    [Theory]
    [InlineData(false, 9.0, 0.0)]
    [InlineData(true, 4.0, 5.0)]
    public void OnlyAChildWithParametersKeepsItsRebinds(bool unbound, double rewinds, double rebinds)
    {
        var parent = new LoopJoinContext { GoalRewinds = 4.0, GoalRebinds = 5.0, Executions = 2.0, ExecutionRows = 3.0, Ordered = true };

        var child = LoopJoinChildContext.Rebind(parent, unbound);

        Assert.Equal(new LoopJoinContext { GoalRewinds = rewinds, GoalRebinds = rebinds, Executions = 2.0, ExecutionRows = 3.0, Ordered = true }, child);
    }

    [Fact]
    public void RebindOfNoContextStaysNoContext()
    {
        Assert.Null(LoopJoinChildContext.Rebind(null, false));
        Assert.Null(LoopJoinChildContext.Rebind(new LoopJoinContext(), false));
    }

    private static readonly OperatorCost RepeatableChild = new(
        0.0,
        0.0,
        1.0,
        Lines: OptCostLines.FromTotals(0.5, 1.0, 0.1, 0.2, 0.3, 0.4, 100.0, CpuIo.Zero));

    private static readonly CostModelContext SerialContext = new(EffectiveDop: 1, CostThresholdForParallelism: 5, AvailableMemoryBytes: 256.0 * 1024.0 * 1024.0, CompatibilityLevel: 160);

    [Theory]
    [InlineData(false, 0.2)]
    [InlineData(true, 0.4)]
    public void RepeatedSortRereadsItsRunsWithoutTheRowCopy(bool unbound, double childRebind)
    {
        var sort = OperatorCostModel.CostSort(RepeatableChild, 100.0, 64, SerialContext, new SortOptions(ChildHasUnboundParameters: unbound));

        var reread = sort.CpuCost - 64e-9 + sort.IoCost;
        Assert.Equal(sort.CpuCost + sort.IoCost + 1.0, sort.Lines!.InitialAtGoal(0.0), precision: 12);
        Assert.Equal(reread + 0.2, sort.Lines.RewindAtGoal(0.0), precision: 12);
        Assert.Equal(reread + childRebind, sort.Lines.RebindAtGoal(0.0), precision: 12);
    }

    [Fact]
    public void RepeatedStreamAggregateRewindsItsChildOneGroupAtATimeForTheFirstRow()
    {
        var child = RepeatableChild.Lines!;

        var lines = OperatorCostModel.CostStreamAggregate(RepeatableChild, 100.0, 10.0, false, SerialContext).Lines!;

        Assert.Equal(child.Rewind(10.0) - child.Initial(10.0), lines.Rewind(1.0) - lines.Initial(1.0), precision: 12);
        Assert.Equal(0.2 - 1.0, lines.RewindAtGoal(0.0) - lines.InitialAtGoal(0.0), precision: 12);
        Assert.Equal(lines.RewindAtGoal(0.0), lines.RebindAtGoal(0.0), precision: 12);
    }

    [Theory]
    [InlineData(false, 0.2)]
    [InlineData(true, 0.4)]
    public void RepeatedHashAggregateReadsItsChildAgain(bool unbound, double childLast)
    {
        var options = new HashAggregateOptions(ChildHasUnboundParameters: unbound);

        var lines = OperatorCostModel.CostHashAggregate(RepeatableChild, 100.0, 10.0, SerialContext, options).Lines!;

        Assert.Equal(childLast - 1.0, lines.RebindAtGoal(0.0) - lines.InitialAtGoal(0.0), precision: 12);
        Assert.Equal(0.2 - 1.0, lines.RewindAtGoal(0.0) - lines.InitialAtGoal(0.0), precision: 12);
    }

    [Fact]
    public void RequiredPropertiesWithDifferentContextsAreDifferentRequests()
    {
        var plain = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, Parallel: false);
        var rewound = plain with { Context = new LoopJoinContext { GoalRewinds = 9.0 } };

        Assert.Equal(RequiredProperties.AnySerial, plain);
        Assert.NotEqual(plain, rewound);
        Assert.Equal(rewound, plain with { Context = new LoopJoinContext { GoalRewinds = 9.0 } });
    }
}
