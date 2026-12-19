using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class FormatMessageNullArgAsTextVerifier : RuleVerifier<ControlFlowRiskFinding>
{
    public override string RuleId => FindingRuleIds.ControlFlowRiskFormatMessageNullArgAsTextRuleId;

    protected override Perturbation Describe(ControlFlowRiskFinding finding) =>
        FragmentRewrite.Describe(finding.SourcePath, finding.RewritableFragmentText, finding.FragmentOffsetInModule, finding.ReplacementFragmentText, finding.BaselineFragmentText);
}
