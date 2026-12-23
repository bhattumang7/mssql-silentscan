using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;

namespace SilentScan.Tests.Optimizer;

public sealed class ComputedColumnMatchingTests
{
    private const string Schema = """
        CREATE TABLE dbo.T (A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, S VARCHAR(20) NOT NULL, D DATE NOT NULL, N INT NULL, J VARCHAR(100) NOT NULL, Yr AS DATEPART(year, D), Isn AS ISNULL(B, 0), IsNn AS ISNULL(N, 0), Jr AS JSON_VALUE(J, '$.a'), Nest AS ISNULL(B, 0) + 1, Comp AS (B + 1) PERSISTED, Up AS UPPER(S), Lone AS (C + 2), Pick AS IIF(B > 1, B, 0), Bits AS B & 7, Away AS ABS(B - 5), Txt AS CONVERT(VARCHAR(12), B), Either AS B | 3, Cst AS CAST(B + 1 AS BIGINT), Cas AS CASE WHEN B > 2 THEN B ELSE 0 END, Lft AS LEFT(S, 3), Dad AS DATEADD(day, 1, D), Cho AS CHOOSE(B % 3 + 1, 10, 20, 30), Sx AS S + 'x', Styled AS CONVERT(VARCHAR(30), D, (112)), Flip AS B ^ 3);
        GO
        CREATE INDEX IX_Comp ON dbo.T (Comp);
        CREATE INDEX IX_Up ON dbo.T (Up);
        CREATE INDEX IX_Pick ON dbo.T (Pick);
        CREATE INDEX IX_Bits ON dbo.T (Bits);
        CREATE INDEX IX_Away ON dbo.T (Away);
        CREATE INDEX IX_Txt ON dbo.T (Txt);
        CREATE INDEX IX_Either ON dbo.T (Either);
        CREATE INDEX IX_Cst ON dbo.T (Cst);
        CREATE INDEX IX_Cas ON dbo.T (Cas);
        CREATE INDEX IX_Lft ON dbo.T (Lft);
        CREATE INDEX IX_Dad ON dbo.T (Dad);
        CREATE INDEX IX_Cho ON dbo.T (Cho);
        CREATE INDEX IX_Sx ON dbo.T (Sx);
        CREATE INDEX IX_Styled ON dbo.T (Styled);
        CREATE INDEX IX_Flip ON dbo.T (Flip);
        CREATE INDEX IX_Yr ON dbo.T (Yr);
        CREATE INDEX IX_Isn ON dbo.T (Isn);
        CREATE INDEX IX_IsNn ON dbo.T (IsNn);
        CREATE INDEX IX_Jr ON dbo.T (Jr);
        CREATE INDEX IX_Nest ON dbo.T (Nest);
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
    [InlineData("SELECT A FROM dbo.T WHERE ABS(B - 5) = 3", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE ABS(B - 5) = 3", "dbo.P", true)]
    [InlineData("SELECT A FROM dbo.T WHERE CONVERT(VARCHAR(12), B) = '5'", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE CAST(B + 1 AS BIGINT) = 5", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE CASE WHEN B > 2 THEN B ELSE 0 END = 5", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE S + 'x' = 'abx'", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE CONVERT(VARCHAR(30), D, 112) = '20200105'", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE LEFT(S, 3) = 's12'", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE DATEADD(day, 1, D) = '20200105'", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE CHOOSE(B % 3 + 1, 10, 20, 30) = 20", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5 AND LEN(S) = 3", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5 AND ABS(C) = 3", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE DATEPART(year, D) = 2020", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE DATEPART(yy, D) = 2020", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE YEAR(D) = 2020", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE DATEPART(month, D) = 1", null, false)]
    [InlineData("SELECT A FROM dbo.T WHERE ISNULL(N, 0) = 5", null, true)]
    [InlineData("SELECT A FROM dbo.T WHERE JSON_VALUE(J, '$.a') = 'v12'", null, true)]
    public void PredicateIsRewrittenExactlyWhenTheEngineMatches(string query, string? module, bool matched)
    {
        var (root, original) = Apply(query, module);

        Assert.Equal(matched, !Equals(Predicate(root), Predicate(original)));
    }

    [Theory]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5", true)]
    [InlineData("SELECT A FROM dbo.T WHERE IIF(B > 1, B, 0) = 5", false)]
    [InlineData("SELECT A FROM dbo.T WHERE B & 7 = 5", false)]
    [InlineData("SELECT A FROM dbo.T WHERE ABS(B - 5) = 3", true)]
    [InlineData("SELECT A FROM dbo.T WHERE B | 3 = 5", false)]
    [InlineData("SELECT A FROM dbo.T WHERE B ^ 3 = 7", false)]
    [InlineData("SELECT A FROM dbo.T WHERE CONVERT(VARCHAR(30), D, 112) = '20200105'", true)]
    [InlineData("SELECT A FROM dbo.T WHERE CAST(B + 1 AS BIGINT) = 5", true)]
    [InlineData("SELECT A FROM dbo.T WHERE LEFT(S, 3) = 's12'", false)]
    [InlineData("SELECT A FROM dbo.T WHERE DATEADD(day, 1, D) = '20200105'", false)]
    [InlineData("SELECT A FROM dbo.T WHERE DATEPART(year, D) = 2020", true)]
    [InlineData("SELECT A FROM dbo.T WHERE YEAR(D) = 2020", true)]
    [InlineData("SELECT A FROM dbo.T WHERE DATEPART(month, D) = 1", false)]
    [InlineData("SELECT A FROM dbo.T WHERE JSON_VALUE(J, '$.a') = 'v12'", true)]
    public void ForcedParameterizationKeepsALiteralOnlyInsideArithmetic(string query, bool matched)
    {
        var (root, original) = Apply(query, null, forced: true);

        Assert.Equal(matched, !Equals(Predicate(root), Predicate(original)));
    }

    [Theory]
    [InlineData("SELECT A FROM dbo.T WHERE ABS(B - 5) = 3", "Parameterized")]
    [InlineData("SELECT A FROM dbo.T WHERE CONVERT(VARCHAR(12), B, 1) = '5'", "Parameterized")]
    [InlineData("SELECT A FROM dbo.T WHERE CAST(B + 1 AS BIGINT) = 5", "Parameterized")]
    [InlineData("SELECT A FROM dbo.T WHERE LEFT(S, 3) = 'b1'", "Kept")]
    [InlineData("SELECT A FROM dbo.T WHERE RIGHT(S, 3) = 'b1'", "Kept")]
    [InlineData("SELECT A FROM dbo.T WHERE DATEADD(day, 1, D) = '20200101'", "Kept")]
    [InlineData("SELECT A FROM dbo.T WHERE CHOOSE(B % 3 + 1, 10, 20, 30) = 20", "Kept")]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5 AND LEFT(S, 3) = 'b1'", "Kept")]
    [InlineData("SELECT LEN(S) FROM dbo.T WHERE B + 1 = 5", "Kept")]
    [InlineData("SELECT A FROM dbo.T WHERE B + 1 = 5 AND ISNULL(S, '') = 'b1'", "Kept")]
    [InlineData("SELECT A FROM dbo.T WHERE ABS(C) = 1 AND B + 1 = 5", "Parameterized")]
    [InlineData("SELECT A FROM dbo.T WHERE B ^ 3 = 7", "Parameterized")]
    [InlineData("SELECT A FROM dbo.T WHERE B | 3 = 7", "Parameterized")]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESCAN) WHERE B + 1 = 5", "Parameterized")]
    [InlineData("SELECT A FROM dbo.T WITH (NOLOCK, FORCESCAN) WHERE B = 5", "Parameterized")]
    [InlineData("SELECT A FROM dbo.T WHERE dbo.F(B) = 3", "Unknown")]
    public void SimpleParameterizationReachesCallsAndDecodedHints(string query, string fate)
    {
        var script = (TSqlScript)SqlScriptParser.ParseText("query.sql", query).Fragment!;

        var decided = PredicateLiteralParameterization.Decide(script.Batches[0].Statements[0], CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]), null);

        Assert.Equal(fate, decided.ToString());
    }

    [Theory]
    [InlineData("SELECT A FROM dbo.T GROUP BY A, S HAVING LEFT(S, 3) = 's12'", false)]
    [InlineData("SELECT A FROM dbo.T WHERE LEFT(S, 3) = 's12' GROUP BY A", true)]
    [InlineData("SELECT A FROM dbo.T WHERE S LIKE LEFT(S, 3)", false)]
    [InlineData("SELECT A FROM dbo.T WHERE LEFT(S, 3) LIKE 's12'", true)]
    [InlineData("SELECT TOP (LEN(LEFT('abc', 2))) A FROM dbo.T", false)]
    [InlineData("SELECT LEFT(S, 3) FROM dbo.T WHERE A = 1", false)]
    [InlineData("SELECT A FROM dbo.T ORDER BY LEFT(S, 3)", false)]
    [InlineData("SELECT A FROM dbo.T WHERE A = (SELECT MAX(B) FROM dbo.T WHERE LEFT(S, 3) = 's12')", true)]
    [InlineData("SELECT (SELECT MAX(B) FROM dbo.T WHERE LEFT(S, 3) = 's12') FROM dbo.T", false)]
    public void ForcedParameterizationLeavesTheLiteralsOfSomeClauses(string query, bool parameterized)
    {
        var script = (TSqlScript)SqlScriptParser.ParseText("query.sql", query).Fragment!;
        var statement = script.Batches[0].Statements[0];
        var finder = new LastLeftCall();
        statement.Accept(finder);

        Assert.Equal(parameterized, PredicateLiteralParameterization.ForcedParameterizes(statement, finder.Found!));
    }

    [Fact]
    public void SelectListExpressionKeepsItsLiteralUnderSimpleParameterization()
    {
        var (root, original) = Apply("SELECT B + 1 FROM dbo.T WHERE C = 5", null);

        Assert.NotEqual(original, root);
    }

    [Theory]
    [InlineData("SELECT A FROM dbo.T WHERE ISNULL(B, 0) = 5", true)]
    [InlineData("SELECT A FROM dbo.T WHERE ISNULL(N, 0) = 5", false)]
    [InlineData("SELECT A FROM dbo.T WHERE ISNULL(B + 1, 0) = 5", false)]
    [InlineData("SELECT A FROM dbo.T WHERE ISNULL(ISNULL(B, 0), 1) = 5", true)]
    [InlineData("SELECT A FROM dbo.T WHERE ISNULL(NULL, B + 1) = 5", true)]
    [InlineData("SELECT ISNULL(B, 0) FROM dbo.T", true)]
    [InlineData("SELECT x.A FROM dbo.T x LEFT JOIN dbo.T y ON y.A = x.A WHERE ISNULL(y.B, 0) = 5", false)]
    [InlineData("SELECT x.A FROM dbo.T x LEFT JOIN dbo.T y ON y.A = x.A AND ISNULL(y.B, 0) = 5", true)]
    public void IsNullOverAColumnThatCannotBeNullIsReplacedByTheColumn(string query, bool folded)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", Schema)]);
        var script = (TSqlScript)SqlScriptParser.ParseText("query.sql", query).Fragment!;
        var bound = SqlAlgebrizer.Bind(script.Batches[0].Statements[0], catalog, null);

        var result = IsNullFunctionFold.Apply(bound.Root, bound.ColRefs);

        Assert.Equal(folded, !Equals(result, bound.Root));
    }

    [Fact]
    public void IsNullOverANotNullColumnIsNotTheComputedColumnWithTheSameText()
    {
        var (folded, _) = Apply("SELECT A FROM dbo.T WHERE ISNULL(B, 0) = 5", null);
        var (bare, _) = Apply("SELECT A FROM dbo.T WHERE B = 5", null);

        Assert.Equal(Predicate(bare), Predicate(folded));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("dbo.P")]
    public void ADefinitionAsWrittenWinsOverOneThatOnlyMatchesAfterTheFold(string? module)
    {
        var (root, _) = Apply("SELECT A FROM dbo.T WHERE ISNULL(B, 0) + 1 = 5", module);

        Assert.IsType<ScaColRef>(Assert.IsType<ScaComp>(Predicate(root)).Left);
    }

    private sealed class LastLeftCall : TSqlFragmentVisitor
    {
        public LeftFunctionCall? Found { get; private set; }

        public override void Visit(LeftFunctionCall node)
        {
            if (Found is null || node.StartOffset > Found.StartOffset)
            {
                Found = node;
            }
        }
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
