namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class ConstraintProperty
{
    private static readonly HashSet<string> OtherMatchedBuiltins = new(
        ["newid", "coalesce", "nullif"],
        StringComparer.OrdinalIgnoreCase);

    private static bool MatchesRepeatedCall(string functionName) =>
        SemanticCacheFreeBuiltins.Contains(functionName) || OtherMatchedBuiltins.Contains(functionName);
}
