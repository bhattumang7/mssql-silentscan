using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class PartitionedViewMemberEliminationLostVerifier : RuleVerifier<SargabilityFinding>
{
    public override string RuleId => FindingRuleIds.Tier1PartitionedViewMemberEliminationLostRuleId;

    protected override Perturbation Describe(SargabilityFinding finding)
    {
        if (finding.PredicateFragmentText is not { Length: > 0 } wrapper || BareColumn(wrapper, finding.ColumnName) is not { } bare)
        {
            return Perturbation.NotApplicable("The finding does not carry the wrapped predicate text the probe has to rewrite.");
        }

        return new Perturbation(
            [new TouchedExpression(wrapper)],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Replace(wrapper, bare, StringComparison.OrdinalIgnoreCase),
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: PlanClaims.MoreMemberTablesRead()));
    }

    private static string? BareColumn(string wrapper, string columnName)
    {
        var column = Regex.Escape(columnName);
        var reference = VerifierRegex.Create(
            $@"(?<![\w\].])(?:(?:\[[^\]]+\]|[A-Za-z_]\w*)\s*\.\s*)*(?:\[{column}\]|\b{column}\b)(?![\w(])",
            RegexOptions.IgnoreCase);
        return reference.Match(wrapper) is { Success: true } match ? match.Value : null;
    }
}
