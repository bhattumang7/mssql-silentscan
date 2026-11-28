using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class RegexpReplaceMissingGroupVerifier : RuleVerifier<RegexpReplaceBackreferenceFinding>
{
    public override string RuleId => FindingRuleIds.RegexpReplaceMissingGroupRuleId;

    protected override Perturbation Describe(RegexpReplaceBackreferenceFinding finding) =>
        new(
            [],
            Difference.ResultUnchanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Replace(finding.Token, string.Empty, StringComparison.Ordinal));
}
