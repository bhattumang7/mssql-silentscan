using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class ScalarFunctionArgumentMismatchVerifier : RuleVerifier<TvfCallArgumentMismatchFinding>
{
    public override string RuleId => FindingRuleIds.ScalarFunctionArgumentMismatchRuleId;

    protected override Perturbation Describe(TvfCallArgumentMismatchFinding finding) =>
        CalleeParameterWidening.Describe(finding.CalleeQualifiedName, finding.FormalParameterName, finding.FormalParameterTypeDisplay);
}
