using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Optimizer;

public sealed class CreateTableCompilationDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private string database = "";

    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        database = await BlankDatabasePool.Shared.RentAsync(Options, null, null);
        ConnectionString = Options.BuildConnectionString(database);
    }

    public async Task DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await BlankDatabasePool.Shared.ReturnAsync(database);
    }
}

[Trait("Category", "Oracle")]
public sealed class CreateTableCompilationOracleTests(CreateTableCompilationDatabase database)
    : IClassFixture<CreateTableCompilationDatabase>
{
    [Theory]
    [InlineData("CREATE TABLE t(a int NOT NULL, b nvarchar(4000), c decimal(38, 38), d time(7), e float(53), f sql_variant);")]
    [InlineData("CREATE TABLE t(a int IDENTITY(1, 1), b uniqueidentifier ROWGUIDCOL, c rowversion);")]
    [InlineData("CREATE TABLE t(a tinyint IDENTITY(255, 1));")]
    [InlineData("CREATE TABLE t(a smallint IDENTITY(-32768, -1));")]
    [InlineData("CREATE TABLE t(a decimal(3, 0) IDENTITY(-999, 999));")]
    [InlineData("CREATE TABLE t(a int NOT NULL PRIMARY KEY, b int CHECK (b > 0) CONSTRAINT d DEFAULT 1);")]
    [InlineData("CREATE TABLE #t(a int);")]
    [InlineData("CREATE TABLE t(a int, A int);")]
    [InlineData("CREATE TABLE t(a varchar(10) IDENTITY);")]
    [InlineData("CREATE TABLE t(a decimal(5, 2) IDENTITY);")]
    [InlineData("CREATE TABLE t(a int IDENTITY, b int IDENTITY);")]
    [InlineData("CREATE TABLE t(a int IDENTITY(1, 0));")]
    [InlineData("CREATE TABLE t(a tinyint IDENTITY(256, 1));")]
    [InlineData("CREATE TABLE t(a tinyint IDENTITY(1, -1));")]
    [InlineData("CREATE TABLE t(a decimal(3, 0) IDENTITY(1000, 1));")]
    [InlineData("CREATE TABLE t(a int ROWGUIDCOL);")]
    [InlineData("CREATE TABLE t(a rowversion, b timestamp);")]
    [InlineData("CREATE TABLE t(a int NULL IDENTITY);")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY, b int PRIMARY KEY);")]
    [InlineData("CREATE TABLE t(a varchar(9000));")]
    [InlineData("CREATE TABLE t(a int, b int, a int IDENTITY);")]
    [InlineData("CREATE TABLE t(a varchar(10) IDENTITY, b uniqueidentifier, b int);")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY, b int UNIQUE, c int, INDEX i (c, b));")]
    [InlineData("CREATE TABLE t(a int, b AS a + 1 PERSISTED PRIMARY KEY);")]
    [InlineData("CREATE TABLE t(a int, b AS ISNULL(a, 0) PRIMARY KEY);")]
    [InlineData("CREATE TABLE t(a int, b AS a UNIQUE);")]
    [InlineData("CREATE TABLE t(a int, b AS a PERSISTED NOT NULL);")]
    [InlineData("CREATE TABLE t(a nvarchar(max), b xml, c sysname, d hierarchyid PRIMARY KEY) TEXTIMAGE_ON [PRIMARY];")]
    [InlineData("CREATE TABLE t(a int NULL PRIMARY KEY);")]
    [InlineData("CREATE TABLE t(a int, PRIMARY KEY (zz));")]
    [InlineData("CREATE TABLE t(a int, INDEX i (zz));")]
    [InlineData("CREATE TABLE t(a varchar(max) PRIMARY KEY);")]
    [InlineData("CREATE TABLE t(a xml UNIQUE);")]
    [InlineData("CREATE TABLE t(a geometry, INDEX i (a));")]
    [InlineData("CREATE TABLE t(a int, b int, PRIMARY KEY (a, A));")]
    [InlineData("CREATE TABLE t(a int, b AS a + 1 PRIMARY KEY);")]
    [InlineData("CREATE TABLE t(a int, b AS a, c AS b + 1);")]
    [InlineData("CREATE TABLE t(a int, b AS zz);")]
    [InlineData("CREATE TABLE t(a int, b AS b);")]
    [InlineData("CREATE TABLE t(a int, a AS 1);")]
    [InlineData("CREATE TABLE t(a int) TEXTIMAGE_ON [PRIMARY];")]
    [InlineData("CREATE TABLE t(a sysname(10));")]
    [InlineData("CREATE TABLE t(a AS 1);")]
    [InlineData("CREATE TABLE t(a AS 1, a AS 2);")]
    [InlineData("CREATE TABLE t(a nvarchar(4001));")]
    [InlineData("CREATE TABLE t(a decimal(39, 2));")]
    [InlineData("CREATE TABLE t(a float(54));")]
    [InlineData("CREATE TABLE t(a int COLLATE Latin1_General_CI_AS);")]
    [InlineData("CREATE TABLE t(a int, b AS SUM(a));")]
    [InlineData("CREATE TABLE t(a int) FILESTREAM_ON [PRIMARY];")]
    [InlineData("CREATE TABLE t(a int, INDEX i (a) WITH (IGNORE_DUP_KEY = ON));")]
    [InlineData("CREATE TABLE t(a int, b AS GETDATE() PERSISTED);")]
    [InlineData("CREATE TABLE t(a int, b AS RAND() PERSISTED);")]
    [InlineData("CREATE TABLE t(a int, b AS DATEPART(weekday, GETDATE()) PERSISTED);")]
    [InlineData("CREATE TABLE t(a datetime, b AS DATEPART(weekday, a) PERSISTED);")]
    [InlineData("CREATE TABLE t(a varchar(30), b AS CAST(a AS datetime) PERSISTED);")]
    [InlineData("CREATE TABLE t(a varchar(30), b AS CONVERT(datetime, a, 100) PERSISTED);")]
    [InlineData("CREATE TABLE t(a datetime, b AS CONVERT(varchar(30), a) PERSISTED);")]
    [InlineData("CREATE TABLE t(a datetime, b AS DATEDIFF(day, '20000101', a) PERSISTED);")]
    [InlineData("CREATE TABLE t(a sql_variant, b AS CAST(a AS int) PERSISTED);")]
    [InlineData("CREATE TABLE t(a int, b AS GETDATE() UNIQUE);")]
    [InlineData("CREATE TABLE t(a int, b AS GETDATE(), INDEX i (b));")]
    [InlineData("CREATE TABLE t(a float, b AS a * 2 UNIQUE);")]
    [InlineData("CREATE TABLE t(a int, b AS CAST(a AS bigint) PERSISTED);")]
    [InlineData("CREATE TABLE t(a float, b AS a * 2 PERSISTED UNIQUE);")]
    [InlineData("CREATE TABLE t(a datetime, b AS CONVERT(varchar(30), a, 112) PERSISTED);")]
    [InlineData("CREATE TABLE t(a date, b AS CAST(a AS varchar(30)) PERSISTED);")]
    [InlineData("CREATE TABLE t(a varchar(30), b AS CONVERT(date, a, 23) PERSISTED);")]
    [InlineData("CREATE TABLE t(a int, b AS GETDATE());")]
    [InlineData("CREATE TABLE t(a int, b AS RAND(1) PERSISTED);")]
    [InlineData("CREATE TABLE t(a int PRIMARY KEY WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, IGNORE_DUP_KEY = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, FILLFACTOR = 90) ON [PRIMARY]) ON [PRIMARY];")]
    public async Task TheFirstErrorNumberMatchesTheServer(string sql) => await Compare(sql);

    [Theory]
    [InlineData(1024)]
    [InlineData(1025)]
    public async Task TheColumnLimitMatchesTheServer(int count) =>
        await Compare($"CREATE TABLE t({string.Join(", ", Enumerable.Range(0, count).Select(i => $"c{i} int"))});");

    [Theory]
    [InlineData("date")]
    [InlineData("datetime")]
    [InlineData("datetime2")]
    [InlineData("smalldatetime")]
    [InlineData("time")]
    [InlineData("datetimeoffset")]
    public async Task DateConversionDeterminismMatchesTheServer(string type)
    {
        var expressions = new[]
        {
            (Source: type, Expression: "CONVERT(varchar(40), a, 0)"),
            (Source: type, Expression: "CONVERT(varchar(40), a, 121)"),
            (Source: type, Expression: "CAST(a AS varchar(40))"),
            (Source: "varchar(40)", Expression: $"CONVERT({type}, a, 0)"),
            (Source: "varchar(40)", Expression: $"CONVERT({type}, a, 121)"),
            (Source: "varchar(40)", Expression: $"CAST(a AS {type})"),
        };
        foreach (var (source, expression) in expressions)
        {
            await Compare($"CREATE TABLE t(a {source}, b AS {expression} PERSISTED);");
        }
    }

    [Theory]
    [InlineData("QUOTED_IDENTIFIER", "OFF", "CREATE TABLE t(a int, b AS a PERSISTED);")]
    [InlineData("QUOTED_IDENTIFIER", "OFF", "CREATE TABLE t(a int, b AS GETDATE() PERSISTED);")]
    [InlineData("QUOTED_IDENTIFIER", "OFF", "CREATE TABLE t(a int, b AS a UNIQUE);")]
    [InlineData("NUMERIC_ROUNDABORT", "ON", "CREATE TABLE t(a int, b AS a PERSISTED);")]
    [InlineData("ANSI_NULLS", "OFF", "CREATE TABLE t(a int, b AS a UNIQUE);")]
    [InlineData("ANSI_NULLS", "OFF", "CREATE TABLE t(a int, b AS a PERSISTED);")]
    public async Task SetOptionErrorsMatchTheServer(string option, string value, string sql) =>
        Assert.Equal(await ServerNumber(sql, $"SET {option} {value};"), EngineNumber(sql, option));

    private async Task Compare(string sql) => Assert.Equal(await ServerNumber(sql), EngineNumber(sql));

    private async Task<int> ServerNumber(string sql, string? setStatement = null)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        if (setStatement is not null)
        {
            await using var set = new SqlCommand(setStatement, connection);
            await set.ExecuteNonQueryAsync();
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = new SqlCommand(sql, connection, transaction);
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

    private static int EngineNumber(string sql, params string[] incorrectSetOptions)
    {
        var binder = new DdlStatementBinder(
            new BindSession { Settings = new BindSettings { LedgerDatabase = false } },
            StringComparer.OrdinalIgnoreCase)
        {
            AnsiNullDefaultOn = true,
            IncorrectSetOptions = incorrectSetOptions,
        };
        var script = (TSqlScript)SqlScriptParser.ParseText("ddl.sql", sql).Fragment!;
        try
        {
            binder.Bind(script.Batches[0].Statements[0]);
        }
        catch (EngineErrorException raised)
        {
            return raised.Number;
        }
        catch (NotSupportedException stopped) when (stopped.Message is "TableCreationExecution is not ported.")
        {
            return 0;
        }

        return 0;
    }
}
