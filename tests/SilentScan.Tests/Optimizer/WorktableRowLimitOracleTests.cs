using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
public sealed class WorktableRowLimitOracleTests : OracleTestFixture
{
    private const string Tables = """
        CREATE TABLE dbo.w1(A int NOT NULL PRIMARY KEY CLUSTERED, X char(5000) NOT NULL);
        CREATE TABLE dbo.w2(A int NOT NULL PRIMARY KEY CLUSTERED, P char(3053) NOT NULL);
        CREATE TABLE dbo.w3(A int NOT NULL PRIMARY KEY CLUSTERED, Q char(3054) NOT NULL);
        CREATE TABLE dbo.w4(A int NOT NULL PRIMARY KEY CLUSTERED, F char(8000) NOT NULL, V1 varchar(100) NOT NULL, V2 varchar(100) NOT NULL, V3 varchar(100) NOT NULL);
        CREATE TABLE dbo.t(A int NOT NULL PRIMARY KEY CLUSTERED, B int NOT NULL, C int NOT NULL);
        CREATE TABLE dbo.w5(A int NOT NULL PRIMARY KEY CLUSTERED, X char(8000) NOT NULL, Y char(49) NOT NULL);
        CREATE TABLE dbo.w6(A int NOT NULL PRIMARY KEY CLUSTERED, X char(8000) NOT NULL, Y char(41) NOT NULL);
        CREATE TABLE dbo.w7(A int NOT NULL PRIMARY KEY CLUSTERED, X char(8000) NOT NULL, Y char(42) NOT NULL);
        CREATE TABLE dbo.w8(A int NOT NULL PRIMARY KEY CLUSTERED, X char(8000) NOT NULL, Y char(48) NOT NULL);
        CREATE TABLE dbo.m1(K int NOT NULL, X char(8000) NOT NULL, Y char(45) NOT NULL);
        CREATE TABLE dbo.m2(K int NOT NULL, P char(8000) NOT NULL, Q char(45) NOT NULL);
        """;

    private static readonly string[] Statements =
    [
        "SELECT x.X, y.P FROM dbo.w1 x CROSS JOIN dbo.w2 y ORDER BY x.X, y.P;",
        "SELECT x.X, y.Q FROM dbo.w1 x CROSS JOIN dbo.w3 y ORDER BY x.X, y.Q;",
        "SELECT DISTINCT x.X, y.Q FROM dbo.w1 x CROSS JOIN dbo.w3 y;",
        "SELECT x.X, y.Q FROM dbo.w1 x CROSS JOIN dbo.w3 y;",
        "SELECT F, V1, V2, V3 FROM dbo.w4 ORDER BY V1;",
        "SELECT F, V1, V2, V3 FROM dbo.w4 ORDER BY V1 OPTION (ROBUST PLAN);",
        "SELECT CAST(A AS char(5000)) AS P, CAST(B AS char(5000)) AS Q FROM dbo.t ORDER BY C;",
        "SELECT A, X, Y, SUM(A) OVER (ORDER BY A RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.w5;",
        "SELECT A, X, Y, SUM(A) OVER (ORDER BY A ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.w6;",
        "SELECT A, X, Y, SUM(A) OVER (ORDER BY A ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.w7;",
        "SELECT A, X, Y, SUM(A) OVER (ORDER BY A) FROM dbo.w5;",
        "SELECT A, X, Y, SUM(A) OVER (ORDER BY A) FROM dbo.w8;",
        "SELECT x.X, x.Y, y.P, y.Q FROM dbo.m1 x FULL JOIN dbo.m2 y ON x.K = y.K OPTION (MERGE JOIN);",
    ];

    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;

    protected override string Ddl => Tables;

    [Fact]
    public async Task TheRowLimitErrorIsTheEnginesError()
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Tables)]);
        await using var connection = await OpenConnectionAsync();
        var differences = new List<string>();
        foreach (var sql in Statements)
        {
            var engine = await EngineErrorAsync(connection, sql);
            var tool = ToolError(catalog, sql);
            if (engine != tool)
            {
                differences.Add($"engine {engine}, tool {tool}: {sql}");
            }
        }

        Assert.Empty(differences);
    }

    private static async Task<int> EngineErrorAsync(SqlConnection connection, string sql)
    {
        try
        {
            await ExecuteAsync(connection, sql);
            return 0;
        }
        catch (SqlException exception)
        {
            return exception.Errors[0].Number;
        }
    }

    private static int ToolError(DatabaseCatalog catalog, string sql)
    {
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements.OfType<SelectStatement>().Single();
        return CascadesEngine.Optimize(statement, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog)).ErrorNumber ?? 0;
    }
}
