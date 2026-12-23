using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EngineJoinContextTests
{
    private static readonly ColRefId A = new(1);
    private static readonly ColRefId B = new(2);
    private static readonly ColRefId C = new(3);
    private static readonly ColRefId D1 = new(4);
    private static readonly ColRefId D2 = new(5);

    [Theory]
    [InlineData(0.5, true, 1_000.0, 100.0, 0.5, null, true, 0.5)]
    [InlineData(null, true, 1_000.0, 100.0, 0.5, null, false, 0.05)]
    [InlineData(null, true, 1_000.0, 100.0, 0.5, 10.0, true, 0.1)]
    [InlineData(null, true, 1_000.0, 100.0, 0.5, 10.0, false, 0.05)]
    [InlineData(null, true, 1_000.0, 100.0, 0.5, 0.5, true, 0.05)]
    [InlineData(null, true, 100.0, 1_000.0, 0.5, 10.0, true, 1.0)]
    [InlineData(null, false, 1_000.0, 100.0, 0.5, 10.0, true, 1.0)]
    [InlineData(null, true, 1_000.0, 0.0, 1.0, null, true, 0.001)]
    [InlineData(null, true, 1_000.0, 0.0, 1.0, null, false, 0.0)]
    public void SemiSelectivityFallsBackToTheReducedOtherRows(
        double? histogram,
        bool equality,
        double sideRows,
        double otherRows,
        double contextSelectivity,
        double? sideDistinct,
        bool fixes,
        double expected)
    {
        var selectivity = EngineJoinContext.ProbSemiSelectivity(new SemiSelectivityInput(
            histogram, equality, sideRows, otherRows, contextSelectivity, sideDistinct, fixes, true, 1.0));

        Assert.Equal(expected, selectivity, 12);
    }

    [Theory]
    [InlineData(false, 1.0)]
    [InlineData(true, 0.0)]
    public void ZeroSemiSelectivityIsNotPatchedWithoutCollectionOrJoinRows(bool collection, double joinRows)
    {
        var selectivity = EngineJoinContext.ProbSemiSelectivity(new SemiSelectivityInput(0.0, true, 1_000.0, 10.0, 1.0, null, true, collection, joinRows));

        Assert.Equal(0.0, selectivity);
    }

    [Theory]
    [InlineData(10.0, 50.0, 25.0, 0.5)]
    [InlineData(100.0, 50.0, 25.0, 0.25)]
    [InlineData(0.0, 0.0, 0.0, 0.0)]
    public void SeveralEdgesDivideTheDistinctInContextByTheLargerSide(double side, double other, double inContext, double expected) =>
        Assert.Equal(expected, EngineJoinContext.MultipleEdgesSelectivity(side, other, inContext), 12);

    [Fact]
    public void ContextMultipliesTheEntriesOfTheAskedLeaves()
    {
        var context = new EngineDistinctContext();
        context.AddSelectivity(new HashSet<ColRefId> { A, B }, 0.5);
        var copy = context.Copy();
        copy.AddSelectivity(new HashSet<ColRefId> { C }, 0.2);

        Assert.Equal(1.0, context.Selectivity(C));
        Assert.Equal(0.5, copy.Selectivity(A), 12);
        Assert.Equal(0.2, copy.Selectivity(C), 12);
        Assert.Equal(0.1, copy.IntersectingSelectivity([B, C]), 12);
        Assert.Equal(0.1, copy.Product(), 12);
    }

    [Theory]
    [InlineData(50.0, 200.0, 150, 0.25)]
    [InlineData(200.0, 200.0, 170, 1.0)]
    [InlineData(0.0, 200.0, 150, 1.0)]
    [InlineData(0.0, 200.0, 160, 0.0)]
    public void JoinWithoutEdgesReducesTheChildLeavesByItsRowShare(double joinRows, double childRows, int level, double expected)
    {
        var context = new EngineDistinctContext();
        context.AddJoinRowShare([new HashSet<ColRefId> { A }], joinRows, childRows, level);

        Assert.Equal(expected, context.Selectivity(A), 12);
    }

    [Theory]
    [InlineData(0.2, 0.5, 0.4)]
    [InlineData(0.8, 0.5, 1.0)]
    [InlineData(0.5, 0.0, 1.0)]
    public void LeafHistogramIsSampledByTheContextBeyondItsIntervals(double context, double intervals, double expected) =>
        Assert.Equal(expected, EngineDistinctContext.LeafMungeProbability(context, intervals), 12);

    [Fact]
    public void EdgeSelectivityIsReadUnderTheReductionsOfTheOtherEdges()
    {
        IReadOnlyList<IReadOnlySet<ColRefId>>[] leaves =
        [
            [new HashSet<ColRefId> { A }, new HashSet<ColRefId> { C }],
            [new HashSet<ColRefId> { D1, D2 }],
        ];
        ContextEdge[] edges =
        [
            new(A, D1, new HashSet<ColRefId> { A }, new HashSet<ColRefId> { D1 }, true),
            new(C, D2, new HashSet<ColRefId> { C }, new HashSet<ColRefId> { D2 }, true),
        ];
        var calculators = new ContextCalculators(
            (index, side, context) => side == 0 ? context.Selectivity(D1) * 0.5 : index == 0 ? 0.25 : 0.4,
            (_, _, _) => null,
            (_, _, _, _) => null);
        var recursion = new EngineJoinContext(leaves, edges, calculators);
        var output = new EngineDistinctContext();

        Assert.True(recursion.TryAdjust(output));
        Assert.True(recursion.Touched);
        Assert.Equal(0.2, output.Selectivity(A), 12);
        Assert.Equal(0.125, output.Selectivity(C), 12);
        Assert.Equal(0.025, output.Product(), 12);
    }

    [Fact]
    public void OtherOperatorEdgesJoinTheRemainingEdgesWhenAnEqualityReachesTheLeaf()
    {
        IReadOnlyList<IReadOnlySet<ColRefId>>[] leaves =
        [
            [new HashSet<ColRefId> { A, B }],
            [new HashSet<ColRefId> { D1, D2 }],
        ];
        ContextEdge[] edges =
        [
            new(A, D1, new HashSet<ColRefId> { A }, new HashSet<ColRefId> { D1 }, true),
            new(B, D2, new HashSet<ColRefId> { B }, new HashSet<ColRefId> { D2 }, false),
        ];
        var calculators = new ContextCalculators(
            (_, _, context) => context.Selectivity(D1),
            (_, _, _) => null,
            (_, _, isTop, _) => isTop ? 0.9 : 0.3);
        var recursion = new EngineJoinContext(leaves, edges, calculators);
        var output = new EngineDistinctContext();

        Assert.True(recursion.TryAdjust(output));
        Assert.Equal(0.3, output.Product(), 12);
    }

    [Theory]
    [InlineData(1.0, 0.5, 0.5)]
    [InlineData(0.5, 0.25, 0.25)]
    public void AnEdgeReachingTheSecondLeafThroughTheInnerJoinLeavesThatLeafWithBothEdges(double alone, double reduced, double expected)
    {
        IReadOnlyList<IReadOnlySet<ColRefId>>[] leaves =
        [
            [new HashSet<ColRefId> { A }, new HashSet<ColRefId> { B, C }],
            [new HashSet<ColRefId> { D1, D2 }],
        ];
        ContextEdge[] edges =
        [
            new(A, D1, new HashSet<ColRefId> { A, B }, new HashSet<ColRefId> { D1 }, true),
            new(C, D2, new HashSet<ColRefId> { C }, new HashSet<ColRefId> { D2 }, true),
        ];
        var calculators = new ContextCalculators(
            (_, side, context) => side == 1 ? 0.5 : context.Selectivity(D1) < 1.0 ? reduced : alone,
            (_, _, _) => 1.0,
            (_, _, _, _) => null);
        var recursion = new EngineJoinContext(leaves, edges, calculators);
        var output = new EngineDistinctContext();

        Assert.True(recursion.TryAdjust(output));
        Assert.Equal(expected, output.Product(), 12);
    }

    [Fact]
    public void SeveralEdgesOfTheFirstLeafAreReadUnderTheEdgeOfTheSecond()
    {
        var second = new ColRefId(6);
        var third = new ColRefId(7);
        IReadOnlyList<IReadOnlySet<ColRefId>>[] leaves =
        [
            [new HashSet<ColRefId> { A, B }, new HashSet<ColRefId> { C, second }],
            [new HashSet<ColRefId> { D1, D2, third }],
        ];
        ContextEdge[] edges =
        [
            new(A, D1, new HashSet<ColRefId> { A, C }, new HashSet<ColRefId> { D1 }, true),
            new(B, D2, new HashSet<ColRefId> { B }, new HashSet<ColRefId> { D2 }, true),
            new(second, third, new HashSet<ColRefId> { second }, new HashSet<ColRefId> { third }, true),
        ];
        var calculators = new ContextCalculators(
            (index, _, _) => index == 2 ? 0.5 : 1.0,
            (indexes, _, context) => indexes.Contains(1) && context.Selectivity(D1) < 1.0 ? 0.5 : 1.0,
            (_, _, _, _) => null);
        var recursion = new EngineJoinContext(leaves, edges, calculators);
        var output = new EngineDistinctContext();

        Assert.True(recursion.TryAdjust(output));
        Assert.Equal(0.5, output.Product(), 12);
    }

    [Fact]
    public void SideHistogramsUnderTheContextAreBothMunged()
    {
        var requested = new List<bool>();
        FunctionJoinSide<string> Side(string name, bool supported) => new(
            0,
            supported,
            true,
            () => null,
            _ => null,
            (extended, _) =>
            {
                requested.Add(extended);
                return name;
            });

        var joined = EngineJoinContext.HistogramForSideMunged([Side("x", true), Side("y", true)], 0, 0, (first, second, _) => first + second);
        var unsupported = EngineJoinContext.HistogramForSideMunged([Side("x", false), Side("y", true)], 0, 0, (first, second, _) => first + second);

        Assert.Equal("xy", joined);
        Assert.Null(unsupported);
        Assert.Equal(2, requested.Count);
        Assert.All(requested, Assert.True);
    }
}
