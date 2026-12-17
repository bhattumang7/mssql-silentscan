using SilentScan.Core.Reporting;

namespace SilentScan.Tests.Reporting;

public sealed class RulePageMarkdownWriterTests
{
    [Fact]
    public void Write_RuleWithNoFixGuidanceOrExamples_OmitsHowToFixItSection()
    {
        var rule = new RuleDefinition("silentscan/test/no-extras", "Some rationale.");

        var markdown = RulePageMarkdownWriter.Write(rule, []);

        Assert.DoesNotContain("How can I fix it?", markdown);
        Assert.DoesNotContain("Verified by an automated test", markdown);
        Assert.Contains("Some rationale.", markdown);
    }

    [Fact]
    public void Write_RuleWithFixGuidance_RendersHowToFixItSection()
    {
        var rule = new RuleDefinition("silentscan/test/with-fix", "Some rationale.", "Do the fix instead.");

        var markdown = RulePageMarkdownWriter.Write(rule, []);

        Assert.Contains("How can I fix it?", markdown);
        Assert.Contains("Do the fix instead.", markdown);
    }

    [Fact]
    public void Write_VerifiedExampleWithNoCleanCounterpart_OmitsCleanBlock()
    {
        var rule = new RuleDefinition("silentscan/test/fires-only", "Some rationale.");
        var example = new RuleExample("path/fires.sql", "SELECT 1;", CleanPath: null, CleanSql: null);

        var markdown = RulePageMarkdownWriter.Write(rule, [example]);

        Assert.Contains("Verified by an automated test", markdown);
        Assert.Contains("SELECT 1;", markdown);
        Assert.DoesNotContain("path/clean.sql", markdown);
    }

    [Fact]
    public void Write_VerifiedExampleWithCleanCounterpart_RendersBothBlocks()
    {
        var rule = new RuleDefinition("silentscan/test/fires-and-clean", "Some rationale.");
        var example = new RuleExample("path/fires.sql", "SELECT bad;", "path/clean.sql", "SELECT good;");

        var markdown = RulePageMarkdownWriter.Write(rule, [example]);

        Assert.Contains("SELECT bad;", markdown);
        Assert.Contains("SELECT good;", markdown);
        Assert.Contains("path/clean.sql", markdown);
    }

    [Fact]
    public void Write_RationaleMarkupIsEscaped()
    {
        var rule = new RuleDefinition("silentscan/test/encoding", "A <script> tag & an {{ x }} *star* a|b.");

        var markdown = RulePageMarkdownWriter.Write(rule, []);

        Assert.DoesNotContain("<script>", markdown);
        Assert.Contains("A &lt;script&gt; tag &amp; an &#123;&#123; x }} \\*star\\* a\\|b.", markdown);
    }

    [Fact]
    public void Write_TitleIsHumanizedNotRawId()
    {
        var rule = new RuleDefinition("silentscan/control-flow/trigger-emits-output", "Some rationale.");

        var markdown = RulePageMarkdownWriter.Write(rule, []);

        Assert.Contains("\n# Trigger Emits Output\n", markdown);
        Assert.Contains("silentscan/control-flow/trigger-emits-output", markdown);
    }

    [Fact]
    public void Write_BacktickSpans_RenderAsInlineCode()
    {
        var rule = new RuleDefinition("silentscan/tier1/backticks", "Use `EXEC <x>` here and `a & b` there.", "Prefer `sp_executesql`.");

        var markdown = RulePageMarkdownWriter.Write(rule, []);

        Assert.Contains("Use `EXEC <x>` here and `a & b` there.", markdown, StringComparison.Ordinal);
        Assert.Contains("Prefer `sp_executesql`.", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Write_UnpairedBacktick_StaysLiteral()
    {
        var rule = new RuleDefinition("silentscan/tier1/unpaired", "A lone ` stays.");

        var markdown = RulePageMarkdownWriter.Write(rule, []);

        Assert.Contains("A lone \\` stays.", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Write_TopBarLinksHomeCatalogAndOwnFamily()
    {
        var rule = new RuleDefinition("silentscan/tier1/function-wrapped-column", "Some rationale.");

        var markdown = RulePageMarkdownWriter.Write(rule, []);

        Assert.Contains("](../index.md)", markdown, StringComparison.Ordinal);
        Assert.Contains("](../rules.md)", markdown, StringComparison.Ordinal);
        Assert.Contains($"](../rules.md#{RuleFamilies.Of(rule.Id).Slug})", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Write_EveryPageOfTheCatalog_PairsItsBackticks()
    {
        foreach (var rule in RuleCatalog.BaseRules)
        {
            Assert.Equal(0, RulePageMarkdownWriter.Write(rule, []).Count(c => c == '`') % 2);
        }
    }
}
