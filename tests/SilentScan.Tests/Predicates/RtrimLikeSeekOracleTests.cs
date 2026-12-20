using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class RtrimLikeSeekOracleTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.T (V VARCHAR(40) NOT NULL, C CHAR(40) NOT NULL, N NVARCHAR(40) NOT NULL, P CHAR(100) NOT NULL);
        CREATE CLUSTERED INDEX CX ON dbo.T (P);
        CREATE INDEX IX ON dbo.T (V);
        CREATE INDEX IC ON dbo.T (C);
        CREATE INDEX IW ON dbo.T (N);
        """;

    [Theory]
    [InlineData("RTRIM(V) LIKE @p", true)]
    [InlineData("RTRIM(C) LIKE @p", true)]
    [InlineData("RTRIM(N) LIKE @p", true)]
    [InlineData("RTRIM(V) LIKE 'ab%'", false)]
    [InlineData("LTRIM(V) LIKE @p", false)]
    [InlineData("RTRIM(V) LIKE @p + '%'", true)]
    [InlineData("RTRIM(V) LIKE CONCAT(@p, '%')", true)]
    [InlineData("RTRIM(V, '3') LIKE @p", true)]
    [InlineData("RTRIM(V) LIKE CAST('ab%' AS VARCHAR(10))", false)]
    public async Task TrimWrappedLike_IsReportedOnlyWhenItLosesTheSeek(string predicate, bool seeks)
    {
        var plan = await PlanInSessionAsync(string.Empty, $"DECLARE @p VARCHAR(40) = 'ab%'; SELECT 1 FROM dbo.T WHERE {predicate};");
        Assert.Equal(seeks, plan.Descendants().Any(element => (string?)element.Attribute("PhysicalOp") == "Index Seek"));

        var report = await EngineAuthoritativeScan.ScanOnAsync(
            Ddl + $"\nGO\nCREATE PROCEDURE dbo.Q @p VARCHAR(40) AS BEGIN SELECT V FROM dbo.T WHERE {predicate}; END\nGO\n", Options, null);

        Assert.Equal(!seeks, report.FindingsByRuleId.Values.SelectMany(group => group).Any(finding => finding is not IndexDesignFinding));
    }

    [Fact]
    public async Task TrimWrappedLikeAgainstAnotherRowOfTheSameTableSeeks()
    {
        const string query = "SELECT a.V FROM dbo.T AS b JOIN dbo.T AS a ON RTRIM(a.V) LIKE b.V + '%'";
        var plan = await PlanInSessionAsync(string.Empty, query + " OPTION (LOOP JOIN, FORCE ORDER, TABLE HINT(a, FORCESEEK));");
        Assert.Contains(plan.Descendants(), element => (string?)element.Attribute("PhysicalOp") == "Index Seek");

        var report = await EngineAuthoritativeScan.ScanOnAsync(Ddl + $"\nGO\nCREATE PROCEDURE dbo.Q AS BEGIN {query}; END\nGO\n", Options, null);

        Assert.DoesNotContain(report.FindingsByRuleId.Values.SelectMany(group => group).OfType<SargabilityFinding>(), finding => finding.Kind == SargabilityFindingKind.FunctionWrappedColumn);
    }
}
