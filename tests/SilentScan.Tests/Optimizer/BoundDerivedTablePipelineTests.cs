using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class BoundDerivedTablePipelineTests
{
    private const string Schema = """
        CREATE TABLE a(id int NOT NULL, k varchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS);
        CREATE TABLE b(id int, n bigint);
        """;

    private static IReadOnlyList<BoundOutputColumn> Bind(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var statement = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment).Batches[0].Statements.OfType<SelectStatement>().Single();
        var session = BindSession.For(catalog);
        var binder = new SelectBinder(session);
        return binder.Bind(new QueryTreeBuilder(session, binder.Arena).Build(statement));
    }

    [Theory]
    [InlineData("SELECT d.id FROM (SELECT id FROM a) d;")]
    [InlineData("SELECT d.id FROM (SELECT id FROM a) AS d WHERE d.id = 1;")]
    [InlineData("SELECT id FROM ((SELECT id FROM a)) d;")]
    [InlineData("SELECT d.id FROM (SELECT a.id FROM a) d, b;")]
    [InlineData("SELECT d.id FROM b JOIN (SELECT id FROM a) d ON d.id = b.id;")]
    [InlineData("SELECT d.id FROM b CROSS APPLY (SELECT a.id FROM a WHERE a.id = b.id) d;")]
    [InlineData("SELECT x.y FROM (SELECT d.y FROM (SELECT id FROM a) d(y)) x;")]
    [InlineData("SELECT d.k FROM (SELECT k FROM a) d GROUP BY d.k;")]
    public void BindsADerivedTable(string sql)
    {
        Assert.Single(Bind(sql));
    }

    [Fact]
    public void ColumnsKeepTheTypeAndNameOfTheInnerSelectList()
    {
        var output = Bind("SELECT d.first, d.second FROM (SELECT id, k FROM a) d(first, second);");

        Assert.Equal(["first", "second"], output.Select(column => column.Name));
        Assert.Equal(56, output[0].Type.Xvt);
        Assert.Equal(167, output[1].Type.Xvt);
        Assert.NotEqual(0, output[0].Type.Flags & 1);
    }

    [Fact]
    public void AnOuterJoinClearsTheNotNullBitOfTheDerivedColumn()
    {
        var output = Bind("SELECT d.id FROM b LEFT JOIN (SELECT id FROM a) d ON d.id = b.id;");

        Assert.Equal(0, output[0].Type.Flags & 1);
    }

    [Theory]
    [InlineData("SELECT 1 FROM (SELECT 1 FROM a) d;", 8155)]
    [InlineData("SELECT d.id FROM (SELECT id, id FROM a) d;", 8156)]
    [InlineData("SELECT d.x FROM (SELECT id, k FROM a) d(x, x);", 8156)]
    [InlineData("SELECT d.x FROM (SELECT id, k FROM a) d(x);", 8158)]
    [InlineData("SELECT d.x FROM (SELECT id FROM a) d(x, y);", 8159)]
    [InlineData("SELECT d.n FROM (SELECT id FROM a) d;", 207)]
    [InlineData("SELECT 1 FROM (SELECT id FROM a) d, (SELECT id FROM a) d;", 1011)]
    [InlineData("SELECT d.id FROM (SELECT id, k FROM a) d GROUP BY d.k;", 8120)]
    public void ReportsTheEngineErrorNumber(string sql, int number)
    {
        Assert.Equal(number, Assert.Throws<EngineErrorException>(() => Bind(sql)).Number);
    }
}
