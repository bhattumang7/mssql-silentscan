using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class UnreadScalarAggregateTests
{
    private const string Ddl = """
        CREATE TABLE dbo.a(Id int NOT NULL PRIMARY KEY CLUSTERED, V int NOT NULL);
        CREATE TABLE dbo.b(Id int NOT NULL PRIMARY KEY CLUSTERED, V int NOT NULL);
        """;

    [Theory]
    [InlineData("SELECT a.V FROM dbo.a AS a CROSS JOIN (SELECT COUNT(*) AS c FROM dbo.b) AS d WHERE a.Id = 1", false)]
    [InlineData("SELECT a.V FROM dbo.a AS a WHERE EXISTS (SELECT COUNT(*) FROM dbo.b) AND a.Id = 1", false)]
    [InlineData("SELECT a.V, d.c FROM dbo.a AS a CROSS JOIN (SELECT COUNT(*) AS c FROM dbo.b) AS d WHERE a.Id = 1", true)]
    [InlineData("SELECT a.V FROM dbo.a AS a CROSS JOIN (SELECT COUNT(*) AS c FROM dbo.b HAVING COUNT(*) > 0) AS d WHERE a.Id = 1", true)]
    [InlineData("SELECT a.V FROM dbo.a AS a CROSS JOIN (SELECT COUNT(*) AS c FROM dbo.b GROUP BY ()) AS d WHERE a.Id = 1", true)]
    public void AScalarAggregateNobodyReadsLeavesThePlan(string sql, bool readsTheOtherTable)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        catalog.AddOrReplace(catalog.Find("dbo.a")! with { RowCount = 2000 });
        catalog.AddOrReplace(catalog.Find("dbo.b")! with { RowCount = 2000 });
        var result = CascadesEngine.Optimize(
            ((TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!).Batches[0].Statements.OfType<SelectStatement>().Single(),
            catalog,
            CardinalityModelOptions.New(170),
            CostModelContext.From(catalog, statementMaxDop: 1));

        Assert.Equal(readsTheOtherTable, TableNames(result.Plan!).Contains("b"));
    }

    [Theory]
    [InlineData("SELECT COUNT(*) AS c FROM dbo.b WHERE 1 = 0 GROUP BY ()", false)]
    [InlineData("SELECT COUNT(*) AS c FROM dbo.b WHERE 1 = 0", true)]
    public void AnAggregateOverAnEmptyInputStaysOnlyWhenItIsScalar(string sql, bool aggregates)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        var result = CascadesEngine.Optimize(
            ((TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!).Batches[0].Statements.OfType<SelectStatement>().Single(),
            catalog,
            CardinalityModelOptions.New(170),
            CostModelContext.From(catalog, statementMaxDop: 1));

        Assert.Equal(aggregates, Kinds(result.Plan!).Contains(PhysicalOperatorKind.StreamAggregate));
    }

    private static IEnumerable<PhysicalOperatorKind> Kinds(PhysicalPlanNode node) =>
        node.Children.SelectMany(Kinds).Append(node.Kind);

    [Fact]
    public void ASemiJoinLosesItsOneRowLeftInputOnlyWhereDuplicatesDoNotMatter()
    {
        var colTable = new ColRefTable();
        var type = new SqlType(SqlTypeCategory.Int);
        var outer = colTable.AllocateComputed("x", type, false);
        var inner = colTable.AllocateComputed("y", type, false);
        var one = new RelConstTableGet(1, EquatableList<ColRefId>.Empty);
        var kept = new RelConstTableGet(5, EquatableList.From([inner]));
        var semi = new RelJoin(one, kept, JoinKind.LeftSemi, EquatableList<JoinColPredicate>.Empty);
        var nested = new RelJoin(new RelConstTableGet(3, EquatableList.From([outer])), semi, JoinKind.LeftSemi, EquatableList<JoinColPredicate>.Empty);

        Assert.IsType<RelJoin>(UnreadOneRowRemoval.Apply(semi, colTable));
        Assert.Equal(kept, Assert.IsType<RelJoin>(UnreadOneRowRemoval.Apply(nested, colTable)).Right);
        Assert.Equal(kept, UnreadOneRowRemoval.Apply(semi with { Kind = JoinKind.Inner }, colTable));
    }

    private static IEnumerable<string> TableNames(PhysicalPlanNode node) =>
        node.Children.SelectMany(TableNames).Concat(node.Metadata?.Table?.Name is { } name ? [name] : []);
}
