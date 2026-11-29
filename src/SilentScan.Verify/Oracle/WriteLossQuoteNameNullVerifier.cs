using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossQuoteNameNullVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossQuoteNameNullRuleId;

    protected override Perturbation Describe(WriteLossFinding finding) =>
        RewrittenModuleProbe.Describe(finding.SourcePath, definition => ConversionWidening.CutQuotedArgument(definition, finding.ColumnName));
}
