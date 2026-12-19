using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class BinaryTrailingZeroIgnoredVerifier : RuleVerifier<ControlFlowRiskFinding>
{
    public override string RuleId => FindingRuleIds.ControlFlowRiskBinaryTrailingZeroIgnoredRuleId;

    protected override Perturbation Describe(ControlFlowRiskFinding finding) =>
        FragmentRewrite.Describe(finding.SourcePath, finding.RewritableFragmentText, finding.FragmentOffsetInModule, finding.ReplacementFragmentText, finding.BaselineFragmentText);
}
