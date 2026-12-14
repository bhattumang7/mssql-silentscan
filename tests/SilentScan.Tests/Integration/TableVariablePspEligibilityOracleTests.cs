using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.QueryAntiPatternTableVariablePspSkipRuleId)]
public sealed class TableVariablePspEligibilityOracleTests : EngineDivergenceOracleTestBase
{
    private const string Level140 = "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140'))";

    private const string Level160 = "OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))";

    private const string Schema = """
        CREATE TABLE dbo.Orders (Id INT IDENTITY PRIMARY KEY, CustomerId INT NOT NULL, Grp INT NOT NULL, WideKey BIGINT NOT NULL, Name VARCHAR(10) NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x', INDEX IX_Customer (CustomerId));
        CREATE TABLE dbo.Small (Id INT IDENTITY PRIMARY KEY, CustomerId INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x', INDEX IX_Customer (CustomerId));
        CREATE TYPE dbo.IdList AS TABLE (Id INT NOT NULL PRIMARY KEY);
        """;

    private const string HistoryTable = """
        CREATE TABLE dbo.History (Id INT NOT NULL PRIMARY KEY, CustomerId INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x', ValidFrom DATETIME2 GENERATED ALWAYS AS ROW START HIDDEN NOT NULL, ValidTo DATETIME2 GENERATED ALWAYS AS ROW END HIDDEN NOT NULL, PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo), INDEX IX_Customer (CustomerId)) WITH (SYSTEM_VERSIONING = ON);
        """;

