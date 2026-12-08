using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class FilteredIndexParameterVerifier : RuleVerifier<FilteredIndexParameterMismatchFinding>
{
    public override string RuleId => FindingRuleIds.FilteredIndexParameterMismatchRuleId;

    protected override Perturbation Describe(FilteredIndexParameterMismatchFinding finding)
    {
        if (finding.IndexName is not { } index)
        {
            return Perturbation.NotApplicable("The finding does not name the filtered index.");
        }

        return StatementHintPerturbation.Create(
            finding.SourcePath, finding.Line, finding.VariableName, "RECOMPILE",
            PlanClaims.IndexUseGained(index, new FlaggedStatement(finding.SourcePath, finding.Line)));
    }
}
