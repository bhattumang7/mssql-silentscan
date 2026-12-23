using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using Xunit;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
public sealed class AlterTableCompilationOracleTests(CreateTableCompilationDatabase database)
    : IClassFixture<CreateTableCompilationDatabase>
{
    [Theory]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD c int;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD c int NOT NULL DEFAULT 1;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD c AS a + 1;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD c AS a + 1 PERSISTED;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD c int IDENTITY(1, 1);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD CONSTRAINT p PRIMARY KEY (a);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD CONSTRAINT u UNIQUE (b);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD CONSTRAINT k CHECK (a > 0);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD CONSTRAINT d DEFAULT 5 FOR b;")]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int IDENTITY, c uniqueidentifier ROWGUIDCOL);", "INSERT t(a, c) VALUES (1, NEWID()), (2, NEWID());", "ALTER TABLE t ADD d int NULL;")]
    [InlineData("CREATE TABLE t(a int, INDEX c CLUSTERED COLUMNSTORE);", "INSERT t(a) VALUES (1), (2);", "ALTER TABLE t ADD d int NULL;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD a int;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD A AS b + 1;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD c int, c int;")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD CONSTRAINT p PRIMARY KEY (b);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD CONSTRAINT u UNIQUE (zz);")]
    [InlineData("CREATE TABLE t(a int NOT NULL, b int NULL);", "INSERT t(a, b) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD c int PRIMARY KEY, d int PRIMARY KEY;")]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int IDENTITY, c uniqueidentifier ROWGUIDCOL);", "INSERT t(a, c) VALUES (1, NEWID()), (2, NEWID());", "ALTER TABLE t ADD CONSTRAINT q PRIMARY KEY (a);")]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int IDENTITY, c uniqueidentifier ROWGUIDCOL);", "INSERT t(a, c) VALUES (1, NEWID()), (2, NEWID());", "ALTER TABLE t ADD d int IDENTITY;")]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int IDENTITY, c uniqueidentifier ROWGUIDCOL);", "INSERT t(a, c) VALUES (1, NEWID()), (2, NEWID());", "ALTER TABLE t ADD d uniqueidentifier ROWGUIDCOL;")]
    [InlineData("CREATE TABLE t(a int, INDEX c CLUSTERED COLUMNSTORE);", "INSERT t(a) VALUES (1), (2);", "ALTER TABLE t ADD d sql_variant;")]
    [InlineData("CREATE TABLE t(a int, INDEX c CLUSTERED COLUMNSTORE);", "INSERT t(a) VALUES (1), (2);", "ALTER TABLE t ADD d AS a + 1 PERSISTED;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "INSERT t(b, e) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD CONSTRAINT x DEFAULT 5 FOR zz;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "INSERT t(b, e) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD DEFAULT 5 FOR d;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "INSERT t(b, e) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD DEFAULT 5 FOR c;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "INSERT t(b, e) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD DEFAULT 5 FOR a;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "INSERT t(b, e) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD DEFAULT 5 FOR b;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "INSERT t(b, e) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD DEFAULT 5 FOR e, DEFAULT 6 FOR E;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, c rowversion, d AS b + 1, e int, f uniqueidentifier);", "INSERT t(b, e) VALUES (1, 1), (2, 2);", "ALTER TABLE t ADD DEFAULT ISNULL(NEWSEQUENTIALID(), NEWID()) FOR f;")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR e;")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT NEWID() FOR e;")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR v;")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT CAST(NEWSEQUENTIALID() AS varchar(40)) FOR v;")]
    [InlineData("CREATE TABLE t(e int, v varchar(40), g uniqueidentifier);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR g;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT (NEWSEQUENTIALID()) FOR g;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT ISNULL(NEWSEQUENTIALID(), NEWID()) FOR g;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT ISNULL(NEWSEQUENTIALID(), NEWID()) FOR e;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT CAST(NEWSEQUENTIALID() AS varchar(40)) FOR e;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT (NEWSEQUENTIALID()) FOR v;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR x;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT NEWSEQUENTIALID() FOR b;")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int NULL DEFAULT 1, e int, v varchar(40), g uniqueidentifier, x xml);", "INSERT t(e) VALUES (1), (2);", "ALTER TABLE t ADD DEFAULT NEWID() FOR a;")]
    public async Task AlterTableAddMatchesTheServer(string table, string rows, string sql)
    {
        var engine = EngineNumber(table, sql);
        Assert.Equal(engine, await ServerNumber(table, null, sql));
        Assert.Equal(engine, await ServerNumber(table, rows, sql));
    }

    [Fact]
    public async Task NotNullColumnWithoutDefaultFailsOnlyAtExecution()
    {
        const string table = "CREATE TABLE t(a int NOT NULL, b int NULL);";
        const string sql = "ALTER TABLE t ADD c int NOT NULL;";
        Assert.Equal(0, EngineNumber(table, sql));
        Assert.Equal(0, await ServerNumber(table, null, sql));
        Assert.Equal(4901, await ServerNumber(table, "INSERT t(a, b) VALUES (1, 1), (2, 2);", sql));
    }

    private async Task<int> ServerNumber(string table, string? rows, string sql)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var create = new SqlCommand($"DROP TABLE IF EXISTS t; {table}", connection);
        await create.ExecuteNonQueryAsync();
        if (rows is not null)
        {
            await using var insert = new SqlCommand(rows, connection);
            await insert.ExecuteNonQueryAsync();
        }

        await using var command = new SqlCommand(sql, connection);
        try
        {
            await command.ExecuteNonQueryAsync();
            return 0;
        }
        catch (SqlException exception)
        {
            return exception.Number;
        }
    }

    private static int EngineNumber(string table, string sql)
    {
        var binder = new DdlStatementBinder(
            new BindSession { Settings = new BindSettings { LedgerDatabase = false } },
            StringComparer.OrdinalIgnoreCase)
        {
            AnsiNullDefaultOn = true,
        };
        var statements = ((TSqlScript)SqlScriptParser.ParseText("ddl.sql", $"{table}\n{sql}").Fragment!).Batches[0].Statements;
        Assert.Throws<NotSupportedException>(() => binder.Bind(statements[0]));
        try
        {
            binder.Bind(statements[1]);
        }
        catch (EngineErrorException raised)
        {
            return raised.Number;
        }
        catch (NotSupportedException stopped) when (stopped.Message is "TableAlterExecution is not ported.")
        {
            return 0;
        }

        return 0;
    }
}
