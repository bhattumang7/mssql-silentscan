using System.Globalization;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class SampledStatisticsOutOfBoundsOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.FullScanned (K INT NOT NULL);
        GO
        CREATE TABLE dbo.Sampled (K INT NOT NULL);
        GO
        """;

    protected override async Task SeedAsync()
    {
        await ExecuteAsync("""
            INSERT dbo.FullScanned (K)
            SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) / 10
            FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            INSERT dbo.Sampled (K) SELECT K FROM dbo.FullScanned;
            CREATE STATISTICS ST_FullScanned_K ON dbo.FullScanned (K) WITH FULLSCAN;
            CREATE STATISTICS ST_Sampled_K ON dbo.Sampled (K) WITH SAMPLE 20 PERCENT;
            """);
    }

    [Theory]
    [InlineData(110, false)]
    [InlineData(120, false)]
    [InlineData(130, false)]
    [InlineData(140, false)]
    [InlineData(150, false)]
    [InlineData(160, false)]
    [InlineData(170, false)]
    [InlineData(120, true)]
    [InlineData(130, true)]
    [InlineData(140, true)]
    [InlineData(150, true)]
    [InlineData(160, true)]
    [InlineData(170, true)]
    public async Task ValueAboveTheHistogramMatchesSqlServer(int level, bool hotfixes)
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var options = level < 120
            ? CardinalityModelOptions.Legacy(level)
            : CardinalityModelOptions.New(level) with { QueryOptimizerHotfixesEnabled = hotfixes };
        var hint = string.Create(CultureInfo.InvariantCulture, $"'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}'")
            + (hotfixes ? ", 'ENABLE_QUERY_OPTIMIZER_HOTFIXES'" : string.Empty);

        foreach (var table in new[] { "dbo.FullScanned", "dbo.Sampled" })
        {
            foreach (var predicate in new[] { "K = 9000000", "K > 9000000" })
            {
                var sql = $"SELECT K FROM {table} WHERE {predicate}";
                var planXml = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, $"{sql} OPTION (USE HINT({hint}));");
                var serverRows = double.Parse(
                    XDocument.Parse(planXml).Descendants().First(e => e.Name.LocalName == "RelOp").Attribute("EstimateRows")!.Value,
                    CultureInfo.InvariantCulture);

                var parsed = SqlScriptParser.ParseText("q.sql", $"{sql};");
                var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
                var bound = SqlAlgebrizer.Bind(select, catalog);
                var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
                var filter = (RelSelect)(normalized is RelProject project ? project.Child : normalized);
                var get = (RelGet)filter.Child;
                var stats = EngineStatsState.FromTable(catalog.Find(table)!, get.ColumnBindings, bound.ColRefs, catalog, options);
                var (toolRows, _) = SingleTableCeCalculator.EstimateSelect(stats, filter.Predicate, bound.ColRefs, options);

                Assert.Equal(serverRows, toolRows, 0.01);
            }
        }
    }
}
