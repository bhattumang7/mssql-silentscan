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
public sealed class UniqueColumnHistogramOracleTests : OracleTestFixture
{
    private const double ShowplanRounding = 5e-6;

    private static readonly string[] Operators = [">", "<="];

    protected override string Ddl => """
        CREATE TABLE dbo.UniqueSampled (K INT NOT NULL);
        GO
        CREATE TABLE dbo.UniqueModified (K INT NOT NULL);
        GO
        CREATE TABLE dbo.IdentitySampled (I INT IDENTITY(1, 1) NOT NULL, Filler INT NOT NULL);
        GO
        CREATE TABLE dbo.UniqueDated (D DATE NOT NULL, Other INT NOT NULL);
        GO
        """;

    protected override async Task SeedAsync()
    {
        await ExecuteAsync("""
            INSERT dbo.UniqueSampled (K)
            SELECT TOP (200000) n * 10 - CASE WHEN n > 100000 THEN 0 ELSE 5 END
            FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns a CROSS JOIN sys.all_columns b) AS numbers
            ORDER BY n;
            CREATE UNIQUE INDEX UX_UniqueSampled_K ON dbo.UniqueSampled (K);
            UPDATE STATISTICS dbo.UniqueSampled UX_UniqueSampled_K WITH SAMPLE 20 PERCENT, NORECOMPUTE;
            INSERT dbo.UniqueSampled (K) SELECT K + 2000000 FROM dbo.UniqueSampled WHERE K <= 100000;

            INSERT dbo.UniqueModified (K)
            SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) * 10 FROM sys.all_columns;
            CREATE UNIQUE INDEX UX_UniqueModified_K ON dbo.UniqueModified (K);
            UPDATE STATISTICS dbo.UniqueModified UX_UniqueModified_K WITH FULLSCAN, NORECOMPUTE;
            INSERT dbo.UniqueModified (K) SELECT K + 3000 FROM dbo.UniqueModified WHERE K <= 1000;

            INSERT dbo.IdentitySampled (Filler)
            SELECT TOP (200000) 0 FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            CREATE STATISTICS ST_IdentitySampled_I ON dbo.IdentitySampled (I) WITH SAMPLE 20 PERCENT, NORECOMPUTE;
            INSERT dbo.IdentitySampled (Filler) SELECT TOP (10000) 0 FROM dbo.IdentitySampled;

            INSERT dbo.UniqueDated (D, Other)
            SELECT DATEADD(DAY, n * 3, '20000101'), n % 50
            FROM (SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns) AS numbers;
            CREATE UNIQUE INDEX UX_UniqueDated_D ON dbo.UniqueDated (D);
            UPDATE STATISTICS dbo.UniqueDated UX_UniqueDated_D WITH FULLSCAN, NORECOMPUTE;
            CREATE STATISTICS ST_UniqueDated_Other ON dbo.UniqueDated (Other) WITH FULLSCAN, NORECOMPUTE;
            INSERT dbo.UniqueDated (D, Other) SELECT DATEADD(DAY, 3000, D), Other FROM dbo.UniqueDated WHERE Other < 25;
            """);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(170)]
    public async Task RangeOnAUniqueOrIdentityColumnMatchesSqlServer(int level)
    {
        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var options = CardinalityModelOptions.New(level);
        var hint = string.Create(CultureInfo.InvariantCulture, $"'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}'");
        var mismatches = new List<string>();

        foreach (var (table, column, values) in new[]
        {
            ("dbo.UniqueSampled", "K", new[] { 500000, 1500000, 2000500 }),
            ("dbo.UniqueModified", "K", new[] { 1500, 3500, 4500 }),
            ("dbo.IdentitySampled", "I", new[] { 50000, 150000, 200500 }),
            ("dbo.UniqueDated", "Other", new[] { 10, 40 }),
        })
        {
            foreach (var predicate in values.SelectMany(value => Operators.Select(op => string.Create(CultureInfo.InvariantCulture, $"{column} {op} {value}"))))
            {
                var sql = $"SELECT {column} FROM {table} WHERE {predicate}";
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

                if (Math.Abs(serverRows - toolRows) > Math.Max(0.01, serverRows * ShowplanRounding))
                {
                    mismatches.Add(string.Create(CultureInfo.InvariantCulture, $"{table} {predicate}: server {serverRows}, tool {toolRows}"));
                }

                if (table == "dbo.UniqueDated")
                {
                    Assert.Contains(stats.ColumnStats.Values, info => info.LeadingStats is { UniqueColumnRebuild: true });
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }
}
