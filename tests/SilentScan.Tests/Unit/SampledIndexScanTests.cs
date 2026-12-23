using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class SampledIndexScanTests
{
    private const string Ddl = """
        CREATE TABLE dbo.t(Id int NOT NULL PRIMARY KEY CLUSTERED, K int NOT NULL, V char(200) NOT NULL);
        CREATE INDEX ix_K ON dbo.t(K);
        """;

    [Theory]
    [InlineData(140, "TABLOCK", true)]
    [InlineData(140, "NOLOCK", false)]
    [InlineData(140, "READUNCOMMITTED", false)]
    [InlineData(170, "NOLOCK", true)]
    public void OnlyADirtyReadOfAFullSampleRefusesTheIndexScan(int level, string hint, bool scansTheIndex)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        catalog.AddOrReplace(catalog.Find("dbo.t")! with { RowCount = 2000 });
        var sql = $"SELECT K FROM dbo.t TABLESAMPLE (100 PERCENT) WITH ({hint})";
        var result = CascadesEngine.Optimize(
            ((TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!).Batches[0].Statements.OfType<SelectStatement>().Single(),
            catalog,
            CardinalityModelOptions.New(level),
            CostModelContext.From(catalog, statementMaxDop: 1));

        Assert.Equal(scansTheIndex, IndexNames(result.Plan!).Contains("ix_K"));
    }

    private static IEnumerable<string> IndexNames(PhysicalPlanNode node) =>
        node.Children.SelectMany(IndexNames).Concat(node.Metadata?.Index?.Name is { } name ? [name] : []);
}
