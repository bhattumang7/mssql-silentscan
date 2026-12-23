using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class ExistsProjectionPlanTests
{
    private const string Ddl = "CREATE TABLE dbo.l (Id int NOT NULL PRIMARY KEY, a int NOT NULL); CREATE TABLE dbo.r (Id int NOT NULL PRIMARY KEY, a int NOT NULL);";

    [Theory]
    [InlineData("SELECT l.Id FROM dbo.l WHERE EXISTS (SELECT 1 FROM dbo.r WHERE r.a = l.a)")]
    [InlineData("SELECT l.Id FROM dbo.l WHERE NOT EXISTS (SELECT 1 FROM dbo.r WHERE r.Id = l.Id)")]
    [InlineData("SELECT l.Id FROM dbo.l WHERE NOT EXISTS (SELECT 1, r.a + 1 FROM dbo.r)")]
    public void TheSelectListOfAnExistsInputIsNotKept(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Ddl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", sql);
        var statement = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(statement, catalog);

        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);

        Assert.Empty(Projections(FindJoin(normalized).Right));
    }

    private static RelJoin FindJoin(RelOp op) => op switch
    {
        RelJoin join => join,
        RelProject project => FindJoin(project.Child),
        RelSelect select => FindJoin(select.Child),
        RelSort sort => FindJoin(sort.Child),
        _ => throw new InvalidOperationException(op.GetType().Name),
    };

    private static List<RelProject> Projections(RelOp op) => op switch
    {
        RelProject { Assignments.Count: > 0 } project => [project, .. Projections(project.Child)],
        RelProject project => Projections(project.Child),
        RelSelect select => Projections(select.Child),
        _ => [],
    };
}
