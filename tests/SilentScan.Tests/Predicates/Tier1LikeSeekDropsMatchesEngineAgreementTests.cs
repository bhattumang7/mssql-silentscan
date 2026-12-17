using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1LikeSeekDropsMatchesRuleId)]
public abstract class Tier1LikeSeekDropsMatchesEngineAgreementTests : OracleTestFixture
{
    private sealed record Case(string Name, string Predicate, bool? EngineDiffers, bool Flagged, string Hint = "", string Join = "", string Tail = "")
    {
        public string Table { get; init; } = "dbo.L";

        public string Statement(string select) => $"{select} FROM {Table} AS l {Hint} {Join} WHERE {Predicate}{Tail}";

        public string ScanStatement => $"SELECT COUNT(*) FROM {Table} AS l WITH (FORCESCAN) {Join} WHERE {Predicate}";
    }

    private static readonly string[] Values = ["ab", "ac", "a^", "a", "b", "ax", "a-", "a]", "a^b", "axb", "a^x", "ab^", "a b", "abc", "a^]", "ab]", "xa]", "abx]"];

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
        new("SetHoldingBracketAndLetter", "V LIKE '[^]a]%'", true, true),
        new("SetClosedByLaterBracket", "V LIKE 'a[^]]'", true, true),
        new("SetClosedByLaterBracketAndLetter", "V LIKE 'a[^]x]'", true, true),
        new("EmptySetBeforeEmptyNegatedSet", "V LIKE '[]a][^]'", false, false),
        new("NegatedMember", "V LIKE 'a[^a]'", false, false),
        new("ClosingBracketMember", "V LIKE 'a[]]'", false, false),
        new("PlainPrefix", "V LIKE 'a%'", false, false),
        new("UnindexedColumn", "X LIKE 'a[^]'", false, false),
        new("NotLike", "V NOT LIKE 'a[^]'", null, false),
        new("WithEscape", "V LIKE 'a[^]' ESCAPE '\\'", null, false),
        new("VariablePattern", "V LIKE @p", null, false),
        new("HintNamedIndexLeadingTheColumn", "V LIKE 'a[^]'", true, true, "WITH (INDEX(IX_L_V))"),
        new("HintNamedIndexLeadingAnotherColumn", "V LIKE 'a[^]'", false, false, "WITH (INDEX(IX_L_W))"),
        new("HintIndexZero", "V LIKE 'a[^]'", false, false, "WITH (INDEX(0))"),
        new("HintForceSeek", "V LIKE 'a[^]'", true, true, "WITH (FORCESEEK)"),
        new("HintForceScan", "V LIKE 'a[^]'", false, false, "WITH (FORCESCAN)"),
        new("OptionHintNamingTheOtherTable", "V LIKE 'a[^]'", true, true, "WITH (FORCESEEK, INDEX(IX_L_V))", "JOIN dbo.M AS m ON m.Id = l.Id", " OPTION (TABLE HINT(m, FORCESCAN))"),
        new("OptionHintNamingTheTable", "V LIKE 'a[^]'", false, false, "", "", " OPTION (TABLE HINT(l, FORCESCAN))"),
        new("OptionIndexHintNamingTheIndexLeadingTheColumn", "V LIKE 'a[^]'", true, true, "", "", " OPTION (TABLE HINT(l, INDEX(IX_L_V)))"),
        new("ForceSeekNamingTheIndexLeadingTheColumn", "V LIKE 'a[^]'", true, true, "WITH (FORCESEEK (IX_L_V (V)))"),
        new("ForceSeekNamingAnIndexLeadingAnotherColumn", "V LIKE 'a[^]' AND W = 'ab'", false, false, "WITH (FORCESEEK (IX_L_W (W)))"),
        new("HintIndexOneWhenTheClusteredKeyLeadsTheColumn", "V LIKE 'a[^]'", true, true, "WITH (INDEX(1))") { Table = "dbo.C" },
        new("HintIndexOneWhenTheClusteredKeyLeadsAnotherColumn", "V LIKE 'a[^]'", false, false, "WITH (INDEX(1))"),
        new("NoExpandOnAViewOverTheIndexedColumn", "V LIKE 'a[^]'", false, false, "WITH (NOEXPAND)") { Table = "dbo.VL" },
    ];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.L (Id INT NOT NULL PRIMARY KEY, V VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL, W VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL, X VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL);\nGO\n"
        + "CREATE INDEX IX_L_V ON dbo.L (V);\nCREATE INDEX IX_L_W ON dbo.L (W);\nGO\n"
        + "INSERT INTO dbo.L (Id, V, W, X) VALUES " + string.Join(", ", Values.Select((v, i) => $"({i + 1}, '{v}', '{v}', '{v}')")) + ";\nGO\n"
        + "CREATE TABLE dbo.M (Id INT NOT NULL PRIMARY KEY);\nGO\nINSERT INTO dbo.M (Id) SELECT Id FROM dbo.L;\nGO\n"
        + "CREATE TABLE dbo.C (V VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL PRIMARY KEY CLUSTERED, Id INT NOT NULL);\nGO\n"
        + "INSERT INTO dbo.C (V, Id) SELECT V, Id FROM dbo.L;\nGO\n"
        + "CREATE VIEW dbo.VL WITH SCHEMABINDING AS SELECT Id, V FROM dbo.L;\nGO\n"
        + "CREATE UNIQUE CLUSTERED INDEX IX_VL_Id ON dbo.VL (Id);\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} @p VARCHAR(20) = 'a[^]' AS {c.Statement("SELECT l.Id")};\nGO\n"));

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerFlagsThePatternExactlyWhereTheSeekLeavesOutRows(string name)
    {
        var match = Cases.Single(c => c.Name == name);
        if (match.EngineDiffers is { } expected)
        {
            var viaPlan = await ScalarAsync<int>(match.Statement("SELECT COUNT(*)") + ";");
            var viaScan = await ScalarAsync<int>(match.ScanStatement + ";");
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
