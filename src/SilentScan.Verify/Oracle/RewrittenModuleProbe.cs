using System.Text.RegularExpressions;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal static class RewrittenModuleProbe
{
    public static Perturbation Describe(string modulePath, Func<string, string> rewrite) => Compare(modulePath, static definition => definition, rewrite);

    public static Perturbation Describe(string modulePath, Func<string, string> baseline, Func<string, string> applied) => Compare(modulePath, baseline, applied);

    public static Perturbation DescribeNullInPlaceOfAValue(string modulePath, Func<string, string> baseline) =>
        Compare(modulePath, baseline, static definition => definition, Difference.NullAppeared);

    public static Perturbation DescribeConstant(string modulePath, Regex expression, string constantTest) =>
        Compare(
            modulePath,
            definition => expression.Replace(definition, match => $"(CASE WHEN {match.Value} {constantTest} THEN 1 ELSE 0 END)"),
            definition => expression.Replace(definition, "0"));

    private static Perturbation Compare(
        string modulePath, Func<string, string> baseline, Func<string, string> applied, Difference expected = Difference.ResultChanged)
    {
        string? original = null;
        return new Perturbation(
            [],
            expected,
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection,
                transaction,
                modulePath,
                string.Empty,
                definition =>
                {
                    original = definition;
                    return baseline(definition);
                },
                cancellationToken),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, modulePath, string.Empty, definition => applied(original ?? definition), cancellationToken),
            static _ => false);
    }
}
