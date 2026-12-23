using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Unit;

public sealed class WorktableRowLimitTests
{
    private const string Ddl = """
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
        CREATE TABLE dbo.c1(K int NOT NULL, X char(5000) NOT NULL, INDEX cci_c1 CLUSTERED COLUMNSTORE);
        CREATE TABLE dbo.c2(K int NOT NULL, Q char(3054) NOT NULL, INDEX cci_c2 CLUSTERED COLUMNSTORE);
        """;

    [Theory]
    [InlineData("SELECT x.X, y.Q FROM dbo.w1 x CROSS JOIN dbo.w3 y ORDER BY x.X, y.Q", 8618)]
    [InlineData("SELECT DISTINCT x.X, y.Q FROM dbo.w1 x CROSS JOIN dbo.w3 y", 8618)]
    [InlineData("SELECT F, V1, V2, V3 FROM dbo.w4 ORDER BY V1 OPTION (ROBUST PLAN)", 8619)]
    [InlineData("SELECT A, X, Y, SUM(A) OVER (ORDER BY A RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.w5", 8618)]
    [InlineData("SELECT A, X, Y, SUM(A) OVER (ORDER BY A ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.w7", 8618)]
    [InlineData("SELECT A, X, Y, SUM(A) OVER (ORDER BY A) FROM dbo.w5", 8618)]
    [InlineData("SELECT A, X, Y, LAG(A) OVER (ORDER BY A) FROM dbo.w6", 8618)]
    [InlineData("SELECT A, X, Y, LEAD(A, 2) OVER (ORDER BY A) FROM dbo.w6", 8618)]
    [InlineData("SELECT x.X, y.Q FROM dbo.c1 x INNER JOIN dbo.c2 y ON x.K = y.K ORDER BY x.X, y.Q OPTION (HASH JOIN)", 8618)]
    public void AWorktableRowWiderThanThePageGivesNoPlan(string sql, int number)
    {
        var result = Optimize(sql);

        Assert.Equal(number, result.ErrorNumber);
        Assert.Null(result.Plan);
    }

    [Theory]
    [InlineData("SELECT x.X, y.P FROM dbo.w1 x CROSS JOIN dbo.w2 y ORDER BY x.X, y.P")]
    [InlineData("SELECT x.X, y.Q FROM dbo.w1 x CROSS JOIN dbo.w3 y")]
    [InlineData("SELECT F, V1, V2, V3 FROM dbo.w4 ORDER BY V1")]
    [InlineData("SELECT CAST(A AS char(5000)) AS P, CAST(B AS char(5000)) AS Q FROM dbo.t ORDER BY C")]
    [InlineData("SELECT A, X, Y, SUM(A) OVER (ORDER BY A ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.w6")]
    [InlineData("SELECT A, X, Y, SUM(A) OVER (ORDER BY A) FROM dbo.w8")]
    [InlineData("SELECT x.X, x.Y, y.P, y.Q FROM dbo.m1 x FULL JOIN dbo.m2 y ON x.K = y.K OPTION (MERGE JOIN)")]
    public void AWorktableRowThatFitsOrIsNotNeededKeepsThePlan(string sql)
    {
        var result = Optimize(sql);

        Assert.Null(result.ErrorNumber);
        Assert.NotNull(result.Plan);
    }

    private static OptimizationResult Optimize(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        return CascadesEngine.Optimize(
            ((TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!).Batches[0].Statements.OfType<SelectStatement>().Single(),
            catalog,
            CardinalityModelOptions.New(170),
            CostModelContext.From(catalog, statementMaxDop: 1));
    }
}
