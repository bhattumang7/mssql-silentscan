using System.Text.RegularExpressions;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal static class StatementHintPerturbation
{
    public static Perturbation Create(string sourcePath, int line, string variableName, string option, PlanClaim claim)
    {
        var statement = VerifierRegex.Create(
            @"(\bWHERE\b(?:(?!OPTION)[^;])*" + Regex.Escape(variableName) + @"\b(?:(?!OPTION)[^;])*)(;)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, sourcePath, string.Empty,
                definition => PlanClaims.ReplaceCovering(statement, definition, line, $"$1 OPTION ({option})$2"), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: claim));
    }
}
