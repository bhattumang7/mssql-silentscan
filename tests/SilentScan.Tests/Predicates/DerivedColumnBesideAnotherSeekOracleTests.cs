using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class DerivedColumnBesideAnotherSeekOracleTests : OracleTestFixture
{
    private const string TableDdl =
        "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, INDEX IX_A (A), INDEX IX_B (B));";

    private const string ViewDdl = "CREATE VIEW dbo.V AS SELECT Id, A, CAST(B AS VARCHAR(10)) AS BText FROM dbo.T;";

    protected override string Ddl => $"{TableDdl}\nGO\n{ViewDdl}";

    protected override Task SeedAsync() => ExecuteAsync(
        "INSERT dbo.T SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 "
        + "FROM sys.all_objects a CROSS JOIN sys.all_objects b; UPDATE STATISTICS dbo.T WITH FULLSCAN;");

    [Theory]
    [InlineData("A = 5 AND BText = '1'", true)]
    [InlineData("BText = '1'", false)]
    public async Task ADerivedColumnIsReportedUnlessAnotherColumnAlreadySeeks(string predicate, bool anotherColumnSeeks)
    {
        var plan = XDocument.Parse(await CaptureActualPlanAsync($"SELECT Id, A FROM dbo.V WHERE {predicate};"));
        Assert.Equal(anotherColumnSeeks, ShowPlan.SeekedColumns(plan, "T").Contains("A"));

        var report = await EngineAuthoritativeScan.ScanAsync($"{Ddl}\nGO\nCREATE PROCEDURE dbo.P AS SELECT Id FROM dbo.V WHERE {predicate};");
        var findings = report.FindingsByRuleId.Values.SelectMany(f => f).OfType<ExpressionDerivedFinding>();

        Assert.Equal(!anotherColumnSeeks, findings.Any());
    }
}
