using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class SpatialNearestNeighborNotIndexedVerifier : RuleVerifier<SargabilityFinding>
{
    public override string RuleId => FindingRuleIds.Tier1SpatialNearestNeighborNotIndexedRuleId;

    protected override Perturbation Describe(SargabilityFinding finding)
    {
        if (finding.Detail is not { Length: > 0 } distance
            || !distance.Contains(finding.ColumnName + ".", StringComparison.OrdinalIgnoreCase))
        {
            return Perturbation.NotApplicable("The finding does not carry the distance expression called on the column.");
        }

        var sorted = $"ORDER BY {distance}";
        return new Perturbation(
            [new TouchedExpression(sorted)],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Replace(
                sorted,
                $"{(statement.Contains(" WHERE ", StringComparison.OrdinalIgnoreCase) ? "AND" : "WHERE")} {distance} IS NOT NULL {sorted}",
                StringComparison.OrdinalIgnoreCase),
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: PlanClaims.SpatialIndexLost()));
    }
}
