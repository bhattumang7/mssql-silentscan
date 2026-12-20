using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
public sealed class OuterJoinSimplificationBarrierOracleTests : OracleTestFixture
{
    private const string SchemaDdl = """
        CREATE TABLE dbo.A (Id INT NOT NULL PRIMARY KEY);
        GO
        CREATE TABLE dbo.B (Id INT NOT NULL PRIMARY KEY, X INT NOT NULL);
        GO
        """;

    protected override string Ddl => SchemaDdl;

    [Theory]
    [InlineData("SELECT s.X FROM (SELECT TOP (5) b.X FROM dbo.A AS a LEFT JOIN dbo.B AS b ON a.Id = b.Id ORDER BY a.Id) AS s WHERE s.X = 1;", true)]
    [InlineData("SELECT s.X, s.N FROM (SELECT b.X, ROW_NUMBER() OVER (ORDER BY a.Id) AS N FROM dbo.A AS a LEFT JOIN dbo.B AS b ON a.Id = b.Id) AS s WHERE s.X = 1;", true)]
    [InlineData("SELECT s.X FROM (SELECT b.X FROM dbo.A AS a LEFT JOIN dbo.B AS b ON a.Id = b.Id) AS s WHERE s.X = 1;", false)]
    public async Task FilterAboveTopOrWindowKeepsTheOuterJoinAsSqlServerDoes(string sql, bool staysOuter)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", SchemaDdl)]);
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);

        var join = FindJoin(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog));
        var plan = await PlanInSessionAsync("SET NOCOUNT ON;", sql);

        Assert.Equal(staysOuter, join!.Kind == JoinKind.LeftOuter);
        Assert.Equal(staysOuter, plan.Descendants().Any(e => ((string?)e.Attribute("LogicalOp"))?.EndsWith(" Outer Join", StringComparison.Ordinal) == true));
    }

    private static RelJoin? FindJoin(RelOp op) => op switch
    {
        RelJoin join => join,
        RelSelect select => FindJoin(select.Child),
        RelProject project => FindJoin(project.Child),
        RelTop top => FindJoin(top.Child),
        RelSort sort => FindJoin(sort.Child),
        RelSequenceProject sequence => FindJoin(sequence.Child),
        _ => null,
    };
}
