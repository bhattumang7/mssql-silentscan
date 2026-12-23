using SilentScan.Tests.Support;

namespace SilentScan.Tests.Optimizer;

[Trait("Category", "Oracle")]
public sealed class GroupByPredicatePushdownOracleTests : OracleTestFixture
{
    protected override string Ddl => GroupByPredicatePushdownTests.SchemaDdl;

    [Theory]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING K = 'a';", true)]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING LEN(K) = 1;", false)]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING UPPER(K) = 'A';", false)]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING K = N'a';", false)]
    [InlineData("SELECT K, COUNT(*) FROM dbo.T GROUP BY K HAVING K LIKE '%a';", false)]
    [InlineData("SELECT K FROM dbo.T GROUP BY K HAVING LEN(K) = 1;", true)]
    [InlineData("SELECT N, COUNT(*) FROM dbo.T GROUP BY N HAVING ABS(N) = 1;", false)]
    [InlineData("SELECT N, COUNT(*) FROM dbo.T GROUP BY N HAVING N + 1 = 2;", true)]
    [InlineData("SELECT N, COUNT(*) FROM dbo.T GROUP BY N HAVING CAST(N AS BIGINT) = 1;", true)]
    public async Task PredicateCrossesTheGroupByAsSqlServerDoes(string sql, bool pushed)
    {
        var plan = await PlanInSessionAsync("SET NOCOUNT ON;", sql);

        Assert.Equal(pushed, !plan.Descendants().Any(e => (string?)e.Attribute("LogicalOp") == "Filter"));
    }
}
