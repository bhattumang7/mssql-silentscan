using System.Text.RegularExpressions;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal sealed record TouchedIndexClaim(string ModuleQualifiedName, string? IndexName, string? ObjectQualifiedName);

[VerifierSupport]
internal static class SetOptionRestoreProbe
{
    public static Perturbation Describe(TouchedIndexClaim touched, Regex setting, string replacement) =>
        new(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, touched.ModuleQualifiedName, string.Empty, definition => setting.Replace(definition, replacement), cancellationToken),
            static _ => false,
            options: Judging(touched));

    public static PerturbationOptions Judging(TouchedIndexClaim touched)
    {
        PlanClaim? claim = touched.IndexName is { } index ? PlanClaims.IndexUseGained(index) : null;
        if (claim is null && TableAddress.TryParse(touched.ObjectQualifiedName) is { } target)
        {
            claim = PlanClaims.ObjectUseGained(target.Touched.Name);
        }

        return new PerturbationOptions(PlanCompiledInModule: true, Claim: claim);
    }
}
