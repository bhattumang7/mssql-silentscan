using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class IdenticalIndexChoiceTests
{
    private const string Ddl = """
        CREATE TABLE dbo.t(Id int NOT NULL PRIMARY KEY CLUSTERED, K int NOT NULL, V char(200) NOT NULL);
        CREATE INDEX ix_K1 ON dbo.t(K);
        CREATE INDEX ix_K2 ON dbo.t(K);
        CREATE INDEX ix_K3 ON dbo.t(K);
        """;

    [Theory]
    [InlineData("SELECT Id FROM dbo.t WHERE K = 7")]
    [InlineData("SELECT K FROM dbo.t")]
    public void TheHighestIndexIdIsTakenAmongIdenticalIndexes(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        catalog.AddOrReplace(catalog.Find("dbo.t")! with { RowCount = 2000 });
        var result = CascadesEngine.Optimize(
            ((TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!).Batches[0].Statements.OfType<SelectStatement>().Single(),
            catalog,
            CardinalityModelOptions.New(170),
            CostModelContext.From(catalog, statementMaxDop: 1));

        Assert.Equal(["ix_K3"], IndexNames(result.Plan!));
    }

    private static IEnumerable<string> IndexNames(PhysicalPlanNode node) =>
        node.Children.SelectMany(IndexNames).Concat(node.Metadata?.Index?.Name is { } name ? [name] : []);
}
