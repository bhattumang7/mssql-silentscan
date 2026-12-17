using SilentScan.Core.Reporting;

namespace SilentScan.Tests.Reporting;

public sealed class RuleCatalogMarkdownWriterTests
{
    [Fact]
    public void Write_EveryCatalogRule_LinksToItsOwnRuleDocSiteUrl()
    {
        var markdown = RuleCatalogMarkdownWriter.Write();

        foreach (var rule in RuleCatalog.BaseRules)
        {
            Assert.Contains($"]({RuleDocSite.RelativePath(rule.Id)})", markdown);
        }
    }

    [Fact]
    public void Write_TaglineCounts_MatchTheCatalog()
    {
        var markdown = RuleCatalogMarkdownWriter.Write();

        var withFixGuidance = RuleCatalog.BaseRules.Count(r => r.FixGuidance is not null);
        var withExamples = RuleCatalog.BaseRules.Count(r => r.Examples.Count > 0);

        Assert.Contains($"{RuleCatalog.BaseRules.Count} rules.", markdown);
        Assert.Contains($"{withFixGuidance} carry fix guidance", markdown);
        Assert.Contains($"{withExamples} link a real fixture example", markdown);
    }

    [Fact]
    public void Write_EveryRule_IsListedUnderExactlyOneOfTheTenFamilySections()
    {
        var markdown = RuleCatalogMarkdownWriter.Write();

        Assert.Equal(10, RuleFamilies.All.Count);
        Assert.Equal(RuleCatalog.BaseRules.Count, RuleCatalog.BaseRules.Count(r => RuleFamilies.All.Count(f => f.Contains(r.Id)) == 1));
        foreach (var family in RuleFamilies.All)
        {
            Assert.Contains($"<a id=\"{family.Slug}\"></a>", markdown, StringComparison.Ordinal);
            Assert.Contains($"](#{family.Slug})", markdown, StringComparison.Ordinal);
        }

        Assert.Equal(10, markdown.Split("\n## ").Length - 1);
    }

    [Fact]
    public void Write_RuleLink_SitsInsideItsOwnFamilySection()
    {
        var markdown = RuleCatalogMarkdownWriter.Write();

        foreach (var rule in RuleCatalog.BaseRules)
        {
            var family = RuleFamilies.Of(rule.Id);
            var sectionStart = markdown.IndexOf($"<a id=\"{family.Slug}\"></a>", StringComparison.Ordinal);
            var sectionEnd = markdown.IndexOf("\n<a id=", sectionStart + 1, StringComparison.Ordinal);
            sectionEnd = sectionEnd < 0 ? markdown.Length : sectionEnd;
            var linkAt = markdown.IndexOf($"]({RuleDocSite.RelativePath(rule.Id)})", StringComparison.Ordinal);
            Assert.InRange(linkAt, sectionStart, sectionEnd);
        }
    }

    [Fact]
    public void Of_RuleOutsideEveryFamily_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => RuleFamilies.Of("silentscan/not-a-family/some-rule"));
    }

    [Theory]
    [InlineData("UPDATE ... FROM ... JOIN where the source - if a row matches twice, one wins. MERGE errors.", "UPDATE ... FROM ... JOIN where the source - if a row matches twice, one wins.")]
    [InlineData("INSERT TOP (n) INTO t SELECT ... ORDER BY ... ignores the order. Use a CTE.", "INSERT TOP (n) INTO t SELECT ... ORDER BY ... ignores the order.")]
    [InlineData("A predicate on dbo.T reads it twice. Second sentence.", "A predicate on dbo.T reads it twice.")]
    [InlineData("A value, e.g. 1.5, is cut. Next.", "A value, e.g. 1.5, is cut.")]
    [InlineData("Only one sentence here", "Only one sentence here")]
    public void Summary_StopsAtTheEndOfTheFirstWholeSentence(string rationale, string expected)
    {
        Assert.Equal(expected, RuleCatalogMarkdownWriter.Summary(rationale));
    }

    [Fact]
    public void Write_BacktickSpans_ArePaired()
    {
        Assert.Equal(0, RuleCatalogMarkdownWriter.Write().Count(c => c == '`') % 2);
    }
}
