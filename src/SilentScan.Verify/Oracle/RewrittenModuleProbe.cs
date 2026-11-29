namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal static class RewrittenModuleProbe
{
    public static Perturbation Describe(string modulePath, Func<string, string> rewrite)
    {
        string? original = null;
        return new Perturbation(
            [],
            Difference.ResultChanged,
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection,
                transaction,
                modulePath,
                string.Empty,
                definition =>
                {
                    original = definition;
                    return rewrite(definition);
                },
                cancellationToken),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, modulePath, string.Empty, definition => original ?? definition, cancellationToken),
            static _ => false);
    }
}
