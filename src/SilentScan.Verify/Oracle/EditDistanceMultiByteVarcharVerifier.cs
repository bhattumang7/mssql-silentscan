using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class EditDistanceMultiByteVarcharVerifier : RuleVerifier<EditDistanceMultiByteVarcharFinding>
{
    public override string RuleId => FindingRuleIds.EditDistanceMultiByteVarcharRuleId;

    protected override Perturbation Describe(EditDistanceMultiByteVarcharFinding finding)
    {
        if (string.IsNullOrEmpty(finding.CallText) || string.IsNullOrEmpty(finding.UnicodeCallText))
        {
            return Perturbation.NotApplicable("The finding does not carry the call as written and with NVARCHAR casts.");
        }

        return new Perturbation(
            [new TouchedExpression(finding.CallText)],
            Difference.ResultChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Replace(finding.CallText, finding.UnicodeCallText, StringComparison.OrdinalIgnoreCase));
    }
}
