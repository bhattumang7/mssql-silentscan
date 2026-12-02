using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class Tier1LikeSeekDropsMatchesVerifier : RuleVerifier<SargabilityFinding>
{
    public override string RuleId => FindingRuleIds.Tier1LikeSeekDropsMatchesRuleId;

    protected override Perturbation Describe(SargabilityFinding finding) => SeekDropsMatchesProbe.Describe(finding.PredicateFragmentText, finding.TableQualifiedName);
}
