using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class JsonPathCaseCollisionVerifier : RuleVerifier<JsonPathCaseCollisionFinding>
{
    public override string RuleId => FindingRuleIds.JsonPathCaseCollisionRuleId;

    protected override Perturbation Describe(JsonPathCaseCollisionFinding finding)
    {
        if (string.IsNullOrEmpty(finding.CallText) || string.IsNullOrEmpty(finding.CallTextWithDistinctPath))
        {
            return Perturbation.NotApplicable("The finding does not carry the call as written and with a path of its own.");
        }

        return new Perturbation(
            [new TouchedExpression(finding.CallText, EveryOccurrence: true)],
            Difference.ResultChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Replace(finding.CallText, finding.CallTextWithDistinctPath, StringComparison.Ordinal));
    }
}
