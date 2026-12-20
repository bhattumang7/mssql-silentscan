using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
public sealed class PredicatePushdownBelowWindowOracleTests : OracleTestFixture
{
    private const string SchemaDdl = """
        CREATE TABLE dbo.T (A INT NOT NULL, B INT NOT NULL);
        GO
        CREATE CLUSTERED INDEX CX ON dbo.T (A, B);
        GO
        """;

    protected override string Ddl => SchemaDdl;

    [Theory]
    [InlineData("SELECT s.A, s.N FROM (SELECT A, ROW_NUMBER() OVER (PARTITION BY A ORDER BY B) AS N FROM dbo.T) AS s WHERE s.A = 1;", true)]
    [InlineData("SELECT s.A, s.N FROM (SELECT A, B, ROW_NUMBER() OVER (PARTITION BY A ORDER BY B) AS N FROM dbo.T) AS s WHERE s.B = 1;", false)]
    public async Task FilterOnAPartitionColumnGoesBelowTheWindowAsSqlServerDoes(string sql, bool pushed)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", SchemaDdl)]);
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);

        var window = FindWindow(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog));
        var plan = await PlanInSessionAsync("SET NOCOUNT ON;", sql);

        Assert.Equal(pushed, window!.Child is RelSelect);
        Assert.Equal(pushed, plan.Descendants().Any(e => (string?)e.Attribute("LogicalOp") == "Clustered Index Seek"));
    }

    private static RelSequenceProject? FindWindow(RelOp op) => op switch
    {
        RelSequenceProject sequence => sequence,
        RelSelect select => FindWindow(select.Child),
        RelProject project => FindWindow(project.Child),
        RelSort sort => FindWindow(sort.Child),
        _ => null,
    };
}
