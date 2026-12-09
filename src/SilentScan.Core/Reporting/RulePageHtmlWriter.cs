using System.Text;
using System.Text.Encodings.Web;
using SilentScan.Core.Reporting.RuleDocs;

namespace SilentScan.Core.Reporting;

public static class RulePageHtmlWriter
{
    private const string ParagraphEnd = "</p>\n";
    private const string CodeBlockEnd = "</code></pre></div>\n";

    public static string Write(RuleDefinition rule, IReadOnlyList<RuleExample> verifiedExamples)
    {
        RuleDocCatalog.ByRuleId.TryGetValue(rule.Id, out var doc);

        var sb = new StringBuilder();
        AppendDocumentStart(sb, rule);
        AppendWhySection(sb, rule, doc);
        AppendFixSection(sb, rule, doc);
        AppendVerifiedSection(sb, verifiedExamples);
        AppendDocumentEnd(sb);

        return sb.ToString();
    }

    private static void AppendDocumentStart(StringBuilder sb, RuleDefinition rule)
    {
        var encodedId = HtmlEncoder.Default.Encode(rule.Id);
        var title = RuleDocSite.HumanizeTitle(rule.Id);
        var encodedTitle = HtmlEncoder.Default.Encode(title);
        var family = RuleFamilies.All.FirstOrDefault(f => f.Contains(rule.Id));

        RuleDocStyle.AppendHead(sb, title + " - SilentScan rules", RuleCatalogHtmlWriter.Summary(rule.Rationale).Replace("`", string.Empty, StringComparison.Ordinal), "../");
        RuleDocStyle.AppendTopBar(sb, "../", onCatalog: false);
        sb.Append("<main id=\"main\">\n");
        sb.Append("  <nav class=\"crumbs\" aria-label=\"Breadcrumb\"><a href=\"../rules.html\">All rules</a>");
        if (family is not null)
        {
            sb.Append("<span class=\"sep\" aria-hidden=\"true\">/</span><a href=\"../rules.html#")
              .Append(family.Slug).Append("\">").Append(HtmlEncoder.Default.Encode(family.Title)).Append("</a>");
        }

        sb.Append("</nav>\n");
        sb.Append("  <h1>").Append(encodedTitle).Append("</h1>\n");
        sb.Append("  <p class=\"rule-key\"><code>").Append(encodedId).Append("</code>").Append(ParagraphEnd);
        sb.Append("  <p class=\"tagline\">A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.").Append(ParagraphEnd);
    }

    private static void AppendWhySection(StringBuilder sb, RuleDefinition rule, RuleDocContent? doc)
    {
        sb.Append("  <h2>Why is this an issue?</h2>\n");
        sb.Append("  <p class=\"rationale\">").Append(RuleDocSite.EncodeInline(rule.Rationale)).Append(ParagraphEnd);
        if (doc?.WhyItMatters is { } whyItMatters)
        {
            AppendParagraphs(sb, whyItMatters);
        }
    }

    private static void AppendFixSection(StringBuilder sb, RuleDefinition rule, RuleDocContent? doc)
    {
        var hasFixContent = doc?.HowToFixIt is not null || rule.FixGuidance is not null || (doc?.AllExamples.Count ?? 0) > 0;
        if (!hasFixContent)
        {
            return;
        }

        sb.Append("  <h2>How can I fix it?</h2>\n");
        if (doc?.HowToFixIt is { } howToFixIt)
        {
            AppendParagraphs(sb, howToFixIt);
        }
        else if (rule.FixGuidance is { } fixGuidance)
        {
            sb.Append("  <p class=\"fix\">").Append(RuleDocSite.EncodeInline(fixGuidance)).Append(ParagraphEnd);
        }

        foreach (var example in doc?.AllExamples ?? [])
        {
            AppendAuthoredExample(sb, example);
        }
    }

    private static void AppendAuthoredExample(StringBuilder sb, RuleDocExample example)
    {
        sb.Append("  <h3>").Append(RuleDocSite.EncodeInline(example.Title)).Append("</h3>\n");
        sb.Append("  <p class=\"example-label fires-label\">Noncompliant code example").Append(ParagraphEnd);
        sb.Append("  <div class=\"fires-block\"><pre><code>").Append(HtmlEncoder.Default.Encode(example.NoncompliantSql.Trim())).Append(CodeBlockEnd);
        AppendExplanation(sb, example.NoncompliantExplanation);

        if (example.CompliantSql is not { } compliantSql)
        {
            return;
        }

        sb.Append("  <p class=\"example-label clean-label\">Compliant solution").Append(ParagraphEnd);
        sb.Append("  <div class=\"clean-block\"><pre><code>").Append(HtmlEncoder.Default.Encode(compliantSql.Trim())).Append(CodeBlockEnd);
        AppendExplanation(sb, example.CompliantExplanation);
    }

    private static void AppendExplanation(StringBuilder sb, string? explanation)
    {
        if (explanation is not null)
        {
            sb.Append("  <p class=\"example-explanation\">").Append(RuleDocSite.EncodeInline(explanation)).Append(ParagraphEnd);
        }
    }

    private static void AppendVerifiedSection(StringBuilder sb, IReadOnlyList<RuleExample> verifiedExamples)
    {
        if (verifiedExamples.Count == 0)
        {
            return;
        }

        sb.Append("  <h2>Verified by an automated test</h2>\n");
        sb.Append("  <p class=\"example\">This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:").Append(ParagraphEnd);
        foreach (var example in verifiedExamples)
        {
            AppendVerifiedExample(sb, example);
        }
    }

    private static void AppendVerifiedExample(StringBuilder sb, RuleExample example)
    {
        AppendFixturePath(sb, example.FiresPath);
        sb.Append("  <div class=\"fires-block\"><pre><code>").Append(HtmlEncoder.Default.Encode(example.FiresSql.Trim())).Append(CodeBlockEnd);

        if (example.CleanSql is not { } cleanSql)
        {
            return;
        }

        AppendFixturePath(sb, example.CleanPath!);
        sb.Append("  <div class=\"clean-block\"><pre><code>").Append(HtmlEncoder.Default.Encode(cleanSql.Trim())).Append(CodeBlockEnd);
    }

    private static void AppendFixturePath(StringBuilder sb, string path) =>
        sb.Append("  <p class=\"example-path\"><code>").Append(HtmlEncoder.Default.Encode(path)).Append("</code>").Append(ParagraphEnd);

    private static void AppendDocumentEnd(StringBuilder sb) =>
        sb.Append("""
              <footer>
                Generated by <code>silentscan rules-doc</code> from RuleCatalog/RuleDocs - do not hand-edit.
              </footer>
            </main>
            </body>
            </html>
            """);

    private static void AppendParagraphs(StringBuilder sb, string text)
    {
        var paragraphs = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var paragraph in paragraphs)
        {
            var normalized = string.Join(' ', paragraph.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            sb.Append("  <p class=\"rationale\">").Append(RuleDocSite.EncodeInline(normalized)).Append(ParagraphEnd);
        }
    }
}
