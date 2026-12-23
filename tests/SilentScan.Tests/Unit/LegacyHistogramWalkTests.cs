using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Integration;

namespace SilentScan.Tests.Unit;

public sealed class LegacyHistogramWalkTests
{
    private static readonly CatalogStatisticsInfo SkewA = Statistic(
        (1, 0, 3000),
        (3031, 30, 1),
        (5903, 2871, 1),
        (6111, 207, 1),
        (9999, 3887, 1),
        (10000, 0, 1));

    private static readonly CatalogStatisticsInfo SkewB = Statistic(
        (1, 0, 500),
        (531, 30, 1),
        (7999, 7467, 1),
        (8000, 0, 1));

    private static readonly CatalogStatisticsInfo Digits = new(
        "z",
        false,
        true,
        HistogramStepsRaw:
        [
            new CatalogHistogramStep(0, null, 0, 100, 0, 1),
            new CatalogHistogramStep(2, null, 101, 100, 1, 101),
            new CatalogHistogramStep(4, null, 100, 100, 1, 100),
            new CatalogHistogramStep(6, null, 100, 100, 1, 100),
            new CatalogHistogramStep(8, null, 100, 100, 1, 100),
            new CatalogHistogramStep(9, null, 0, 100, 0, 1),
        ]);

    [Fact]
    public void JoinReducedOnAnotherColumnWithSeveralRowsPerValueStillEstimates()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(Repeated("A"));
        catalog.AddOrReplace(Repeated("B"));

        var options = CardinalityModelOptions.Legacy(170);
        var unfiltered = JoinEstimateParityOracleTests.OurJoinRows("SELECT a.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K", catalog, options);
        var filtered = JoinEstimateParityOracleTests.OurJoinRows("SELECT a.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K WHERE a.Id < 5000", catalog, options);

