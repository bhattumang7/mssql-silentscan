using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class ScalarUdfInOrderByOracleTests : OracleTestFixture
{
    private const string Setup = """
        CREATE TABLE dbo.T (Id INT NOT NULL, V INT NOT NULL);
        GO
        CREATE FUNCTION dbo.F (@v INT) RETURNS INT WITH SCHEMABINDING AS BEGIN RETURN @v * 2; END
        """;

    protected override string Ddl => Setup;

    [Theory]
    [InlineData("SELECT Id FROM dbo.T ORDER BY dbo.F(V)", true)]
    [InlineData("SELECT dbo.F(V) AS D, COUNT(*) AS C FROM dbo.T GROUP BY dbo.F(V)", true)]
    [InlineData("SELECT dbo.F(V) AS D FROM dbo.T", false)]
    [InlineData("SELECT Id, ROW_NUMBER() OVER (ORDER BY dbo.F(V)) AS R FROM dbo.T", false)]
    [InlineData("SELECT V, dbo.F(V) AS D FROM dbo.T GROUP BY GROUPING SETS ((V), ())", true)]
    [InlineData("SELECT V, dbo.F(MAX(Id)) AS D FROM dbo.T GROUP BY V", true)]
    public async Task InlineableFunction_IsReportedOnlyWhereTheEngineKeepsTheCall(string query, bool kept)
    {
        var report = await EngineAuthoritativeScan.ScanOnAsync(
            Setup + $"\nGO\nCREATE PROCEDURE dbo.P AS BEGIN {query}; END\nGO\n", Options, null);

        Assert.Equal(kept, report.FindingsByRuleId.Values.SelectMany(group => group).OfType<ScalarUdfFinding>().Any());

        if (query.Contains("OVER", StringComparison.Ordinal))
        {
            return;
        }

        var plan = await PlanInSessionAsync(string.Empty, query);
        Assert.Equal(kept, plan.Descendants().Any(element => element.Name.LocalName == "UserDefinedFunction"));
    }
}
