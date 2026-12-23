using SilentScan.Core.Catalog;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class CaseExpressionSelectivityUnitTests
{
    private static readonly SqlType Int = new(SqlTypeCategory.Int);

    [Theory]
    [InlineData("isnull_zero", false, 0.5)]
    [InlineData("isnull_zero", true, 0.5)]
    [InlineData("coalesce_zero", false, 0.5)]
    [InlineData("coalesce_zero", true, 0.44)]
    [InlineData("isnull_column", false, 0.3)]
    [InlineData("isnull_column", true, 0.2)]
    [InlineData("case_second", false, 0.2)]
    [InlineData("case_second", true, 0.2)]
    [InlineData("case_else", false, 0.5)]
    [InlineData("case_else", true, 0.5)]
    [InlineData("case_other_column", false, 0.1)]
    [InlineData("case_other_column", true, 0.1)]
    [InlineData("reversed", false, 0.3)]
    [InlineData("reversed", true, 0.3)]
    [InlineData("coalesce_in", false, 0.7)]
    [InlineData("later_when_other_column", false, 0.35)]
    [InlineData("later_when_other_column", true, 0.35)]
    [InlineData("covering", false, 0.2)]
    [InlineData("covering", true, 0.2)]
    [InlineData("else_column", false, 0.3)]
    [InlineData("between", false, 0.41833)]
    [InlineData("between", true, 0.2)]
    [InlineData("covering_else", false, 0.5)]
    [InlineData("covering_else", true, 0.5)]
    public void EstimatesACaseExpressionComparison(string shape, bool legacy, double expected)
    {
        var options = legacy ? CardinalityModelOptions.Legacy(170) : CardinalityModelOptions.New(170);
        var table = Table();
        var colRefs = new ColRefTable();
        var c = colRefs.AllocateBaseColumn(table, table.Columns[0], "t");
        var d = colRefs.AllocateBaseColumn(table, table.Columns[1], "t");
        var bindings = EquatableList.Of(new ColumnBinding("c", c), new ColumnBinding("d", d));
        var stats = EngineStatsState.FromTable(table, bindings, colRefs, catalog: null, options);

        var actual = SingleTableCeCalculator.EstimateSelectivity(stats, Predicate(shape, new ScaColRef(c), new ScaColRef(d)), colRefs, options);

        Assert.Equal(expected, actual, 5);
    }

    [Theory]
    [InlineData("COALESCE(dt, '20210101') = '20200101'", false, 400.0)]
    [InlineData("COALESCE(dt, '20210101') = '20200101'", true, 320.0)]
    [InlineData("ISNULL(dt, '20200101') = '20200101'", false, 600.0)]
    [InlineData("ISNULL(dt, '20200101') = '20200101'", true, 600.0)]
    [InlineData("CASE WHEN dt = '20200101' THEN 1 ELSE 2 END = 1", false, 400.0)]
    [InlineData("ISNULL(c, 0) = 0", false, 500.0)]
    [InlineData("ISNULL(c, 0) BETWEEN 1 AND 5", true, 200.0)]
    [InlineData("ISNULL(c, -1) = -1", true, 200.0)]
    [InlineData("ISNULL(c, 7) = 7", true, 200.0)]
    [InlineData("ISNULL(c, 20) = 20", true, 200.0)]
    [InlineData("ISNULL(c, 0.9) = 0", true, 500.0)]
    [InlineData("ISNULL(c, 7.9) = 7", true, 200.0)]
    public void EstimatesACaseExpressionBoundFromSqlText(string predicate, bool legacy, double expected)
    {
        var options = legacy ? CardinalityModelOptions.Legacy(170) : CardinalityModelOptions.New(170);
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(Table());
        var sql = $"SELECT c FROM dbo.T WHERE {predicate};";
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var filter = Assert.IsType<RelSelect>(Assert.IsType<RelProject>(bound.Root).Child);
        var get = Assert.IsType<RelGet>(filter.Child);
        var stats = EngineStatsState.FromTable(get.Table, get.ColumnBindings, bound.ColRefs, catalog, options);

        var (rows, _) = SingleTableCeCalculator.EstimateSelect(stats, filter.Predicate, bound.ColRefs, options);

        Assert.Equal(expected, rows, 2);
    }

    [Theory]
    [InlineData("ISNULL(r, 5) = 5", 50.0)]
    [InlineData("ISNULL(r, 5.9) = 5", 50.0)]
    [InlineData("ISNULL(r, '5') = 5", 50.0)]
    [InlineData("ISNULL(r, 5) <> 5", 950.0)]
    [InlineData("ISNULL(r, 0.9) = 0", 500.0)]
    [InlineData("ISNULL(r, '0') = 0", 500.0)]
    public void ConcatenatesAnIsNullReplacementWithTheColumnHistogram(string predicate, double expected)
    {
        var options = CardinalityModelOptions.New(170);
        var statistics = new CatalogStatisticsInfo(
            "ST_r", false, false, ["r"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 200.0, 0.0, 1.0),
                new CatalogHistogramStep(0, "0", 0.0, 300.0, 0.0, 1.0),
                new CatalogHistogramStep(10, "10", 90.0, 410.0, 9.0, 10.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["r"], 1.0 / 11.0, 4.0)]);
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(new CatalogTable(
            "dbo", "R", CatalogTableKind.Table,
            [new CatalogColumn("r", Int, true, false, false, false)],
            [], "ce.sql", 1, RowCount: 1000, Statistics: [statistics]));
        var sql = $"SELECT r FROM dbo.R WHERE {predicate};";
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var filter = Assert.IsType<RelSelect>(bound.Root);
        var get = Assert.IsType<RelGet>(filter.Child);
        var stats = EngineStatsState.FromTable(get.Table, get.ColumnBindings, bound.ColRefs, catalog, options);

        var (rows, _) = SingleTableCeCalculator.EstimateSelect(stats, filter.Predicate, bound.ColRefs, options);

        Assert.Equal(expected, rows, 2);
    }

    private static ScalarOp Predicate(string shape, ScaColRef c, ScaColRef d)
    {
        var isNull = Function("ISNULL", c, Constant(0));
        var coalesce = Function("COALESCE", c, Constant(0));
        var chain = new ScaCase(
            EquatableList.Of(
                new ScaCaseBranch(Equal(c, Constant(0)), Constant(100)),
                new ScaCaseBranch(Equal(c, Constant(5)), Constant(200))),
            Constant(300));
        return shape switch
        {
            "isnull_zero" => Equal(isNull, Constant(0)),
            "coalesce_zero" => Equal(coalesce, Constant(0)),
            "isnull_column" => Equal(Function("ISNULL", c, d), Constant(5)),
            "case_second" => Equal(chain, Constant(200)),
            "case_else" => Equal(chain, Constant(300)),
            "case_other_column" => Equal(new ScaCase(EquatableList.Of(new ScaCaseBranch(Equal(d, Constant(5)), c)), Constant(0)), Constant(5)),
            "reversed" => new ScaComp(ComparisonOperator.LessThan, Constant(5), isNull, false),
            "later_when_other_column" => Equal(
                new ScaCase(EquatableList.Of(new ScaCaseBranch(Equal(c, Constant(0)), Constant(1)), new ScaCaseBranch(Equal(d, Constant(5)), Constant(2))), Constant(3)),
                Constant(2)),
            "covering" => Equal(
                new ScaCase(EquatableList.Of(new ScaCaseBranch(Below(c, 3), Constant(1)), new ScaCaseBranch(Below(c, 10), Constant(2))), Constant(3)),
                Constant(2)),
            "covering_else" => Equal(
                new ScaCase(EquatableList.Of(new ScaCaseBranch(Below(c, 3), Constant(1)), new ScaCaseBranch(Below(c, 10), Constant(2))), Constant(3)),
                Constant(3)),
            "else_column" => Equal(new ScaCase(EquatableList.Of(new ScaCaseBranch(Equal(c, Constant(0)), Constant(100))), c), Constant(10)),
            "between" => new ScaBetween(isNull, Constant(1), Constant(5), IsNot: false),
            _ => new ScaInList(coalesce, EquatableList.Of<ScalarOp>(Constant(0), Constant(5)), IsNot: false),
        };
    }

    private static ScaConst Constant(int value) => new(value, Int, false);

    private static ScaComp Equal(ScalarOp left, ScalarOp right) => new(ComparisonOperator.Equal, left, right, false);

    private static ScaComp Below(ScalarOp left, int value) => new(ComparisonOperator.LessThan, left, Constant(value), false);

    private static ScaIntrinsic Function(string name, ScalarOp first, ScalarOp second) => new(name, EquatableList.Of(first, second));

    private static CatalogTable Table()
    {
        var statisticsC = new CatalogStatisticsInfo(
            "ST_c", false, false, ["c"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 4, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 200.0, 0.0, 1.0),
                new CatalogHistogramStep(0, "0", 0.0, 300.0, 0.0, 1.0),
                new CatalogHistogramStep(5, "5", 0.0, 200.0, 0.0, 1.0),
                new CatalogHistogramStep(10, "10", 0.0, 300.0, 0.0, 1.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["c"], 0.25, 4.0)]);
        var statisticsD = new CatalogStatisticsInfo(
            "ST_d", false, false, ["d"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(0, "0", 0.0, 500.0, 0.0, 1.0),
                new CatalogHistogramStep(5, "5", 0.0, 500.0, 0.0, 1.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["d"], 0.5, 4.0)]);
        var statisticsDt = new CatalogStatisticsInfo(
            "ST_dt", false, false, ["dt"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 3, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 200.0, 0.0, 1.0),
                new CatalogHistogramStep(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), "01/01/2020 00:00:00", 0.0, 400.0, 0.0, 1.0),
                new CatalogHistogramStep(new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), "01/01/2021 00:00:00", 0.0, 400.0, 0.0, 1.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["dt"], 0.5, 3.0)]);
        return new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [
                new CatalogColumn("c", Int, true, false, false, false),
                new CatalogColumn("d", Int, false, false, false, false),
                new CatalogColumn("dt", new SqlType(SqlTypeCategory.Date), true, false, false, false),
            ],
            [], "ce.sql", 1, RowCount: 1000, Statistics: [statisticsC, statisticsD, statisticsDt]);
    }
}
