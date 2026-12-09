using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal static class DecimalArithmetic
{
    public static bool IsDeclaredOperand(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesized => IsDeclaredOperand(parenthesized.Expression),
        ColumnReferenceExpression or VariableReference or CastCall or ConvertCall => true,
        FunctionCall { OverClause: null, Parameters: [var summed] } call when call.FunctionName.Value.Equals("SUM", StringComparison.OrdinalIgnoreCase) => IsDeclaredOperand(summed),
        _ => false,
    };

    public static bool CutsScale(SqlType first, SqlType second, SqlType result) =>
        (first.Category == SqlTypeCategory.Decimal || second.Category == SqlTypeCategory.Decimal)
        && result is { Category: SqlTypeCategory.Decimal, Precision: 38, Scale: { } scale }
        && scale < Math.Max(first.Scale ?? 0, second.Scale ?? 0);
}
