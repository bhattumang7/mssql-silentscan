using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class VariableAccumulationOrderByExpressionVerifier : RuleVerifier<VariableAccumulationOrderByExpressionFinding>
{
    public override string RuleId => FindingRuleIds.VariableAccumulationOrderByExpressionRuleId;

    protected override Perturbation Describe(VariableAccumulationOrderByExpressionFinding finding)
    {
        if (finding.OrderByText is not { Length: > 0 } text || finding.ColumnName is not { Length: > 0 } column)
        {
            return Perturbation.NotApplicable("The finding does not carry the ORDER BY expression and its column.");
        }

        var orderBy = VerifierRegex.Create(@"(ORDER\s+BY\s+)" + Regex.Escape(text), RegexOptions.IgnoreCase);
        var plain = "[" + column.Replace("]", "]]", StringComparison.Ordinal) + "]";
        Func<string, string> withPlainColumn = definition => orderBy.Replace(definition, "${1}" + plain.Replace("$", "$$", StringComparison.Ordinal), 1);
        return new Perturbation(
            [],
            Difference.ResultChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection,
                transaction,
                finding.SourcePath,
                string.Empty,
                definition => withPlainColumn(definition),
                cancellationToken),
            static _ => false);
    }
}
