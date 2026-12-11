using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Verify.Oracle;

public static class ScalarUdfProbeBuilder
{
    public static string? BuildInvocationProbe(ScalarUdfFinding finding, IReadOnlyList<SqlType>? parameterTypes, bool pinInlining)
    {
        if (finding.Kind == ScalarUdfFindingKind.SchemaDependency || parameterTypes is null)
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

        var hint = pinInlining ? " OPTION (USE HINT('DISABLE_TSQL_SCALAR_UDF_INLINING'))" : string.Empty;
        return $"SELECT {SqlIdentifier.BracketQualifiedName(finding.FunctionQualifiedName)}({string.Join(", ", arguments)}){hint};";
    }
}
