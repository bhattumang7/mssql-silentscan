using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class NullableForeignKeyJoinEliminationTests
{
    private const string Schema = """
        CREATE TABLE dbo.TP (A INT NOT NULL PRIMARY KEY);
        GO
        CREATE TABLE dbo.TN (Id INT NOT NULL PRIMARY KEY, A INT NULL CONSTRAINT FK_TN_TP FOREIGN KEY REFERENCES dbo.TP (A));
        """;

    private const string Join = "SELECT c.Id FROM dbo.TN c JOIN dbo.TP p ON c.A = p.A ";

    private const string Semi = "SELECT c.Id FROM dbo.TN c WHERE EXISTS (SELECT 1 FROM dbo.TP p WHERE c.A = p.A) ";

    [Theory]
    [InlineData(Join + "WHERE c.A IS NOT NULL OPTION (MAXDOP 1)", 1)]
    [InlineData(Join + "WHERE c.A IS NOT NULL OPTION (RECOMPILE)", 2)]
    [InlineData(Join + "WHERE c.A IS NOT NULL OPTION (RECOMPILE, MAXDOP 1)", 2)]
    [InlineData(Join + "WHERE c.A > 0 OPTION (MAXDOP 1)", 2)]
    [InlineData(Join + "WHERE c.A > 0 OPTION (RECOMPILE)", 2)]
    [InlineData(Join + "OPTION (MAXDOP 1)", 2)]
    [InlineData(Join + "WHERE c.A IS NOT NULL AND c.Id > 10 OPTION (MAXDOP 1)", 1)]
    [InlineData(Join + "WHERE c.A IS NOT NULL AND c.A > 0 OPTION (MAXDOP 1)", 2)]
    [InlineData(Join + "WHERE c.A <> 5 OPTION (MAXDOP 1)", 1)]
    [InlineData("SELECT c.Id FROM dbo.TN c, dbo.TP p WHERE c.A = p.A AND c.A IS NOT NULL OPTION (RECOMPILE)", 1)]
    [InlineData(Semi + "AND c.A IS NOT NULL OPTION (MAXDOP 1)", 1)]
    [InlineData(Semi + "AND c.A IS NOT NULL OPTION (RECOMPILE)", 1)]
    public void ParentIsReadExactlyWhereTheEngineReadsIt(string query, int tablesRead)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        catalog.AddForeignKey(new ForeignKeyRelationship("FK_TN_TP", "dbo.TN", "A", "dbo.TP", "A"));
        var script = (TSqlScript)SqlScriptParser.ParseText("query.sql", query).Fragment!;
        var bound = SqlAlgebrizer.Bind(script.Batches[0].Statements[0], catalog);

        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, hints: bound.QueryHints);

        Assert.Equal(tablesRead, Gets(normalized));
    }

    private static int Gets(RelOp op) => op switch
    {
        RelGet => 1,
        RelSelect select => Gets(select.Child),
        RelProject project => Gets(project.Child),
        RelJoin join => Gets(join.Left) + Gets(join.Right),
        _ => 0,
    };
}
