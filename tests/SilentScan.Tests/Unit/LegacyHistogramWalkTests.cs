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

    private static LegacyHistogramWalk Load(CatalogStatisticsInfo statistic, double rows)
    {
        var loaded = LegacyHistogramWalk.Load(statistic, rows);
        Assert.NotNull(loaded);
        return loaded.Value.Histogram;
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
