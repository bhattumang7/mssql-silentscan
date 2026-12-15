using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Core.Catalog;
using SilentScan.Core.Reporting;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class StaleSelectStarViewPositionalBindingEngineAgreementTests : OracleTestFixture
{
    protected override string Ddl => """
        CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A VARCHAR(20) NOT NULL, B INT NOT NULL);
        GO
        INSERT INTO dbo.T (Id, A, B) VALUES (1, 'a', 10), (2, 'b', 20);
        GO
        CREATE VIEW dbo.V AS SELECT * FROM dbo.T;
        GO
        ALTER TABLE dbo.T DROP COLUMN A;
        GO
        ALTER TABLE dbo.T ADD X VARCHAR(20) NOT NULL DEFAULT '5';
        GO
        CREATE INDEX IX_T_X ON dbo.T (X);
        GO
        CREATE PROCEDURE dbo.P AS SELECT Id FROM dbo.V WHERE B = N'5';
        """;

    [Fact]
    public async Task TheStaleViewNameResolvesToTheColumnTheEngineReadsByPosition()
    {
        var planXml = await new PlanXmlCapture(Options).CaptureAsync(DatabaseName, "SELECT Id FROM dbo.V WHERE B = N'5';");
        Assert.Contains("CONVERT_IMPLICIT", planXml);
        Assert.Contains("[X]", planXml);

        var report = await EngineAuthoritativeScan.ScanAsync(Ddl);
        var finding = Assert.Single(report.Find<TypedPredicateFinding>("TypedPredicateExtractor"), f => f.Column.ColumnName == "X");
        Assert.Equal(Verdict.ScanForced, finding.Verdict);
        Assert.Equal("dbo.T", finding.Column.TableQualifiedName);
    }
}
