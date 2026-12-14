using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.EditDistanceCappedComparisonRuleId)]
public sealed class EditDistanceCappedComparisonEngineFactOracleTests : EngineDivergenceOracleTestBase
{
    private const string Pairs = """
        (VALUES ('abcdefghij', 'zyxwvutsrq'), ('abcdef', 'uvwxyz'), ('kitten', 'sitting'), ('', 'abcdefgh'), ('abcdefgh', ''),
                ('a', 'abcdefghijklmnop'), ('same', 'same'), ('abcd', 'abxd')) AS p(a, b)
        """;

    private const string UnicodePairs = """
        (VALUES (N'abcdefghij', N'zyxwvutsrq'), (N'abcdef', N'uvwxyz'), (N'kitten', N'sitting'), (N'', N'abcdefgh'),
                (N'a', N'abcdefghijklmnop'), (N'same', N'same'), (N'abcd', N'abxd')) AS p(a, b)
        """;

    private const string Utf8Pairs = """
        (VALUES (CAST('abcdefghij' AS varchar(40)) COLLATE Latin1_General_100_CI_AS_SC_UTF8, CAST('zyxwvutsrq' AS varchar(40)) COLLATE Latin1_General_100_CI_AS_SC_UTF8),
                (CAST('abcdef' AS varchar(40)) COLLATE Latin1_General_100_CI_AS_SC_UTF8, CAST('uvwxyz' AS varchar(40)) COLLATE Latin1_General_100_CI_AS_SC_UTF8),
                (CAST('' AS varchar(40)) COLLATE Latin1_General_100_CI_AS_SC_UTF8, CAST('abcdefgh' AS varchar(40)) COLLATE Latin1_General_100_CI_AS_SC_UTF8)) AS p(a, b)
        """;

    [Theory]
    [InlineData(Pairs, 2, "> 2")]
    [InlineData(Pairs, 2, ">= 3")]
    [InlineData(Pairs, 2, "= 6")]
    [InlineData(Pairs, 4, "> 4")]
    [InlineData(Pairs, 1, "= 3")]
    [InlineData(UnicodePairs, 2, "> 2")]
    [InlineData(UnicodePairs, 3, ">= 4")]
    [InlineData(Utf8Pairs, 2, "> 2")]
    [InlineData(Utf8Pairs, 3, "= 6")]
    public async Task CapReachedOrExceeded_ResultNeverGoesAboveTheCap(string pairs, int cap, string comparison)
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170; ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;");
        var capped = $"SELECT COUNT(*) FROM {pairs} WHERE EDIT_DISTANCE(p.a, p.b, {cap}) {comparison};";
        var uncapped = $"SELECT COUNT(*) FROM {pairs} WHERE EDIT_DISTANCE(p.a, p.b) {comparison};";

        Assert.Equal(0, await ScalarAsync<int>(capped));
        Assert.True(await ScalarAsync<int>(uncapped) > 0);

        var finding = Assert.Single(EditDistanceCappedComparisonScanner.Scan(Parse(capped).Result));
        Assert.Equal(cap, finding.MaxDistance);
        Assert.Empty(EditDistanceCappedComparisonScanner.Scan(Parse(uncapped).Result));
    }

    [Theory]
    [InlineData(Pairs, 2, ">= 2")]
    [InlineData(Pairs, 4, "= 4")]
    public async Task CapReached_ResultEqualsTheCap_SoComparisonAtTheCapStaysReachable(string pairs, int cap, string comparison)
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170; ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;");
        var capped = $"SELECT COUNT(*) FROM {pairs} WHERE EDIT_DISTANCE(p.a, p.b, {cap}) {comparison};";

        Assert.True(await ScalarAsync<int>(capped) > 0);
        Assert.Empty(EditDistanceCappedComparisonScanner.Scan(Parse(capped).Result));
    }

    [Fact]
    public async Task NonPositiveCap_MeansNoCap()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170; ALTER DATABASE SCOPED CONFIGURATION SET PREVIEW_FEATURES = ON;");
        var sql = $"SELECT COUNT(*) FROM {Pairs} WHERE EDIT_DISTANCE(p.a, p.b, 0) > 2;";

        Assert.True(await ScalarAsync<int>(sql) > 0);
        Assert.Empty(EditDistanceCappedComparisonScanner.Scan(Parse(sql).Result));
    }
}
