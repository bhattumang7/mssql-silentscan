using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.CatchAllPredicateRuleId)]
public sealed partial class CatchAllOptionalParameterOptimizationOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(CatchAllOptionalParameterOptimizationOracleTests)}_{Guid.NewGuid():N}";

    private const string Ddl = """
        CREATE TABLE dbo.Wide (Id INT NOT NULL, A INT NOT NULL);
        GO
        INSERT INTO dbo.Wide (Id, A)
        SELECT TOP (400000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 4000
        FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c;
        CREATE INDEX IX_Wide_A ON dbo.Wide(A);
        UPDATE STATISTICS dbo.Wide WITH FULLSCAN;
        GO
        CREATE PROCEDURE dbo.FindByA @p INT = NULL AS SELECT Id FROM dbo.Wide WHERE (A = @p OR @p IS NULL);
        GO
        CREATE TABLE dbo.Pair (Id INT NOT NULL, A INT NOT NULL, B INT NOT NULL, Pad CHAR(200) NOT NULL);
        GO
        INSERT INTO dbo.Pair (Id, A, B, Pad)
        SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 4000,
            ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 4000, 'x'
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        CREATE INDEX IX_Pair_A ON dbo.Pair(A);
        CREATE INDEX IX_Pair_B ON dbo.Pair(B);
        UPDATE STATISTICS dbo.Pair WITH FULLSCAN;
        GO
        CREATE PROCEDURE dbo.FindByEither @a INT = NULL, @b INT = NULL AS
            SELECT Id, Pad FROM dbo.Pair WHERE (A = @a OR @a IS NULL) AND (B = @b OR @b IS NULL);
        GO
        CREATE TABLE dbo.Few (Id INT NOT NULL, A INT NOT NULL);
        GO
        INSERT INTO dbo.Few (Id, A) SELECT TOP (9000) Id, A FROM dbo.Wide ORDER BY Id;
        CREATE INDEX IX_Few_A ON dbo.Few(A);
        UPDATE STATISTICS dbo.Few WITH FULLSCAN;
        GO
        CREATE PROCEDURE dbo.FindInFew @p INT = NULL AS SELECT Id FROM dbo.Few WHERE (A = @p OR @p IS NULL);
        GO
        CREATE TABLE dbo.Lopsided (Id INT NOT NULL, A INT NOT NULL);
        GO
        INSERT INTO dbo.Lopsided (Id, A) SELECT Id, CASE WHEN Id <= 200000 THEN 1 ELSE Id END FROM dbo.Wide;
        CREATE INDEX IX_Lopsided_A ON dbo.Lopsided(A);
        UPDATE STATISTICS dbo.Lopsided WITH FULLSCAN;
        GO
        CREATE PROCEDURE dbo.FindInLopsided @p INT = NULL AS SELECT Id FROM dbo.Lopsided WHERE (A = @p OR @p IS NULL);
        GO
        CREATE TABLE dbo.Sink (Id INT NOT NULL);
        GO
        CREATE PROCEDURE dbo.UpdateByA @p INT = NULL AS UPDATE dbo.Wide SET Id = Id WHERE (A = @p OR @p IS NULL);
        GO
        CREATE PROCEDURE dbo.DeleteByA @p INT = NULL AS DELETE dbo.Wide WHERE (A = @p OR @p IS NULL);
        GO
        CREATE PROCEDURE dbo.InsertSelectByA @p INT = NULL AS INSERT dbo.Sink (Id) SELECT Id FROM dbo.Wide WHERE (A = @p OR @p IS NULL);
        GO
        CREATE PROCEDURE dbo.AssignByA @p INT = NULL AS DECLARE @x INT; SELECT @x = Id FROM dbo.Wide WHERE (A = @p OR @p IS NULL);
        GO
        CREATE PROCEDURE dbo.SetByA @p INT = NULL AS DECLARE @x INT; SET @x = (SELECT COUNT(*) FROM dbo.Wide WHERE (A = @p OR @p IS NULL));
        GO
        CREATE PROCEDURE dbo.DeclareByA @p INT = NULL AS DECLARE @x INT = (SELECT COUNT(*) FROM dbo.Wide WHERE (A = @p OR @p IS NULL));
        GO
        CREATE PROCEDURE dbo.IfByA @p INT = NULL AS IF EXISTS (SELECT 1 FROM dbo.Wide WHERE (A = @p OR @p IS NULL)) SELECT 1;
        GO
        CREATE PROCEDURE dbo.CursorByA @p INT = NULL AS
            DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT Id FROM dbo.Wide WHERE (A = @p OR @p IS NULL);
            OPEN c; FETCH NEXT FROM c; CLOSE c; DEALLOCATE c;
        GO
        CREATE PROCEDURE dbo.TableVariableByA @p INT = NULL AS DECLARE @t TABLE (Id INT); INSERT @t SELECT Id FROM dbo.Wide WHERE (A = @p OR @p IS NULL);
        GO
        """;

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(Ddl, _databaseName);
    }

    public async Task DisposeAsync() =>
        await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private async Task<long> LogicalReadsAsync(int compatibilityLevel, string statement, string table = "Wide")
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();

        await using (var setup = new SqlCommand(
            $"ALTER DATABASE [{_databaseName}] SET COMPATIBILITY_LEVEL = {compatibilityLevel}; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE; SET STATISTICS IO ON;", connection))
        {
            await setup.ExecuteNonQueryAsync();
        }

        long reads = 0;
        connection.InfoMessage += (_, e) =>
        {
            foreach (System.Text.RegularExpressions.Match match in LogicalReads().Matches(e.Message))
            {
                if (match.Groups[1].Value == table)
                {
                    reads += long.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
        };

        await using var call = new SqlCommand(statement, connection);
        await using (var reader = await call.ExecuteReaderAsync())
        {
            while (await reader.NextResultAsync())
            {
            }
        }

        return reads;
    }

    [Theory]
    [InlineData("dbo.FindByA", true)]
    [InlineData("dbo.AssignByA", false)]
    [InlineData("dbo.SetByA", false)]
    [InlineData("dbo.DeclareByA", false)]
    [InlineData("dbo.IfByA", false)]
    [InlineData("dbo.CursorByA", false)]
    [InlineData("dbo.TableVariableByA", false)]
    public async Task AtCompat170_OnlySomeStatementKindsGetAPlanPerBranch(string procedure, bool dispatched)
    {
        Assert.Equal(dispatched, await PlanDispatchesOnOptionalParameterAsync(170, $"EXEC {procedure} @p = 7;"));
    }

    [Fact]
    public async Task DisablingTheDatabaseScopedOptimization_MakesCompat170ScanLikeTheOlderLevels()
    {
        var enabled = await LogicalReadsAsync(170, "EXEC dbo.FindByA @p = 7;");

        await using (var connection = new SqlConnection(Options.BuildConnectionString(_databaseName)))
        {
            await connection.OpenAsync();
            await using var off = new SqlCommand("ALTER DATABASE SCOPED CONFIGURATION SET OPTIONAL_PARAMETER_OPTIMIZATION = OFF;", connection);
            await off.ExecuteNonQueryAsync();
        }

        var disabled = await LogicalReadsAsync(170, "EXEC dbo.FindByA @p = 7;");

        Assert.True(disabled > enabled * 5, $"optimization on read {enabled} pages, off read {disabled}");
    }

    [Fact]
    public async Task SelectiveCallOnAProcedureParameter_ScansAtCompat150_ButSeeksAtCompat170()
    {
        var before = await LogicalReadsAsync(150, "EXEC dbo.FindByA @p = 7;");
        var after = await LogicalReadsAsync(170, "EXEC dbo.FindByA @p = 7;");

        Assert.True(before > after * 5, $"compat 150 read {before} pages, compat 170 read {after}");
    }

    private async Task<bool> PlanDispatchesOnOptionalParameterAsync(int compatibilityLevel, string statement)
    {
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();

        await using (var setup = new SqlCommand(
            $"ALTER DATABASE [{_databaseName}] SET COMPATIBILITY_LEVEL = {compatibilityLevel}; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE; SET STATISTICS XML ON;", connection))
        {
            await setup.ExecuteNonQueryAsync();
        }

        await using var call = new SqlCommand(statement, connection);
        await using var reader = await call.ExecuteReaderAsync();
        var dispatched = false;
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount > 0 && reader.GetValue(0) is string text && text.Contains("OptionalParameterPredicate", StringComparison.Ordinal))
                {
                    dispatched = true;
                }
            }
        }
        while (await reader.NextResultAsync());

        return dispatched;
    }

    [Theory]
    [InlineData("UpdateByA")]
    [InlineData("DeleteByA")]
    [InlineData("InsertSelectByA")]
    public async Task ModificationOnAProcedureParameter_IsDispatchedOnTheOptionalParameterAtCompat170Only(string procedure)
    {
        var statement = $"BEGIN TRAN; EXEC dbo.{procedure} @p = 7; ROLLBACK;";

        Assert.False(await PlanDispatchesOnOptionalParameterAsync(150, statement));
        Assert.True(await PlanDispatchesOnOptionalParameterAsync(170, statement));
    }

    [Fact]
    public async Task SecondOptionalParameterOnTheStatement_LeavesOneCallScanningAtCompat170_AndBothAreReported()
    {
        var byA = await LogicalReadsAsync(170, "EXEC dbo.FindByEither @a = 7; EXEC dbo.FindByEither @b = 7;", "Pair");
        var bothSeek = await LogicalReadsAsync(170, "EXEC dbo.FindByEither @a = 7; EXEC dbo.FindByEither @a = 8;", "Pair");

        Assert.True(byA > bothSeek * 5, $"calls on each parameter read {byA} pages, two calls on the first read {bothSeek}");

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            "ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;\nGO\n" + Ddl, Options, null);
        var reported = report.FindingsByRuleId.Values.SelectMany(group => group).OfType<CatchAllPredicateFinding>()
            .Where(f => f.SourcePath.Contains("FindByEither", StringComparison.Ordinal))
            .Select(f => f.ParameterName)
            .Order(StringComparer.Ordinal);

        Assert.Equal(["@a", "@b"], reported);
    }

    [Fact]
    public async Task SelectiveCallOnALocalVariable_StillScansAtCompat170()
    {
        var variableReads = await LogicalReadsAsync(
            170, "DECLARE @p INT = 7; SELECT Id FROM dbo.Wide WHERE (A = @p OR @p IS NULL);");
        var parameterReads = await LogicalReadsAsync(170, "EXEC dbo.FindByA @p = 7;");

        Assert.True(variableReads > parameterReads * 5, $"local variable read {variableReads} pages, parameter read {parameterReads}");
    }

    [Theory]
    [InlineData("dbo.FindInFew", "7", false)]
    [InlineData("dbo.FindInFew", "NULL", false)]
    [InlineData("dbo.FindInLopsided", "1", false)]
    [InlineData("dbo.FindInLopsided", "300000", true)]
    [InlineData("dbo.FindInLopsided", "NULL", true)]
    public async Task AtCompat170_TheRowCountAndTheFirstValueDecideTheDispatcher(string procedure, string value, bool dispatched)
    {
        Assert.Equal(dispatched, await PlanDispatchesOnOptionalParameterAsync(170, $"EXEC {procedure} @p = {value};"));
    }

    [Fact]
    public async Task ATableTheEngineBuildsNoVariantsFor_IsStillReportedAtCompat170()
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(
            "ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;\nGO\n" + Ddl, Options, null);
        var findings = report.FindingsByRuleId.Values.SelectMany(group => group).OfType<CatchAllPredicateFinding>().ToList();

        Assert.Contains(findings, finding => finding.TableQualifiedName.EndsWith("Few", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.TableQualifiedName.EndsWith("Lopsided", StringComparison.Ordinal));
        Assert.DoesNotContain(findings, finding => finding.TableQualifiedName.EndsWith("Wide", StringComparison.Ordinal)
            && finding.SourcePath.Contains("FindByA", StringComparison.Ordinal));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"Table '(\w+)'\. Scan count \d+, logical reads (\d+)")]
    private static partial System.Text.RegularExpressions.Regex LogicalReads();
}
