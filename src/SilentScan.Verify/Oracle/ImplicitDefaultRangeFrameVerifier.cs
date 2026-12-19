using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class ImplicitDefaultRangeFrameVerifier : RuleVerifier<WindowFrameFinding>
{
    public override string RuleId => FindingRuleIds.WindowFrameImplicitDefaultRangeFrameRuleId;

    protected override Perturbation Describe(WindowFrameFinding finding) =>
        WindowSpoolSpillProbe.Describe(finding.SourcePath, finding.RewritableFragmentText, finding.ReplacementFragmentText);
}
