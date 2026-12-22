using SilentScan.Core.Optimizer.Costing;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class LoopJoinCachedInfoTests
{
    private static LoopJoinCachedRequest Request(int joinType, double outer, double inner, double output) =>
        new(joinType, outer, inner, output) { HasPredicate = true };

    private static LoopJoinCachedInfo Calc(LoopJoinCachedRequest request) =>
        LoopJoinCostModel.CalcLoopJoinCachedInfo(request);

    [Fact]
    public void InnerJoinWithoutRowGoal()
    {
        var info = Calc(Request(1, 100.0, 1000.0, 50.0));

        Assert.Equal(50.0, info.OutputRows);
        Assert.Equal(100.0, info.OuterRows);
        Assert.Equal(1000.0, info.InnerRows);
        Assert.Equal(2.0, info.OuterGoal);
        Assert.Equal(1000.0, info.InnerGoal);
        Assert.Equal(100000.0, info.Pairs);
        Assert.Equal(1000.0, info.InnerRowsUsed);
        Assert.Equal(1.0, info.RewindsPerOutputRow);
        Assert.Equal(99.0, info.Rewinds);
        Assert.Equal(1.0, info.RewindsBeforeFirstRow);
        Assert.Equal(99.0, info.TotalRewinds);
        Assert.Equal(99.0, info.RewindsAtGoal);
        Assert.Equal(0.0, info.OuterRowGoal);
        Assert.Equal(0.0, info.InnerRowGoal);
        Assert.False(info.ReferencesOrdered);
    }

    [Fact]
    public void RowGoalBelowOutputScalesRewindsByOuterFraction()
    {
        var info = Calc(Request(1, 100.0, 1000.0, 50.0) with { Context = new LoopJoinContext { RowGoal = 10.0 } });

        Assert.Equal(20.0, info.OuterRowGoal);
        Assert.Equal(19.8, info.RewindsAtGoal, 9);
        Assert.Equal(0.0, info.RebindsAtGoal);
        Assert.Equal(0.0, info.InnerRowGoal);
    }

    [Fact]
    public void RowGoalBelowRatioSetsInnerRowGoal()
    {
        var info = Calc(Request(1, 100.0, 1000.0, 50.0) with { Context = new LoopJoinContext { RowGoal = 0.25 } });

        Assert.Equal(1.0, info.OuterRowGoal);
        Assert.Equal(500.0, info.InnerRowGoal);
        Assert.Equal(0.5, info.RewindsAtGoal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void SemiJoinWithoutPredicateOrApplyTakesOuterAsPairs(bool hasPredicate, bool isApply)
    {
        var info = Calc(Request(2, 100.0, 40.0, 25.0) with { HasPredicate = hasPredicate, IsApply = isApply });

        Assert.Equal(100.0, info.Pairs);
        Assert.Equal(30.0, info.InnerRowsUsed);
        Assert.Equal(30.0, info.InnerRowGoal);
        Assert.Equal(4.0, info.OuterGoal);
        Assert.Equal(1.0, info.InnerGoal);
    }

    [Fact]
    public void SemiJoinWithPredicateKeepsScanPairs()
    {
        var info = Calc(Request(2, 100.0, 40.0, 25.0));

        Assert.Equal(3500.0, info.Pairs);
        Assert.Equal(40.0, info.InnerRowsUsed);
        Assert.Equal(40.0, info.InnerGoal);
        Assert.Equal(0.0, info.InnerRowGoal);
    }

    [Fact]
    public void AntiJoinPairsUseCeilingOfHalfTheInnerRows()
    {
        var info = Calc(Request(4, 100.0, 5.0, 25.0));

        Assert.Equal(450.0, info.Pairs);
    }

    [Fact]
    public void AntiJoinWithoutPredicateScalesInnerRowsByOutputFraction()
    {
        var info = Calc(Request(4, 100.0, 5.0, 25.0) with { HasPredicate = false });

        Assert.Equal(100.0, info.Pairs);
        Assert.Equal(1.25, info.InnerRowsUsed);
    }

    [Theory]
    [InlineData(2, 1.0)]
    [InlineData(4, 0.0)]
    public void SemiAndAntiOutputIsCappedAtOuter(int joinType, double used)
    {
        var info = Calc(Request(joinType, 100.0, 40.0, 200.0) with { HasPredicate = false });

        Assert.Equal(100.0, info.OutputRows);
        Assert.Equal(used, info.InnerRowsUsed);
    }

    [Theory]
    [InlineData(1, 2.0)]
    [InlineData(6, 1.0)]
    public void LeftOuterJoinLimitsOuterGoalToOne(int joinType, double outerGoal)
    {
        var info = Calc(Request(joinType, 100.0, 10.0, 50.0));

        Assert.Equal(outerGoal, info.OuterGoal);
        Assert.Equal(10.0, info.InnerGoal);
        Assert.Equal(1000.0, info.Pairs);
    }

    [Fact]
    public void OutputAboveOuterDividesInnerGoalByRatio()
    {
        var info = Calc(Request(1, 100.0, 10.0, 400.0));

        Assert.Equal(1.0, info.OuterGoal);
        Assert.Equal(2.5, info.InnerGoal);
    }

    [Fact]
    public void JoinTypeZeroUsesUnitGoals()
    {
        var info = Calc(Request(0, 100.0, 10.0, 50.0));

        Assert.Equal(1.0, info.OuterGoal);
        Assert.Equal(1.0, info.InnerGoal);
        Assert.Equal(1.0, info.InnerRowGoal);
        Assert.Equal(1000.0, info.Pairs);
        Assert.Equal(0.0, info.RewindsAtGoal);
        Assert.Equal(0.0, info.OuterRowGoal);
    }

    [Fact]
    public void OtherJoinTypesHaveNoPairs()
    {
        var info = Calc(Request(7, 100.0, 10.0, 50.0));

        Assert.Equal(0.0, info.Pairs);
        Assert.Equal(0.0, info.OuterGoal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ZeroContextOutputKeepsCardsAsGoals(int joinType)
    {
        var info = Calc(Request(joinType, 10.0, 5.0, 100.0) with { Context = new LoopJoinContext { OutputCard = 0.0 } });

        Assert.Equal(0.0, info.OutputRows);
        Assert.Equal(10.0, info.OuterGoal);
        Assert.Equal(5.0, info.InnerGoal);
        Assert.Equal(50.0, info.Pairs);
        Assert.Equal(9.0, info.RewindsBeforeFirstRow);
    }

    [Fact]
    public void CardsComeFromContextOrFlooredGroupCardTimesBitmapSelectivity()
    {
        var floored = Calc(Request(1, 0.5, 0.5, 0.5));
        var context = Calc(Request(1, 500.0, 500.0, 500.0) with
        {
            OuterBitmapExponent = -1,
            Context = new LoopJoinContext { InnerCard = 0.5 },
        });

        Assert.Equal(1.0, floored.OuterRows);
        Assert.Equal(1.0, floored.InnerRows);
        Assert.Equal(1.0, floored.OutputRows);
        Assert.Equal(50.0, context.OuterRows, 9);
        Assert.Equal(0.5, context.InnerRows);
        Assert.Equal(500.0, context.OutputRows);
    }

    [Theory]
    [InlineData(false, 7.0, 0.0, 0.0, false)]
    [InlineData(true, 3.0, 4.0, 5.0, true)]
    public void ContextGoalExecutionsDependOnOuterUnboundParameters(
        bool outerUnbound,
        double goalRewinds,
        double goalRebinds,
        double executions,
        bool ordered)
    {
        var context = new LoopJoinContext { GoalRewinds = 3.0, GoalRebinds = 4.0, Executions = 5.0, Ordered = true };

        var info = Calc(Request(1, 100.0, 1000.0, 50.0) with { Context = context, OuterHasUnboundParameters = outerUnbound });

        Assert.Equal(goalRewinds, info.GoalRewinds);
        Assert.Equal(goalRebinds, info.GoalRebinds);
        Assert.Equal(executions, info.ContextExecutions);
        Assert.Equal(ordered, info.ContextOrdered);
        Assert.Equal(15.0, info.RewindsBeforeFirstRow);
        Assert.Equal(799.0, info.TotalRewinds);
    }

    [Fact]
    public void UnboundInnerWithoutReboundReferencesCopiesContextFlags()
    {
        var info = Calc(Request(1, 100.0, 1000.0, 50.0) with
        {
            InnerHasUnboundParameters = true,
            Context = new LoopJoinContext { Ordered = true, Executions = 5.0 },
        });

        Assert.True(info.ReferencesOrdered);
        Assert.Equal(5.0, info.ReferenceExecutions);
    }

    private static LoopJoinCachedInfo CalcBound(LoopJoinReboundReferences references, double executions = 0.0) =>
        Calc(Request(1, 100.0, 1000.0, 50.0) with
        {
            InnerHasUnboundParameters = true,
            References = references,
            Context = new LoopJoinContext { Executions = executions },
        });

    [Fact]
    public void OrderedReferencesRewindOuterMinusDistinct()
    {
        var info = CalcBound(new LoopJoinReboundReferences([1], 20.0, [1], []));

        Assert.True(info.ReferencesOrdered);
        Assert.Equal(80.0, info.Rewinds);
        Assert.Equal(19.0, info.Rebinds);
        Assert.Equal(1.6, info.RewindsBeforeFirstRow, 9);
        Assert.Equal(0.38, info.RebindsBeforeFirstRow, 9);
        Assert.Equal(20.0, info.ReferenceExecutions);
    }

    [Theory]
    [InlineData(20.0, 3.0, 60.0)]
    [InlineData(500.0, 0.0, 100.0)]
    [InlineData(0.5, 0.0, 1.0)]
    public void ReferenceExecutionsClampDistinctAndMultiplyByContextExecutions(double distinct, double executions, double expected)
    {
        var info = CalcBound(new LoopJoinReboundReferences([1], distinct, [], []), executions);

        Assert.Equal(expected, info.ReferenceExecutions);
    }

    [Theory]
    [InlineData(1, 7.0)]
    [InlineData(2, 4.0)]
    public void HistogramRewindsApplyOnlyToASingleReference(int columns, double expected)
    {
        var references = new LoopJoinReboundReferences(Enumerable.Range(1, columns).ToList(), 20.0, [], [])
        {
            HistogramRewinds = 7.0,
        };

        Assert.Equal(expected, CalcBound(references).Rewinds);
    }

    [Fact]
    public void ReferenceOrderingCanComeFromSkipOrApplyFlag()
    {
        var skipped = CalcBound(new LoopJoinReboundReferences([1], 20.0, [], []) { SkipsOrderCheck = true });
        var applied = Calc(Request(1, 100.0, 1000.0, 50.0) with
        {
            InnerHasUnboundParameters = true,
            ApplyOrdersReferences = true,
            References = new LoopJoinReboundReferences([1], 20.0, [], []),
        });

        Assert.True(skipped.ReferencesOrdered);
        Assert.True(applied.ReferencesOrdered);
    }

    [Fact]
    public void ReferencesAreOrderedByAnOrderColumnOrItsFirstKey()
    {
        Assert.True(new LoopJoinReboundReferences([1], 1.0, [5, 1], []).IsOrderedByOuter());
        Assert.True(new LoopJoinReboundReferences([1, 2], 1.0, [3], [[3, 1, 2]]).IsOrderedByOuter());
        Assert.False(new LoopJoinReboundReferences([1, 2], 1.0, [3], [[3, 1]]).IsOrderedByOuter());
        Assert.False(new LoopJoinReboundReferences([1], 1.0, [3], [[3], [3, 1]]).IsOrderedByOuter());
        Assert.False(new LoopJoinReboundReferences([1], 1.0, [], [[1]]).IsOrderedByOuter());
    }

    [Theory]
    [InlineData(true, 5.0, 160, false, 0.0)]
    [InlineData(true, 1.0, 160, false, 500.0)]
    [InlineData(true, 5.0, 120, false, 500.0)]
    [InlineData(true, 5.0, 120, true, 0.0)]
    [InlineData(false, 5.0, 160, false, 500.0)]
    public void InnerRowGoalIsDroppedWhenContextExecutionsExceedInnerKeyDistinct(
        bool outerUnbound,
        double executions,
        int compatibilityLevel,
        bool fixEnabled,
        double expected)
    {
        var info = Calc(Request(1, 100.0, 1000.0, 50.0) with
        {
            OuterHasUnboundParameters = outerUnbound,
            CompatibilityLevel = compatibilityLevel,
            DistinctCheckFixEnabled = fixEnabled,
            InnerKeyDistinct = 2.0,
            Context = new LoopJoinContext { RowGoal = 0.25, Executions = executions },
        });

        Assert.Equal(expected, info.InnerRowGoal);
    }
}
