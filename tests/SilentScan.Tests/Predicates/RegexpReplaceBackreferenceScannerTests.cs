using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class RegexpReplaceBackreferenceScannerTests
{
    private static IReadOnlyList<RegexpReplaceBackreferenceFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return RegexpReplaceBackreferenceScanner.Scan(result);
    }

    [Fact]
    public void DollarBackreference_WithinCaptureGroupCount_Fires()
    {
        var findings = Scan("SELECT REGEXP_REPLACE('abc123def', '([a-z]+)([0-9]+)', '$2-$1');");

        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => f.Token == "$1");
        Assert.Contains(findings, f => f.Token == "$2");
    }

    [Theory]
    [InlineData("(?i)b", "$1")]
    [InlineData("(?i:a)b", "$1")]
    [InlineData("(?i:a)(b)", "$2")]
    [InlineData("(?s)(?i)b", "$1")]
    public void DollarToken_BeyondTheCapturingGroups_NeverFires(string pattern, string replacement)
    {
        Assert.Empty(Scan($"SELECT REGEXP_REPLACE('abc', '{pattern}', '[{replacement}]');"));
    }

    [Theory]
    [InlineData("(?i:a)(b)", "$1")]
    [InlineData("(?P<x>b)", "$1")]
    [InlineData("(?i)(b)", "$1")]
    public void DollarToken_OnACapturingGroup_StillFires(string pattern, string replacement)
    {
        Assert.Single(Scan($"SELECT REGEXP_REPLACE('abc', '{pattern}', '[{replacement}]');"));
    }

    [Fact]
    public void BackslashBackreference_NeverFires()
    {
        var findings = Scan("SELECT REGEXP_REPLACE('abc123def', '([a-z]+)([0-9]+)', '\\2-\\1');");

        Assert.Empty(findings);
    }

    [Fact]
    public void DollarToken_NoCaptureGroupsInPattern_NeverFires()
    {
        var findings = Scan("SELECT REGEXP_REPLACE('price is 5', '[0-9]+', '$1 off');");

        Assert.Empty(findings);
    }

    [Fact]
    public void DollarToken_ExceedsCaptureGroupCount_NeverFires()
    {
        var findings = Scan("SELECT REGEXP_REPLACE('abc', '(a)', '$2');");

        Assert.Empty(findings);
    }

    [Fact]
    public void NonCapturingGroup_NotCountedAsCaptureGroup()
    {
        var findings = Scan("SELECT REGEXP_REPLACE('abc', '(?:a)(b)', '$2');");

        Assert.Empty(findings);
    }

    [Fact]
    public void NonLiteralReplacement_NeverFires()
    {
        var findings = Scan("DECLARE @r VARCHAR(10) = '$1'; SELECT REGEXP_REPLACE('abc', '(a)', @r);");

        Assert.Empty(findings);
    }

    [Fact]
    public void NonLiteralPattern_NeverFires()
    {
        var findings = Scan("DECLARE @p VARCHAR(10) = '(a)'; SELECT REGEXP_REPLACE('abc', @p, '$1');");

        Assert.Empty(findings);
    }

    [Fact]
    public void OtherFunction_NeverFires()
    {
        var findings = Scan("SELECT REGEXP_LIKE('abc', '(a)') UNION ALL SELECT CONCAT('$1', 'x');");

        Assert.Empty(findings);
    }

    [Theory]
    [InlineData(@"\Q(\E(b)", "$2", false)]
    [InlineData(@"\Q(\E(b)", "$1", true)]
    [InlineData(@"\Q(b)", "$1", false)]
    public void ParenthesesInsideAQuotedLiteralRun_AreNotGroups(string pattern, string replacement, bool fires)
    {
        Assert.Equal(fires, Scan($"SELECT REGEXP_REPLACE('a(b', '{pattern}', '{replacement}');").Count > 0);
    }

    [Theory]
    [InlineData(@"[^)]+(a)", 1)]
    [InlineData(@"[](](a)", 1)]
    [InlineData(@"[\](](a)", 1)]
    [InlineData(@"[[:digit:](]+(a)", 1)]
    [InlineData(@"\Q((", 0)]
    [InlineData(@"\((a)", 1)]
    public void CaptureGroupCount_IgnoresParenthesesThatAreNotGroups(string pattern, int groups)
    {
        var findings = Scan($"SELECT REGEXP_REPLACE('a', '{pattern}', '\\{groups + 1}\\{Math.Max(groups, 1)}');");

        Assert.Equal($"\\{groups + 1}", Assert.Single(findings).Token);
    }

    [Theory]
    [InlineData("(a)", "$0")]
    [InlineData("a", "$0")]
    [InlineData("(a)", "[$0] and [$1]")]
    public void DollarZero_AlwaysFires_BecauseItStaysLiteral(string pattern, string replacement)
    {
        var finding = Assert.Single(Scan($"SELECT REGEXP_REPLACE('abc', '{pattern}', '{replacement}');"), f => f.Token == "$0");

        Assert.Equal(RegexpReplaceBackreferenceFindingKind.DollarToken, finding.Kind);
    }

    [Theory]
    [InlineData("(a)", @"X\0Y")]
    [InlineData("a", @"X\0Y")]
    public void BackslashZero_AlwaysFires_BecauseItIsEmittedLiterally(string pattern, string replacement)
    {
        var finding = Assert.Single(Scan($"SELECT REGEXP_REPLACE('abc', '{pattern}', '{replacement}');"));

        Assert.Equal(RegexpReplaceBackreferenceFindingKind.MissingGroup, finding.Kind);
        Assert.Equal(@"\0", finding.Token);
    }

    [Fact]
    public void DoubledBackslashBeforeZero_NeverFires()
    {
        Assert.Empty(Scan(@"SELECT REGEXP_REPLACE('abc', '(a)', 'X\\0Y');"));
    }

    [Theory]
    [InlineData("SELECT REGEXP_SUBSTR('abc', '(a)', 1, 1, 'c', 2);", true, "group 2")]
    [InlineData("SELECT REGEXP_SUBSTR('abc', '(a)', 1, 1, 'c', 1);", false, "")]
    [InlineData("SELECT REGEXP_INSTR('abc', '(a)', 1, 1, 0, 'c', 2);", true, "group 2")]
    [InlineData("SELECT REGEXP_INSTR('abc', '(a)', 1, 1, 0, 'c', 1);", false, "")]
    public void RegexpSubstrAndInstr_OutOfRangeGroup_FiresMissingGroup(string sql, bool fires, string expectedToken)
    {
        var findings = Scan(sql);
        if (!fires)
        {
            Assert.Empty(findings);
            return;
        }

        var finding = Assert.Single(findings);
        Assert.Equal(RegexpReplaceBackreferenceFindingKind.MissingGroup, finding.Kind);
        Assert.Equal(expectedToken, finding.Token);
    }
}
