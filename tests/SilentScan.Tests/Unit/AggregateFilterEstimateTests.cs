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
    [InlineData("SELECT g FROM dbo.P GROUP BY g HAVING SUM(x) > 2500", 35.203934)]
    [InlineData("SELECT g FROM dbo.P GROUP BY g HAVING SUM(m) > 3100", 44.90168)]
    public void EstimatesAFilterOnAnAggregateAsTheServerDoes(string query, double expected)
    {
        var rows = JoinEstimateParityOracleTests.OurJoinRows(query, Catalog(), CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{query} expected={expected} ours={rows}");
    }

    [Theory]
    [InlineData("HAVING SUM(x) = @v", 31.622777)]
    [InlineData("HAVING SUM(x) <> @v", 68.377223)]
    [InlineData("HAVING SUM(x) > @v", 30.000001)]
    [InlineData("HAVING @v < SUM(x)", 30.000001)]
    [InlineData("HAVING SUM(x) BETWEEN @v AND @w", 9.0000004)]
    public void GuessesAFilterOnAnAggregateAgainstAVariableAsTheLegacyEstimatorDoes(string having, double expected)
    {
        var query = $"DECLARE @v INT, @w INT; SELECT g FROM dbo.S GROUP BY g {having}";
        var rows = JoinEstimateParityOracleTests.OurJoinRows(query, Catalog(), CardinalityModelOptions.Legacy(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{query} expected={expected} ours={rows}");
    }

    [Theory]
    [InlineData("HAVING SUM(x) > @v", 30.000001)]
    [InlineData("HAVING SUM(x) <= @v", 30.000001)]
    [InlineData("HAVING SUM(x) <> @v", 89.999998)]
    [InlineData("HAVING SUM(x) BETWEEN @v AND @w", 16.431677)]
    public void GuessesAFilterOnAnAggregateAgainstAVariableAsTheNewEstimatorDoes(string having, double expected)
    {
        var query = $"DECLARE @v INT, @w INT; SELECT g FROM dbo.S GROUP BY g {having}";
        var rows = JoinEstimateParityOracleTests.OurJoinRows(query, Catalog(), CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{query} expected={expected} ours={rows}");
    }

    [Theory]
    [InlineData("x = @v", 200.0)]
    [InlineData("x <> @v", 8999.9998)]
    [InlineData("@v <> x", 8999.9998)]
    [InlineData("x > @v", 3000.0001)]
    public void GuessesAColumnComparedToAVariableAsTheNewEstimatorDoes(string predicate, double expected)
    {
        var query = $"DECLARE @v INT; SELECT g FROM dbo.P WHERE {predicate}";
        var rows = JoinEstimateParityOracleTests.OurJoinRows(query, Catalog(), CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{query} expected={expected} ours={rows}");
    }

    [Theory]
    [InlineData("d.c > 2 AND d.c < 100000", 26.793531)]
    [InlineData("d.c IN (1, 100000)", 36.603233)]
    public void EstimatesMergedBoundsOnADerivedAggregateColumn(string predicate, double expected)
    {
        var query = $"SELECT d.g FROM (SELECT g, COUNT(*) AS c FROM dbo.S GROUP BY g) AS d WHERE {predicate}";
        var rows = JoinEstimateParityOracleTests.OurJoinRows(query, Catalog(), CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{query} expected={expected} ours={rows}");
    }

    [Theory]
    [InlineData("d.c >= 2 AND d.c <= 4", "COUNT(*) BETWEEN 2 AND 4")]
    [InlineData("d.c BETWEEN 2 AND 4", "COUNT(*) >= 2 AND COUNT(*) <= 4")]
    [InlineData("d.c > 1 AND d.c < 5", "COUNT(*) > 1 AND COUNT(*) < 5")]
    [InlineData("d.c < 2 OR d.c > 4", "COUNT(*) < 2 OR COUNT(*) > 4")]
    [InlineData("d.c IN (2, 3)", "COUNT(*) IN (2, 3)")]
    public void EstimatesADerivedAggregateColumnAsHaving(string where, string having)
    {
        var derived = JoinEstimateParityOracleTests.OurJoinRows(
            $"SELECT d.g FROM (SELECT g, COUNT(*) AS c FROM dbo.S GROUP BY g) AS d WHERE {where}",
            Catalog(),
            CardinalityModelOptions.New(170));
        var grouped = JoinEstimateParityOracleTests.OurJoinRows(
            $"SELECT g FROM dbo.S GROUP BY g HAVING {having}",
            Catalog(),
            CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(derived - grouped) <= grouped * 1e-9, $"{where} derived={derived} having={grouped}");
    }

    [Theory]
    [InlineData("HAVING COUNT(*) > SUM(x)", 30.000002)]
    [InlineData("HAVING COUNT(*) <= SUM(x)", 30.000002)]
    [InlineData("HAVING COUNT(*) = SUM(x)", 10.0)]
    [InlineData("HAVING COUNT(*) <> SUM(x)", 89.999998)]
    [InlineData("HAVING g = COUNT(*)", 10.0)]
    [InlineData("HAVING g > SUM(x)", 30.000002)]
    public void GuessesAnAggregateComparedToAnAggregateOrAGroupingKey(string having, double expected)
    {
        var query = $"SELECT g FROM dbo.S GROUP BY g {having}";

        foreach (var options in new[] { CardinalityModelOptions.New(170), CardinalityModelOptions.Legacy(170) })
        {
            var rows = JoinEstimateParityOracleTests.OurJoinRows(query, Catalog(), options);

            Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{query} {options.Estimator} expected={expected} ours={rows}");
        }
    }

    [Theory]
    [InlineData("HAVING SUM(x) > 2500 AND SUM(m) > 3100", 23.589705)]
    [InlineData("HAVING SUM(x) > 2500 OR SUM(m) > 3100", 55.648056)]
    public void CombinesFiltersOnTwoAggregatesByExponentialBackoff(string having, double expected)
    {
        var query = $"SELECT g FROM dbo.P GROUP BY g {having}";
        var rows = JoinEstimateParityOracleTests.OurJoinRows(query, Catalog(), CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{query} expected={expected} ours={rows}");
    }

    [Theory]
    [InlineData("HAVING v LIKE '%5'", 9.0000004)]
    [InlineData("HAVING LEN(v) = 1", 1.0)]
    public void EstimatesAFilterOnAGroupingKeyOverOneRowPerGroup(string having, double expected)
    {
        var query = $"SELECT v, COUNT(*) FROM dbo.C GROUP BY v {having}";
        var rows = JoinEstimateParityOracleTests.OurJoinRows(query, Catalog(), CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(rows - expected) <= expected * 2e-5, $"{query} expected={expected} ours={rows}");
    }

    private static DatabaseCatalog Catalog()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(Table("S", 200));
        catalog.AddOrReplace(Table("B", 10000));
        catalog.AddOrReplace(DecimalTable("P", 10000));
        catalog.AddOrReplace(TextTable("C", 100000));
        return catalog;
    }

    private static CatalogTable TextTable(string name, int rows)
    {
        var values = Enumerable.Range(0, 100)
            .Select(static value => value.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToList();
        var statistic = new CatalogStatisticsInfo(
            "ST_v", false, false, ["v"],
            Properties: new CatalogStatisticsProperties(rows, rows, values.Count, rows, 0),
            HistogramStepsRaw: [.. values.Select(value => new CatalogHistogramStep(value, value, 0.0, (double)rows / values.Count, 0.0, 1.0))],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["v"], 1.0 / values.Count, 2.0)]);
        return new CatalogTable(
            "dbo", name, CatalogTableKind.Table,
            [new CatalogColumn("v", new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS")), false, false, false, false)],
            [], "agg.sql", 1, RowCount: rows, Statistics: [statistic]);
    }

    private static CatalogTable DecimalTable(string name, int rows) => new(
        "dbo", name, CatalogTableKind.Table,
        [
            new CatalogColumn("g", new SqlType(SqlTypeCategory.Int), false, false, false, false),
            new CatalogColumn("x", new SqlType(SqlTypeCategory.Int), false, false, false, false),
            new CatalogColumn("m", new SqlType(SqlTypeCategory.Decimal, Precision: 10, Scale: 2), false, false, false, false),
        ],
        [], "agg.sql", 1, RowCount: rows, Statistics: [Statistic("g", rows, 100), Statistic("x", rows, 50), DecimalStatistic("m", rows, 50)]);

    private static CatalogStatisticsInfo DecimalStatistic(string column, int rows, int values) => new(
        $"ST_{column}", false, false, [column],
        Properties: new CatalogStatisticsProperties(rows, rows, values, rows, 0),
        HistogramStepsRaw:
        [
            .. Enumerable.Range(0, values).Select(value =>
                new CatalogHistogramStep(value * 1.25m, (value * 1.25m).ToString(System.Globalization.CultureInfo.InvariantCulture), 0.0, (double)rows / values, 0.0, 1.0)),
        ],
        DensityVectorRaw: [new CatalogDensityVectorEntry([column], 1.0 / values, 9.0)]);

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
