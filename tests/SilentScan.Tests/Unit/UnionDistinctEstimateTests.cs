using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class UnionDistinctEstimateTests
{
    [Theory]
    [InlineData("SELECT x FROM dbo.UP_A UNION SELECT x FROM dbo.UP_B", 100.0)]
    [InlineData("SELECT x, y FROM dbo.UP_A UNION SELECT x, y FROM dbo.UP_B", 999.99695)]
    [InlineData("SELECT x, 1 AS y FROM dbo.UP_A UNION SELECT x, 1 FROM dbo.UP_B", 100.0)]
    [InlineData("SELECT x, k FROM (SELECT x, 7 AS k FROM dbo.UP_A) t GROUP BY x, k", 100.0)]
    public void WithoutMultiColumnStatisticsEachColumnComesFromTheUnionHistogram(string sql, double expected)
    {
        var rows = Rows(Catalog(Numbered("UP_A", 10000, 100, 1), Numbered("UP_B", 2000, 50, 1)), sql);

        Assert.Equal(expected, rows, 3);
    }

    [Fact]
    public void MultiColumnStatisticsOnOtherColumnsPlanNoInput()
    {
        var catalog = Catalog(
            Numbered("UP_A", 10000, 100, 1, multiColumn: true, thirdValues: 7),
            Numbered("UP_B", 2000, 50, 1, multiColumn: true, thirdValues: 5));

        var rows = Rows(catalog, "SELECT x, z FROM dbo.UP_A UNION SELECT x, z FROM dbo.UP_B");

        Assert.Equal(700.0, rows, 3);
    }

    [Fact]
    public void OneInputWithMultiColumnStatisticsPlansEveryInput()
    {
        var catalog = Catalog(Numbered("UP_A", 10000, 100, 1, multiColumn: true), Numbered("UP_B", 2000, 50, 1));

        var rows = Rows(catalog, "SELECT x, y FROM dbo.UP_A UNION SELECT x, y FROM dbo.UP_B");

        Assert.Equal(542.927, rows, 3);
    }

    [Fact]
    public void EachInputHistogramIsReducedToOneStepBeforeTheConcatenation()
    {
        var catalog = Catalog(Numbered("UP_A", 10000, 100, 10), Numbered("UP_B", 2000, 50, 10));

        var rows = Rows(catalog, "SELECT x FROM dbo.UP_A UNION SELECT x FROM dbo.UP_B");

        Assert.Equal(124.5, rows, 3);
    }

    [Fact]
    public void AnInputWithoutHistogramIsLeftOutOfTheUnionHistogram()
    {
        var catalog = Catalog(Numbered("UP_A", 10000, 100, 1), Table("UP_B", 2000, []));

        var rows = Rows(catalog, "SELECT x FROM dbo.UP_A UNION SELECT x FROM dbo.UP_B");

        Assert.Equal(100.0, rows, 3);
    }

    private static double Rows(DatabaseCatalog catalog, string sql)
    {
        var result = CascadesEngine.Optimize(
            ((TSqlScript)SqlScriptParser.ParseText("query", sql + " OPTION (MAXDOP 1)").Fragment!).Batches[0].Statements.OfType<SelectStatement>().Single(),
            catalog,
            CardinalityModelOptions.New(170),
            CostModelContext.From(catalog, statementMaxDop: 1));
        return result.Plan!.EstimatedRows;
    }

    private static DatabaseCatalog Catalog(CatalogTable first, CatalogTable second)
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 170 };
        catalog.AddOrReplace(first);
        catalog.AddOrReplace(second);
        return catalog;
    }

    private static CatalogTable Numbered(string name, long rows, int keys, int spacing, bool multiColumn = false, int thirdValues = 0)
    {
        var xSteps = Steps(rows, keys, spacing);
        List<CatalogStatisticsInfo> statistics =
        [
            new("st_x", false, false, ["x"], HistogramStepsRaw: xSteps, DensityVectorRaw: [new CatalogDensityVectorEntry(["x"], 1.0 / keys, 4.0)]),
            new("st_y", false, false, ["y"], HistogramStepsRaw: Steps(rows, 10, 1), DensityVectorRaw: [new CatalogDensityVectorEntry(["y"], 0.1, 4.0)]),
        ];
        if (multiColumn)
        {
            statistics.Add(new(
                "st_xy",
                false,
                false,
                ["x", "y"],
                HistogramStepsRaw: xSteps,
                DensityVectorRaw:
                [
                    new CatalogDensityVectorEntry(["x"], 1.0 / keys, 4.0),
                    new CatalogDensityVectorEntry(["x", "y"], 1.0 / keys, 8.0),
                ]));
        }

        if (thirdValues > 0)
        {
            statistics.Add(new("st_z", false, false, ["z"], HistogramStepsRaw: Steps(rows, thirdValues, 1), DensityVectorRaw: [new CatalogDensityVectorEntry(["z"], 1.0 / thirdValues, 4.0)]));
        }

        return Table(name, rows, statistics);
    }

    private static CatalogTable Table(string name, long rows, IReadOnlyList<CatalogStatisticsInfo> statistics)
    {
        var type = new SqlType(SqlTypeCategory.Int);
        return new CatalogTable(
            "dbo",
            name,
            CatalogTableKind.Table,
            [new CatalogColumn("x", type, false, false, false, false), new CatalogColumn("y", type, false, false, false, false), new CatalogColumn("z", type, false, false, false, false)],
            [],
            "test.sql",
            1,
            Statistics: statistics,
            RowCount: rows);
    }

    private static CatalogHistogramStep[] Steps(long rows, int values, int spacing) =>
        [.. Enumerable.Range(0, values).Select(v => new CatalogHistogramStep((long)(v * spacing), null, 0.0, (double)rows / values, 0.0, 1.0))];
}