    private async Task SeedDataAsync()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;");
        await ExecuteAsync("ALTER DATABASE CURRENT SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);");
        await ExecuteAsync(Schema);
        await ExecuteAsync(HistoryTable);
        await ExecuteAsync("""
            INSERT dbo.Orders (CustomerId, Grp, WideKey, Name)
            SELECT c, c, c, CAST(c AS VARCHAR(10))
            FROM (SELECT TOP (200000) CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT 1)) <= 199996 THEN 1 ELSE ROW_NUMBER() OVER (ORDER BY (SELECT 1)) END AS c FROM sys.all_columns a CROSS JOIN sys.all_columns b) AS numbers;
            INSERT dbo.Small (CustomerId) SELECT TOP (2000) CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT 1)) <= 1996 THEN 1 ELSE ROW_NUMBER() OVER (ORDER BY (SELECT 1)) END FROM sys.all_columns;
            INSERT dbo.History (Id, CustomerId) SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT 1)) <= 199996 THEN 1 ELSE ROW_NUMBER() OVER (ORDER BY (SELECT 1)) END FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            UPDATE STATISTICS dbo.Orders WITH FULLSCAN;
            UPDATE STATISTICS dbo.Small WITH FULLSCAN;
            UPDATE STATISTICS dbo.History WITH FULLSCAN;
            """);
    }

    private async Task<DatabaseCatalog> LiveCatalogAsync() =>
        await new LiveCatalogReader(Options.BuildConnectionString(DatabaseName)).ReadAsync();

    private async Task<bool> DispatchedAsync(string module, string call)
    {
        await ExecuteAsync(call.Replace("{0}", "1", StringComparison.Ordinal));
        await ExecuteAsync(call.Replace("{0}", "199999", StringComparison.Ordinal));
        await ExecuteAsync("EXEC sys.sp_query_store_flush_db;");
        return await ScalarAsync<int>($"""
            SELECT COUNT(*) FROM sys.query_store_plan p
            JOIN sys.query_store_query q ON q.query_id = p.query_id
            WHERE p.plan_type_desc = N'Dispatcher Plan' AND q.object_id = OBJECT_ID(N'dbo.{module}');
            """) > 0;
    }

    private static IReadOnlyList<QueryAntiPatternFinding> Scan(string code, DatabaseCatalog live, params string[] liveTables)
    {
        var (result, catalog) = Parse($"{Schema}\nGO\n{code}");
        catalog.CompatibilityLevel = live.CompatibilityLevel;
        catalog.IsAutoCreateStatsOn = live.IsAutoCreateStatsOn;
        foreach (var name in live.DisabledScopedConfigurations)
        {
            catalog.DisabledScopedConfigurations.Add(name);
        }

        foreach (var table in liveTables)
        {
            catalog.AddOrReplace(live.Find(table)!);
        }

        return QueryAntiPatternScanner.Scan(result, catalog);
    }

    public static TheoryData<string, string, string, string, string, string, bool> Cases => new()
    {
        { "skewed-indexed-column", "dbo.Orders", "o.CustomerId = @c", "", "", "", true },
        { "table-below-the-row-floor", "dbo.Small", "o.CustomerId = @c", "", "", "", false },
        { "range-comparison", "dbo.Orders", "o.CustomerId > @c", "", "", "", false },
        { "bigint-parameter-against-an-int-column", "dbo.Orders", "o.CustomerId = @b", "", "", "", false },
        { "int-parameter-against-a-bigint-column", "dbo.Orders", "o.WideKey = @c", "", "", "", true },
        { "varchar-parameter-against-a-varchar-column", "dbo.Orders", "o.Name = @n", "", "", "", true },
        { "nvarchar-parameter-against-a-varchar-column", "dbo.Orders", "o.Name = @u", "", "", "", false },
        { "local-variable-in-the-statement", "dbo.Orders", "o.CustomerId = @c AND o.Id > @floor", "", "DECLARE @floor INT = 0;", "", false },
        { "optimize-for-unknown", "dbo.Orders", "o.CustomerId = @c", "OPTION (OPTIMIZE FOR UNKNOWN)", "", "", false },
        { "optimize-for-unknown-on-the-compared-parameter", "dbo.Orders", "o.CustomerId = @c", "OPTION (OPTIMIZE FOR (@c UNKNOWN))", "", "", false },
        { "equality-and-range-predicates-without-hints", "dbo.Orders", "o.CustomerId = @c AND o.WideKey > @b", "", "", "", true },
        { "optimize-for-unknown-on-another-parameter", "dbo.Orders", "o.CustomerId = @c AND o.WideKey > @b", "OPTION (OPTIMIZE FOR (@b UNKNOWN))", "", "", false },
        { "optimize-for-a-value", "dbo.Orders", "o.CustomerId = @c", "OPTION (OPTIMIZE FOR (@c = 1))", "", "", false },
        { "recompile-hint", "dbo.Orders", "o.CustomerId = @c", "OPTION (RECOMPILE)", "", "", false },
        { "parameter-sniffing-hint", "dbo.Orders", "o.CustomerId = @c", "OPTION (USE HINT('DISABLE_PARAMETER_SNIFFING'))", "", "", false },
        { "psp-hint-short-spelling", "dbo.Orders", "o.CustomerId = @c", "OPTION (USE HINT('DISABLE_PARAMETER_SENSITIVE_PLAN'))", "", "", false },
        { "level-hint-below-160", "dbo.Orders", "o.CustomerId = @c", Level140, "", "", false },
        { "level-hint-160", "dbo.Orders", "o.CustomerId = @c", Level160, "", "", true },
        { "temporal-all", "dbo.History FOR SYSTEM_TIME ALL", "o.CustomerId = @c", "", "", "", true },
        { "temporal-as-of", "dbo.History FOR SYSTEM_TIME AS OF '2100-01-01'", "o.CustomerId = @c", "", "", "", true },
        { "temporal-between", "dbo.History FOR SYSTEM_TIME BETWEEN '2000-01-01' AND '2100-01-01'", "o.CustomerId = @c", "", "", "", true },
        { "temporal-table-without-the-clause", "dbo.History", "o.CustomerId = @c", "", "", "", true },
        { "sniffing-off-for-the-database", "dbo.Orders", "o.CustomerId = @c", "", "", "ALTER DATABASE SCOPED CONFIGURATION SET PARAMETER_SNIFFING = OFF;", false },
        { "psp-off-for-the-database", "dbo.Orders", "o.CustomerId = @c", "", "", "ALTER DATABASE SCOPED CONFIGURATION SET PARAMETER_SENSITIVE_PLAN_OPTIMIZATION = OFF;", false },
        { "column-without-statistics", "dbo.Orders", "o.Grp = @c", "", "", "ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;", false },
        { "column-with-automatic-statistics", "dbo.Orders", "o.Grp = @c", "", "", "", true },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TableVariableCostsAParameterSensitivePlan_OnlyWhereTheStatementWouldHaveHadOne(
        string name, string source, string predicate, string option, string prelude, string setup, bool available)
    {
        await SeedDataAsync();
        if (setup.Length > 0)
        {
            await ExecuteAsync(setup);
        }

        var table = source.Split(' ')[0];
        var plainProcedure = $"CREATE PROCEDURE dbo.Plain @c INT, @b BIGINT = 0, @n VARCHAR(10) = '', @u NVARCHAR(10) = N'' AS BEGIN {prelude} SELECT COUNT(*) FROM {source} o WHERE {predicate} {option}; END";
        var readingProcedure = $"CREATE PROCEDURE dbo.ReadsTable @c INT, @b BIGINT = 0, @n VARCHAR(10) = '', @u NVARCHAR(10) = N'', @ids dbo.IdList READONLY AS BEGIN {prelude} SELECT COUNT(*) FROM {source} o WHERE {predicate} AND EXISTS (SELECT 1 FROM @ids i WHERE i.Id = o.Id) {option}; END";
        await ExecuteAsync(plainProcedure);

        var call = predicate.Contains("@b", StringComparison.Ordinal) ? "EXEC dbo.Plain @c = 1, @b = {0};"
            : predicate.Contains("@n", StringComparison.Ordinal) ? "EXEC dbo.Plain @c = 1, @n = '{0}';"
            : predicate.Contains("@u", StringComparison.Ordinal) ? "EXEC dbo.Plain @c = 1, @u = N'{0}';"
            : "EXEC dbo.Plain @c = {0};";
        Assert.True(available == await DispatchedAsync("Plain", call), name);

        var live = await LiveCatalogAsync();
        var findings = Scan($"{readingProcedure}", live, table);
        Assert.True(available == findings.Any(f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip), name);
    }

    [Fact]
    public async Task DeclaredTableVariableReadByTheStatement_CostsTheParameterSensitivePlanTheSameWay()
    {
        await SeedDataAsync();
        await ExecuteAsync("CREATE PROCEDURE dbo.Plain @c INT AS BEGIN SELECT COUNT(*) FROM dbo.Orders o WHERE o.CustomerId = @c; END");
        await ExecuteAsync("CREATE PROCEDURE dbo.ReadsDeclared @c INT AS BEGIN DECLARE @t TABLE (Id INT NOT NULL PRIMARY KEY); SELECT COUNT(*) FROM dbo.Orders o WHERE o.CustomerId = @c AND EXISTS (SELECT 1 FROM @t i WHERE i.Id = o.Id); END");

        Assert.True(await DispatchedAsync("Plain", "EXEC dbo.Plain @c = {0};"));
        Assert.False(await DispatchedAsync("ReadsDeclared", "EXEC dbo.ReadsDeclared @c = {0};"));

        var live = await LiveCatalogAsync();
        var reading = "CREATE PROCEDURE dbo.ReadsDeclared @c INT AS BEGIN DECLARE @t TABLE (Id INT NOT NULL PRIMARY KEY); SELECT COUNT(*) FROM dbo.Orders o WHERE o.CustomerId = @c AND EXISTS (SELECT 1 FROM @t i WHERE i.Id = o.Id); END";
        Assert.Contains(Scan(reading, live, "dbo.Orders"), f => f.Kind == QueryAntiPatternFindingKind.TableVariablePspSkip);
    }

    [Fact]
    public async Task TheLongSpellingOfThePspHint_IsNotAHintTheEngineAccepts()
    {
        await SeedDataAsync();

        var error = await SqlErrorNumberAsync("SELECT COUNT(*) FROM dbo.Orders WHERE CustomerId = 1 OPTION (USE HINT('DISABLE_PARAMETER_SENSITIVE_PLAN_OPTIMIZATION'));");
        var accepted = await SqlErrorNumberAsync("SELECT COUNT(*) FROM dbo.Orders WHERE CustomerId = 1 OPTION (USE HINT('DISABLE_PARAMETER_SENSITIVE_PLAN'));");

        Assert.NotNull(error);
        Assert.Null(accepted);
    }
}
