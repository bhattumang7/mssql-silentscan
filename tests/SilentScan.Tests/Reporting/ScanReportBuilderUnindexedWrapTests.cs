using SilentScan.Tests.Support;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Reporting;

[Trait("Category", "Oracle")]
public sealed class ScanReportBuilderUnindexedWrapTests
{
    private const string Sql = """
        CREATE TABLE dbo.Unindexed (Id INT NOT NULL, Code VARCHAR(20) NOT NULL, INDEX IX_Unindexed_IdCode (Id, Code));
        GO
        CREATE TABLE dbo.Indexed (Code VARCHAR(20) NOT NULL, INDEX IX_Indexed_Code (Code));
        GO
        SELECT 1 FROM dbo.Unindexed WHERE UPPER(Code) = 'X';
        GO
        SELECT 1 FROM dbo.Indexed WHERE UPPER(Code) = 'X';
        """;

    [Fact]
    public async Task OnlyTheFindingOnAColumnThatLeadsAnIndexIsPublished()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(Sql);

        var finding = Assert.Single(report.Find<SargabilityFinding>("NonSargablePredicateScanner"));
        Assert.Equal("dbo.Indexed", finding.TableQualifiedName);
        Assert.True(finding.Indexed);
    }
}
