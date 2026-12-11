using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Verify.Oracle;

public static class ScalarUdfProbeBuilder
{
    public static string? BuildInvocationProbe(ScalarUdfFinding finding, IReadOnlyList<SqlType>? parameterTypes, bool pinInlining)
    {
        if (finding.Kind == ScalarUdfFindingKind.SchemaDependency
            || parameterTypes is null
            || SqlTypeSyntaxFormatter.FormatNullArguments(parameterTypes) is not { } arguments)
        {
            return null;
        }

        var hint = pinInlining ? " OPTION (USE HINT('DISABLE_TSQL_SCALAR_UDF_INLINING'))" : string.Empty;
        return $"SELECT {SqlIdentifier.BracketQualifiedName(finding.FunctionQualifiedName)}({string.Join(", ", arguments)}){hint};";
    }
}
