using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.RegexpReplaceMissingGroupRuleId)]
public sealed class RegexpReplaceMissingGroupEngineFactOracleTests : EngineDivergenceOracleTestBase
{

    [Theory]
    [InlineData("(b)", @"<\2>", "a<>c", true)]
    [InlineData("(b)", @"<\1>", "a<b>c", false)]
    [InlineData("b", @"<\1>", "a<>c", true)]
    [InlineData("b", @"<\0>", @"a<\0>c", true)]
    [InlineData("(b)", @"<\0>", @"a<\0>c", true)]
    [InlineData("(b)", @"<\\0>", @"a<\0>c", false)]
    [InlineData("(?:b)(c)", @"<\2>", "a<>", true)]
    [InlineData("(?i:b)", @"<\1>", "a<>c", true)]
    [InlineData("(?P<x>b)", @"<\1>", "a<b>c", false)]
    [InlineData("[(]|b", @"<\1>", "a<>c", true)]
    [InlineData("[[:alpha:](]{3}", @"<\1>", "<>", true)]
    [InlineData(@"\Q(\E|b", @"<\1>", "a<>c", true)]
    [InlineData("(b)", @"<\\2>", @"a<\2>c", false)]
    public async Task BackslashReferenceBeyondTheCaptureGroups_IsReplacedWithNothing(
        string pattern, string replacement, string expected, bool dropped)
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;");
        var sql = $"SELECT REGEXP_REPLACE('abc', '{pattern}', '{replacement}');";

        Assert.Equal(expected, await ScalarAsync<string>(sql));

        var findings = RegexpReplaceBackreferenceScanner.Scan(Parse(sql).Result);
        Assert.Equal(dropped, findings.Any(f => f.Kind == RegexpReplaceBackreferenceFindingKind.MissingGroup));
    }

    [Fact]
    public async Task OnlyOneDigitFollowsTheBackslash()
    {
        await ExecuteAsync("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;");
        const string sql = @"SELECT REGEXP_REPLACE('abc', '(b)', '<\10>');";

        Assert.Equal("a<b0>c", await ScalarAsync<string>(sql));
        Assert.Empty(RegexpReplaceBackreferenceScanner.Scan(Parse(sql).Result));
    }
}
