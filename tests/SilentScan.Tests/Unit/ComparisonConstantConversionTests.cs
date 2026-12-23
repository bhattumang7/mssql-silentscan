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

public sealed class ComparisonConstantConversionTests
{
    [Theory]
    [InlineData("dt = '20200101'", 100.0)]
    [InlineData("dt = '2020-01-01'", 100.0)]
    [InlineData("'20200101' = dt", 100.0)]
    [InlineData("dt >= '20200101' AND dt < '20210101'", 300.0)]
    [InlineData("dt IN ('20200101', '20200301')", 300.0)]
    [InlineData("dt <> '20200101'", 900.0)]
    [InlineData("dt > '20200101'", 900.0)]
    [InlineData("dt = CAST('20200101' AS DATE)", 100.0)]
    [InlineData("d2 = '2020-01-01 10:00'", 100.0)]
    [InlineData("d2 > '20200601'", 700.0)]
    [InlineData("tm = '10:00'", 100.0)]
    [InlineData("n = '5'", 100.0)]
    [InlineData("n > '5'", 900.0)]
    public void EstimatesAConvertedLiteral(string predicate, double expected)
    {
        Assert.Equal(expected, Estimate(predicate, CardinalityModelOptions.New(170)), 2);
        Assert.Equal(expected, Estimate(predicate, CardinalityModelOptions.Legacy(170)), 2);
    }

    [Theory]
    [InlineData("v = 5", 100.0)]
    [InlineData("5 = v", 100.0)]
    [InlineData("v > 5", 300.0)]
    [InlineData("v <> 5", 510.0)]
    [InlineData("v IN (1, 5)", 455.67)]
    [InlineData("v NOT IN (1, 5)", 554.1)]
    public void EstimatesAComparisonThatConvertsTheColumn(string predicate, double expected) =>
        Assert.Equal(expected, Estimate(predicate, CardinalityModelOptions.New(170)), 2);

    [Theory]
    [InlineData("v = 5", 333.33)]
    [InlineData("v IN (1, 5)", 555.56)]
    [InlineData("v <> 5", 822.17)]
    [InlineData("v NOT IN (1, 5)", 115.48)]
    public void EstimatesAConvertedColumnWithTheLegacyEstimator(string predicate, double expected) =>
        Assert.Equal(expected, Estimate(predicate, CardinalityModelOptions.Legacy(170)), 2);

    [Theory]
    [InlineData("v = 5", false, 10000.0)]
    [InlineData("v = 5", true, 1000.0)]
    [InlineData("LEN(v) = 2", false, 10000.0)]
    [InlineData("LEN(v) IN (1, 2)", false, 1496.2)]
    [InlineData("LEN(v) IN (1, 2, 3)", false, 1743.4)]
    [InlineData("UPPER(v) = '5'", false, 1000.0)]
    [InlineData("LOWER(v) = '5'", false, 1000.0)]
    [InlineData("RTRIM(v) = '5'", false, 1000.0)]
    [InlineData("ISNUMERIC(v) = 1", false, 100000.0)]
    public void EstimatesAHiddenColumnAsMeasured(string predicate, bool trivialPlanDisabled, double expected) =>
        Assert.Equal(expected, EstimateHidden(predicate, trivialPlanDisabled), 1);

    [Theory]
    [InlineData("dt = 'abc'")]
    [InlineData("n = 'abc'")]
    [InlineData("n = '99999999999'")]
    public void EstimatesALiteralTheConversionRejects(string predicate) =>
        Assert.InRange(Estimate(predicate, CardinalityModelOptions.New(170)), 0.0, 1000.0);

    [Fact]
    public void RoundsADateTimeLiteralToTheStoredPrecision()
    {
        var (predicate, colRefs) = Bind("dtm = '2020-01-01 10:00:00.005'");

        var comparison = Assert.IsType<ScaComp>(ComparisonConstantConversion.Apply(predicate, colRefs));

        var constant = Assert.IsType<ScaConst>(comparison.Right);
        Assert.Equal(new DateTime(2020, 1, 1, 10, 0, 0, 7, DateTimeKind.Unspecified), constant.Value);
    }

    [Fact]
    public void ConvertsTheColumnWhenItsTypeIsTheLowerOne()
    {
        var (predicate, colRefs) = Bind("v BETWEEN 1 AND 5");

        var logical = Assert.IsType<ScaLogical>(ComparisonConstantConversion.Apply(predicate, colRefs));

        Assert.Equal(LogicalBoolOp.And, logical.Operator);
        Assert.All(logical.Children, child => Assert.IsType<ScaConvert>(Assert.IsType<ScaComp>(child).Left));
    }

