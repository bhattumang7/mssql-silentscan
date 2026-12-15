using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;
using SilentScan.Tests.Support;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.VerdictScanForcedRuleId)]
public sealed class VariableComparisonContradictionOracleTests : OracleTestFixture
{
    private const string SchemaDdl = """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NULL, B INT NULL, F FLOAT NULL, V VARCHAR(20) NULL);
        GO
        """;

    private const string Declarations = "DECLARE @p INT = 5, @q INT = 7, @d DATETIME = GETDATE(), @s VARCHAR(5) = 'a';\n";

    protected override string Ddl => SchemaDdl;

    [Theory]
    [InlineData("a < 5 AND a > 5 ORDER BY b")]
    [InlineData("a < @p AND a > @p")]
    [InlineData("a = @p AND a <> @p")]
    [InlineData("a < @p AND a >= @p")]
    [InlineData("@p > a AND a > @p")]
    [InlineData("a < @p + 1 AND a > @p + 1")]
    [InlineData("a < ABS(@p) AND a > ABS(@p)")]
    [InlineData("a < CAST(@p AS BIGINT) AND a > CAST(@p AS BIGINT)")]
    [InlineData("a < @p AND a > @p AND b = 3")]
    [InlineData("a < @p AND NOT a <= @p")]
    [InlineData("a < YEAR(@d) AND a > YEAR(@d)")]
    [InlineData("a < ISNULL(@p, 1) AND a > ISNULL(@p, 1)")]
    [InlineData("v < @s AND v > @s")]
    [InlineData("a < @p AND b > @p AND a = b")]
    [InlineData("a = @p AND b = @p AND a < 3 AND b > 10")]
    [InlineData("a = @p AND b = @p AND a < @q AND b > @q")]
    public async Task ContradictoryComparisonsAgainstSameVariableExpression_FoldToEmptyMatchingSqlServer(string predicate)
    {
        var sql = $"SELECT id FROM dbo.T WHERE {predicate};";
        Assert.IsType<RelConstTableGet>(Normalize(sql));
        Assert.Equal(0, ((RelConstTableGet)Normalize(sql)).RowCount);

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, Declarations + sql);
        Assert.Contains("Constant Scan", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("IndexScan", plan, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a <= @p AND a >= @p")]
    [InlineData("a < @p + 0 AND a > @p")]
    [InlineData("a < @p AND a > @q")]
    [InlineData("a < GETDATE() AND a > GETDATE()")]
    [InlineData("f < RAND() AND f > RAND()")]
    [InlineData("a < @p OR a > @p")]
    [InlineData("a < @p AND (a > @p OR b = 1)")]
    [InlineData("a < CAST(@p AS BIGINT) AND a > TRY_CAST(@p AS BIGINT)")]
    [InlineData("a < LEN(CONVERT(VARCHAR(30), @d, 101)) AND a > LEN(CONVERT(VARCHAR(30), @d, 103))")]
    [InlineData("a < 0 - @p AND a > -@p")]
    [InlineData("a < (SELECT 5) AND a > (SELECT 5)")]
    public async Task ComparisonsTheEngineDoesNotMatch_StayScansMatchingSqlServer(string predicate)
    {
        var sql = $"SELECT id FROM dbo.T WHERE {predicate};";
        Assert.IsNotType<RelConstTableGet>(Normalize(sql));

        var plan = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, Declarations + sql);
        Assert.Contains("IndexScan", plan, StringComparison.Ordinal);
    }

    private static RelOp Normalize(string sql)
    {
        var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText("ddl.sql", SchemaDdl)]);
        var parsed = SqlScriptParser.ParseText("q.sql", sql);
        var select = (SelectStatement)((TSqlScript)parsed.Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        bound.ColRefs.VariableTypes = new Dictionary<string, SqlType?>(StringComparer.OrdinalIgnoreCase)
        {
            ["@p"] = new SqlType(SqlTypeCategory.Int),
            ["@q"] = new SqlType(SqlTypeCategory.Int),
            ["@d"] = new SqlType(SqlTypeCategory.DateTime),
            ["@s"] = new SqlType(SqlTypeCategory.VarChar, Length: 5),
        };
        return QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
    }
}
