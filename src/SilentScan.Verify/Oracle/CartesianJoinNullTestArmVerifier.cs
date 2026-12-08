using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class CartesianJoinNullTestArmVerifier : RuleVerifier<CartesianJoinFinding>
{
    public override string RuleId => FindingRuleIds.CartesianJoinNullTestArmRuleId;

    protected override Perturbation Describe(CartesianJoinFinding finding)
    {
        if (TableAddress.TryParse(finding.FirstTableQualifiedName) is not { } first
            || TableAddress.TryParse(finding.SecondTableQualifiedName) is not { } second)
        {
            return Perturbation.NotApplicable("The finding does not name two plain tables.");
        }

        var arm = VerifierRegex.Create(@"\s+OR\s+[\w\[\]]+\.[\w\[\]]+\s+IS\s+NULL", RegexOptions.IgnoreCase);
        return new Perturbation(
            [first.Touched, second.Touched],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(1),
            static _ => false,
            options: new PerturbationOptions(
                AppliedStatement: statement => arm.Replace(statement, string.Empty),
                Claim: PlanClaims.KeyedJoinGained()));
    }
}
