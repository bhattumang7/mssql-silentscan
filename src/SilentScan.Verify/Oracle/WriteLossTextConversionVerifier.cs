using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossTextConversionVerifier : RuleVerifier<WriteLossFinding>
{
    private const string Unconverted = "SQL_VARIANT";

    private const string UnconvertedColumn = "FLOAT";

    public override string RuleId => FindingRuleIds.WriteLossTextConversionRuleId;

    protected override Perturbation Describe(WriteLossFinding finding) =>
        finding.Target.ToString() switch
        {
            "ConcatArgument" => DescribeConvertedArgument(finding, ConversionWidening.WidenConcatVariable),
            "ExplicitConversion" => DescribeConvertedArgument(finding, ConversionWidening.WidenNumericOrTemporalVariable),
            _ => DescribeAssignment(finding),
        };

    private static Perturbation DescribeConvertedArgument(WriteLossFinding finding, Func<string, string, Func<string, string>, string> widen) =>
        finding.ColumnName.StartsWith('@')
            ? RewrittenModuleProbe.Describe(
                finding.SourcePath, definition => widen(definition, finding.ColumnName, ExactType))
            : WidenedColumnProbe.Describe(finding.TableQualifiedName, finding.ColumnName, finding.SourcePath, ExactType);

    private static string ExactType(string declared) =>
        declared.Equals("datetime", StringComparison.OrdinalIgnoreCase) ? "DATETIME2(3)" : "DECIMAL(38,10)";

    private static Perturbation DescribeAssignment(WriteLossFinding finding) =>
        finding.Target.ToString() == "Column"
            ? WidenedColumnProbe.Describe(finding.TableQualifiedName, finding.ColumnName, finding.SourcePath, static _ => UnconvertedColumn)
            : WidenedVariableProbe.Describe(
                finding.Target.ToString(),
                finding.ColumnName,
                finding.SourcePath,
                @"n?(?:var)?char(?:\s*\(\s*(?:\d+|max)\s*\))?(?![\w])",
                static _ => Unconverted);
}
