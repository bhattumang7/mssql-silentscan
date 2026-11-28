using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ScalarUdfNestedUnderViewOrTvfRuleId)]
public sealed class ScalarUdfNestedInliningOracleTests
{
    [Theory]
    [InlineData(160, "RETURN @x + 1;", false)]
    [InlineData(140, "RETURN @x + 1;", true)]
    [InlineData(160, "DECLARE @i INT = 0; WHILE @i < 0 SET @i += 1; RETURN @x + 1;", true)]
    public async Task ViewOverAUdfIsReportedOnlyWhileTheFunctionIsNotInlined(int compatibilityLevel, string body, bool fires)
    {
        var report = await EngineAuthoritativeScan.ScanAsync($"""
            ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {compatibilityLevel};
            GO
            CREATE TABLE dbo.T (V INT NOT NULL);
            GO
            CREATE FUNCTION dbo.F(@x INT) RETURNS INT AS BEGIN {body} END;
            GO
            CREATE VIEW dbo.W AS SELECT dbo.F(V) AS C FROM dbo.T;
            GO
            CREATE PROCEDURE dbo.P AS SELECT C FROM dbo.W;
            """);

        Assert.Equal(
            fires,
            report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ScalarUdfFinding>()
                .Any(finding => finding.Kind == ScalarUdfFindingKind.NestedUnderViewOrTvf));
    }
}
