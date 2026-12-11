using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Verify.Oracle;

public static class TvfFenceProbeBuilder
{
    public static string? BuildFunctionProbe(TvfFenceFinding finding, IReadOnlyList<SqlType>? parameterTypes)
    {
        if (finding.FunctionQualifiedName is not { } qualifiedName
            || parameterTypes is null
            || SqlTypeSyntaxFormatter.FormatNullArguments(parameterTypes) is not { } arguments)
        {
            return null;
        }

        return $"SELECT * FROM {SqlIdentifier.BracketQualifiedName(qualifiedName)}({string.Join(", ", arguments)});";
    }
}
