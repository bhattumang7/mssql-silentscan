using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Integration;

namespace SilentScan.Tests.Unit;

public sealed class AggregateFilterEstimateTests
{
    [Theory]
    [InlineData("SELECT g, COUNT(*) FROM dbo.S GROUP BY g HAVING COUNT(*) > 5", 1.3254558)]
    [InlineData("SELECT g, COUNT(*) FROM dbo.S GROUP BY g HAVING COUNT(*) > 2", 26.793531)]
    [InlineData("SELECT g, COUNT(*) FROM dbo.S GROUP BY g HAVING COUNT(*) = 1", 36.603233)]
    [InlineData("SELECT d.g FROM (SELECT g, COUNT(*) AS c FROM dbo.S GROUP BY g) AS d WHERE d.c > 2", 26.793531)]
    [InlineData("SELECT g, COUNT(*) FROM dbo.B GROUP BY g HAVING COUNT(*) > 100", 47.996082)]
    [InlineData("SELECT g, SUM(x) FROM dbo.B GROUP BY g HAVING SUM(x) = 10", 1.0)]
    public void EstimatesAFilterOnAnAggregateAsTheServerDoes(string query, double expected)
    {
        var rows = JoinEstimateParityOracleTests.OurJoinRows(query, Catalog(), CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{query} expected={expected} ours={rows}");
    }

    private static DatabaseCatalog Catalog()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(Table("S", 200));
        catalog.AddOrReplace(Table("B", 10000));
        return catalog;
    }

    private static CatalogTable Table(string name, int rows) => new(
        "dbo", name, CatalogTableKind.Table,
        [
            new CatalogColumn("g", new SqlType(SqlTypeCategory.Int), false, false, false, false),
            new CatalogColumn("x", new SqlType(SqlTypeCategory.Int), false, false, false, false),
        ],
        [], "agg.sql", 1, RowCount: rows, Statistics: [Statistic("g", rows, 100), Statistic("x", rows, 10)]);

    private static CatalogStatisticsInfo Statistic(string column, int rows, int values) => new(
        $"ST_{column}", false, false, [column],
        Properties: new CatalogStatisticsProperties(rows, rows, values, rows, 0),
        HistogramStepsRaw:
        [
            .. Enumerable.Range(0, values).Select(value =>
                new CatalogHistogramStep(value, value.ToString(System.Globalization.CultureInfo.InvariantCulture), 0.0, (double)rows / values, 0.0, 1.0)),
        ],
        DensityVectorRaw: [new CatalogDensityVectorEntry([column], 1.0 / values, 4.0)]);
}
