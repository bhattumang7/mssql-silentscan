using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed partial class SpatialNearestNeighborTargetNotConstantVerifier : RuleVerifier<SargabilityFinding>
{
    public override string RuleId => FindingRuleIds.Tier1SpatialNearestNeighborTargetNotConstantRuleId;

    protected override Perturbation Describe(SargabilityFinding finding)
    {
        if (finding.Detail is not { Length: > 0 } detail
            || Sorted().Match(detail) is not { Success: true } sorted
            || Call().Match(sorted.Groups["distance"].Value) is not { Success: true } call
            || !call.Groups["receiver"].Value.EndsWith(finding.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return Perturbation.NotApplicable("The finding does not carry the distance expression called on the column.");
        }

        var distance = sorted.Groups["distance"].Value;
        var order = $"ORDER BY {distance}";
        var assigned = $"{call.Groups["receiver"].Value}.STDistance(@silentscan_target)";
        var declare = $"DECLARE @silentscan_target {sorted.Groups["type"].Value} = {call.Groups["argument"].Value}; ";
        return new Perturbation(
            [new TouchedExpression(order)],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Contains(order, StringComparison.OrdinalIgnoreCase)
                ? Declared(Filtered(statement, order, assigned).Replace(distance, assigned, StringComparison.OrdinalIgnoreCase), declare)
                : null,
            options: new PerturbationOptions(
                AppliedStatement: statement => Filtered(statement, order, distance),
                PlanCompiledInModule: true,
                Claim: PlanClaims.SpatialIndexLost()));
    }

    private static string? Declared(string statement, string declare)
    {
        var at = statement.StartsWith("WITH ", StringComparison.OrdinalIgnoreCase)
            ? 0
            : statement.IndexOf("SELECT ", StringComparison.OrdinalIgnoreCase);
        return at < 0 ? null : statement.Insert(at, declare);
    }

    private static string Filtered(string statement, string order, string distance) =>
        statement.Replace(order, $"WHERE {distance} IS NOT NULL ORDER BY {distance}", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^(?<distance>.+) as (?<type>geography|geometry)$", RegexOptions.Singleline)]
    private static partial Regex Sorted();

    [GeneratedRegex(@"^(?<receiver>.+?)\.STDistance\((?<argument>.+)\)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Call();
}
