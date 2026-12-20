using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class TooManyColumnsForExchangeVerifier : RuleVerifier<ForcedSerialFinding>
{
    public override string RuleId => FindingRuleIds.ForcedSerialTooManyColumnsForExchangeRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        var wideStar = VerifierRegex.Create(@",\s*\w+\.\*(?=\s+FROM\b)", RegexOptions.IgnoreCase);
        var counted = int.TryParse(finding.DetailText, System.Globalization.CultureInfo.InvariantCulture, out var columns) && columns > 0;
        string? written = null;
        return new Perturbation(
            [],
            Difference.PlanChanged,
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition =>
                {
                    written = definition;
                    return definition;
                },
                cancellationToken),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition => counted ? wideStar.Replace(written ?? definition, string.Empty) : written ?? definition, cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: new PlanClaim(
                    (before, after) => !before.RunsInParallel() && after.RunsInParallel(),
                    "a parallel plan once the last table's columns are no longer selected")));
    }
}
