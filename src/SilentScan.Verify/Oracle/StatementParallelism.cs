using System.Text;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Verify.Oracle;

internal sealed record StatementPlan(string Text, bool Parallel, string? SerialReason)
{
    public string Signature => Text + (Parallel ? "=parallel" : "=serial:" + SerialReason);
}

internal static class StatementParallelism
{
    private const int QuotedTextLimit = 4000;

    public static IReadOnlyList<StatementPlan> Read(IEnumerable<string> planDocuments) =>
        [.. planDocuments.SelectMany(ReadDocument)];

    public static string Signature(IReadOnlyList<StatementPlan> statements) => string.Join(";", statements.Select(s => s.Signature));

    public static string? Normalize(string text)
    {
        var tokens = SilentScan.Core.Parsing.SqlScriptParser.Tokenize(text, initialQuotedIdentifiers: true, compatibilityLevel: 160, out var errors);
        if (errors.Count > 0)
        {
            return null;
        }

        var built = new StringBuilder();
        foreach (var token in tokens.Where(t => t.TokenType != TSqlTokenType.EndOfFile))
        {
            var gap = token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment;
            if (!gap)
            {
                built.Append(token.Text);
            }
            else if (built.Length > 0 && built[^1] != ' ')
            {
                built.Append(' ');
            }
        }

        return built.ToString().Trim().TrimEnd(';').TrimEnd();
    }

    public static EngineVerification Judge(
        IReadOnlyList<StatementPlan> baseline, IReadOnlyList<StatementPlan> perturbed, Func<string, bool>? isJudged, Func<string, string>? rewrite)
    {
        if (isJudged is null)
        {
            return Undecided("The verifier does not say which statement carries the claim, so its parallelism cannot be observed.");
        }

        if (baseline.Any(s => s.Text.Length >= QuotedTextLimit))
        {
            return Undecided("The plan quotes a statement of the module only in part, so the statement carrying the claim cannot be told from the rest.");
        }

        var normalized = baseline.Select(s => (Plan: s, Text: Normalize(s.Text))).ToList();
        if (normalized.Exists(s => s.Text is null))
        {
            return Undecided("A statement of the module could not be read back from the plan.");
        }

        var claimed = normalized.Where(s => isJudged(s.Text!)).ToList();
        if (claimed.Count != 1)
        {
            return Undecided($"Exactly one statement of the module must carry the claim, and {claimed.Count} do, so its plan cannot be singled out.");
        }

        var before = claimed[0].Plan;
        var expectedText = Normalize(rewrite is null ? claimed[0].Text! : rewrite(claimed[0].Text!));
        if (expectedText is null)
        {
            return Undecided("The claimed statement cannot be rewritten into the form the module takes without the construct.");
        }

        var counterparts = perturbed.Where(s => s.Text.Length < QuotedTextLimit && Normalize(s.Text) == expectedText).ToList();
        if (counterparts.Count != 1)
        {
            return Undecided($"After the rewrite {counterparts.Count} statements are the claimed one, so its plan cannot be singled out.");
        }

        var after = counterparts[0];
        if (before.Parallel)
        {
            return new EngineVerification(EngineVerdict.Refuted, "The claimed statement is already parallel with the construct in place, so the construct does not force it serial.");
        }

        return after.Parallel
            ? new EngineVerification(EngineVerdict.Confirmed, $"The claimed statement is serial with the construct ({before.SerialReason ?? "no reason reported"}) and parallel once it is removed.")
            : new EngineVerification(EngineVerdict.Refuted, $"The claimed statement stays serial without the construct ({after.SerialReason ?? "no reason reported"}), so something else keeps it serial.");
    }

    private static EngineVerification Undecided(string detail) => new(EngineVerdict.NotDecided, detail);

    private static IEnumerable<StatementPlan> ReadDocument(string planXml)
    {
        var statements = XDocument.Parse(planXml).Descendants().Where(e => e.Name.LocalName == "StmtSimple" && !e.Ancestors().Any(a => a.Name.LocalName == "StmtCursor"));
        foreach (var statement in statements)
        {
            var plan = statement.Elements().FirstOrDefault(e => e.Name.LocalName == "QueryPlan");
            if (plan is null)
            {
                continue;
            }

            var parallel = plan.Descendants().Any(e =>
                e.Name.LocalName == "RelOp" && (string?)e.Attribute("PhysicalOp") == "Parallelism" && e.Ancestors().First(a => a.Name.LocalName == "QueryPlan") == plan);
            yield return new StatementPlan((string?)statement.Attribute("StatementText") ?? string.Empty, parallel, (string?)plan.Attribute("NonParallelPlanReason"));
        }
    }
}
