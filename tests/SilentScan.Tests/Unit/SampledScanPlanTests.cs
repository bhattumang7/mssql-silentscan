using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class SampledScanPlanTests
{
    private const string Ddl = """
        CREATE TABLE dbo.a(Id int NOT NULL PRIMARY KEY CLUSTERED, K int NOT NULL, Pad char(200) NOT NULL);
        CREATE INDEX ix_K ON dbo.a(K);
        CREATE TABLE dbo.n(Id int NOT NULL PRIMARY KEY CLUSTERED, K int NOT NULL, Pad char(200) NOT NULL);
        CREATE NONCLUSTERED COLUMNSTORE INDEX ncc_K ON dbo.n(K);
        """;

    [Theory]
    [InlineData("a", "100 PERCENT", "NOLOCK", 140, false, "ClusteredIndexScan PK")]
    [InlineData("a", "100 PERCENT", "READUNCOMMITTED", 140, false, "ClusteredIndexScan PK")]
    [InlineData("n", "100 PERCENT", "NOLOCK", 140, false, "ClusteredIndexScan PK")]
    [InlineData("a", "100 PERCENT", "NOLOCK", 140, true, "IndexScan ix_K")]
    [InlineData("a", "99 PERCENT", "NOLOCK", 140, false, "IndexScan ix_K")]
    [InlineData("a", "100 PERCENT", "NOLOCK", 150, false, "IndexScan ix_K")]
    public void AFullDirtySampleBelowLevel150ReadsNoIndexUnlessHotfixesAreOn(
        string table,
        string sample,
        string hint,
        int level,
        bool hotfixes,
        string access)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        var sql = $"SELECT K FROM dbo.{table} TABLESAMPLE ({sample}) WITH ({hint})";
        var statement = ((TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!)
            .Batches[0].Statements.OfType<SelectStatement>().Single();

        var result = CascadesEngine.Optimize(
            statement,
            catalog,
            CardinalityModelOptions.New(level) with { QueryOptimizerHotfixesEnabled = hotfixes },
            CostModelContext.From(catalog, statementMaxDop: 1));

        Assert.NotNull(result.Plan);
        var leaf = Assert.Single(Leaves(result.Plan));
        var name = leaf.Details.Index is { } index ? index.IsClustered ? " PK" : $" {index.Name}" : string.Empty;
        Assert.Equal(access, $"{leaf.Kind}{name}");
    }

    private static IEnumerable<PhysicalPlanNode> Leaves(PhysicalPlanNode node) =>
        node.Children.Count == 0 ? [node] : node.Children.SelectMany(Leaves);
}
