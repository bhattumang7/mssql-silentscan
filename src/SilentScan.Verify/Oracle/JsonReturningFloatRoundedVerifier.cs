using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class JsonReturningFloatRoundedVerifier : RuleVerifier<JsonReturningFloatRoundedFinding>
{
    public override string RuleId => FindingRuleIds.JsonReturningFloatRoundedRuleId;

    protected override Perturbation Describe(JsonReturningFloatRoundedFinding finding)
    {
        if (string.IsNullOrEmpty(finding.CallText) || string.IsNullOrEmpty(finding.CallTextWithoutReturning))
        {
            return Perturbation.NotApplicable("The finding does not carry the call as written and without its RETURNING clause.");
        }

        return new Perturbation(
            [new TouchedExpression(finding.CallText)],
            Difference.ResultChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Replace(finding.CallText, finding.CallTextWithoutReturning, StringComparison.OrdinalIgnoreCase));
    }
}
