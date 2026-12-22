using SilentScan.Core.Optimizer.Costing;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class CostUtilsPortTests
{
    [Fact]
    public void ChildsRowGoalScalesGoalByCardRatio()
    {
        var result = RowGoalModel.CalculateChildsRowGoal(1000.0, 100.0, 10.0);

        Assert.Equal(100.0, result.RowGoal);
        Assert.Equal(10.0, result.RowsPerOutput);
    }

    [Theory]
    [InlineData(1000.0, 100.0, 0.0, 0.0, 10.0)]
    [InlineData(1000.0, 100.0, 101.0, 0.0, 10.0)]
    [InlineData(1000.0, 100.0, 100.0, 0.0, 10.0)]
    [InlineData(0.0, 100.0, 10.0, 0.0, 0.0)]
    [InlineData(1000.0, 0.0, 0.0, 0.0, 0.0)]
    public void ChildsRowGoalZeroCases(double child, double parent, double goal, double expectedGoal, double expectedRatio)
    {
        var result = RowGoalModel.CalculateChildsRowGoal(child, parent, goal);

        Assert.Equal(expectedGoal, result.RowGoal);
        Assert.Equal(expectedRatio, result.RowsPerOutput);
    }

    [Fact]
    public void ChildsRowGoalFloorsAtOne()
    {
        var result = RowGoalModel.CalculateChildsRowGoal(10.0, 1000.0, 2.0);

        Assert.Equal(1.0, result.RowGoal);
        Assert.Equal(1.0, result.RowsPerOutput);
    }

    [Fact]
    public void ChildsRowGoalDropsValuesAboveChildCard()
    {
        var result = RowGoalModel.CalculateChildsRowGoal(0.5, 100.0, 10.0);

        Assert.Equal(0.0, result.RowGoal);
        Assert.Equal(0.0, result.RowsPerOutput);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    public void ProbeRowGoalScalesCostGoalWhenCardsExceedOutput(int joinType)
    {
        var result = RowGoalModel.CalculateHashJoinProbeRowGoals(
            joinType, 100.0, 0.0, null, 10.0, 1000.0, new CardsWithoutResidual(100.0, 50.0, 50.0), 7.0);

        Assert.Equal(100.0, result.ProbeRowGoal);
        Assert.Equal(10.0, result.RowsPerOutput);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void ProbeRowGoalIsZeroForLeftSemiAndLeftAntiJoins(int joinType)
    {
        var result = RowGoalModel.CalculateHashJoinProbeRowGoals(
            joinType, 100.0, 0.0, null, 10.0, 1000.0, new CardsWithoutResidual(0.0, 0.0, 0.0), 7.0);

        Assert.Equal(0.0, result.ProbeRowGoal);
        Assert.Equal(7.0, result.RowsPerOutput);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public void ProbeRowGoalUsesCPlusAAsParentForOuterJoins(int joinType)
    {
        var result = RowGoalModel.CalculateHashJoinProbeRowGoals(
            joinType, 1000.0, 0.0, null, 10.0, 2000.0, new CardsWithoutResidual(100.0, 500.0, 100.0), 7.0);

        Assert.Equal(100.0, result.ProbeRowGoal);
        Assert.Equal(10.0, result.RowsPerOutput);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public void ProbeRowGoalIsNotWrittenForUnknownJoinTypes(int joinType)
    {
        var result = RowGoalModel.CalculateHashJoinProbeRowGoals(
            joinType, 100.0, 0.0, null, 10.0, 1000.0, new CardsWithoutResidual(0.0, 0.0, 0.0), 7.0);

        Assert.Null(result.ProbeRowGoal);
        Assert.Equal(7.0, result.RowsPerOutput);
    }

    [Fact]
    public void ProbeRowGoalAppliesBitmapExponentAndFloorToGroupCard()
    {
        var result = RowGoalModel.CalculateHashJoinProbeRowGoals(
            1, -1.0, 100.0, -3, 10.0, 1000.0, new CardsWithoutResidual(0.0, 0.0, 0.0), 0.0);

        Assert.Equal(0.0, result.ProbeRowGoal);
        Assert.Equal(1000.0, result.RowsPerOutput);
    }

    [Fact]
    public void GetCardUsesContextCardWithoutFloorOrBitmap()
    {
        var cards = JoinSelectivityModel.GetCard(0.25, 500.0, -1, 3.0, 4.0);

        Assert.Equal(new JoinCards(0.25, 3.0, 4.0), cards);
    }

    [Theory]
    [InlineData(500.0, -1, 50.0)]
    [InlineData(5.0, -1, 1.0)]
    [InlineData(500.0, 1, 5000.0)]
    public void GetCardFallsBackToGroupCard(double groupCard, int exponent, double expected)
    {
        var cards = JoinSelectivityModel.GetCard(-1.0, groupCard, exponent, 3.0, 4.0);

        Assert.Equal(expected, cards.Outer);
    }

    [Theory]
    [InlineData(1, true, 0.05)]
    [InlineData(1, false, 0.5)]
    [InlineData(7, false, 0.5)]
    [InlineData(2, true, 1.0)]
    [InlineData(4, false, 1.0)]
    [InlineData(3, true, 0.5)]
    [InlineData(5, false, 0.5)]
    [InlineData(6, true, 0.05)]
    [InlineData(8, true, 0.05)]
    [InlineData(0, true, 1.0)]
    [InlineData(9, true, 1.0)]
    public void SelJoinSelectivityByJoinType(int joinType, bool pair, double expected)
    {
        var selectivity = JoinSelectivityModel.SelJoinSelectivity(joinType, 10.0, 0.0, null, 20.0, 10.0, pair);

        Assert.Equal(expected, selectivity);
    }

    [Fact]
    public void SelJoinSelectivityLeftOuterWithoutPairDividesByInnerPlusOuterMinusOne()
    {
        var selectivity = JoinSelectivityModel.SelJoinSelectivity(6, 11.0, 0.0, null, 30.0, 10.0, false);

        Assert.Equal(0.25, selectivity);
    }

    [Theory]
    [InlineData(10.0, 30.0, false, 0.25)]
    [InlineData(1.0, 39.0, true, 0.25)]
    [InlineData(39.0, 1.0, true, 0.25)]
    [InlineData(10.0, 30.0, true, 10.0 / 300.0)]
    [InlineData(1.5, 2.0, true, 1.0)]
    public void SelJoinSelectivityFullOuterDivisor(double outer, double inner, bool pair, double expected)
    {
        var selectivity = JoinSelectivityModel.SelJoinSelectivity(8, outer, 0.0, null, inner, 10.0, pair);

        Assert.Equal(expected, selectivity);
    }

    [Theory]
    [InlineData(0.0, 20.0, 10.0)]
    [InlineData(10.0, 0.0, 10.0)]
    [InlineData(10.0, 20.0, 0.0)]
    public void SelJoinSelectivityZeroCardGivesOne(double outer, double inner, double output)
    {
        var selectivity = JoinSelectivityModel.SelJoinSelectivity(1, outer, 0.0, null, inner, output, true);

        Assert.Equal(1.0, selectivity);
    }

    [Fact]
    public void SelJoinSelectivityFloorsPositiveInnerAtOne()
    {
        var selectivity = JoinSelectivityModel.SelJoinSelectivity(3, 10.0, 0.0, null, 0.5, 0.25, true);

        Assert.Equal(0.25, selectivity);
    }

    [Fact]
    public void SelJoinSelectivityNegativeQuotientGivesZero()
    {
        var selectivity = JoinSelectivityModel.SelJoinSelectivity(3, 10.0, 0.0, null, 20.0, -5.0, true);

        Assert.Equal(0.0, selectivity);
    }

    [Fact]
    public void RebindsAndRewindsIgnoreHistogramWhenOrdered()
    {
        var counts = CorrelatedExecutionModel.EstimateRebindsAndRewinds(1.0, 100.0, 40.0, true, 5.0);

        Assert.Equal(60.0, counts.Rewinds);
        Assert.Equal(39.0, counts.Rebinds);
    }

    [Fact]
    public void RebindsAndRewindsTreatNaNHistogramAsZero()
    {
        var counts = CorrelatedExecutionModel.EstimateRebindsAndRewinds(1.0, 100.0, 40.0, false, double.NaN);

        Assert.Equal(0.0, counts.Rewinds);
        Assert.Equal(99.0, counts.Rebinds);
    }

    [Fact]
    public void HashBucketCardKindSelectsTheRowCap()
    {
        const double memory = 1024.0 * 1024.0 * 1024.0;

        Assert.Equal(2048.0, OperatorCostModel.HashBucketCount(memory, 100.0, HashBucketCardKind.Rows, 1000.0, 10.0, false));
        Assert.Equal(256.0, OperatorCostModel.HashBucketCount(memory, 100.0, HashBucketCardKind.Distinct, 1000.0, 10.0, false));
        Assert.Equal(256.0, OperatorCostModel.HashBucketCount(memory, 100.0, HashBucketCardKind.One, 1000.0, 10.0, false));
        Assert.Equal(256.0, OperatorCostModel.HashBucketCount(memory, 100.0, HashBucketCardKind.None, 1000.0, 10.0, false));
        Assert.Equal(5000.0, OperatorCostModel.HashBucketCount(memory, 100.0, HashBucketCardKind.One, 1.0, 5000.0, true));
    }
}
