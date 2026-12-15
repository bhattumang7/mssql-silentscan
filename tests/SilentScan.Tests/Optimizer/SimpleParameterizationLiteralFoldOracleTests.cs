using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class SimpleParameterizationLiteralFoldOracleTests : OracleTestFixture
{
    private const string SchemaDdl = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NULL, B INT NULL, V VARCHAR(20) NULL);
        GO
        CREATE TABLE dbo.M (Id INT NOT NULL PRIMARY KEY, A INT NULL, B INT NULL, V VARCHAR(20) NULL);
        CREATE INDEX ix_m_a ON dbo.M (A);
        CREATE INDEX ix_m_b ON dbo.M (B);
        GO
        """;

    protected override string Ddl => SchemaDdl;

    [Theory]
    [InlineData("a < 5 AND a > 6")]
    [InlineData("a < 5 AND a > 5")]
    [InlineData("a = 5 AND a > 5")]
    [InlineData("a = 5 AND a = 6")]
    [InlineData("a BETWEEN 1 AND 5 AND a > 6")]
    [InlineData("a = 1 AND b = 2 AND a = 3")]
    public async Task AdHocTrivialPlanKeepsLiteralsAsParameters_LiteralIntervalIsNotFolded(string predicate)
    {
        var sql = $"SELECT id FROM dbo.T WHERE {predicate};";

        Assert.IsType<RelConstTableGet>(Normalize(sql, LiteralBinding.Constants));
        Assert.IsNotType<RelConstTableGet>(Normalize(sql, LiteralBinding.SimpleParameterized));

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql);
        Assert.Contains("ParameterizedText=", plan, StringComparison.Ordinal);
        Assert.Contains("StatementOptmLevel=\"TRIVIAL\"", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("Constant Scan", plan, StringComparison.Ordinal);
        Assert.Contains("IndexScan", plan, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a < 5 AND a > 6")]
    [InlineData("a = 5 AND a > 5")]
    [InlineData("a = 1 AND b = 2 AND a = 3")]
    public async Task ModuleBodyKeepsLiteralsAsConstants_LiteralIntervalFoldsEvenInATrivialPlan(string predicate)
    {
        var procedure = $"dbo.Fold{Math.Abs(predicate.GetHashCode(StringComparison.Ordinal))}";
        var sql = $"SELECT id FROM dbo.T WHERE {predicate};";
        await ExecuteAsync($"CREATE OR ALTER PROCEDURE {procedure} AS {sql}");

        Assert.IsType<RelConstTableGet>(Normalize(sql, LiteralBinding.Constants));
        Assert.Equal(LiteralBinding.Constants, BindingInsideModule($"CREATE PROCEDURE dbo.P AS {sql}"));

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, $"EXEC {procedure}");
        Assert.Contains("StatementOptmLevel=\"TRIVIAL\"", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("ParameterizedText=", plan, StringComparison.Ordinal);
        Assert.Contains("Constant Scan", plan, StringComparison.Ordinal);
    }

    [Fact]
    public void AdHocStatementThatMayBeSimpleParameterizedBindsLiteralsAsParameters()
    {
        Assert.Equal(LiteralBinding.SimpleParameterized, BindingAdHoc("SELECT id FROM dbo.T WHERE a < 5 AND a > 6;"));
    }

    [Theory]
    [InlineData("a = 5 AND a IS NULL")]
    [InlineData("a IS NULL AND a > 5")]
    [InlineData("a > 5 AND a IS NULL")]
    public async Task NullnessContradictionIsIndependentOfTheLiteralValue_FoldsInATrivialPlanWithParameters(string predicate)
    {
        var sql = $"SELECT id FROM dbo.T WHERE {predicate};";

        Assert.IsType<RelConstTableGet>(Normalize(sql, LiteralBinding.SimpleParameterized));

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql);
        Assert.Contains("ParameterizedText=", plan, StringComparison.Ordinal);
        Assert.Contains("StatementOptmLevel=\"TRIVIAL\"", plan, StringComparison.Ordinal);
        Assert.Contains("Constant Scan", plan, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT id FROM dbo.T WHERE a <> 5 AND a < 5 AND a > 6")]
    [InlineData("SELECT id FROM dbo.T WHERE NOT a = 5 AND a < 5 AND a > 6")]
    public async Task UnabsorbedPredicateMakesTheEngineFullyOptimize_LiteralIntervalFolds(string statement)
    {
        var sql = statement + ";";

        Assert.IsType<RelConstTableGet>(Normalize(sql, LiteralBinding.SimpleParameterized));

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql);
        Assert.Contains("StatementOptmLevel=\"FULL\"", plan, StringComparison.Ordinal);
        Assert.Contains("Constant Scan", plan, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SeveralIndexesOnAnEmptyTable_TrivialPlanKeepsParametersSoNothingFolds()
    {
        const string sql = "SELECT id FROM dbo.M WHERE a < 5 AND a > 6;";

        Assert.IsNotType<RelConstTableGet>(Normalize(sql, LiteralBinding.SimpleParameterized));

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql);
        Assert.Contains("StatementOptmLevel=\"TRIVIAL\"", plan, StringComparison.Ordinal);
        Assert.Contains("ParameterizedText=", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("Constant Scan", plan, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a = @p AND a IS NULL")]
    [InlineData("a > @p AND a IS NULL")]
    public async Task ComparisonWithAProcedureParameterImpliesNotNull_ContradictionFolds(string predicate)
    {
        var procedure = $"dbo.NotNull{Math.Abs(predicate.GetHashCode(StringComparison.Ordinal))}";
        var body = $"SELECT id FROM dbo.T WHERE {predicate};";
        await ExecuteAsync($"CREATE OR ALTER PROCEDURE {procedure} @p INT AS {body}");

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, $"EXEC {procedure} 5");
        Assert.Contains("Constant Scan", plan, StringComparison.Ordinal);

        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", SchemaDdl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", $"CREATE PROCEDURE dbo.P @p INT AS {body}");
        var finder = new FirstSelectFinder();
        parsed.Fragment!.Accept(finder);
        var bound = SqlAlgebrizer.Bind(finder.Select!, catalog);
        bound.ColRefs.VariableTypes = new Dictionary<string, SqlType?>(StringComparer.OrdinalIgnoreCase) { ["@p"] = new SqlType(SqlTypeCategory.Int) };
        Assert.IsType<RelConstTableGet>(QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, LiteralBinding.SimpleParameterized));
    }

    private sealed class FirstSelectFinder : TSqlFragmentVisitor
    {
        public SelectStatement? Select { get; private set; }

        public override void ExplicitVisit(SelectStatement node) => Select ??= node;
    }

    [Theory]
    [InlineData("SELECT TOP 5 id FROM dbo.T WHERE a < 5 AND a > 6")]
    [InlineData("SELECT a FROM dbo.T WHERE a < 5 AND a > 6 GROUP BY a")]
    [InlineData("SELECT DISTINCT a FROM dbo.T WHERE a < 5 AND a > 6")]
    [InlineData("SELECT id FROM dbo.T WHERE a < 5 AND a > 6 OPTION (MAXDOP 1)")]
    [InlineData("SELECT id FROM dbo.T WHERE a < 5 AND a > 6 OPTION (RECOMPILE)")]
    [InlineData("SELECT id FROM dbo.T WHERE a IN (1, 2) AND a > 5")]
    [InlineData("SELECT id FROM dbo.T WHERE (a < 5 OR a > 10) AND a = 7")]
    [InlineData("SELECT t1.id FROM dbo.T AS t1 INNER JOIN dbo.T AS t2 ON t1.id = t2.id WHERE t1.a < 5 AND t1.a > 6")]
    public async Task StatementShapesSimpleParameterizationDoesNotTouch_LiteralsStayConstantsAndFold(string statement)
    {
        var sql = statement + ";";

        Assert.Equal(LiteralBinding.Constants, BindingAdHoc(sql));
        Assert.IsType<RelConstTableGet>(Normalize(sql, LiteralBinding.Constants));

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql);
        Assert.DoesNotContain("ParameterizedText=", plan, StringComparison.Ordinal);
        Assert.Contains("Constant Scan", plan, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT id FROM dbo.T WHERE a < 5 AND a > 6 ORDER BY b")]
    public async Task FullOptimizationReplacesParametersByConstants_LiteralIntervalFolds(string statement)
    {
        var sql = statement + ";";

        Assert.IsType<RelConstTableGet>(Normalize(sql, LiteralBinding.Constants));

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql);
        Assert.Contains("StatementOptmLevel=\"FULL\"", plan, StringComparison.Ordinal);
        Assert.Contains("Constant Scan", plan, StringComparison.Ordinal);
    }

    private static RelOp Normalize(string sql, LiteralBinding literals)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", SchemaDdl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", sql);
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[^1];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        return QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, literals);
    }

    private static LiteralBinding BindingAdHoc(string sql) => BindingOf(sql);

    private static LiteralBinding BindingInsideModule(string sql) => BindingOf(sql);

    private static LiteralBinding BindingOf(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", SchemaDdl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", sql);
        var rule = new BindingProbe();
        parsed.Fragment!.Accept(new ModuleWalker(
            parsed.SourcePath, catalog, new Dictionary<string, SilentScan.Core.Lineage.ResolvedRelation>(), rules: [rule]));
        return Assert.Single(rule.Bindings);
    }

    private sealed class BindingProbe : IModuleRule
    {
        public List<LiteralBinding> Bindings { get; } = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker) =>
            Bindings.Add(walker.LiteralBindingOf(node));
    }
}
