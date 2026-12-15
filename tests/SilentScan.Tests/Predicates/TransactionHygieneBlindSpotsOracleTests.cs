using Microsoft.Data.SqlClient;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.TransactionHygieneImplicitTransactionUnresolvedOnSomePathRuleId)]
public sealed class TransactionHygieneBlindSpotsOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.T1 (Id INT NOT NULL PRIMARY KEY);
        GO
        CREATE PROCEDURE dbo.p_explicit_transaction_leak AS
        BEGIN
            BEGIN TRANSACTION;
            UPDATE dbo.T1 SET Id = Id;
            RETURN;
        END
        GO
        CREATE PROCEDURE dbo.p_implicit_transaction_leak AS
        BEGIN
            SET IMPLICIT_TRANSACTIONS ON;
            UPDATE dbo.T1 SET Id = Id;
            RETURN;
        END
        GO
        CREATE PROCEDURE dbo.p_implicit_transaction_committed AS
        BEGIN
            SET IMPLICIT_TRANSACTIONS ON;
            UPDATE dbo.T1 SET Id = Id;
            COMMIT TRANSACTION;
            RETURN;
        END
        GO
        CREATE PROCEDURE dbo.p_implicit_transaction_drained_by_loop AS
        BEGIN
            SET IMPLICIT_TRANSACTIONS ON;
            UPDATE dbo.T1 SET Id = Id;
            WHILE @@TRANCOUNT > 0 COMMIT TRANSACTION;
            RETURN;
        END
        GO
        CREATE PROCEDURE dbo.p_implicit_transaction_no_dml AS
        BEGIN
            SET IMPLICIT_TRANSACTIONS ON;
            DECLARE @x INT = 1;
            SELECT @x;
            RETURN;
        END
        GO
        """;

    private static IReadOnlyList<TransactionHygieneFinding> Scan(string procedureBody)
    {
        var sql = $"CREATE PROCEDURE dbo.p AS\nBEGIN\n{procedureBody}\nEND";
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return TransactionHygieneScanner.Scan(result);
    }

    private new async Task<SqlConnection> OpenConnectionAsync()
    {
        var connection = new SqlConnection(Options.BuildConnectionString(DatabaseName));
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<int> ReadTranCountAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand("SELECT @@TRANCOUNT;", connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task CleanUpAnyOpenTransactionAsync(SqlConnection connection)
    {
        await using var cleanup = new SqlCommand("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;", connection);
        await cleanup.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ImplicitTransactions_UnclosedUpdate_EngineLeavesTranCountElevatedWithNoBeginTransactionInSourceAndNoWarning()
    {
        await using var connection = await OpenConnectionAsync();
        try
        {
            await using var exec = new SqlCommand("EXEC dbo.p_implicit_transaction_leak;", connection);
            await exec.ExecuteNonQueryAsync();

            Assert.Equal(1, await ReadTranCountAsync(connection));
        }
        finally
        {
            await CleanUpAnyOpenTransactionAsync(connection);
        }
    }

    [Fact]
    public async Task ExplicitTransaction_UnclosedUpdate_UnlikeTheImplicitCase_RaisesMsg266WhenTheProcedureReturns()
    {
        await using var connection = await OpenConnectionAsync();
        try
        {
            await using var exec = new SqlCommand("EXEC dbo.p_explicit_transaction_leak;", connection);
            var ex = await Assert.ThrowsAsync<SqlException>(() => exec.ExecuteNonQueryAsync());

            Assert.Equal(266, ex.Number);
        }
        finally
        {
            await CleanUpAnyOpenTransactionAsync(connection);
        }
    }

    [Fact]
    public void ImplicitTransactions_ScannerFlagsTheImplicitlyOpenedTransaction()
    {
        var findings = Scan(
            """
            SET IMPLICIT_TRANSACTIONS ON;
            UPDATE dbo.T1 SET Id = Id;
            RETURN;
            """);

        var finding = Assert.Single(findings);
        Assert.Equal(TransactionHygieneFindingKind.ImplicitTransactionUnresolvedOnSomePath, finding.Kind);
    }

    [Fact]
    public async Task ImplicitTransactions_DrainedByAWhileTranCountLoop_LeavesNothingOpenAndNeverFires()
    {
        await using var connection = await OpenConnectionAsync();

        await using var exec = new SqlCommand("EXEC dbo.p_implicit_transaction_drained_by_loop;", connection);
        await exec.ExecuteNonQueryAsync();

        Assert.Equal(0, await ReadTranCountAsync(connection));

        var findings = Scan(
            """
            SET IMPLICIT_TRANSACTIONS ON;
            UPDATE dbo.T1 SET Id = Id;
            WHILE @@TRANCOUNT > 0 COMMIT TRANSACTION;
            RETURN;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public async Task ImplicitTransactions_Committed_NeverFires()
    {
        await using var connection = await OpenConnectionAsync();

        await using var exec = new SqlCommand("EXEC dbo.p_implicit_transaction_committed;", connection);
        await exec.ExecuteNonQueryAsync();

        Assert.Equal(0, await ReadTranCountAsync(connection));

        var findings = Scan(
            """
            SET IMPLICIT_TRANSACTIONS ON;
            UPDATE dbo.T1 SET Id = Id;
            COMMIT TRANSACTION;
            RETURN;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public async Task ImplicitTransactions_NoDmlOnlyDeclareAndFromlessSelect_NeverOpensATransaction_NeverFires()
    {
        await using var connection = await OpenConnectionAsync();

        await using var exec = new SqlCommand("EXEC dbo.p_implicit_transaction_no_dml;", connection);
        await exec.ExecuteNonQueryAsync();

        Assert.Equal(0, await ReadTranCountAsync(connection));

        var findings = Scan(
            """
            SET IMPLICIT_TRANSACTIONS ON;
            DECLARE @x INT = 1;
            SELECT @x;
            RETURN;
            """);

        Assert.Empty(findings);
    }

    [Fact]
    public async Task ImplicitTransactions_NestedBeginCommitAndWhileSecondPass_LeaveTranCountElevated_MatchesSqlServer()
    {
        const string nestedBody = """
            SET IMPLICIT_TRANSACTIONS ON;
            UPDATE dbo.T1 SET Id = Id;
            BEGIN TRANSACTION;
            COMMIT TRANSACTION;
            """;

        const string whileBody = """
            DECLARE @i INT = 0;
            WHILE @i < 2
            BEGIN
                IF @i = 1
                    UPDATE dbo.T1 SET Id = Id;
                SET IMPLICIT_TRANSACTIONS ON;
                SET @i = @i + 1;
            END
            """;

        await using var connection = await OpenConnectionAsync();
        try
        {
            await using (var create = new SqlCommand(
                $"CREATE PROCEDURE dbo.p_nested_implicit AS BEGIN\n{nestedBody}\nEND", connection))
            {
                await create.ExecuteNonQueryAsync();
            }

            await using (var create2 = new SqlCommand(
                $"CREATE PROCEDURE dbo.p_while_implicit AS BEGIN\n{whileBody}\nEND", connection))
            {
                await create2.ExecuteNonQueryAsync();
            }

            await using (var exec1 = new SqlCommand("EXEC dbo.p_nested_implicit;", connection))
            {
                await exec1.ExecuteNonQueryAsync();
            }

            Assert.Equal(1, await ReadTranCountAsync(connection));
            await CleanUpAnyOpenTransactionAsync(connection);

            await using (var exec2 = new SqlCommand("EXEC dbo.p_while_implicit;", connection))
            {
                await exec2.ExecuteNonQueryAsync();
            }

            Assert.Equal(1, await ReadTranCountAsync(connection));
        }
        finally
        {
            await CleanUpAnyOpenTransactionAsync(connection);
        }

        Assert.Single(Scan(nestedBody));
        Assert.Single(Scan(whileBody));
    }

    [Fact]
    public async Task AlterIndexUnderImplicitTransactions_LeavesOpenTransactionAndScannerFlags()
    {
        const string alterIndexBody = """
            SET IMPLICIT_TRANSACTIONS ON;
            ALTER INDEX ALL ON dbo.T1 REBUILD;
            """;

        await using var connection = await OpenConnectionAsync();
        try
        {
            await using (var create = new SqlCommand(
                $"CREATE PROCEDURE dbo.p_alter_index_implicit AS BEGIN\n{alterIndexBody}\nEND", connection))
            {
                await create.ExecuteNonQueryAsync();
            }

            await using (var exec = new SqlCommand("EXEC dbo.p_alter_index_implicit;", connection))
            {
                await exec.ExecuteNonQueryAsync();
            }

            Assert.Equal(1, await ReadTranCountAsync(connection));
        }
        finally
        {
            await CleanUpAnyOpenTransactionAsync(connection);
        }

        Assert.Single(Scan(alterIndexBody));
    }

    [Theory]
    [InlineData("SELECT (SELECT COUNT(*) FROM dbo.T1);", true)]
    [InlineData("DECLARE @x INT = (SELECT COUNT(*) FROM dbo.T1);", true)]
    [InlineData("DECLARE @x INT; SET @x = (SELECT COUNT(*) FROM dbo.T1);", true)]
    [InlineData("SELECT Id FROM dbo.T1 UNION ALL SELECT Id FROM dbo.T1;", true)]
    [InlineData("DECLARE @t TABLE (a INT); SELECT a FROM @t;", true)]
    [InlineData("SELECT 1 AS a INTO #z;", true)]
    [InlineData("SELECT 1 AS a;", false)]
    [InlineData("SELECT a FROM (VALUES (1)) v(a) UNION SELECT 2;", false)]
    [InlineData("DECLARE @x INT = 1; IF EXISTS (SELECT 1 FROM dbo.T1) SET @x = 2;", false)]
    [InlineData("SELECT value FROM STRING_SPLIT('a,b', ',');", false)]
    [InlineData("WITH c AS (SELECT 1 AS a) SELECT a FROM c;", false)]
    public async Task QueryStatementThatReadsATableAnywhere_StartsAnImplicitTransaction_AndScannerAgrees(string statement, bool opens)
    {
        await using var connection = await OpenConnectionAsync();
        try
        {
            await using (var command = new SqlCommand($"SET IMPLICIT_TRANSACTIONS ON; {statement}", connection))
            {
                await command.ExecuteNonQueryAsync();
            }

            Assert.Equal(opens ? 1 : 0, await ReadTranCountAsync(connection));
        }
        finally
        {
            await CleanUpAnyOpenTransactionAsync(connection);
        }

        Assert.Equal(opens, Scan($"SET IMPLICIT_TRANSACTIONS ON; {statement} RETURN;").Count == 1);
    }
}