        Assert.InRange(filtered, 1.0, unfiltered * 0.5);
    }

    private static CatalogTable Repeated(string name)
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        return new CatalogTable(
            SchemaName: "dbo",
            Name: name,
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("K", intType, false, false, false, false),
            ],
            Indexes: [],
            SourcePath: "dbo." + name,
            SourceLine: 0,
            Statistics:
            [
                new CatalogStatisticsInfo("ST_K", false, false, ["K"],
                    Properties: new CatalogStatisticsProperties(10_000, 10_000, 2, 10_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 100.0, 0.0, 1.0), new CatalogHistogramStep(101, "101", 9_800.0, 100.0, 98.0, 100.0)]),
            ],
            RowCount: 10_000,
            DataPageCount: 100);
    }

    [Fact]
    public void SelfJoinMatchesServer()
    {
        var histogram = Load(SkewA, 10000);

        Assert.Equal(9007000.0, LegacyHistogramWalk.JoinRows(histogram, 1.0, histogram, 1.0), 1.0);
    }

    [Fact]
    public void RangeCutSelfJoinMatchesServer()
    {
        var histogram = Load(SkewA, 10000).Restrict(null, false, 5000, false);

        Assert.Equal(4999.3145, histogram.KeyedRows, 0.001);
        Assert.Equal(9001999.0, LegacyHistogramWalk.JoinRows(histogram, 1.0, histogram, 1.0), 1.0);
    }

    [Fact]
    public void OtherColumnFilterScalesDistinctRows()
    {
        const double filtered = 999.90009;

        var rows = LegacyHistogramWalk.JoinRows(Load(SkewA, 10000), 10000 / filtered, Load(SkewB, 8000), 1.0);

        Assert.Equal(150485.84, rows * filtered / 10000, 0.01);
    }

    [Fact]
    public void OtherColumnFilterScalesSelfJoin()
    {
        const double filtered = 4999.5;

        var rows = LegacyHistogramWalk.JoinRows(Load(SkewA, 10000), 10000 / filtered, Load(SkewA, 10000), 1.0);

        Assert.Equal(4503049.5, rows * filtered / 10000, 0.5);
    }

    [Fact]
    public void DateJoinReducedOnAnotherColumnMatchesServer()
    {
        const double filtered = 4999.5;
        var left = Load(LegacyHistogramWalkData.DatesLeft, 10000);
        var right = Load(LegacyHistogramWalkData.DatesRight, 6000);
        var reduced = left.ReducedBy(filtered / 10000, 10000);

        var unfiltered = Joined(left, 1.0, right, 1.0);
        var output = Joined(reduced, 10000 / filtered, right, 1.0);

        Assert.Equal(74004.867, unfiltered.TotalRows / 10000 * 10000 * 6000, 0.01);
        Assert.Equal(37892.211, output.TotalRows / 10000 * filtered * 6000, 0.01);
    }

    [Fact]
    public void TextJoinReducedOnAnotherColumnMatchesServer()
    {
        const double filtered = 4999.5;
        var reduced = LoadText(LegacyHistogramWalkData.TextLeft, 10000).ReducedBy(filtered / 10000, 10000);

        var rows = LegacyHistogramWalk.JoinRows(reduced, 10000 / filtered, LoadText(LegacyHistogramWalkData.TextRight, 6000), 1.0);

        Assert.Equal(28986.229, rows / (10000.0 * 6000) * filtered * 6000, 0.01);
    }

    [Fact]
    public void JoinOverJoinOutputMatchesServer()
    {
        var first = Joined(Load(LegacyHistogramWalkData.ChainA, 10000), 1.0, Load(LegacyHistogramWalkData.ChainB, 6000), 1.0);
        var third = Load(LegacyHistogramWalkData.ChainC, 2000);
        var firstRows = first.TotalRows / 10000 * 10000 * 6000;

        var second = Joined(first, first.TotalRows / firstRows, third, 1.0);
        var semi = LegacyHistogramWalk.SemiRows(first, first.TotalRows / firstRows, third, 1.0);

        Assert.Equal(59639.143, firstRows, 0.001);
        Assert.Equal(154302.286, second.TotalRows / first.TotalRows * firstRows * 2000, 0.001);
        Assert.Equal(30860.457, semi / first.TotalRows * firstRows, 0.001);
    }

    [Fact]
    public void JoinOverSemiJoinOutputMatchesServer()
    {
        var right = Load(LegacyHistogramWalkData.ChainB, 6000);
        var other = Load(LegacyHistogramWalkData.ChainC, 2000);

        var semi = LegacyHistogramWalk.SemiOutput(Load(LegacyHistogramWalkData.ChainA, 10000), 1.0, other, 1.0, false);
        var mirrored = LegacyHistogramWalk.SemiOutput(right, 1.0, other, 1.0, false);

        Assert.NotNull(semi);
        Assert.NotNull(mirrored);
        var joined = Joined(semi, 1.0, right, 1.0);
        Assert.Equal(31090.763, joined.TotalRows * 6000, 0.001);
        Assert.Equal(2393.486, mirrored.TotalRows, 0.001);
    }

    [Fact]
    public void NullSafeJoinsKeepNullRows()
    {
        var left = Load(LegacyHistogramWalkData.NullableA, 10000);
        var right = Load(LegacyHistogramWalkData.NullableB, 6000);

        Assert.Equal(357761.53, LegacyHistogramWalk.JoinRows(left, 1.0, right, 1.0, true), 0.01);
        Assert.Equal(9727.84, LegacyHistogramWalk.SemiRows(left, 1.0, right, 1.0, true), 0.01);
    }

    [Theory]
    [InlineData(null, false, 3.0, false, 401.0)]
    [InlineData(null, false, 1.0, false, 201.0)]
    [InlineData(null, false, 3.0, true, 401.0)]
    [InlineData(3.0, false, null, false, 700.0)]
    [InlineData(4.0, true, null, false, 600.0)]
    [InlineData(2.0, true, 5.0, true, 350.0)]
    public void RangeFilterMatchesServer(double? low, bool lowInclusive, double? high, bool highInclusive, double expected)
    {
        var histogram = Load(Digits, 1001).Restrict(low, lowInclusive, high, highInclusive);

        Assert.Equal(expected, histogram.KeyedRows, 0.001);
    }

    [Fact]
    public void AntiJoinOutputKeepsUnmatchedValues()
    {
        var exposed = Load("1:0:5:1 2:0:3:1 3:0:2:1", 10);
        var semi = LegacyHistogramWalk.SemiOutput(exposed, 1.0, Load("1:0:4:1 2:0:2:1", 6), 1.0, false);
        Assert.NotNull(semi);

        var anti = LegacyHistogramWalk.Complement(exposed, semi, 10, true);

        Assert.Equal(8.0, semi.TotalRows, 9);
        Assert.Equal(3.6, anti.TotalRows, 9);
    }

    [Fact]
    public void AntiJoinOutputIsCappedBySemiJoinRows()
    {
        var exposed = Load("1:0:2:1 2:0:98:1", 100);
        var semi = LegacyHistogramWalk.SemiOutput(exposed, 1.0, Load("1:0:1:1", 1), 1.0, false);
        Assert.NotNull(semi);

        var anti = LegacyHistogramWalk.Complement(exposed, semi, 100, true);

        Assert.Equal(2.0, anti.TotalRows, 9);
    }

    [Fact]
    public void OuterJoinOutputUnionsMatchedAndUnmatchedRows()
    {
        var exposed = Load("1:0:5:1 2:0:3:1 3:0:2:1", 10);
        var other = Load("1:0:4:1 2:0:2:1", 6);
        var matched = Joined(exposed, 1.0, other, 1.0);
        var semi = LegacyHistogramWalk.SemiOutput(exposed, 1.0, other, 1.0, false);
        Assert.NotNull(semi);
        var anti = LegacyHistogramWalk.Complement(exposed, semi, 10, true);

        var preserved = LegacyHistogramWalk.MergeByRows(matched, 26, anti, 2);
        var supplied = LegacyHistogramWalk.MergeByRows(matched, 26, LegacyHistogramWalk.NullsOnly(), 2);

        Assert.Equal(28.0, preserved.TotalRows, 9);
        Assert.Equal(28.0, supplied.TotalRows, 9);
        Assert.Equal(2.0, supplied.NullRows, 9);
        Assert.Same(matched, LegacyHistogramWalk.MergeByRows(matched, 1000, anti, 1));
    }

    private static LegacyHistogramWalk Load(CatalogStatisticsInfo statistic, double rows)
    {
        var loaded = LegacyHistogramWalk.Load(statistic, rows);
        Assert.NotNull(loaded);
        return loaded.Value.Histogram;
    }

    private static LegacyHistogramWalk Joined(LegacyHistogramWalk left, double leftScale, LegacyHistogramWalk right, double rightScale)
    {
        var output = LegacyHistogramWalk.JoinOutput(left, leftScale, right, rightScale, false);
        Assert.NotNull(output);
        return output;
    }

    private static LegacyHistogramWalk Load(string steps, double rows) => Load(Statistic(steps), rows);

    private static LegacyHistogramWalk LoadText(string steps, double rows)
    {
        var loaded = LegacyHistogramWalk.LoadText(Statistic(steps), rows, 52);
        Assert.NotNull(loaded);
        return loaded.Value.Histogram;
    }

    private static CatalogStatisticsInfo Statistic(string steps) =>
        new(
            "s",
            false,
            true,
            HistogramStepsRaw:
            [
                .. steps.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(static item =>
                {
                    var parts = item.Split(':');
                    var rangeRows = double.Parse(parts[1], CultureInfo.InvariantCulture);
                    var average = double.Parse(parts[3], CultureInfo.InvariantCulture);
                    return new CatalogHistogramStep(
                        Key(parts[0]),
                        null,
                        rangeRows,
                        double.Parse(parts[2], CultureInfo.InvariantCulture),
                        rangeRows / average,
                        average);
                }),
            ]);

    private static object? Key(string text)
    {
        if (text == "NULL")
        {
            return null;
        }

        if (text[0] == 'k')
        {
            return text;
        }

        return text.Contains('-', StringComparison.Ordinal)
            ? DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture)
            : int.Parse(text, CultureInfo.InvariantCulture);
    }

    private static CatalogStatisticsInfo Statistic(params (int Key, double RangeRows, double EqualRows)[] steps) =>
        new(
            "s",
            false,
            true,
            HistogramStepsRaw:
            [
                .. steps.Select(static step => new CatalogHistogramStep(step.Key, null, step.RangeRows, step.EqualRows, step.RangeRows, 1.0)),
            ]);
}
