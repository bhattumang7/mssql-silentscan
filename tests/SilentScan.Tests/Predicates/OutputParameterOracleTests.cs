using Microsoft.Data.SqlClient;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.OutputParameterRuleId)]
public sealed class OutputParameterOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE PROCEDURE dbo.p_never_assigns @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            IF (1 = 0) SET @x = 42;
        END
        GO
        CREATE PROCEDURE dbo.p_always_assigns @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            SET @x = 42;
        END
        GO
        CREATE PROCEDURE dbo.p_conditional_select_assigns @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @T TABLE (Id INT, Val INT);
            SELECT @x = Val FROM @T WHERE Id = 1;
        END
        GO
        CREATE PROCEDURE dbo.p_conditional_aggregate_assigns @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @T TABLE (Id INT, Val INT);
            SELECT @x = SUM(Val) FROM @T WHERE Id = 1;
        END
        GO
        CREATE PROCEDURE dbo.p_status_seven AS RETURN 7;
        GO
        CREATE PROCEDURE dbo.p_narrow_never_assigns @s VARCHAR(3) OUTPUT, @d DECIMAL(9,1) OUTPUT, @n NVARCHAR(2) OUTPUT AS RETURN;
        GO
        CREATE PROCEDURE dbo.p_return_status_assigns @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            EXEC @x = dbo.p_status_seven;
        END
        GO
        CREATE PROCEDURE dbo.p_assign_in_try_swallowing_catch @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            BEGIN TRY
                SET @x = 42;
            END TRY
            BEGIN CATCH
                DECLARE @message NVARCHAR(2048) = ERROR_MESSAGE();
            END CATCH
        END
        GO
        CREATE PROCEDURE dbo.p_throw_before_assign @x INT OUTPUT, @fail BIT AS
        BEGIN
            SET NOCOUNT ON;
            BEGIN TRY
                IF (@fail = 1) THROW 50001, 'boom', 1;
                SET @x = 42;
            END TRY
            BEGIN CATCH
                DECLARE @message NVARCHAR(2048) = ERROR_MESSAGE();
            END CATCH
        END
        GO
        CREATE PROCEDURE dbo.p_throw_after_assign @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            BEGIN TRY
                SET @x = 42;
                THROW 50001, 'boom', 1;
            END TRY
            BEGIN CATCH
                DECLARE @message NVARCHAR(2048) = ERROR_MESSAGE();
            END CATCH
        END
        GO
        CREATE PROCEDURE dbo.p_break_before_return @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @i INT = 0;
            WHILE @i = 0
            BEGIN
                BREAK;
                RETURN;
            END
            SET @x = 42;
        END
        GO
        CREATE PROCEDURE dbo.p_break_before_assign @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @i INT = 0;
            WHILE @i = 0
            BEGIN
                BREAK;
                SET @x = 42;
            END
        END
        GO
        CREATE PROCEDURE dbo.p_raiserror_before_return @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            BEGIN TRY
                RAISERROR('boom', 16, 1);
                RETURN;
            END TRY
            BEGIN CATCH
                SET @x = 7;
            END CATCH
        END
        GO
        CREATE TABLE dbo.CatchRan (Id INT);
        GO
        CREATE PROCEDURE dbo.p_fatal_raiserror_in_try @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            BEGIN TRY
                RAISERROR('boom', 20, 1) WITH LOG;
                RETURN;
            END TRY
            BEGIN CATCH
                INSERT dbo.CatchRan VALUES (1);
            END CATCH
        END
        GO
        CREATE PROCEDURE dbo.p_severe_raiserror_without_log @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            BEGIN TRY
                RAISERROR('boom', 20, 1);
                RETURN;
            END TRY
            BEGIN CATCH
                SET @x = 7;
            END CATCH
        END
        GO
        CREATE PROCEDURE dbo.p_fetch_no_row @x INT OUTPUT AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @T TABLE (Val INT);
            DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT Val FROM @T;
            OPEN c;
            FETCH NEXT FROM c INTO @x;
            CLOSE c;
            DEALLOCATE c;
        END
        GO
        """;

    private new async Task<SqlConnection> OpenConnectionAsync()
    {
        var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        return connection;
    }

    [Fact]
    public async Task NeverAssignedOutputParameter_LeavesCallerVariableAtItsPriorRealValue_NotNull()
    {
        await using var connection = await OpenConnectionAsync();

        await using var command = new SqlCommand(
            "DECLARE @caller INT = 999; EXEC dbo.p_never_assigns @x = @caller OUTPUT; SELECT @caller;",
            connection);
        var result = await command.ExecuteScalarAsync();

        Assert.Equal(999, (int)result!);
    }

    [Fact]
    public async Task NeverAssignedOutputParameter_LeavesCallerVariableNull_WhenItStartedNull()
    {
        await using var connection = await OpenConnectionAsync();

        await using var command = new SqlCommand(
            "DECLARE @caller INT = NULL; EXEC dbo.p_never_assigns @x = @caller OUTPUT; SELECT @caller;",
            connection);
        var result = await command.ExecuteScalarAsync();

        Assert.True(result is null or DBNull);
    }

    [Fact]
    public async Task UnassignedOutputParameterNarrowerThanTheCallerVariable_ReturnsTheCallerValueCutOrRoundedToTheParameterType_AndScannerFlagsEachParameter()
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new SqlCommand(
            "DECLARE @s VARCHAR(20) = 'abcdefgh', @d DECIMAL(9,4) = 1.2345, @n NVARCHAR(10) = N'xyz123'; EXEC dbo.p_narrow_never_assigns @s OUTPUT, @d OUTPUT, @n OUTPUT; SELECT @s, CAST(@d AS VARCHAR(20)), @n;",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("abc", reader.GetString(0));
        Assert.Equal("1.2000", reader.GetString(1));
        Assert.Equal("xy", reader.GetString(2));

        var result = SqlScriptParser.ParseText("test.sql", "CREATE PROCEDURE dbo.p @s VARCHAR(3) OUTPUT, @d DECIMAL(9,1) OUTPUT, @n NVARCHAR(2) OUTPUT AS RETURN;");
        Assert.False(result.HasErrors);
        Assert.Equal(["@d", "@n", "@s"], OutputParameterScanner.Scan(result).Select(f => f.ParameterName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AlwaysAssignedOutputParameter_OverwritesWhateverTheCallerHeldBefore()
    {
        await using var connection = await OpenConnectionAsync();

        await using var command = new SqlCommand(
            "DECLARE @caller INT = 999; EXEC dbo.p_always_assigns @x = @caller OUTPUT; SELECT @caller;",
            connection);
        var result = await command.ExecuteScalarAsync();

        Assert.Equal(42, (int)result!);
    }

    [Fact]
    public async Task ConditionalNonAggregateSelectAssignment_ZeroMatchingRows_LeavesCallerVariableAtItsPriorRealValue_AndScannerNowFlagsSoleAssignment()
    {
        await using var connection = await OpenConnectionAsync();

        await using var command = new SqlCommand(
            "DECLARE @caller INT = 42; EXEC dbo.p_conditional_select_assigns @x = @caller OUTPUT; SELECT @caller;",
            connection);
        var result = await command.ExecuteScalarAsync();

        Assert.Equal(42, (int)result!);

        var findings = Scan(
            """
            DECLARE @T TABLE (Id INT, Val INT);
            SELECT @x = Val FROM @T WHERE Id = 1;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal("@x", finding.ParameterName);
    }

    [Fact]
    public async Task ConditionalAggregateSelectAssignment_ZeroMatchingRows_StillAssignsNull_AndScannerStillDoesNotFlagSoleAssignment()
    {
        await using var connection = await OpenConnectionAsync();

        await using var command = new SqlCommand(
            "DECLARE @caller INT = 42; EXEC dbo.p_conditional_aggregate_assigns @x = @caller OUTPUT; SELECT @caller;",
            connection);
        var result = await command.ExecuteScalarAsync();

        Assert.True(result is null or DBNull);

        var findings = Scan(
            """
            DECLARE @T TABLE (Id INT, Val INT);
            SELECT @x = SUM(Val) FROM @T WHERE Id = 1;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public async Task NoFromClauseSelectSetVariable_AlwaysAssigns_AndScannerStillDoesNotFlagSoleAssignment()
    {
        await using var connection = await OpenConnectionAsync();

        await using var command = new SqlCommand(
            "DECLARE @caller INT = 999; SELECT @caller = 42; SELECT @caller;",
            connection);
        var result = await command.ExecuteScalarAsync();

        Assert.Equal(42, (int)result!);

        var findings = Scan("SELECT @x = 42;");

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData("SELECT @V = 1 WHERE @f = 1", 999, true)]
    [InlineData("SELECT @V = COUNT(*) FROM @T HAVING COUNT(*) > 5", 999, true)]
    [InlineData("SELECT TOP 0 @V = 1", 999, true)]
    [InlineData("SELECT TOP (0) @V = COUNT(*) FROM @T", 999, true)]
    [InlineData("SELECT @V = 1 WHERE 1 = 1", 1, false)]
    [InlineData("SELECT @V = 1 WHERE 1 = 2", 999, true)]
    [InlineData("SELECT @V = COUNT(*) FROM @T WHERE @f = 1", 0, false)]
    [InlineData("SELECT @V = COUNT(*) WHERE @f = 1", 0, false)]
    [InlineData("SELECT TOP 1 @V = 1", 1, false)]
    [InlineData("SELECT @V = 1", 1, false)]
    public async Task SelectAssignmentThatAWhereHavingOrTopZeroCanSkip_LeavesTheCallerVariableUnchanged_AndScannerFlagsSoleAssignmentOnlyThen(
        string assignment, int callerValueAfter, bool flagged)
    {
        const string Prelude = "DECLARE @f INT = 0; DECLARE @T TABLE (Id INT); INSERT INTO @T VALUES (1), (2); ";

        Assert.Equal(callerValueAfter, await CallerValueAfterAsync(Prelude + assignment.Replace("@V", "@caller", StringComparison.Ordinal)));

        var findings = Scan("DECLARE @f INT = 0; DECLARE @T TABLE (Id INT); " + assignment.Replace("@V", "@x", StringComparison.Ordinal) + ";");

        Assert.Equal(flagged, findings.Count == 1);
    }

    private async Task<object?> CallerValueAfterAsync(string call)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new SqlCommand($"DECLARE @caller INT = 999; {call}; SELECT @caller;", connection);
        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    [Fact]
    public async Task ExecReturnStatusIntoOutputParameter_OverwritesCallerVariable_AndScannerDoesNotFlagIt()
    {
        Assert.Equal(7, await CallerValueAfterAsync("EXEC dbo.p_return_status_assigns @x = @caller OUTPUT"));
        Assert.Equal(999, await CallerValueAfterAsync("EXEC dbo.p_never_assigns @x = @caller OUTPUT"));

        Assert.Empty(Scan("EXEC @x = dbo.p_status_seven;"));
        Assert.Single(Scan("EXEC dbo.p_status_seven;"));
    }

    [Fact]
    public async Task TryBodyThatCompletesWithoutError_NeverRunsCatch_AssignedValueReachesCaller_AndScannerDoesNotFlagIt()
    {
        Assert.Equal(42, await CallerValueAfterAsync("EXEC dbo.p_assign_in_try_swallowing_catch @x = @caller OUTPUT"));

        Assert.Empty(Scan(
            """
            BEGIN TRY
                SET @x = 42;
            END TRY
            BEGIN CATCH
                DECLARE @message NVARCHAR(2048) = ERROR_MESSAGE();
            END CATCH
            """));
    }

    [Fact]
    public async Task ThrowBeforeAssignmentInTry_LeavesCallerVariableUnchanged_NoThrowControlAssigns_AndScannerFlagsOnlyTheFormer()
    {
        Assert.Equal(999, await CallerValueAfterAsync("EXEC dbo.p_throw_before_assign @x = @caller OUTPUT, @fail = 1"));
        Assert.Equal(42, await CallerValueAfterAsync("EXEC dbo.p_throw_before_assign @x = @caller OUTPUT, @fail = 0"));
        Assert.Equal(42, await CallerValueAfterAsync("EXEC dbo.p_throw_after_assign @x = @caller OUTPUT"));

        Assert.Single(Scan(
            """
            BEGIN TRY
                IF (@fail = 1) THROW 50001, 'boom', 1;
                SET @x = 42;
            END TRY
            BEGIN CATCH
                DECLARE @message NVARCHAR(2048) = ERROR_MESSAGE();
            END CATCH
            """));
        Assert.Empty(Scan(
            """
            BEGIN TRY
                SET @x = 42;
                THROW 50001, 'boom', 1;
            END TRY
            BEGIN CATCH
                DECLARE @message NVARCHAR(2048) = ERROR_MESSAGE();
            END CATCH
            """));
    }

    private static IReadOnlyList<OutputParameterFinding> Scan(string procedureBody)
    {
        var sql = $"CREATE PROCEDURE dbo.p @x INT OUTPUT AS\nBEGIN\n{procedureBody}\nEND";
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return OutputParameterScanner.Scan(result);
    }

    [Fact]
    public async Task BreakLeavesTheLoopBeforeAnyLaterStatementOfItsBody()
    {
        Assert.Equal(42, await CallerValueAfterAsync("EXEC dbo.p_break_before_return @x = @caller OUTPUT"));
        Assert.Equal(999, await CallerValueAfterAsync("EXEC dbo.p_break_before_assign @x = @caller OUTPUT"));

        Assert.Empty(Scan("WHILE @x IS NULL BEGIN BREAK; RETURN; END SET @x = 42;"));
        Assert.Single(Scan("WHILE @x IS NULL BEGIN BREAK; SET @x = 42; END"));
    }

    [Fact]
    public async Task RaiserrorInsideTryJumpsToCatchBeforeAnyLaterStatement()
    {
        Assert.Equal(7, await CallerValueAfterAsync("EXEC dbo.p_raiserror_before_return @x = @caller OUTPUT"));

        Assert.Empty(Scan("BEGIN TRY RAISERROR('boom', 16, 1); RETURN; END TRY BEGIN CATCH SET @x = 7; END CATCH"));
        Assert.Single(Scan("BEGIN TRY RAISERROR('note', 10, 1); RETURN; END TRY BEGIN CATCH SET @x = 7; END CATCH"));
    }

    [Fact]
    public async Task FatalRaiserrorEndsTheConnectionWithoutEnteringCatchOrReturning()
    {
        await using (var doomed = await OpenConnectionAsync())
        {
            await using var command = new SqlCommand("DECLARE @caller INT; EXEC dbo.p_fatal_raiserror_in_try @x = @caller OUTPUT;", doomed);
            var error = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());
            Assert.Equal(20, error.Class);
            Assert.Equal(System.Data.ConnectionState.Closed, doomed.State);
        }

        await using var connection = await OpenConnectionAsync();
        await using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.CatchRan;", connection);
        Assert.Equal(0, (int)(await count.ExecuteScalarAsync())!);
        Assert.Equal(7, await CallerValueAfterAsync("EXEC dbo.p_severe_raiserror_without_log @x = @caller OUTPUT"));

        Assert.Empty(Scan("BEGIN TRY RAISERROR('boom', 20, 1) WITH LOG; RETURN; END TRY BEGIN CATCH PRINT 1; END CATCH SET @x = 1;"));
        Assert.Empty(Scan("IF @x IS NULL BEGIN RAISERROR('boom', 20, 1) WITH LOG; RETURN; END SET @x = 1;"));
        Assert.Empty(Scan("BEGIN TRY RAISERROR('boom', 20, 1); RETURN; END TRY BEGIN CATCH SET @x = 7; END CATCH"));
    }

    [Fact]
    public async Task FetchWithNoRowLeavesTheTargetUnchanged()
    {
        Assert.Equal(999, await CallerValueAfterAsync("EXEC dbo.p_fetch_no_row @x = @caller OUTPUT"));

        Assert.Single(Scan("DECLARE c CURSOR LOCAL FOR SELECT Val FROM dbo.T; OPEN c; FETCH c INTO @x; CLOSE c; DEALLOCATE c;"));
        Assert.Empty(Scan("DECLARE c CURSOR LOCAL FOR SELECT 7; OPEN c; FETCH c INTO @x; CLOSE c; DEALLOCATE c;"));
    }
}
