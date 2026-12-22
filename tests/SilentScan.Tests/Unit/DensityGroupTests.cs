using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class DensityGroupTests
{
    private static DensityGroup TwoSets() =>
        new(
            [["B", "A"], ["A", "B", "C"]],
            [[10.0, 4.0], [20.0, 8.0, 2.0]]);

    [Fact]
    public void FindDensityByColumn_ReadsTheFirstSetLedByTheColumn()
    {
        var group = TwoSets();

        Assert.Equal(20.0, group.FindDensityByColumn("a"));
        Assert.Equal(10.0, group.FindDensityByColumn("B"));
        Assert.Null(group.FindDensityByColumn("C"));
    }

    [Fact]
    public void FindMultiColumnDensity_TakesTheFirstSetWhosePrefixHoldsEveryColumn()
    {
        var match = TwoSets().FindMultiColumnDensity(["A", "B"]);

        Assert.NotNull(match);
        Assert.Equal(4.0, match.Value);
        Assert.Equal(0, match.SetIndex);
        Assert.Equal([1, 0], match.Positions);
    }

    [Fact]
    public void FindMultiColumnDensity_SkipsSetsShorterThanTheColumnList()
    {
        var match = TwoSets().FindMultiColumnDensity(["C", "B", "A"]);

        Assert.NotNull(match);
        Assert.Equal(2.0, match.Value);
        Assert.Equal(1, match.SetIndex);
        Assert.Equal([2, 1, 0], match.Positions);
    }

    [Fact]
    public void FindMultiColumnDensity_RejectsAColumnBeyondThePrefix()
    {
        Assert.Null(TwoSets().FindMultiColumnDensity(["A", "C"]));
        Assert.Null(TwoSets().FindMultiColumnDensity([]));
    }

    [Fact]
    public void FindMultiColumnDensity_WithEquivalenceSetsSearchesTheirMembers()
    {
        var group = TwoSets();

        var match = group.FindMultiColumnDensity(["X", "B"], column => column == "X" ? ["Z", "A"] : [column]);

        Assert.NotNull(match);
        Assert.Equal(4.0, match.Value);
        Assert.Null(group.FindMultiColumnDensity(["A", "B"], _ => null));
    }

    [Fact]
    public void FindLongestPrefix_ComparesPositionByPositionAndKeepsTheFirstLongest()
    {
        var group = new DensityGroup(
            [["A", "B", "C"], ["A", "B"], ["A", "C", "D"]],
            [[1.0, 2.0, 3.0], [4.0, 5.0], [6.0, 7.0, 8.0]]);

        Assert.Equal(2, group.FindLongestPrefix(["A", "C", "X"], out var values));
        Assert.Equal([6.0, 7.0, 8.0], values!);
        Assert.Equal(1, group.FindLongestPrefix(["A"], out var first));
        Assert.Equal([1.0, 2.0, 3.0], first!);
        Assert.Equal(0, group.FindLongestPrefix(null, out var none));
        Assert.Null(none);
    }

    [Theory]
    [InlineData(100.0, 100.0, true)]
    [InlineData(101.0, 100.0, false)]
    [InlineData(1.0, 0.5, true)]
    [InlineData(1.5, 0.5, false)]
    public void IsValid_BoundsEveryValueByTheRowCountAndOne(double value, double rows, bool expected)
    {
        var group = new DensityGroup([["A"]], [[value]]);

        Assert.Equal(expected, group.IsValid(rows));
    }

    [Fact]
    public void Cap_ChangesOnlyTheCopy()
    {
        var group = TwoSets();

        var copy = group.Copy();
        copy.Cap(5.0);

        Assert.Equal([5.0, 4.0], copy.ValuesOf(0));
        Assert.Equal([5.0, 5.0, 2.0], copy.ValuesOf(1));
        Assert.Equal(["A", "B", "C"], copy.ColumnsOf(1));
        Assert.Equal([10.0, 4.0], group.ValuesOf(0));
    }

    [Fact]
    public void Cap_NeverGoesBelowOne()
    {
        var group = new DensityGroup([["A"]], [[7.0]]);

        group.Cap(0.0);

        Assert.Equal([1.0], group.ValuesOf(0));
    }

    [Theory]
    [InlineData(1, new byte[] { 0x18, 0x08 }, true)]
    [InlineData(1, new byte[] { 0x08, 0x08 }, false)]
    [InlineData(1, new byte[] { 0x28, 0x08 }, false)]
    [InlineData(1, new byte[] { 0x18, 0x00 }, false)]
    [InlineData(7, new byte[] { 0x08, 0x28 }, true)]
    [InlineData(7, new byte[] { 0x18, 0x08 }, true)]
    [InlineData(3, new byte[] { 0x38, 0x38 }, false)]
    public void IsSkewedOverMultipleDensity_NeedsEveryFlagMatchedAndOneSkew(int mode, byte[] flags, bool expected)
    {
        Assert.Equal(expected, DensityGroup.IsSkewedOverMultipleDensity(mode, flags, flags.Length - 1));
    }

    [Fact]
    public void FromStatistics_BuildsOneSetPerUnfilteredStatistics()
    {
        var table = new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [new CatalogColumn("A", null, false, false, false, false), new CatalogColumn("B", null, false, false, false, false)],
            [],
            "dbo.T", 0,
            Statistics:
            [
                new CatalogStatisticsInfo(
                    "ST_Filtered", false, false, ["B"],
                    FilterDefinition: "([A]=(1))",
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["B"], 0.9, 4.0)]),
                new CatalogStatisticsInfo(
                    "ST_AB", false, false, ["A", "B"],
                    DensityVectorRaw:
                    [
                        new CatalogDensityVectorEntry(["A"], 0.1, 4.0),
                        new CatalogDensityVectorEntry(["A", "B"], 0.05, 8.0),
                    ]),
            ],
            RowCount: 1000);

        var group = DensityGroup.FromStatistics(table);

        Assert.Equal(1, group.Count);
        Assert.Equal([0.1, 0.05], group.ValuesOf(0));
        Assert.Equal((0.05, "A"), group.FindDensityWithLead(["B", "A"]));
        Assert.Equal((0.1, "A"), group.FindDensityWithLead(["A"]));
        Assert.Null(group.FindDensityWithLead(["B"]));
        Assert.Equal((0.05, "A"), HistogramEvaluator.FindMultiColumnDensityWithLead(table, ["A", "B"]));
    }
}
