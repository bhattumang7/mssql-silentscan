using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Reporting;

[Trait("Category", "Oracle")]
public sealed class FindingBaselineVerdictTests
{
    private const string Table = "CREATE TABLE dbo.Codes (Code VARCHAR(40) NOT NULL);\nCREATE INDEX IxCode ON dbo.Codes (Code);\nGO\n";

    [Fact]
    public async Task Apply_BaselineOfOneVerdict_DoesNotHideADifferentVerdictInTheSameModule()
    {
        var scanForced = await EngineAuthoritativeScan.ScanAsync(
            Table + "CREATE PROCEDURE dbo.P @Prefix NVARCHAR(20) AS BEGIN SELECT Code FROM dbo.Codes WHERE Code LIKE @Prefix; END\nGO\n", "Latin1_General_100_CI_AS");
        var other = await EngineAuthoritativeScan.ScanAsync(
            Table + "CREATE PROCEDURE dbo.P AS BEGIN SELECT Code FROM dbo.Codes WHERE Code LIKE N'abc%'; END\nGO\n", "Latin1_General_100_CI_AS");
        var baselined = scanForced.Find<TypedPredicateFinding>("TypedPredicateExtractor");
        var fresh = other.Find<TypedPredicateFinding>("TypedPredicateExtractor");
        Assert.NotEmpty(baselined);
        Assert.NotEmpty(fresh);
        Assert.DoesNotContain(fresh, finding => baselined.Any(old => old.Verdict == finding.Verdict));

        var result = FindingBaseline.Capture(scanForced).Apply(other);

        Assert.Equal(fresh.Count, result.Report.Find<TypedPredicateFinding>("TypedPredicateExtractor").Count);
    }
}
