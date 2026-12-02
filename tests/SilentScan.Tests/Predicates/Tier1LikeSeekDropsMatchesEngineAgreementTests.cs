using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1LikeSeekDropsMatchesRuleId)]
public abstract class Tier1LikeSeekDropsMatchesEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Predicate, bool? EngineDiffers, bool Flagged);

    private static readonly string[] Values = ["ab", "ac", "a^", "a", "b", "ax", "a-", "a]", "a^b", "axb", "a^x", "ab^", "a b", "abc", "a^]"];

    private static readonly Case[] Cases =
    [
        new("TrailingSet", "V LIKE 'a[^]'", true, true),
        new("OnlySet", "V LIKE '[^]'", true, true),
        new("MiddleSet", "V LIKE 'a[^]b'", true, true),
        new("SetThenPercent", "V LIKE 'a[^]%'", true, true),
        new("SetThenUnderscore", "V LIKE 'a[^]_'", true, true),
        new("SetAfterTwoLetters", "V LIKE 'ab[^]'", true, true),
        new("LeadingSetThenUnderscore", "V LIKE '[^]_'", true, true),
        new("LeadingSetThenPercent", "V LIKE '[^]%'", null, false),
        new("SetHoldingBracketAndLetter", "V LIKE '[^]a]%'", false, false),
        new("SetClosedByLaterBracket", "V LIKE 'a[^]]'", false, false),
        new("NegatedMember", "V LIKE 'a[^a]'", false, false),
        new("ClosingBracketMember", "V LIKE 'a[]]'", false, false),
        new("PlainPrefix", "V LIKE 'a%'", false, false),
        new("UnindexedColumn", "W LIKE 'a[^]'", false, false),
        new("NotLike", "V NOT LIKE 'a[^]'", null, false),
        new("WithEscape", "V LIKE 'a[^]' ESCAPE '\\'", null, false),
        new("VariablePattern", "V LIKE @p", null, false),
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.L (Id INT NOT NULL PRIMARY KEY, V VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL, W VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL);\nGO\n"
        + "CREATE INDEX IX_L_V ON dbo.L (V);\nGO\n"
        + "INSERT INTO dbo.L (Id, V, W) VALUES " + string.Join(", ", Values.Select((v, i) => $"({i + 1}, '{v}', '{v}')")) + ";\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} @p VARCHAR(20) = 'a[^]' AS SELECT Id FROM dbo.L WHERE {c.Predicate};\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsThePatternExactlyWhereTheSeekLeavesOutRows(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        if (match.EngineDiffers is { } expected)
        {
            var viaPlan = await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.L WHERE {match.Predicate};");
            var viaScan = await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.L WITH (FORCESCAN) WHERE {match.Predicate};");
            Assert.Equal(expected, viaPlan != viaScan);
        }

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
            .Any(f => f.Kind == SargabilityFindingKind.LikeSeekDropsMatches && f.SourcePath == $"dbo.P_{name}");

        Assert.Equal(match.Flagged, flagged);
    }
}

public sealed class Tier1LikeSeekDropsMatchesOnDockerTests : Tier1LikeSeekDropsMatchesEngineAgreementTests
{
}

public sealed class Tier1LikeSeekDropsMatchesOnLatestTests : Tier1LikeSeekDropsMatchesEngineAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
