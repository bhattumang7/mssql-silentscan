using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class JoinSharedParentAndAntiHistogramTests
{
    private const string Ddl =
        """
        CREATE TABLE dbo.P (Id INT NOT NULL PRIMARY KEY, V INT NOT NULL);
        GO
        CREATE TABLE dbo.C (Id INT NOT NULL PRIMARY KEY, Pid INT NOT NULL);
        GO
        CREATE TABLE dbo.O (Id INT NOT NULL PRIMARY KEY, Pid INT NOT NULL);
        GO
        CREATE TABLE dbo.N (Id INT NOT NULL PRIMARY KEY, Pid INT NULL);
        """;

    [Theory]
    [InlineData("SELECT c.Id, o.Id FROM dbo.C c JOIN dbo.P p ON p.Id = c.Pid JOIN dbo.O o ON o.Pid = p.Id", 2)]
    [InlineData("SELECT c.Id, o.Id, p.V FROM dbo.C c JOIN dbo.P p ON p.Id = c.Pid JOIN dbo.O o ON o.Pid = p.Id", 3)]
    [InlineData("SELECT c.Id FROM dbo.N c JOIN dbo.P p ON p.Id = c.Pid WHERE c.Pid IS NOT NULL", 1)]
    [InlineData("SELECT c.Id FROM dbo.N c JOIN dbo.P p ON p.Id = c.Pid WHERE c.Pid > 0", 2)]
    [InlineData("SELECT c.Id FROM dbo.C c JOIN dbo.P p ON p.Id = c.Pid", 1)]
    public void PlanReadsTheTablesTheServerReads(string sql, int tables)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        foreach (var child in new[] { "dbo.C", "dbo.O", "dbo.N" })
        {
            catalog.AddForeignKey(new ForeignKeyRelationship("FK_" + child[4..] + "_P", child, "Pid", "dbo.P", "Id"));
        }

        var script = (TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!;
        var statement = Assert.IsType<SelectStatement>(script.Batches[0].Statements[0]);

        var result = CascadesEngine.Optimize(statement, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1));

        Assert.NotNull(result.Plan);
        Assert.Equal(tables, CountLeaves(result.Plan));
    }

    [Fact]
    public void AntiJoinOutputHistogramKeepsOnlyUnmatchedKeys()
    {
        var a = Histogram(500.0, new WalkStep(new WalkKey(2, 0), 300.0, 1.0, 1.0), new WalkStep(new WalkKey(3, 0), 200.0, 1.0, 1.0));
        var b = Histogram(400.0, new WalkStep(new WalkKey(2, 0), 200.0, 1.0, 1.0));
        var c = Histogram(10.0, new WalkStep(new WalkKey(3, 0), 50.0, 2.0, 2.0));

        var anti = EngineHistogramJoinWalk.JoinOutput(a, b, 2, false, HistogramWalkerKind.Coarse, HistogramJoinKind.Anti);

        Assert.NotNull(anti);
        Assert.Equal(200.0, anti.TotalRows, 6);
        var selectivity = EngineHistogramJoinWalk.EstimateSelectivity(anti, c, 2, HistogramJoinKind.Inner);
        Assert.Equal(5000.0, selectivity!.Value * anti.TotalRows * c.TotalRows, 6);
    }

    [Fact]
    public void LeftOuterOutputHistogramKeepsAnEmptyStepForUnmatchedPreservedKeys()
    {
        var a = Histogram(500.0, new WalkStep(new WalkKey(2, 0), 300.0, 1.0, 1.0), new WalkStep(new WalkKey(3, 0), 200.0, 1.0, 1.0));
        var b = Histogram(400.0, new WalkStep(new WalkKey(2, 0), 200.0, 1.0, 1.0));
        var c = Histogram(10.0, new WalkStep(new WalkKey(2, 0), 20.0, 1.0, 1.0), new WalkStep(new WalkKey(3, 0), 30.0, 1.0, 1.0));

        var preserved = EngineHistogramJoinWalk.JoinOutput(a, b, 2, false, HistogramWalkerKind.Coarse, preserveOwn: true);
        var extended = EngineHistogramJoinWalk.JoinOutput(b, a, 2, false, HistogramWalkerKind.Coarse, preserveOther: true);

        Assert.NotNull(preserved);
        Assert.Equal(260000.0, preserved.TotalRows, 6);
        var selectivity = EngineHistogramJoinWalk.EstimateSelectivity(preserved, c, 2, HistogramJoinKind.Inner);
        Assert.Equal(3500000.0, selectivity!.Value * preserved.TotalRows * c.TotalRows, 6);
        Assert.NotNull(extended);
        Assert.Equal(200.0, extended.NullRows, 6);
        Assert.Equal(260200.0, extended.TotalRows, 6);
    }

    [Fact]
    public void LeftOuterOutputHistogramKeepsRowsOfAnUnmatchedPreservedMinimum()
    {
        var x = Histogram(5000.0, new WalkStep(new WalkKey(3, 0), 12500.0, 2.0, 2.0));
        var d = new WalkHistogram(
            new WalkKey(2, 0),
            50.0,
            1.0,
            1.0,
            [new WalkStep(new WalkKey(3, 0), 0.0, 0.0, 0.0), new WalkStep(new WalkKey(4, 0), 500.0, 1.0, 1.0)],
            0.0,
            0.0,
            0.0,
            WalkKeyKind.Numeric);
        var b = Histogram(400.0, new WalkStep(new WalkKey(2, 0), 200.0, 1.0, 1.0));

        var preserved = EngineHistogramJoinWalk.JoinOutput(x, d, 2, false, HistogramWalkerKind.Coarse, preserveOwn: true);

        Assert.NotNull(preserved);
        Assert.Equal(5000.0, preserved.TotalRows, 6);
        var selectivity = EngineHistogramJoinWalk.EstimateSelectivity(preserved, b, 2, HistogramJoinKind.Inner);
        Assert.Equal(400.0 / 600.0, selectivity!.Value, 6);
    }

    [Fact]
    public void OuterJoinExtensionAddsNullRowsInProportionToTheHistogram()
    {
        var a = Histogram(500.0, new WalkStep(new WalkKey(2, 0), 500.0, 1.0, 1.0));

        var extended = a.ExtendedForOuterJoin(2000.0, 1000.0);

        Assert.Equal(500.0, extended.NullRows, 6);
        Assert.Equal(1500.0, extended.TotalRows, 6);
    }

    private static WalkHistogram Histogram(double minimumRows, params WalkStep[] steps) =>
        new(new WalkKey(1, 0), minimumRows, 1.0, 1.0, steps, 0.0, 0.0, 0.0, WalkKeyKind.Numeric);

    private static int CountLeaves(PhysicalPlanNode node) =>
        node.Children.Count == 0 ? 1 : node.Children.Sum(CountLeaves);
}
