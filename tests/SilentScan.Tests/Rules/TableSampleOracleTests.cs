using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Rules;

[Trait("Category", "Oracle")]
public sealed class TableSampleOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(TableSampleOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        foreach (var statement in new[] { "CREATE TABLE dbo.ts (a int)", "CREATE VIEW dbo.vs AS SELECT a FROM dbo.ts" })
        {
            await using var command = new SqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private static SampleOperand Const(byte xvt, double value, byte scale = 0) => new(true, xvt, scale, value);

    [Fact]
    public async Task FirstError_AgreesWithTheEngineForEveryTableSampleForm()
    {
        var cases = new (string Clause, string Table, TableSampleFacts Facts)[]
        {
            ("(10 PERCENT)", "dbo.ts", new() { SizeIsPercent = true, Size = Const(0x3e, 10) }),
            ("(100 PERCENT)", "dbo.ts", new() { SizeIsPercent = true, Size = Const(0x3e, 100) }),
            ("(101 PERCENT)", "dbo.ts", new() { SizeIsPercent = true, Size = Const(0x3e, 101) }),
            ("(-1 PERCENT)", "dbo.ts", new() { SizeIsPercent = true, Size = Const(0x3e, -1) }),
            ("(0 PERCENT)", "dbo.ts", new() { SizeIsPercent = true, Size = Const(0x3e, 0) }),
            ("(10 ROWS)", "dbo.ts", new() { Size = Const(0x38, 10) }),
            ("(0 ROWS)", "dbo.ts", new() { Size = Const(0x38, 0) }),
            ("(-5 ROWS)", "dbo.ts", new() { Size = Const(0x38, -5) }),
            ("(1.5 ROWS)", "dbo.ts", new() { Size = Const(0x6c, 1.5, 1) }),
            ("(1.0 ROWS)", "dbo.ts", new() { Size = Const(0x6c, 1, 1) }),
            ("(1e0 ROWS)", "dbo.ts", new() { Size = Const(0x3e, 1) }),
            ("(5000000000 ROWS)", "dbo.ts", new() { Size = Const(0x6c, 5000000000, 0) }),
            ("('5' ROWS)", "dbo.ts", new() { Size = Const(0xa7, 5) }),
            ("(10)", "dbo.ts", new() { SizeIsPercent = true, Size = Const(0x38, 10) }),
            ("(10 ROWS) REPEATABLE (0)", "dbo.ts", new() { Size = Const(0x38, 10), Seed = Const(0x38, 0) }),
            ("(10 ROWS) REPEATABLE (-1)", "dbo.ts", new() { Size = Const(0x38, 10), Seed = Const(0x38, -1) }),
            ("(10 ROWS) REPEATABLE (1.5)", "dbo.ts", new() { Size = Const(0x38, 10), Seed = Const(0x6c, 1.5, 1) }),
            ("(10 ROWS) REPEATABLE (1e0)", "dbo.ts", new() { Size = Const(0x38, 10), Seed = Const(0x3e, 1) }),
            ("(10 PERCENT) REPEATABLE (5)", "dbo.ts", new() { SizeIsPercent = true, Size = Const(0x3e, 10), Seed = Const(0x38, 5) }),
            ("(101 PERCENT) REPEATABLE (0)", "dbo.ts", new() { SizeIsPercent = true, Size = Const(0x3e, 101), Seed = Const(0x38, 0) }),
            ("(10 PERCENT)", "dbo.vs", new() { IsPlainTable = false, SizeIsPercent = true, Size = Const(0x3e, 10) }),
            ("(10 PERCENT)", "sys.objects", new() { IsPlainTable = false, SizeIsPercent = true, Size = Const(0x3e, 10) }),
        };
        await using var connection = new SqlConnection(Options.BuildConnectionString(_databaseName));
        await connection.OpenAsync();
        var mismatches = new List<string>();
        foreach (var (clause, table, facts) in cases)
        {
            int? engine = null;
            try
            {
                await using var command = new SqlCommand($"SELECT a FROM {table} TABLESAMPLE {clause}", connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (SqlException exception)
            {
                engine = exception.Number;
            }

            var tool = TableSampleCheck.FirstError(facts);
            if (engine != tool)
            {
                mismatches.Add($"{table} {clause}: engine {engine}, tool {tool}");
            }
        }

        Assert.True(mismatches.Count == 0, string.Join("; ", mismatches));
    }
}
