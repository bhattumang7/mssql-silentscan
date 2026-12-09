using System.Text.RegularExpressions;
using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Tests.Reporting;

public sealed partial class RuleDocSiteTests
{
    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SlugPattern();

    [Fact]
    public void Slug_EveryCatalogRule_IsUniqueAndWellFormed()
    {
        var slugs = RuleCatalog.BaseRules.Select(r => RuleDocSite.Slug(r.Id)).ToList();

        foreach (var slug in slugs)
        {
            Assert.Matches(SlugPattern(), slug);
        }

        var distinct = slugs.Distinct(StringComparer.Ordinal).Count();
        Assert.Equal(slugs.Count, distinct);
    }

    [Fact]
    public void BaseRuleId_StripsConfidenceSuffixesOnly()
    {
        Assert.Equal("silentscan/tier1/function-wrapped-column", RuleDocSite.BaseRuleId("silentscan/tier1/function-wrapped-column/medium-confidence"));
        Assert.Equal("silentscan/tier1/function-wrapped-column", RuleDocSite.BaseRuleId("silentscan/tier1/function-wrapped-column/low-confidence"));
        Assert.Equal("silentscan/tier1/function-wrapped-column", RuleDocSite.BaseRuleId("silentscan/tier1/function-wrapped-column"));
    }

    [Fact]
    public void Url_ConfidenceVariant_ResolvesToTheSameUrlAsItsBaseRule()
    {
        var baseUrl = RuleDocSite.Url("silentscan/tier1/function-wrapped-column");
        Assert.Equal(baseUrl, RuleDocSite.Url("silentscan/tier1/function-wrapped-column/medium-confidence"));
        Assert.Equal(baseUrl, RuleDocSite.Url("silentscan/tier1/function-wrapped-column/low-confidence"));
    }

    [Fact]
    public void RelativePath_MatchesUrlsOwnSlug()
    {
        Assert.Equal("rules/tier1-function-wrapped-column.html", RuleDocSite.RelativePath("silentscan/tier1/function-wrapped-column"));
        Assert.Equal(
            RuleDocSite.RelativePath("silentscan/tier1/function-wrapped-column"),
            RuleDocSite.RelativePath("silentscan/tier1/function-wrapped-column/medium-confidence"));
    }

    [Fact]
    public void AllRules_EveryEntry_CarriesAHelpUriMatchingRuleDocSite()
    {
        foreach (var rule in SarifRuleCatalog.AllRules)
        {
            Assert.Equal(RuleDocSite.Url(rule.Id), rule.HelpUri);
        }
    }

    [Theory]
    [InlineData("silentscan/call-graph/sp-executesql-parameter-type-mismatch", "sp_executesql Parameter Type Mismatch")]
    [InlineData("silentscan/catalog/rls-predicate-unindexed-column", "RLS Predicate Unindexed Column")]
    [InlineData("silentscan/json-builtin/json-value-long-result-null", "JSON_VALUE Long Result NULL")]
    [InlineData("silentscan/json-builtin/openjson-column-truncated", "OPENJSON Column Truncated")]
    [InlineData("silentscan/string-builtin/string-agg-missing-order", "STRING_AGG Missing Order")]
    [InlineData("silentscan/query/multi-row-insert-ignore-dup-key-drop", "Multi Row Insert IGNORE_DUP_KEY Drop")]
    [InlineData("silentscan/correctness/scope-identity-after-insert-without-identity", "SCOPE_IDENTITY After Insert Without Identity")]
    [InlineData("silentscan/query/for-xml-path-missing-order", "FOR XML PATH Missing Order")]
    [InlineData("silentscan/tier1/case-fold-on-column", "Case Fold On Column")]
    [InlineData("silentscan/predicates/catch-all-parameter", "Catch All Parameter")]
    [InlineData("silentscan/tier1/function-wrapped-column", "Function Wrapped Column")]
    public void HumanizeTitle_KeepsSqlNamesInTheirOwnSpelling(string ruleId, string expected)
    {
        Assert.Equal(expected, RuleDocSite.HumanizeTitle(ruleId));
    }
}
