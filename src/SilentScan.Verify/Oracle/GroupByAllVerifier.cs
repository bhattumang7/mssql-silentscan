using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class GroupByAllVerifier : RuleVerifier<QueryAntiPatternFinding>
{
    public override string RuleId => FindingRuleIds.QueryAntiPatternGroupByAllRereadsRuleId;

    protected override Perturbation Describe(QueryAntiPatternFinding finding)
    {
        if (TableAddress.TryParse(finding.TableQualifiedName) is not { } table)
        {
            return Perturbation.NotApplicable("The finding does not name a plain table.");
        }

        var all = VerifierRegex.Create(@"(?<=\bGROUP\s+BY\s+)ALL\s+", RegexOptions.IgnoreCase);
        return new Perturbation(
            [table.Touched],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(1),
            static _ => false,
            options: new PerturbationOptions(
                AppliedStatement: statement => all.Replace(statement, string.Empty),
                Claim: PlanClaims.FewerAccesses(table.Touched.Name)));
    }
}
