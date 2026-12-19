namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal static class WindowSpoolSpillProbe
{
    public static Perturbation Describe(string modulePath, string? text, string? replacement)
    {
        if (text is null || replacement is null)
        {
            return Perturbation.NotApplicable("The finding does not carry the frame it claims about.");
        }

        string? written = null;
        return new Perturbation(
            [],
            Difference.WorktableReadsAppeared,
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, modulePath, string.Empty,
                definition =>
                {
                    written = definition;
                    return definition.Replace(text, replacement, StringComparison.Ordinal);
                },
                cancellationToken),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, modulePath, string.Empty, definition => written ?? definition, cancellationToken),
            static _ => false);
    }
}
