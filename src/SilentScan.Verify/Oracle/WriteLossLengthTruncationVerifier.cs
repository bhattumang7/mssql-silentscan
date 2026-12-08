using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossLengthTruncationVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossLengthTruncationRuleId;

    protected override Perturbation Describe(WriteLossFinding finding) =>
        finding.Target.ToString() == "ExplicitConversion"
            ? RewrittenModuleProbe.Describe(
                finding.SourcePath,
                definition => finding.Confidence.ToString() == "Low"
                    ? ConversionWidening.WidenDeclaredLength(definition, finding.ColumnName)
                    : ConversionWidening.WidenUnspecifiedLength(definition, finding.ColumnName))
            : DescribeAssignment(finding);

    private static Perturbation DescribeAssignment(WriteLossFinding finding) =>
        finding.Target.ToString() == "Column"
            ? WidenedColumnProbe.Describe(finding.TableQualifiedName, finding.ColumnName, finding.SourcePath, Unbounded)
            : WidenedVariableProbe.Describe(
                finding.Target.ToString(),
                finding.ColumnName,
                finding.SourcePath,
                @"(?<!\w)(?:n?var(?:char|binary)|n?char|binary)\s*\(\s*\d+\s*\)",
                Unbounded);

    private static string Unbounded(string type) => type.ToUpperInvariant() switch
    {
        var t when t.StartsWith("NVARCHAR", StringComparison.Ordinal) || t.StartsWith("NCHAR", StringComparison.Ordinal) => "NVARCHAR(MAX)",
        var t when t.StartsWith("VARBINARY", StringComparison.Ordinal) || t.StartsWith("BINARY", StringComparison.Ordinal) => "VARBINARY(MAX)",
        _ => "VARCHAR(MAX)",
    };
}
