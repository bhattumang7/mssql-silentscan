using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ScalarUdfPredicateInvocationRuleId)]
public sealed class ScalarUdfInliningStatementLevelOracleTests : OracleTestFixture
{
    private const int RowCount = 50;

    private const string Level150 = "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150'))";

    private const string Level140 = "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140'))";

    private const string Level160 = "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))";

    private const string Level130WithHotfixes = "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'), USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'))";

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => $"""
        CREATE TABLE dbo.Source (Id INT NOT NULL PRIMARY KEY);
        GO
        INSERT INTO dbo.Source (Id) SELECT TOP ({RowCount}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects;
        GO
        CREATE FUNCTION dbo.Plain(@x INT) RETURNS INT AS BEGIN RETURN @x + 1; END;
        GO
        """;

    private async Task<long> UdfExecutionsAsync(string statement)
    {
        const string counter = "SELECT ISNULL(SUM(execution_count), 0) FROM sys.dm_exec_function_stats WHERE database_id = DB_ID() AND object_id = OBJECT_ID('dbo.Plain');";
        var before = await ScalarAsync<long>(counter);
        await ExecuteAsync(statement);
        return await ScalarAsync<long>(counter) - before;
    }

    private async Task<IReadOnlyList<ScalarUdfFinding>> ScanAsync(string statement)
    {
        var live = await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();
        var result = SqlScriptParser.ParseText("test.sql", $"{Ddl}\n{statement}");
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        var catalog = CatalogBuilder.Build([result]);
        catalog.CompatibilityLevel = live.CompatibilityLevel;
        Assert.True(live.TryGetScalarUdfInfo("dbo.Plain", out var info));
        catalog.AddScalarUdfInfo("dbo.Plain", info!);
        var (views, _) = ViewDefinitionExtractor.Extract([result], catalog.DefaultCollation, catalog.TypeAliases);
        return ScalarUdfScanner.Scan(result, catalog, ScalarUdfMap.Build(views, catalog));
    }

    [Theory]
    [InlineData(140, "", false)]
    [InlineData(140, Level140, false)]
    [InlineData(140, Level150, true)]
    [InlineData(140, Level160, true)]
    [InlineData(140, Level130WithHotfixes, false)]
    [InlineData(160, "", true)]
    [InlineData(160, Level150, true)]
    [InlineData(160, Level140, false)]
    [InlineData(160, Level130WithHotfixes, false)]
    [InlineData(160, "OPTION (USE HINT('DISABLE_TSQL_SCALAR_UDF_INLINING'))", false)]
    public async Task ScalarUdfCall_IsInlinedByTheStatementLevelNotTheDatabaseLevel_AndOnlyTheNotInlinedCallIsReported(int databaseLevel, string option, bool inlined)
    {
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(DatabaseName, databaseLevel);
        var statement = $"SELECT Id FROM dbo.Source WHERE dbo.Plain(Id) > 0 {option};";

        var executions = await UdfExecutionsAsync(statement);
        var findings = await ScanAsync(statement);

        Assert.Equal(inlined, executions == 0);
        Assert.Equal(!inlined, findings.Any(f => f.Kind == ScalarUdfFindingKind.PredicateInvocation));
    }
}
