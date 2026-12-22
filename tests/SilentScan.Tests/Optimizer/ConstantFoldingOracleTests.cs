using SilentScan.Core.Optimizer.Ir;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
public sealed class ConstantFoldingOracleTests : OracleTestFixture
{
    private static readonly string[] Expressions =
    [
        "1 + 2", "7 / 2", "-7 / 2", "-7 % 2", "7 % -2", "6 & 3", "6 | 3", "6 ^ 3", "~5", "-(1 + 2)", "(1 + 2) * 3",
        "2147483648 + 1", "1.5 + 2.25", "1.5 - 2.25", "1.5 * 1.5", "1.0 / 4", "5.5 % 2", "1 + 1.50",
        "'ab' + 'cd'", "N'a' + 'b'", "'a ' + 'b'",
        "CAST(1.25 AS decimal(3,1))", "CAST(-1.25 AS decimal(3,1))", "CAST(1.9 AS int)", "CAST(-1.9 AS int)",
        "CAST('  12 ' AS int)", "CAST('+12' AS int)", "CAST('' AS int)", "CAST('1.5' AS decimal(5,2))",
        "CAST(2 AS bit)", "CAST(123 AS char(5))", "CAST(-5 AS varchar(10))", "CAST(0.5 AS varchar(10))", "CAST(0.5 AS bit)",
        "CAST('abcdef' AS varchar(3))", "CAST(N'ab' AS nchar(4))", "CONVERT(varchar(10), 42)", "1 + NULL", "CAST(NULL AS int)",
    ];

    private static readonly string[] Failing = ["1 / 0", "1 % 0", "2147483647 + 1", "CAST(300 AS tinyint)", "CAST('abc' AS int)"];

    private static readonly string[] Predicates = ["1 = 1", "1 > 2", "2 >= 2", "1 <> 1.0", "'a' = 'a  '"];

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => ConstantFoldingPipelineTests.Schema;

    [Fact]
    public async Task FoldedValuesMatchTheServer()
    {
        await using var connection = await OpenConnectionAsync();
        var differences = new List<string>();
        foreach (var expression in Expressions)
        {
            var server = await ScalarAsync<string>(connection, $"SELECT CONVERT(nvarchar(4000), {expression});");
            var folded = ConstantFoldingPipelineTests.Projected(expression).Operator;
            var tool = folded is BoundConstant constant ? constant.Value.IsNull ? null : constant.Value.Text : "not folded";
            if (server != tool)
            {
                differences.Add($"engine '{server}', tool '{tool}': {expression}");
            }
        }

        Assert.Empty(differences);
    }

    [Fact]
    public async Task FailingExpressionsStayUnfoldedAndFailOnTheServer()
    {
        await using var connection = await OpenConnectionAsync();
        foreach (var expression in Failing)
        {
            Assert.NotNull(await SqlErrorNumberAsync(connection, $"SELECT {expression};"));
            Assert.IsNotType<BoundConstant>(ConstantFoldingPipelineTests.Projected(expression).Operator);
        }
    }

    [Fact]
    public async Task FoldedPredicatesMatchTheServer()
    {
        await using var connection = await OpenConnectionAsync();
        foreach (var predicate in Predicates)
        {
            var server = await ScalarAsync<int>(connection, $"SELECT CASE WHEN {predicate} THEN 1 ELSE 0 END;");
            var node = ConstantFoldingPipelineTests.Projected($"CASE WHEN {predicate} THEN 1 ELSE 0 END");
            Assert.Equal(server, Assert.IsType<BoundConstant>(node.Operator).Value.Value);
        }
    }

    [Theory]
    [InlineData("CASE WHEN 1 = 1 THEN CAST('a' AS varchar(20)) ELSE CAST('b' AS char(10)) END", "varchar(20)")]
    [InlineData("CAST('x' AS varchar(20)) + CAST('a' AS varchar(5))", "varchar(25)")]
    public async Task FoldedTypesMatchTheServer(string expression, string type)
    {
        var server = await ScalarAsync<string>(
            $"SELECT system_type_name FROM sys.dm_exec_describe_first_result_set(N'SELECT {expression.Replace("'", "''", StringComparison.Ordinal)} AS x', NULL, 0);");

        Assert.Equal(type, server);
    }

    [Fact]
    public async Task AFoldedOrderingConstantIsRefusedByTheServer()
    {
        var number = await SqlErrorNumberAsync("SELECT STRING_AGG(k, ',') WITHIN GROUP (ORDER BY 1 + 1) FROM dbo.a;");

        Assert.Equal(5308, number);
    }
}
