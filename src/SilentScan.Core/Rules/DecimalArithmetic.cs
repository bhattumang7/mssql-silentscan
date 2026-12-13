using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal static class DecimalArithmetic
{
    private const int MinimumDivisionScale = 6;

    public static bool IsDeclaredOperand(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesized => IsDeclaredOperand(parenthesized.Expression),
        ColumnReferenceExpression or VariableReference or CastCall or ConvertCall => true,
        FunctionCall { OverClause: null, Parameters: [var summed] } call when call.FunctionName.Value.Equals("SUM", StringComparison.OrdinalIgnoreCase) => IsDeclaredOperand(summed),
        _ => false,
    };

    public static bool CutsScale(SqlType first, SqlType second, SqlType result) =>
        CutsScale(BinaryExpressionType.Add, first, second, result);

    public static bool CutsScale(BinaryExpressionType operation, SqlType first, SqlType second, SqlType result)
    {
        if ((first.Category != SqlTypeCategory.Decimal && second.Category != SqlTypeCategory.Decimal)
            || result is not { Category: SqlTypeCategory.Decimal, Precision: 38, Scale: { } scale })
        {
            return false;
        }

        var firstScale = first.Scale ?? 0;
        var secondScale = second.Scale ?? 0;
        var expectedScale = operation switch
        {
            BinaryExpressionType.Multiply => firstScale + secondScale,
            BinaryExpressionType.Divide => Math.Max(MinimumDivisionScale, firstScale + (second.ExactNumericDigits(18) ?? 18) + 1),
            _ => Math.Max(firstScale, secondScale),
        };
        return scale < expectedScale
            && (operation != BinaryExpressionType.Divide || scale <= MinimumDivisionScale || scale < Math.Max(firstScale, secondScale));
    }
}
