using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Verify.Oracle;

public static class TvfFenceProbeBuilder
{
    public static string? BuildFunctionProbe(TvfFenceFinding finding, IReadOnlyList<SqlType>? parameterTypes)
    {
        if (finding.FunctionQualifiedName is not { } qualifiedName || parameterTypes is null)
        {
            return null;
        }

        var arguments = new List<string>(parameterTypes.Count);
        foreach (var type in parameterTypes)
        {
            var typeSyntax = SqlTypeSyntaxFormatter.Format(type);
            if (typeSyntax is null)
            {
                return null;
            }

            arguments.Add($"CAST(NULL AS {typeSyntax})");
        }

        return $"SELECT * FROM {SqlIdentifier.BracketQualifiedName(qualifiedName)}({string.Join(", ", arguments)});";
    }
}
