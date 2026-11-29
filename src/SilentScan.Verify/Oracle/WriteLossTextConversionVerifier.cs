using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossTextConversionVerifier : RuleVerifier<WriteLossFinding>
{
    private const string Unconverted = "SQL_VARIANT";

    private const string UnconvertedColumn = "FLOAT";

    public override string RuleId => FindingRuleIds.WriteLossTextConversionRuleId;

    protected override Perturbation Describe(WriteLossFinding finding) =>
        finding.Target.ToString() == "Column"
            ? WidenedColumnProbe.Describe(finding.TableQualifiedName, finding.ColumnName, finding.SourcePath, static _ => UnconvertedColumn)
            : WidenedVariableProbe.Describe(
                finding.Target.ToString(),
                finding.ColumnName,
                finding.SourcePath,
                @"n?(?:var)?char(?:\s*\(\s*(?:\d+|max)\s*\))?(?![\w])",
                static _ => Unconverted);
}
