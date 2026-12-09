using SilentScan.Core.Reporting;

namespace SilentScan.Tests.Reporting;

public sealed class RuleCatalogHtmlWriterTests
{
    [Fact]
    public void Write_EveryCatalogRule_LinksToItsOwnRuleDocSiteUrl()
    {
        var html = RuleCatalogHtmlWriter.Write();

        foreach (var rule in RuleCatalog.BaseRules)
        {
            Assert.Contains($"href=\"{RuleDocSite.RelativePath(rule.Id)}\"", html);
        }
    }

    [Fact]
    public void Write_TaglineCounts_MatchTheCatalog()
    {
        var html = RuleCatalogHtmlWriter.Write();

        var withFixGuidance = RuleCatalog.BaseRules.Count(r => r.FixGuidance is not null);
        var withExamples = RuleCatalog.BaseRules.Count(r => r.Examples.Count > 0);

        Assert.Contains($"{RuleCatalog.BaseRules.Count} rules.", html);
        Assert.Contains($"{withFixGuidance} carry fix guidance", html);
        Assert.Contains($"{withExamples} link a real fixture example", html);
    }

    [Fact]
    public void Write_EveryRule_IsListedUnderExactlyOneOfTheTenFamilySections()
    {
        var html = RuleCatalogHtmlWriter.Write();

        Assert.Equal(10, RuleFamilies.All.Count);
        Assert.Equal(RuleCatalog.BaseRules.Count, RuleCatalog.BaseRules.Count(r => RuleFamilies.All.Count(f => f.Contains(r.Id)) == 1));
        foreach (var family in RuleFamilies.All)
        {
            Assert.Contains($"<section class=\"family-section\" id=\"{family.Slug}\"", html, StringComparison.Ordinal);
            Assert.Contains($"href=\"#{family.Slug}\"", html, StringComparison.Ordinal);
        }

        Assert.Equal(10, html.Split("<section class=\"family-section\"").Length - 1);
    }

    [Fact]
    public void Write_RuleLink_SitsInsideItsOwnFamilySection()
    {
        var html = RuleCatalogHtmlWriter.Write();

        foreach (var rule in RuleCatalog.BaseRules)
        {
            var family = RuleFamilies.Of(rule.Id);
            var sectionStart = html.IndexOf($"id=\"{family.Slug}\"", StringComparison.Ordinal);
            var sectionEnd = html.IndexOf("</section>", sectionStart, StringComparison.Ordinal);
            var linkAt = html.IndexOf($"href=\"{RuleDocSite.RelativePath(rule.Id)}\"", StringComparison.Ordinal);
            Assert.InRange(linkAt, sectionStart, sectionEnd);
        }
    }

    [Fact]
    public void Of_RuleOutsideEveryFamily_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => RuleFamilies.Of("silentscan/not-a-family/some-rule"));
    }

    [Fact]
    public void Write_OffersAFilterBox()
    {
        var html = RuleCatalogHtmlWriter.Write();

        Assert.Contains("<input id=\"rule-filter\" type=\"search\"", html, StringComparison.Ordinal);
        Assert.Contains("<label for=\"rule-filter\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UPDATE ... FROM ... JOIN where the source - if a row matches twice, one wins. MERGE errors.", "UPDATE ... FROM ... JOIN where the source - if a row matches twice, one wins.")]
    [InlineData("INSERT TOP (n) INTO t SELECT ... ORDER BY ... ignores the order. Use a CTE.", "INSERT TOP (n) INTO t SELECT ... ORDER BY ... ignores the order.")]
    [InlineData("A predicate on dbo.T reads it twice. Second sentence.", "A predicate on dbo.T reads it twice.")]
    [InlineData("A value, e.g. 1.5, is cut. Next.", "A value, e.g. 1.5, is cut.")]
    [InlineData("Only one sentence here", "Only one sentence here")]
    public void Summary_StopsAtTheEndOfTheFirstWholeSentence(string rationale, string expected)
    {
        Assert.Equal(expected, RuleCatalogHtmlWriter.Summary(rationale));
    }

    [Fact]
    public void Write_SummaryWithBackticks_RendersInlineCode()
    {
        var html = RuleCatalogHtmlWriter.Write();

        Assert.DoesNotContain("`", html, StringComparison.Ordinal);
    }
}
