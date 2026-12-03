using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WindowPartitionVariableVerifier : RuleVerifier<WindowPartitionVariableFinding>
{
    public override string RuleId => FindingRuleIds.WindowPartitionVariableBelowCompat160RuleId;

    protected override Perturbation Describe(WindowPartitionVariableFinding finding)
    {
        if (TableAddress.TryParse(finding.TableQualifiedName) is not { } table || finding.PartitionColumn.Length == 0)
        {
            return Perturbation.NotApplicable("The finding does not name a plain table and its partition column.");
        }

        var statement = VerifierRegex.Create(
            @"(\bWHERE\b(?:(?!OPTION)[^;])*" + Regex.Escape(finding.VariableName) + @"\b(?:(?!OPTION)[^;])*)(;)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition => PlanClaims.ReplaceCovering(statement, definition, finding.Line, "$1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))$2"), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: PlanClaims.SeekAppears(table.Touched.Name, finding.PartitionColumn, new FlaggedStatement(finding.SourcePath, finding.Line))));
    }
}
