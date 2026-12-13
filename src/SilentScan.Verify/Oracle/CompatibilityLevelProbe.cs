using System.Globalization;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal static class CompatibilityLevelProbe
{
    private const int DefaultBoundaryLevel = 130;

    public static Perturbation Describe(int? currentLevel, bool advisory, string expression, int boundaryLevel = DefaultBoundaryLevel, string sessionSetup = "")
    {
        if (currentLevel is not { } current)
        {
            return Perturbation.NotApplicable("The database compatibility level is not known, so the level cannot be switched to compare.");
        }

        var target = advisory ? boundaryLevel : boundaryLevel - 10;
        bool Names(string statement) =>
            statement.Contains(expression, StringComparison.OrdinalIgnoreCase)
            || statement.Contains(expression.Replace("'", "''", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        string? Observe(string statement) => Names(statement) ? Guarded(sessionSetup + statement) + " " + SetLevel(target) : null;
        string? AtTarget(string statement) => Names(statement) ? Guarded(sessionSetup + statement) : null;

        return new Perturbation(
            [],
            Difference.ResultChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => TableAddress.ExecuteAsync(connection, transaction, SetLevel(current), cancellationToken),
            static _ => false,
            baselineStatement: Observe,
            options: new PerturbationOptions(AppliedStatement: AtTarget, Autocommit: true));
    }

    private static string SetLevel(int level) =>
        string.Create(CultureInfo.InvariantCulture, $"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {level};");

    private static string Guarded(string statement) =>
        "EXEC(N'BEGIN TRY ; " + statement.Replace("'", "''", StringComparison.Ordinal)
        + "; END TRY BEGIN CATCH SELECT CONCAT(N''error '', ERROR_NUMBER()); END CATCH');";
}
