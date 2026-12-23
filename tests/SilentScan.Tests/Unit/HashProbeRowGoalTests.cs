using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Rules;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class HashProbeRowGoalTests
{
    [Theory]
    [InlineData(1, 500.0, 0.0, 0.0)]
    [InlineData(2, 500.0, 0.0, 0.0)]
    [InlineData(3, 500.0, 0.0, 0.0)]
    [InlineData(4, 0.0, 500.0, 0.0)]
    [InlineData(5, 0.0, 0.0, 500.0)]
    [InlineData(6, 500.0, 0.0, 0.0)]
    [InlineData(7, 500.0, 0.0, 0.0)]
    [InlineData(8, 500.0, 0.0, 0.0)]
    [InlineData(0, 0.0, 0.0, 0.0)]
    [InlineData(9, 0.0, 0.0, 0.0)]
    public void CardsWithoutResidualPlaceTheJoinCardByJoinType(int joinType, double a, double b, double c)
    {
        var cards = RowGoalModel.CalcCardWithoutResidualPredicate(joinType, -1.0, 500.0, null, null);

        Assert.Equal(new CardsWithoutResidual(a, b, c), cards);
    }

    [Theory]
    [InlineData(1, -5.0)]
    [InlineData(6, 0.0)]
    public void NegativeContextCardIsClampedOnlyForOuterJoins(int joinType, double expected)
    {
        var cards = RowGoalModel.CalcCardWithoutResidualPredicate(joinType, -5.0, 500.0, -1, null);

        Assert.Equal(expected, cards.A);
    }

    [Fact]
    public void CardsWithoutResidualApplyTheBitmapExponent()
    {
        var cards = RowGoalModel.CalcCardWithoutResidualPredicate(1, -1.0, 500.0, -1, null);

        Assert.Equal(50.0, cards.A, 9);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(1)]
    [InlineData(4)]
    public void ResidualCardsSubtractBothAntiCardsFromTheOutput(int joinType)
    {
        var cards = RowGoalModel.CalcCardWithoutResidualPredicate(
            joinType, -1.0, 5.0, null, new JoinWithoutResidualEstimate(1000.0, 100.0, 200.0));

        Assert.Equal(new CardsWithoutResidual(700.0, 100.0, 200.0), cards);
    }

    [Fact]
    public void ResidualCardsScaleByBitmapSelectivity()
    {
        var cards = RowGoalModel.CalcCardWithoutResidualPredicate(
            6, -1.0, 5.0, -1, new JoinWithoutResidualEstimate(1000.0, 100.0, 200.0));

        Assert.Equal(70.0, cards.A, 9);
        Assert.Equal(10.0, cards.B, 9);
        Assert.Equal(20.0, cards.C, 9);
    }

    [Fact]
    public void ResidualMatchedCardIsNotNegative()
    {
        var cards = RowGoalModel.CalcCardWithoutResidualPredicate(
            8, -1.0, 5.0, null, new JoinWithoutResidualEstimate(100.0, 80.0, 40.0));

        Assert.Equal(new CardsWithoutResidual(0.0, 80.0, 40.0), cards);
    }

    [Theory]
    [InlineData(JoinKind.Inner, 100.0)]
    [InlineData(JoinKind.LeftOuter, 100.0)]
    [InlineData(JoinKind.RightOuter, 100.0)]
    [InlineData(JoinKind.FullOuter, 100.0)]
    [InlineData(JoinKind.RightSemi, 100.0)]
    [InlineData(JoinKind.RightAntiSemi, 100.0)]
    [InlineData(JoinKind.LeftSemi, 0.0)]
    [InlineData(JoinKind.LeftAntiSemi, 0.0)]
    public void ProbeRowGoalByJoinKind(JoinKind kind, double expected)
    {
        Assert.Equal(expected, EngineAccessHelper.ResolveHashJoinProbeRowGoal(kind, 1000.0, 100.0, 10.0));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(101.0)]
    public void LeftOuterProbeRowGoalIsZeroWithoutAUsableGoal(double rowGoal)
    {
        Assert.Equal(0.0, EngineAccessHelper.ResolveHashJoinProbeRowGoal(JoinKind.LeftOuter, 1000.0, 100.0, rowGoal));
    }

    [Theory]
    [InlineData(JoinKind.LeftOuter)]
    [InlineData(JoinKind.FullOuter)]
    public void OuterProbeRowGoalWithResidualMatchesTheServer(JoinKind kind)
    {
        var goal = EngineAccessHelper.ResolveHashJoinProbeRowGoal(
            kind, 10000.0, 100000.0, 1000.0, new JoinWithoutResidualEstimate(109900.0, 99900.0, 0.0));

        Assert.Equal(1099.0, goal, 9);
    }

    [Theory]
    [InlineData(JoinKind.LeftOuter)]
    [InlineData(JoinKind.FullOuter)]
    public void OuterProbeRowGoalWithoutResidualMatchesTheServer(JoinKind kind)
    {
        var goal = EngineAccessHelper.ResolveHashJoinProbeRowGoal(kind, 10000.0, 109900.0, 1000.0);

        Assert.Equal(90.991814, goal, 5);
    }

    [Fact]
    public void FullOuterProbeRowGoalAddsTheProbeAntiCardToTheMatchedCard()
    {
        var goal = EngineAccessHelper.ResolveHashJoinProbeRowGoal(
            JoinKind.FullOuter, 10000.0, 100100.0, 1000.0, new JoinWithoutResidualEstimate(110000.0, 99900.0, 100.0));

        Assert.Equal(1000.0 * (110000.0 / 100100.0) * (10000.0 / 10100.0), goal, 9);
    }

    [Fact]
    public void ProbeRowGoalAppliesTheBitmapExponentToTheCardsWithoutResidualOnly()
    {
        var goal = EngineAccessHelper.ResolveHashJoinProbeRowGoal(
            JoinKind.LeftOuter, 10000.0, 10000.0, 100.0, new JoinWithoutResidualEstimate(109900.0, 99900.0, 0.0), -1);

        Assert.Equal(100.0 * (10990.0 / 10000.0) * (10000.0 / 1000.0), goal, 9);
    }

    [Fact]
    public void LeftOuterProbeRowGoalWithResidualUsesProbeAntiCardAndMatchedCard()
    {
        var goal = EngineAccessHelper.ResolveHashJoinProbeRowGoal(
            JoinKind.LeftOuter, 1000.0, 200.0, 10.0, new JoinWithoutResidualEstimate(700.0, 100.0, 500.0));

        Assert.Equal(35.0 * (1000.0 / 600.0), goal, 9);
    }
}
