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
