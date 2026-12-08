using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class HashIndexKeyPartlyBoundVerifier : RuleVerifier<CompositeIndexLeadingColumnFinding>
{
    private const string Filter = "WHERE ";

    public override string RuleId => FindingRuleIds.HashIndexKeyPartlyBoundRuleId;

    protected override Perturbation Describe(CompositeIndexLeadingColumnFinding finding)
    {
        if (TableAddress.TryParse(finding.TableQualifiedName) is not { } table
            || finding.IndexName is not { } index
            || finding.UnboundHashKeyColumns is not [var first, ..] unbound)
        {
            return Perturbation.NotApplicable("The finding does not name a table, a hash index and its unbound key columns.");
        }

        var bindings = string.Concat(unbound.Select(column => $"[{column}] = 1 AND "));
        return new Perturbation(
            [table.Touched],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(1),
            static _ => false,
            options: new PerturbationOptions(
                AppliedStatement: statement => statement.Contains(Filter, StringComparison.Ordinal)
                    ? statement.Replace(Filter, Filter + bindings, StringComparison.Ordinal)
                    : null,
                Claim: PlanClaims.SeekGained(index, table.Touched.Name, first)));
    }
}
