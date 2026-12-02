namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal static class FragmentRewrite
{
    private const int CreateToAlterShift = 1;

    public static Perturbation Describe(string modulePath, string? text, int? offset, string replacement, string? baselineReplacement = null)
    {
        if (string.IsNullOrEmpty(text) || offset is not { } position)
        {
            return Perturbation.NotApplicable("The finding does not carry the position of the fragment, so the module cannot be rewritten at exactly that place.");
        }

        var at = position - CreateToAlterShift;
        return RewrittenModuleProbe.Describe(
            modulePath,
            definition => baselineReplacement is null ? definition : Apply(definition, at, text, baselineReplacement),
            definition => Apply(definition, at, text, replacement));
    }

    public static Perturbation DescribeNullInOriginal(string modulePath, string? text, int? offset, string replacement)
    {
        if (string.IsNullOrEmpty(text) || offset is not { } position)
        {
            return Perturbation.NotApplicable("The finding does not carry the position of the fragment, so the module cannot be rewritten at exactly that place.");
        }

        return RewrittenModuleProbe.DescribeNullInPlaceOfAValue(modulePath, definition => Apply(definition, position - CreateToAlterShift, text, replacement));
    }

    private static string Apply(string definition, int offset, string text, string replacement) =>
        offset >= 0 && offset + text.Length <= definition.Length && string.CompareOrdinal(definition, offset, text, 0, text.Length) == 0
            ? string.Concat(definition.AsSpan(0, offset), replacement, definition.AsSpan(offset + text.Length))
            : definition;
}
