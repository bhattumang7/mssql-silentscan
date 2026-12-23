using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class ComputedColumnMatchingTests
{
    private const string Schema = """
        CREATE TABLE dbo.T (A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, S VARCHAR(20) NOT NULL, Comp AS (B + 1) PERSISTED, Up AS UPPER(S), Lone AS (C + 2), Pick AS IIF(B > 1, B, 0), Bits AS B & 7);
        GO
        CREATE INDEX IX_Comp ON dbo.T (Comp);
        CREATE INDEX IX_Up ON dbo.T (Up);
        CREATE INDEX IX_Pick ON dbo.T (Pick);
        CREATE INDEX IX_Bits ON dbo.T (Bits);
        """;

    [Theory]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5", null, false)]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK) WHERE B + 1 = 5", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5 OPTION (RECOMPILE)", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5", "dbo.P", true)]
    [InlineData("DELETE FROM dbo.T WHERE B + 1 = 5", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = @v", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5 OR C = 1", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE 1 + B = 5", "dbo.P", false)]
    [InlineData("SELECT A FROM dbo.T WHERE B + 2 = 5", "dbo.P", false)]
    [InlineData("SELECT A FROM dbo.T WHERE C + 2 = 5", "dbo.P", false)]
    [InlineData("SELECT A FROM dbo.T WHERE upper(S) = 'B1'", null, true)]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(IX_Comp)) WHERE B + 1 = 5", null, true)]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK(IX_Comp (Comp))) WHERE B + 1 = 5 AND C = 5", null, true)]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK) WHERE IIF(B > 1, B, 0) = 5", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE IIF(B > 1, B, 0) = 5 OPTION (RECOMPILE)", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE IIF(B > 1, B, 0) = 5", "dbo.P", true)]
    [InlineData("SELECT A FROM dbo.T WHERE B & 7 = 5", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE B & 7 = 5", "dbo.P", true)]
    public void PredicateIsRewrittenExactlyWhenTheEngineMatches(string query, string? module, bool matched)
    {
        var (root, original) = Apply(query, module);

        Assert.Equal(matched, !Equals(Predicate(root), Predicate(original)));
    }

    [Theory]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5", true)]
    [InlineData("SELECT A FROM dbo.T WHERE IIF(B > 1, B, 0) = 5", false)]
    [InlineData("SELECT A FROM dbo.T WHERE B & 7 = 5", false)]
    public void ForcedParameterizationKeepsALiteralOnlyInsideArithmetic(string query, bool matched)
    {
        var (root, original) = Apply(query, null, forced: true);

        Assert.Equal(matched, !Equals(Predicate(root), Predicate(original)));
    }

    [Fact]
    public void SelectListExpressionKeepsItsLiteralUnderSimpleParameterization()
    {
        var (root, original) = Apply("SELECT B + 1 FROM dbo.T WHERE C = 5", null);

        Assert.NotEqual(original, root);
    }

    private static (RelOp Matched, RelOp Original) Apply(string sql, string? module, bool forced = false)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        catalog.IsParameterizationForced = forced;
        var script = (TSqlScript)SqlScriptParser.ParseText("query.sql", sql).Fragment!;
        var statement = script.Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(statement, catalog, module);
        return (ComputedColumnMatching.Apply(bound, statement, catalog, module), bound.Root);
    }

    private static ScalarOp? Predicate(RelOp op) => op switch
    {
        RelSelect select => select.Predicate,
        RelProject project => Predicate(project.Child),
        _ => null,
    };
}
