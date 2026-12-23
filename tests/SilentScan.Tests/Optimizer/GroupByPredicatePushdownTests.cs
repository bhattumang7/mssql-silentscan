using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class GroupByPredicatePushdownTests
{
    internal const string SchemaDdl = """
        CREATE TABLE dbo.T (K VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, N INT NOT NULL);
        GO
        CREATE CLUSTERED INDEX CX ON dbo.T (K, N);
        GO
        """;

    [Theory]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING K = 'a';", true)]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING LEN(K) = 1;", false)]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING UPPER(K) = 'A';", false)]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING K = N'a';", false)]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING K LIKE '%a';", false)]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING K LIKE 'a%';", true)]
    [InlineData("SELECT K FROM dbo.T GROUP BY K HAVING LEN(K) = 1;", true)]
    [InlineData("SELECT N, COUNT(*) FROM dbo.T GROUP BY N HAVING ABS(N) = 1;", false)]
    [InlineData("SELECT N, COUNT(*) FROM dbo.T GROUP BY N HAVING N + 1 = 2;", true)]
    [InlineData("SELECT N, COUNT(*) FROM dbo.T GROUP BY N HAVING CAST(N AS BIGINT) = 1;", true)]
    public void PredicateCrossesTheGroupByOnlyWhenEqualKeysStayEqual(string sql, bool pushed)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", SchemaDdl)]);
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);

        var group = FindGroupBy(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog));

        Assert.Equal(pushed, group!.Child is RelSelect);
    }

    private static RelGroupBy? FindGroupBy(RelOp op) => op switch
    {
        RelGroupBy groupBy => groupBy,
        RelSelect select => FindGroupBy(select.Child),
        RelProject project => FindGroupBy(project.Child),
        RelSort sort => FindGroupBy(sort.Child),
        _ => null,
    };
}
