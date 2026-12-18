using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class ForXmlAutoMissingOrderVerifier : RuleVerifier<ForXmlAutoMissingOrderFinding>
{
    public override string RuleId => FindingRuleIds.ForXmlAutoMissingOrderRuleId;

    protected override Perturbation Describe(ForXmlAutoMissingOrderFinding finding) =>
        ScratchIndexOrderProbe.Describe(finding.TableQualifiedName, finding.ColumnName);
}
