using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class WrappedColumnBesideAnotherSeekOracleTests : OracleTestFixture
{
    private const string TableDdl =
        "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, INDEX IX_A (A), INDEX IX_B (B));";

    protected override string Ddl => TableDdl;

    protected override Task SeedAsync() => ExecuteAsync(
        "INSERT dbo.T SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 "
        + "FROM sys.all_objects a CROSS JOIN sys.all_objects b; UPDATE STATISTICS dbo.T WITH FULLSCAN;");

    [Theory]
    [InlineData("A = 5 AND B + 1 = 2", true)]
    [InlineData("B + 1 = 2", false)]
    public async Task AWrappedColumnIsReportedUnlessAnotherColumnAlreadySeeks(string predicate, bool anotherColumnSeeks)
    {
        var plan = XDocument.Parse(await CaptureActualPlanAsync($"SELECT Id, A, B FROM dbo.T WHERE {predicate};"));
        Assert.Equal(anotherColumnSeeks, ShowPlan.SeekedColumns(plan, "T").Contains("A"));

        var report = await EngineAuthoritativeScan.ScanAsync($"{TableDdl}\nGO\nCREATE PROCEDURE dbo.P AS SELECT Id FROM dbo.T WHERE {predicate};");
        var findings = report.FindingsByRuleId.Values.SelectMany(f => f).OfType<SargabilityFinding>()
            .Where(f => f.Kind == SargabilityFindingKind.ColumnArithmetic);

        Assert.Equal(!anotherColumnSeeks, findings.Any());
    }
}
