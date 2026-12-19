using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class TrivialPlanEligibilityOracleTests : OracleTestFixture
{
    private const string SchemaDdl = """
        CREATE TABLE dbo.Hp (Id INT NOT NULL, A INT NULL, B INT NULL, V VARCHAR(20) NULL);
        GO
        CREATE TABLE dbo.Pk (Id INT NOT NULL PRIMARY KEY, A INT NULL, B INT NULL, V VARCHAR(20) NULL);
        GO
        CREATE TABLE dbo.Ix (Id INT NOT NULL PRIMARY KEY, A INT NULL, B INT NULL, V VARCHAR(20) NULL);
        CREATE INDEX ix_ix_a ON dbo.Ix (A);
        GO
        CREATE TABLE dbo.Uq (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, V VARCHAR(20) NULL);
        CREATE UNIQUE INDEX ux_uq_ab ON dbo.Uq (A, B);
        GO
        """;

    protected override string Ddl => SchemaDdl;

    [Theory]
    [InlineData("SELECT * FROM dbo.Hp")]
    [InlineData("SELECT * FROM dbo.Hp WHERE b = 3")]
    [InlineData("SELECT id FROM dbo.Pk WHERE id = 5")]
    [InlineData("SELECT id FROM dbo.Pk WHERE a = 5")]
    [InlineData("SELECT id FROM dbo.Pk WHERE id > 5")]
    [InlineData("SELECT id FROM dbo.Pk WHERE a IS NULL")]
    [InlineData("SELECT id FROM dbo.Pk WHERE id IS NULL")]
    [InlineData("SELECT id FROM dbo.Pk WHERE a = 1 OR a = 2")]
    [InlineData("SELECT id FROM dbo.Pk WHERE id = 1 OR id = 2")]
    [InlineData("SELECT id FROM dbo.Pk WHERE id IN (1, 2)")]
    [InlineData("SELECT id FROM dbo.Pk WHERE id BETWEEN 1 AND 5")]
    [InlineData("SELECT id FROM dbo.Pk WHERE id = 1 AND (b = 1 OR b = 2)")]
    [InlineData("SELECT id FROM dbo.Uq WHERE a = 5 AND b = 3")]
    [InlineData("SELECT * FROM dbo.Uq WHERE a = 5 AND b = 3")]
    [InlineData("SELECT * FROM dbo.Uq WHERE a IS NOT NULL")]
    [InlineData("SELECT id FROM dbo.Pk WHERE a <> 5")]
    [InlineData("SELECT id FROM dbo.Pk WHERE NOT a = 5")]
    [InlineData("SELECT id FROM dbo.Pk WHERE id <> 5")]
    [InlineData("SELECT id FROM dbo.Ix WHERE a <> 5")]
    [InlineData("SELECT id FROM dbo.Pk WHERE ABS(a) = 5")]
    [InlineData("SELECT id FROM dbo.Pk WHERE v LIKE 'x%'")]
    [InlineData("SELECT * FROM dbo.Ix WHERE a = 3")]
    [InlineData("SELECT * FROM dbo.Ix WHERE b = 3")]
    [InlineData("SELECT * FROM dbo.Ix WHERE a = 1 OR a = 2")]
    [InlineData("SELECT id FROM dbo.Ix WHERE b = 3 OR b = 4")]
    [InlineData("SELECT COUNT(*) FROM dbo.Pk")]
    [InlineData("SELECT SUM(a) FROM dbo.Pk WHERE id > 5")]
    [InlineData("SELECT MIN(a) FROM dbo.Pk")]
    [InlineData("SELECT MAX(id) FROM dbo.Pk")]
    [InlineData("SELECT COUNT(DISTINCT a) FROM dbo.Pk")]
    [InlineData("SELECT COUNT(*), MIN(a) FROM dbo.Pk")]
    [InlineData("SELECT * FROM dbo.Pk TABLESAMPLE (10 PERCENT)")]
    [InlineData("SELECT * FROM dbo.Pk TABLESAMPLE (10 PERCENT) WHERE a = 5")]
    [InlineData("SELECT * FROM dbo.Hp TABLESAMPLE (10 PERCENT) WHERE a = 5")]
    [InlineData("SELECT id FROM dbo.Pk WITH (FORCESEEK) WHERE id = 5")]
    [InlineData("SELECT id FROM dbo.Ix WITH (FORCESEEK) WHERE a = 5")]
    [InlineData("SELECT TOP (10) id FROM dbo.Pk")]
    [InlineData("SELECT TOP (10) PERCENT id FROM dbo.Pk")]
    [InlineData("SELECT TOP (10) WITH TIES id FROM dbo.Pk ORDER BY id")]
    public async Task EligibilityVerdictAgreesWithTheOptimizationLevelTheEngineReports(string sql)
    {
        var verdict = Verdict(sql + ";");

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, sql + ";");
        var trivial = plan.Contains("StatementOptmLevel=\"TRIVIAL\"", StringComparison.Ordinal);
        var full = plan.Contains("StatementOptmLevel=\"FULL\"", StringComparison.Ordinal);
        Assert.True(trivial ^ full, plan);

        if (verdict == TrivialPlanVerdict.Eligible)
        {
            Assert.True(trivial, $"{verdict}: {sql}");
        }
        else if (verdict == TrivialPlanVerdict.NotEligible)
        {
            Assert.True(full, $"{verdict}: {sql}");
        }
    }

    [Theory]
    [InlineData("SELECT id FROM dbo.Pk WHERE a <> 5", TrivialPlanVerdict.NotEligible)]
    [InlineData("SELECT id FROM dbo.Pk WHERE a = 1 OR a = 2", TrivialPlanVerdict.NotEligible)]
    [InlineData("SELECT TOP (10) PERCENT id FROM dbo.Pk", TrivialPlanVerdict.NotEligible)]
    [InlineData("SELECT * FROM dbo.Pk TABLESAMPLE (10 PERCENT)", TrivialPlanVerdict.NotEligible)]
    [InlineData("SELECT * FROM dbo.Hp TABLESAMPLE (10 PERCENT) WHERE a = 5", TrivialPlanVerdict.NotEligible)]
    [InlineData("SELECT MIN(a) FROM dbo.Pk", TrivialPlanVerdict.NotEligible)]
    [InlineData("SELECT COUNT(DISTINCT a) FROM dbo.Pk", TrivialPlanVerdict.NotEligible)]
    [InlineData("SELECT id FROM dbo.Pk WHERE id <> 5", TrivialPlanVerdict.DataDependent)]
    [InlineData("SELECT id FROM dbo.Pk WHERE id = 5", TrivialPlanVerdict.Eligible)]
    [InlineData("SELECT * FROM dbo.Hp WHERE b = 3", TrivialPlanVerdict.Eligible)]
    [InlineData("SELECT * FROM dbo.Pk TABLESAMPLE (10 PERCENT) WHERE a = 5", TrivialPlanVerdict.Eligible)]
    [InlineData("SELECT SUM(a) FROM dbo.Pk", TrivialPlanVerdict.Eligible)]
    [InlineData("SELECT * FROM dbo.Uq WHERE a = 5 AND b = 3", TrivialPlanVerdict.Eligible)]
    public void VerdictIsDecidedForTheShapesTheEngineDecidesWithoutRowCounts(string sql, TrivialPlanVerdict expected)
    {
        Assert.Equal(expected, Verdict(sql + ";"));
    }

    private static TrivialPlanVerdict Verdict(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", SchemaDdl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", sql);
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[^1];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
        return TrivialPlanEligibility.Evaluate(normalized, bound.ColRefs, catalog.IdentifierComparer);
    }
}
