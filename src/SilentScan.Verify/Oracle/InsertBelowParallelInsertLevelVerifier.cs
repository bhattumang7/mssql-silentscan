using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class InsertBelowParallelInsertLevelVerifier : RuleVerifier<ForcedSerialFinding>
{
    private const string Prefer = "'ENABLE_PARALLEL_PLAN_PREFERENCE'";

    public override string RuleId => FindingRuleIds.ForcedSerialInsertBelowParallelInsertLevelRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        var table = finding.DetailText ?? string.Empty;
        bool Names(string statement) => statement.Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal).Contains(table, StringComparison.OrdinalIgnoreCase);
        var tail = VerifierRegex.Create(@"\s*;?\s*$", RegexOptions.None);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(1),
            static _ => false,
            baselineStatement: statement => !Names(statement) ? null : tail.Replace(statement, $" OPTION (USE HINT({Prefer}));", 1),
            options: new PerturbationOptions(
                AppliedStatement: statement => !Names(statement) ? null : tail.Replace(statement, $" OPTION (USE HINT({Prefer}, 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130'));", 1),
                Claim: PlanClaims.InsertGainedParallelZone()));
    }
}
