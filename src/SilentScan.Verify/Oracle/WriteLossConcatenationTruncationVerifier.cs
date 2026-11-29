using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossConcatenationTruncationVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossConcatenationTruncationRuleId;

    protected override Perturbation Describe(WriteLossFinding finding) =>
        RewrittenModuleProbe.Describe(
            finding.SourcePath, definition => ConversionWidening.WidenBoundedStringVariables(definition, finding.ColumnName));
}
