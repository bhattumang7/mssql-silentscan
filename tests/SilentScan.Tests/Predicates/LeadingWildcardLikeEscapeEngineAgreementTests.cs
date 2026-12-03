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
        new("UnclosedLeadingSet", "V LIKE '[ab'", true),
        new("UnclosedLeadingRange", "V LIKE '[a-c'", true),
        new("LeadingSetOfTwoCharacters", "V LIKE '[a'", true),
        new("LoneOpeningBracket", "V LIKE '['", true),
        new("NegatedSetUnderAnEscape", "V LIKE '[^a]%' ESCAPE '\\'", true),
        new("UnclosedSetUnderAnEscape", "V LIKE '[ab' ESCAPE '\\'", true),
        new("UnclosedLeadingSetNotLike", "V NOT LIKE '[ab'", true),
        new("NegatedSetUnicode", "N LIKE '[^a]%'", true),
        new("UnclosedLeadingSetUnicode", "N LIKE '[ab'", true),
        new("UnclosedLeadingSetSqlCollation", "S LIKE '[ab'", true),
        new("NegatedSetSqlCollation", "S LIKE '[^a]%'", true),
        new("UnclosedLeadingSetBinary", "B LIKE '[ab'", true),
        new("EscapedBracketBeforeAnUnclosedSet", "V LIKE '\\[ab' ESCAPE '\\'", false),
        new("EscapedEscapeBeforeAnUnclosedSet", "V LIKE '\\\\[ab' ESCAPE '\\'", false),
        new("PrefixBeforeAnUnclosedSet", "V LIKE 'x[ab'", false),
        new("PrefixBeforeATrailingBracket", "V LIKE 'xy['", false),
        new("ClosedLeadingSet", "V LIKE '[ab]c%'", false),
        new("ClosedLeadingRangeUnicode", "N LIKE '[a-c]%'", false),
        new("ClosedLeadingSetSqlCollation", "S LIKE '[ab]%'", false),
        new("ClosedLeadingSetBinary", "B LIKE '[ab]%'", false),
        new("SingleMemberLeadingSet", "V LIKE '[a]%'", false),
        new("SingleMemberLeadingSetUnicode", "N LIKE '[a]b'", false),
        new("SingleMemberSetEscapedClosing", "V LIKE '[a!]' ESCAPE '!'", true),
    ];

    protected override string Ddl => FullDdl;

    protected override async Task SeedAsync() =>
        await ExecuteAsync("INSERT INTO dbo.L (Id, V, N, S, B) SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), CONCAT(ROW_NUMBER() OVER (ORDER BY (SELECT 1)), '5'), CONCAT(ROW_NUMBER() OVER (ORDER BY (SELECT 1)), '5'), CONCAT(ROW_NUMBER() OVER (ORDER BY (SELECT 1)), '5'), CONCAT(ROW_NUMBER() OVER (ORDER BY (SELECT 1)), '5') FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;");

    private static string FullDdl =>
        "CREATE TABLE dbo.L (Id INT NOT NULL PRIMARY KEY, V VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL, N NVARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL, S VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CS_AS NOT NULL, B VARCHAR(20) COLLATE Latin1_General_BIN2 NOT NULL);\nGO\n"
        + "CREATE INDEX IX_L_V ON dbo.L (V);\nCREATE INDEX IX_L_N ON dbo.L (N);\nCREATE INDEX IX_L_S ON dbo.L (S);\nCREATE INDEX IX_L_B ON dbo.L (B);\nGO\n"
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
