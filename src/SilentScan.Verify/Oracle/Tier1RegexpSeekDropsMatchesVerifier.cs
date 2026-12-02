using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class Tier1RegexpSeekDropsMatchesVerifier : RuleVerifier<SargabilityFinding>
{
    public override string RuleId => FindingRuleIds.Tier1RegexpSeekDropsMatchesRuleId;

    protected override Perturbation Describe(SargabilityFinding finding) => SeekDropsMatchesProbe.Describe(finding.PredicateFragmentText, finding.TableQualifiedName);
}
