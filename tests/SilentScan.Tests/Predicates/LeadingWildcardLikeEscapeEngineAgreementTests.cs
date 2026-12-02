using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1LeadingWildcardLikeRuleId)]
public abstract class LeadingWildcardLikeEscapeEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Predicate, bool Scans);

    private static readonly Case[] Cases =
    [
        new("UnescapedPercent", "V LIKE '%5' ESCAPE '\\'", true),
        new("UnescapedUnderscore", "V LIKE '_5' ESCAPE '\\'", true),
        new("EscapedPercent", "V LIKE '\\%5' ESCAPE '\\'", false),
        new("EscapedUnderscoreThenPercent", "V LIKE '\\_5%' ESCAPE '\\'", false),
        new("LiteralPrefix", "V LIKE '5%' ESCAPE '\\'", false),
        new("HashEscape", "V LIKE '#%5' ESCAPE '#'", false),
        new("PercentIsTheEscape", "V LIKE '%5' ESCAPE '%'", false),
        new("LeadingClass", "V LIKE '[a-c]%' ESCAPE '\\'", false),
        new("NoEscape", "V LIKE '%5'", true),
    ];

    protected override string Ddl => FullDdl;

    protected override async Task SeedAsync() =>
        await ExecuteAsync("INSERT INTO dbo.L (Id, V) SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), CONCAT(ROW_NUMBER() OVER (ORDER BY (SELECT 1)), '5') FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;");

    private static string FullDdl =>
        "CREATE TABLE dbo.L (Id INT NOT NULL PRIMARY KEY, V VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL);\nGO\n"
        + "CREATE INDEX IX_L_V ON dbo.L (V);\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} AS SELECT Id FROM dbo.L WHERE {c.Predicate};\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsTheEscapedPatternExactlyWhereTheEnginePlansAScan(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        var plan = await PlanInSessionAsync(string.Empty, $"SELECT Id FROM dbo.L WHERE {match.Predicate};");
        var seeks = plan.Descendants().Any(e => e.Name.LocalName == "RelOp" && (string?)e.Attribute("PhysicalOp") == "Index Seek");

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
            .Any(f => f.Kind == SargabilityFindingKind.LeadingWildcardLike && f.SourcePath == $"dbo.P_{name}");

        Assert.Equal(!match.Scans, seeks);
        Assert.Equal(match.Scans, flagged);
    }
}

public sealed class LeadingWildcardLikeEscapeOnDockerTests : LeadingWildcardLikeEscapeEngineAgreementTests
{
}

public sealed class LeadingWildcardLikeEscapeOnLatestTests : LeadingWildcardLikeEscapeEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
