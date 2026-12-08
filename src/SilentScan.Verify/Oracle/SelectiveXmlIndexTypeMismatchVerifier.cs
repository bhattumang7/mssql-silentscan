using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class SelectiveXmlIndexTypeMismatchVerifier : RuleVerifier<SargabilityFinding>
{
    private const string Arrow = " -> ";

    public override string RuleId => FindingRuleIds.Tier1SelectiveXmlIndexTypeMismatchRuleId;

    protected override Perturbation Describe(SargabilityFinding finding)
    {
        if (finding.PredicateFragmentText is not { Length: > 0 } written
            || finding.Detail?.Split(Arrow) is not [var requested, var indexed]
            || !written.Contains($"{finding.ColumnName}.value", StringComparison.OrdinalIgnoreCase)
            || !written.Contains(requested, StringComparison.OrdinalIgnoreCase))
        {
            return Perturbation.NotApplicable("The finding does not carry the written predicate and both types.");
        }

        return new Perturbation(
            [new TouchedExpression(requested)],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement
                .Replace(requested, indexed, StringComparison.OrdinalIgnoreCase)
                .Replace(requested.Replace("'", "''", StringComparison.Ordinal), indexed.Replace("'", "''", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase),
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: PlanClaims.SelectiveXmlIndexLost()));
    }
}
