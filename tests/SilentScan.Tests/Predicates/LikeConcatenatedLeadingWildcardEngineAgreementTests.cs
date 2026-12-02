using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.Tier1LeadingWildcardLikeRuleId)]
public sealed class LikeConcatenatedLeadingWildcardEngineAgreementTests : OracleTestFixture
{
    private const int ScanReads = 40;

    private sealed record PatternCase(string Name, string Pattern, bool ReadsTheWholeIndex);

    private static readonly PatternCase[] Cases =
    [
        new("LiteralLeadingPercent", "'%abc'", true),
        new("PercentPlusVariable", "'%' + @p", true),
        new("UnderscorePlusVariable", "'_' + @p", true),
        new("ConcatPercentVariable", "CONCAT('%', @p)", true),
        new("ConcatUnderscoreVariable", "CONCAT('_', @p)", true),
        new("VariablePlusPercent", "@p + '%'", false),
        new("ConcatVariablePercent", "CONCAT(@p, '%')", false),
        new("LiteralPrefix", "'abc%'", false),
        new("PrefixLiteralPlusVariable", "'ab' + @p", false),
    ];

    private static readonly Lazy<Task<HashSet<string>>> FlaggedProcedures = new(FlaggedProceduresAsync);

    public static TheoryData<string> CaseNames() => [.. Cases.Select(c => c.Name)];

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.L (Id INT NOT NULL PRIMARY KEY, V VARCHAR(20) NOT NULL);\nGO\n"
        + "INSERT INTO dbo.L (Id, V) SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), 'row' + CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS VARCHAR(10)) FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;\nGO\n"
        + "CREATE INDEX IX_L_V ON dbo.L (V);\nGO\n"
        + string.Concat(Cases.Select(c => $"CREATE PROCEDURE dbo.P_{c.Name} AS BEGIN DECLARE @p VARCHAR(10) = 'abc'; SELECT COUNT(*) FROM dbo.L WHERE V LIKE {c.Pattern}; END\nGO\n"));

    private static async Task<HashSet<string>> FlaggedProceduresAsync()
    {
        var report = await EngineAuthoritativeScan.ScanAsync(FullDdl);
        return [.. report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<SargabilityFinding>()
            .Where(f => f.Kind == SargabilityFindingKind.LeadingWildcardLike).Select(f => f.SourcePath)];
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task ScannerReportsTheLikeExactlyWhereTheEngineReadsTheWholeIndex(string name)
    {
        var match = Cases.Single(c => c.Name == name);

        var reads = await ScalarAsync<long>(
            "DECLARE @r0 BIGINT = (SELECT logical_reads FROM sys.dm_exec_requests WHERE session_id = @@SPID); "
            + $"DECLARE @p VARCHAR(10) = 'abc'; DECLARE @c INT = (SELECT COUNT(*) FROM dbo.L WHERE V LIKE {match.Pattern}); "
            + "SELECT (SELECT logical_reads FROM sys.dm_exec_requests WHERE session_id = @@SPID) - @r0;");
        var flagged = (await FlaggedProcedures.Value).Contains($"dbo.P_{name}");

        Assert.Equal(match.ReadsTheWholeIndex, reads >= ScanReads);
        Assert.Equal(match.ReadsTheWholeIndex, flagged);
    }
}
