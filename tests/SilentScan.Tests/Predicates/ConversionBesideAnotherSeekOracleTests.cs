using System.Xml.Linq;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
public sealed class ConversionBesideAnotherSeekOracleTests : OracleTestFixture
{
    private const string TableDdl =
        "CREATE TABLE dbo.T (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, V VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL, INDEX IX_A (A), INDEX IX_V (V));";

    protected override string Ddl => TableDdl;

    protected override Task SeedAsync() => ExecuteAsync(
        "INSERT dbo.T SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 'x' "
        + "FROM sys.all_objects a CROSS JOIN sys.all_objects b; UPDATE STATISTICS dbo.T WITH FULLSCAN;");

    [Theory]
    [InlineData("A = 5 AND V = N'x'", true)]
    [InlineData("V = N'x'", false)]
    public async Task AForcedConversionIsReportedUnlessAnotherColumnAlreadySeeks(string predicate, bool anotherColumnSeeks)
    {
        var plan = XDocument.Parse(await CaptureActualPlanAsync($"SELECT Id, A, V FROM dbo.T WHERE {predicate};"));
        Assert.Equal(anotherColumnSeeks, ShowPlan.SeekedColumns(plan, "T").Contains("A"));

        var report = await EngineAuthoritativeScan.ScanAsync($"{TableDdl}\nGO\nCREATE PROCEDURE dbo.P AS SELECT Id FROM dbo.T WHERE {predicate};");
        var findings = report.FindingsByRuleId.Values.SelectMany(f => f).OfType<TypedPredicateFinding>()
            .Where(f => f.Verdict == Verdict.ScanForced);

        Assert.Equal(!anotherColumnSeeks, findings.Any());
    }
}
