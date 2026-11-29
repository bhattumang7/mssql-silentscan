using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossNumericToBitVerifier : RuleVerifier<WriteLossFinding>
{
    private const string Whole = "DECIMAL(38,4)";

    public override string RuleId => FindingRuleIds.WriteLossNumericToBitRuleId;

    protected override Perturbation Describe(WriteLossFinding finding) =>
        finding.Target.ToString() == "Column"
            ? WidenedColumnProbe.Describe(finding.TableQualifiedName, finding.ColumnName, finding.SourcePath, static _ => Whole)
            : WidenedVariableProbe.Describe(
                finding.Target.ToString(),
                finding.ColumnName,
                finding.SourcePath,
                @"bit(?![\w])",
                static _ => Whole);
}
