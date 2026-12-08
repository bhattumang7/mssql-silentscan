using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class SpatialIndexBypassedVerifier : RuleVerifier<SargabilityFinding>
{
    public override string RuleId => FindingRuleIds.Tier1SpatialIndexBypassedRuleId;

    protected override Perturbation Describe(SargabilityFinding finding)
    {
        if (finding.PredicateFragmentText is not { Length: > 0 } written
            || finding.Detail is not { Length: > 0 } supported
            || !supported.Contains(finding.ColumnName + ".", StringComparison.OrdinalIgnoreCase))
        {
            return Perturbation.NotApplicable("The finding does not carry both the written predicate and the form of it that is called on the column.");
        }

        return new Perturbation(
            [new TouchedExpression(written)],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Replace(written, supported, StringComparison.OrdinalIgnoreCase),
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: PlanClaims.SpatialIndexLost()));
    }
}
