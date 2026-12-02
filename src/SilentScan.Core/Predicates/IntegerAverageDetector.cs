using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class IntegerAverageDetector
{
    public static FunctionCall? Detect(ScalarExpression parameter, DataTypeReference target, Func<FunctionCall, SqlType?> typeOf) =>
        parameter is FunctionCall { FunctionName.Value: var name } average
            && name.Equals("AVG", StringComparison.OrdinalIgnoreCase)
            && average.Parameters.Count == 1
            && FractionalTargetType.Holds(target)
            && typeOf(average) is { Category: SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt }
                ? average
                : null;
}
