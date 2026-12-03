using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class OrAcrossColumnsVerifier : RuleVerifier<OrAcrossColumnsFinding>
{
    private const int HintCannotBeSatisfiedErrorNumber = 8622;

    private const int StatementRewritten = -1;

    public override string RuleId => FindingRuleIds.OrAcrossColumnsWithOuterReferenceRuleId;

    protected override Perturbation Describe(OrAcrossColumnsFinding finding)
    {
        if (TableAddress.TryParse(finding.TableQualifiedName) is not { } table || finding.ArmColumns.Count == 0 || finding.TableReferenceText.Length == 0)
        {
            return Perturbation.NotApplicable("The finding does not name a plain table, its arm columns and the text of its table reference.");
        }

        var reference = VerifierRegex.Create(Regex.Escape(finding.TableReferenceText) + @"(?!\w)", RegexOptions.IgnoreCase);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(StatementRewritten),
            static ex => ex.Number == HintCannotBeSatisfiedErrorNumber,
            options: new PerturbationOptions(
                AppliedStatement: statement => ForceSeek(statement, reference),
                Claim: PlanClaims.SeekOnEveryColumnGained(table.Touched.Name, finding.ArmColumns)));
    }

    private static string? ForceSeek(string statement, Regex reference) =>
        reference.IsMatch(statement)
            ? reference.Replace(statement, match => HasHints(statement, match.Index + match.Length) ? match.Value : match.Value + " WITH (FORCESEEK)")
            : null;

    private static bool HasHints(string statement, int from) =>
        VerifierRegex.IsMatch(statement[from..], @"^\s*WITH\s*\(", RegexOptions.IgnoreCase);
}
