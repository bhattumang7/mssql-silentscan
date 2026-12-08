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

        return StatementHintPerturbation.Create(
            finding.SourcePath, finding.Line, finding.VariableName, "USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160')",
            PlanClaims.SeekAppears(table.Touched.Name, finding.PartitionColumn, new FlaggedStatement(finding.SourcePath, finding.Line)));
    }
}
