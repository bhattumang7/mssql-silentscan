using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class MonotoneFunctionEstimateTests
{
    [Theory]
    [InlineData("FLOOR(n) = 10", 200.0)]
    [InlineData("CEILING(n) > 5", 900.0)]
    [InlineData("SIGN(n) = 1", 1000.0)]
    [InlineData("POWER(n, 2) = 100", 200.0)]
    [InlineData("ROUND(n, -1) = 10", 300.0)]
    [InlineData("YEAR(d) = 2020", 1000.0)]
    [InlineData("YEAR(d) = 2021", 700.0)]
    [InlineData("DATEPART(year, d) = 2020", 1000.0)]
    [InlineData("DATEADD(day, 1, d) = '20200302'", 200.0)]
    [InlineData("DATEADD(day, 1, d) > '20200302'", 700.0)]
    [InlineData("DATEADD(day, 1 + 1, d) = '20200303'", 200.0)]
    [InlineData("DATEDIFF(day, '20200101', d) > 0", 900.0)]
    [InlineData("DATEDIFF(day, d, '20210101') = 0", 700.0)]
    [InlineData("DATEDIFF(year, d, '20210101') = 1", 1000.0)]
    [InlineData("LEFT(s, 1) = 'a'", 300.0)]
    [InlineData("SUBSTRING(s, 1, 1) = 'a'", 300.0)]
    [InlineData("MONTH(d) = 3", 83.33)]
    [InlineData("DATEPART(month, d) = 3", 83.33)]
    [InlineData("YEAR(d) <> 2020", 1000.0)]
    [InlineData("YEAR(d) <> 2021", 300.0)]
    [InlineData("DATEDIFF(year, d, '20210101') <> 1", 1000.0)]
    [InlineData("n * 2 <> 20", 800.0)]
    [InlineData("ROUND(n, -1) <> 10", 700.0)]
    [InlineData("n * 2 = 10 OR n * 2 = 40", 800.0)]
    [InlineData("n * 2 NOT IN (10, 40)", 200.0)]
    [InlineData("n * 2 > 10 AND n * 2 < 40", 200.0)]
    [InlineData("n * 2 >= 20 AND n < 20", 200.0)]
    [InlineData("n / 2 = 5", 200.0)]
    [InlineData("YEAR(d) = 2020 OR YEAR(d) = 2021", 1000.0)]
    [InlineData("YEAR(d) IN (2020, 2021)", 1000.0)]
    [InlineData("LOG(n) = LOG(10)", 200.0)]
    public void MapsTheHistogramThroughTheFunction(string predicate, double expected) =>
        Assert.Equal(expected, Estimate(predicate, CardinalityModelOptions.New(170)), 2);

    [Theory]
    [InlineData("LEN(s) = 2", 177.83)]
    [InlineData("LEN(s) <> 2", 822.17)]
    [InlineData("LEN(s) > 2", 300.0)]
    [InlineData("LEN(s) IN (1, 2)", 324.03)]
    [InlineData("MONTH(d) = 3", 83.33)]
    [InlineData("DATEPART(month, d) = 3", 83.33)]
    [InlineData("FLOOR(n) = 10", 177.83)]
    public void GuessesWithoutADensityUnderTheLegacyEstimator(string predicate, double expected) =>
        Assert.Equal(expected, Estimate(predicate, CardinalityModelOptions.Legacy(170)), 2);

    [Theory]
    [InlineData("n + 1 = 11", 200.0)]
    [InlineData("n * 2 > 10", 900.0)]
    [InlineData("YEAR(d) = 2020", 300.0)]
    [InlineData("LEFT(s, 1) = 'a'", 300.0)]
    [InlineData("n / 2 = 5", 200.0)]
    [InlineData("n * 2 = 21", 1.0)]
    [InlineData("SUBSTRING(s, 0, 2) = 'a'", 300.0)]
    [InlineData("SUBSTRING(s, 2, 1) = 'a'", 177.83)]
    [InlineData("-n = -10", 200.0)]
    [InlineData("100 - n = 90", 200.0)]
    [InlineData("n * -1 = -20", 700.0)]
    [InlineData("n * -2 < -21", 700.0)]
    public void MapsArithmeticAndRewritableFunctionsUnderTheLegacyEstimator(string predicate, double expected) =>
        Assert.Equal(expected, Estimate(predicate, CardinalityModelOptions.Legacy(170)), 2);

    [Theory]
    [InlineData("1000 / n = 100", 333.33)]
    [InlineData("1000 / (n + 1) = 100", 333.33)]
    [InlineData("(1000 / n) + 1 = 101", 333.33)]
    public void UsesTheDensityWhereTheLegacyEstimatorDropsTheHistogram(string predicate, double expected) =>
        Assert.Equal(expected, Estimate(predicate, CardinalityModelOptions.Legacy(170)), 2);

    private static double Estimate(string predicate, CardinalityModelOptions options)
    {
        var catalog = Catalog();
        var sql = $"SELECT n FROM dbo.DD WHERE {predicate};";
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var converted = ComparisonConstantConversion.Apply(bound.Root, bound.ColRefs);
        var filter = Assert.IsType<RelSelect>(Assert.IsType<RelProject>(converted).Child);
        var get = Assert.IsType<RelGet>(filter.Child);
        var (rows, _) = SingleTableCeCalculator.EstimateSelect(
            EngineStatsState.FromTable(get.Table, get.ColumnBindings, bound.ColRefs, catalog, options),
            filter.Predicate,
            bound.ColRefs,
            options);
        return rows;
    }

    private static DatabaseCatalog Catalog()
    {
        var varchar = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        CatalogColumn[] columns =
        [
            Column("d", new SqlType(SqlTypeCategory.Date)),
            Column("n", new SqlType(SqlTypeCategory.Int)),
            Column("s", varchar),
        ];
        CatalogStatisticsInfo[] statistics =
        [
            Statistic("d", Day(2020, 1), Day(2020, 3), Day(2021, 1)),
            Statistic("n", 5, 10, 20),
            Statistic("s", "ab", "ac", "b"),
        ];
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(new CatalogTable("dbo", "DD", CatalogTableKind.Table, columns, [], "dbo.DD", 0, Statistics: statistics, RowCount: 1000));
        return catalog;
    }

    private static DateTime Day(int year, int month) => new(year, month, 1, 0, 0, 0, DateTimeKind.Unspecified);

    private static CatalogColumn Column(string name, SqlType type) => new(name, type, false, false, false, false);

    private static CatalogStatisticsInfo Statistic(string column, object first, object second, object third) =>
        new(
            $"s_{column}",
            false,
            false,
            [column],
            Properties: new CatalogStatisticsProperties(1000, 1000, 3, 1000, 0),
            HistogramStepsRaw: [Step(first, 100.0), Step(second, 200.0), Step(third, 700.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry([column], 1.0 / 3.0, 8.0)]);

    private static CatalogHistogramStep Step(object key, double rows) =>
        new(key, Convert.ToString(key, System.Globalization.CultureInfo.InvariantCulture), 0.0, rows, 0.0, 1.0);
}
