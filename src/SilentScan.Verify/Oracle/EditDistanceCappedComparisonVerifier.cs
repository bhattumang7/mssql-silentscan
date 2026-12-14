using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class EditDistanceCappedComparisonVerifier : RuleVerifier<EditDistanceCappedComparisonFinding>
{
    public override string RuleId => FindingRuleIds.EditDistanceCappedComparisonRuleId;

    protected override Perturbation Describe(EditDistanceCappedComparisonFinding finding)
    {
        if (string.IsNullOrEmpty(finding.CallText) || string.IsNullOrEmpty(finding.UncappedCallText))
        {
            return Perturbation.NotApplicable("The finding does not carry the call as written and without its cap.");
        }

        return new Perturbation(
            [new TouchedExpression(finding.CallText)],
            Difference.ResultEmptied,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Replace(finding.CallText, finding.UncappedCallText, StringComparison.OrdinalIgnoreCase));
    }
}