    private static double Estimate(string predicate, CardinalityModelOptions options)
    {
        var catalog = Catalog();
        var (filter, get, colRefs) = BindFilter(predicate, catalog);
        var stats = EngineStatsState.FromTable(get.Table, get.ColumnBindings, colRefs, catalog, options);
        var root = new RelProject(filter, EquatableList.From(new List<ColRefId>()), EquatableList.From(new List<ProjectAssignment>()));
        var converted = Assert.IsType<RelSelect>(Assert.IsType<RelProject>(ComparisonConstantConversion.Apply(root, colRefs)).Child);
        var (rows, _) = SingleTableCeCalculator.EstimateSelect(stats, converted.Predicate, colRefs, options);
        return rows;
    }

    private static double EstimateHidden(string predicate, bool trivialPlanDisabled)
    {
        var options = CardinalityModelOptions.New(170);
        var catalog = HundredValueCatalog();
        var (filter, get, colRefs) = BindFilter(predicate, catalog);
        var stats = EngineStatsState.FromTable(get.Table, get.ColumnBindings, colRefs, catalog, options);
        var root = new RelProject(filter, EquatableList.From(new List<ColRefId>()), EquatableList.From(new List<ProjectAssignment>()));
        var converted = Assert.IsType<RelSelect>(
            Assert.IsType<RelProject>(ComparisonConstantConversion.Apply(root, colRefs, trivialPlanDisabled)).Child);
        var (rows, _) = SingleTableCeCalculator.EstimateSelect(stats, converted.Predicate, colRefs, options);
        return rows;
    }

    private static DatabaseCatalog HundredValueCatalog()
    {
        var varchar = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        CatalogColumn[] columns = [Column("n", new SqlType(SqlTypeCategory.Int)), Column("v", varchar)];
        var keys = Enumerable.Range(0, 100)
            .Select(value => value.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .OrderBy(value => value, StringComparer.Ordinal);
        var statistic = new CatalogStatisticsInfo(
            "s_v",
            false,
            false,
            ["v"],
            Properties: new CatalogStatisticsProperties(100000, 100000, 100, 100000, 0),
            HistogramStepsRaw: [.. keys.Select(key => Step(key, 1000.0))],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["v"], 0.01, 2.0)]);
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(new CatalogTable("dbo", "DD", CatalogTableKind.Table, columns, [], "dbo.DD", 0, Statistics: [statistic], RowCount: 100000));
        return catalog;
    }

    private static (ScalarOp Predicate, ColRefTable ColRefs) Bind(string predicate)
    {
        var (filter, _, colRefs) = BindFilter(predicate, Catalog());
        return (filter.Predicate, colRefs);
    }

    private static (RelSelect Filter, RelGet Get, ColRefTable ColRefs) BindFilter(string predicate, DatabaseCatalog catalog)
    {
        var sql = $"SELECT n FROM dbo.DD WHERE {predicate};";
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var filter = Assert.IsType<RelSelect>(Assert.IsType<RelProject>(bound.Root).Child);
        return (filter, Assert.IsType<RelGet>(filter.Child), bound.ColRefs);
    }

    private static DatabaseCatalog Catalog()
    {
        var varchar = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        CatalogColumn[] columns =
        [
            Column("dt", new SqlType(SqlTypeCategory.Date)),
            Column("d2", new SqlType(SqlTypeCategory.DateTime2, Scale: 7)),
            Column("dtm", new SqlType(SqlTypeCategory.DateTime)),
            Column("tm", new SqlType(SqlTypeCategory.Time, Scale: 7)),
            Column("n", new SqlType(SqlTypeCategory.Int)),
            Column("v", varchar),
        ];
        CatalogStatisticsInfo[] statistics =
        [
            Statistic("dt", Day(2020, 1), Day(2020, 3), Day(2021, 1)),
            Statistic("d2", Day(2020, 1).AddHours(10), Day(2020, 3), Day(2021, 1)),
            Statistic("tm", TimeSpan.FromHours(10), TimeSpan.FromHours(11), TimeSpan.FromHours(12)),
            Statistic("n", 5, 10, 20),
            Statistic("v", "5", "6", "7"),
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
