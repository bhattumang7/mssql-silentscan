using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class LoopJoinCombineCostTests
{
    private const double C = 4.18 / 1_000_000.0;

    private static OptCostLines Lines(double initial, double rewind, double rebind) =>
        OptCostLines.FromTotals(initial, initial * 11, rewind, rewind * 11, rebind, rebind * 11, 11.0, CpuIo.Zero);

    private static LoopJoinCachedInfo Info(double pairs = 121.0, double rebinds = 13.0) =>
        new(5.0, 11.0, 11.0, 2.0, 3.0, pairs, 4.0, 999.0, 999.0, 999.0, 999.0)
        {
            RewindsPerOutputRow = 5.0,
            RebindsPerOutputRow = rebinds > 0.0 ? 7.0 : 0.0,
            Rewinds = 11.0,
            Rebinds = rebinds,
        };

    private static LoopJoinCombineInput Input(LoopJoinCachedInfo info) =>
        new(Lines(1.0, 2.0, 3.0), Lines(10.0, 100.0, 1000.0), info);

    private static void AssertLines(
        OptCostLines lines,
        (double First, double Last) initial,
        (double First, double Last) rewind,
        (double First, double Last) rebind)
    {
        Assert.Equal(initial.First, lines.Initial(1.0), 8);
        Assert.Equal(initial.Last, lines.Initial(5.0), 8);
        Assert.Equal(rewind.First, lines.Rewind(1.0), 8);
        Assert.Equal(rewind.Last, lines.Rewind(5.0), 8);
        Assert.Equal(rebind.First, lines.Rebind(1.0), 8);
        Assert.Equal(rebind.Last, lines.Rebind(5.0), 8);
    }

    [Fact]
    public void CombinesBoundChildrenWithRebinds()
    {
        var lines = LoopJoinCombineCost.Combine(Input(Info()));

        AssertLines(
            lines,
            (30032.0 + (2 * C), 56451.0 + (121 * C)),
            (33004.0 + (2 * C), 60422.0 + (121 * C)),
            (30304.0 + (2 * C), 56822.0 + (121 * C)));
        Assert.Equal(5.0, lines.Card);
        Assert.Equal(121 * C, lines.InitialLastRow.Cpu, 12);
        Assert.Equal(0.0, lines.InitialLastRow.Io);
    }

    [Fact]
    public void RewindUsesInnerRewindWithoutRebinds()
    {
        var lines = LoopJoinCombineCost.Combine(Input(Info(rebinds: 0.0)));

        Assert.Equal(2304.0 + (2 * C), lines.Rewind(1.0), 8);
        Assert.Equal(4822.0 + (121 * C), lines.Rewind(5.0), 8);
    }

    [Fact]
    public void UnboundOuterAndInnerRebind()
    {
        var lines = LoopJoinCombineCost.Combine(Input(Info()) with
        {
            OuterHasUnboundParameters = true,
            InnerHasUnboundParameters = true,
        });

        Assert.Equal(33006.0 + (2 * C), lines.Rebind(1.0), 8);
        Assert.Equal(60433.0 + (121 * C), lines.Rebind(5.0), 8);
        Assert.Equal(33004.0 + (2 * C), lines.Rewind(1.0), 8);
    }

    [Theory]
    [InlineData(false, 4.0)]
    [InlineData(true, 10004.0)]
    public void PredicateCostWhenEveryPairIsTested(bool extendedIndex, double units)
    {
        var lines = LoopJoinCombineCost.Combine(Input(Info()) with
        {
            PredicateUnits = 4.0,
            PredicateSupportedByExtendedIndex = extendedIndex,
        });
        var perPair = units / 10_000_000.0;

        Assert.Equal(30032.0 + (2 * C) + (perPair * 6), lines.Initial(1.0), 8);
        Assert.Equal(56451.0 + (121 * C) + (perPair * 121), lines.Initial(5.0), 8);
        Assert.Equal(33004.0 + (2 * C) + (perPair * 6), lines.Rewind(1.0), 8);
        Assert.Equal(60422.0 + (121 * C) + (perPair * 121), lines.Rewind(5.0), 8);
        Assert.Equal(30304.0 + (2 * C) + (perPair * 6), lines.Rebind(1.0), 8);
        Assert.Equal(56822.0 + (121 * C) + (perPair * 121), lines.Rebind(5.0), 8);
    }

    [Fact]
    public void PredicateCostIsScaledWhenPairsAreFewerThanTheCross()
    {
        var lines = LoopJoinCombineCost.Combine(Input(Info(pairs: 22.0)) with { PredicateUnits = 10004.0 });
        var perPair = 10004.0 / 10_000_000.0;

        Assert.Equal(30032.0 + (2 * C) + (perPair * 22 / 121), lines.Initial(1.0), 8);
        Assert.Equal(56451.0 + (22 * C) + (perPair * 22), lines.Initial(5.0), 8);
    }

    [Fact]
    public void PenaltyAppliesToInitialRowsOnly()
    {
        var lines = LoopJoinCombineCost.Combine(Input(Info()) with { LoopJoinPenalized = true });

        AssertLines(
            lines,
            (1_030_032.0 + (2 * C), 1_056_451.0 + (121 * C)),
            (33004.0 + (2 * C), 60422.0 + (121 * C)),
            (30304.0 + (2 * C), 56822.0 + (121 * C)));
    }

    [Fact]
    public void DopDividesAndWeightScalesLocalCpu()
    {
        var lines = LoopJoinCombineCost.Combine(Input(Info()) with { Dop = 2, CpuWeight = 6.0 });

        Assert.Equal(30032.0 + (6 * C), lines.Initial(1.0), 8);
        Assert.Equal(56451.0 + (363 * C), lines.Initial(5.0), 8);
        Assert.Equal(121 * C / 2, lines.InitialLastRow.Cpu, 12);
    }

    [Fact]
    public void LocalLinesUseEffectiveOuterGoalAndPairs()
    {
        var lines = LoopJoinCombineCost.BuildLocalLines(Info(), 1, 1.0);

        AssertLines(lines, (2 * C, 121 * C), (2 * C, 121 * C), (2 * C, 121 * C));
        Assert.Equal(121 * C, lines.InitialLastRow.Cpu, 12);
    }

    [Fact]
    public void PrecomputedLocalCostReplacesTheLocalVectors()
    {
        var local = OptCostLines.FromTotals(7.0, 70.0, 8.0, 80.0, 9.0, 90.0, 5.0, new CpuIo(70.0, 2.0));
        var lines = LoopJoinCombineCost.Combine(Input(Info()) with { LocalLines = local, Dop = 4 });

        AssertLines(lines, (30039.0, 56521.0), (33012.0, 60502.0), (30313.0, 56912.0));
        Assert.Equal(new CpuIo(70.0, 2.0), lines.InitialLastRow);
    }

    [Fact]
    public void ExchangeCostIsAddedToEveryLine()
    {
        var lines = LoopJoinCombineCost.Combine(Input(Info()) with { Exchange = new ExchangeLocalCost(1.0, 2.0) });

        AssertLines(
            lines,
            (30033.0 + (2 * C), 56453.0 + (121 * C)),
            (33005.0 + (2 * C), 60424.0 + (121 * C)),
            (30305.0 + (2 * C), 56824.0 + (121 * C)));
    }

    [Fact]
    public void ReferencesReboundHereAreInnerReferencesTheOuterOutputs()
    {
        var found = new List<int> { 1 };
        var inner = ColRefSet.From([new ColRefId(70), new ColRefId(3), new ColRefId(5)]);
        var outer = ColRefSet.From([new ColRefId(5), new ColRefId(70), new ColRefId(9)]);

        LoopJoinReferences.FindReboundHere(inner, outer, found);

        Assert.Equal([1, 5, 70], found);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NothingIsReboundWhenEitherSideIsEmpty(bool innerEmpty)
    {
        var columns = ColRefSet.Singleton(new ColRefId(4));
        var found = new List<int>();

        LoopJoinReferences.FindReboundHere(
            innerEmpty ? ColRefSet.Empty : columns,
            innerEmpty ? columns : ColRefSet.Empty,
            found);

        Assert.Empty(found);
    }
}
