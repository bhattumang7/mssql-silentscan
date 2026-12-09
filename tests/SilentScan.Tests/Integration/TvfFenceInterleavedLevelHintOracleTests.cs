using System.Xml.Linq;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.TvfFenceNestedUnderViewOrTvfRuleId)]
public sealed class TvfFenceInterleavedLevelHintOracleTests : EngineDivergenceOracleTestBase
{
    private const string Schema = """
        CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
        GO
        CREATE FUNCTION dbo.GetItems()
        RETURNS @t TABLE (Id INT NOT NULL)
        AS
        BEGIN
            INSERT INTO @t (Id)
            SELECT Id FROM dbo.Items;
            RETURN;
        END;
        GO
        CREATE VIEW dbo.VItems
        AS
        SELECT Id FROM dbo.GetItems();
        GO
        """;

    private async Task SeedAsync(int level)
    {
        await ExecuteAsync($"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {level};");
        await ExecuteAsync("CREATE TABLE dbo.Items (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);");
        await ExecuteAsync("""
            CREATE FUNCTION dbo.GetItems()
            RETURNS @t TABLE (Id INT NOT NULL)
            AS
            BEGIN
                INSERT INTO @t (Id)
                SELECT Id FROM dbo.Items;
                RETURN;
            END;
            """);
        await ExecuteAsync("""
            CREATE VIEW dbo.VItems
            AS
            SELECT Id FROM dbo.GetItems();
            """);
        await ExecuteAsync("""
            INSERT INTO dbo.Items (Id, Val)
            SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1
            FROM sys.all_columns;
            """);
    }

    [Theory]
    [InlineData(130, "", false)]
    [InlineData(130, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140'))", true)]
    [InlineData(140, "", true)]
    [InlineData(140, "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'))", false)]
    public async Task InterleavedExecution_FollowsStatementOptimizerLevelHint(int databaseLevel, string option, bool expectedInterleaved)
    {
        await SeedAsync(databaseLevel);

        var query = $"SELECT i.Id FROM dbo.VItems v JOIN dbo.Items i ON i.Id = v.Id {option};";
        var planXml = await CaptureActualPlanAsync(query);
        var plan = XDocument.Parse(planXml);
        Assert.Equal(expectedInterleaved ? 200 : 100, ShowPlan.EstimatedRows(ShowPlan.Ops(plan, "Table-valued function").Single()));

        var result = SqlScriptParser.ParseText("test.sql", $"{Schema}\n{query}");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = databaseLevel;
        var (views, _) = ViewDefinitionExtractor.Extract([result], catalog.DefaultCollation, catalog.TypeAliases);
        var fenceMap = TvfFenceMap.Build(views, catalog);
        var findings = TvfFenceScanner.Scan(result, catalog, fenceMap);

        Assert.Equal(!expectedInterleaved, findings.Any(f => f.Kind == TvfFenceFindingKind.NestedUnderViewOrTvf));
    }
}
