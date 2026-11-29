using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal static class DecimalArithmetic
{
    public static bool IsDeclaredOperand(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesized => IsDeclaredOperand(parenthesized.Expression),
        ColumnReferenceExpression or VariableReference or CastCall or ConvertCall => true,
        _ => false,
    };

    public static SqlType? CutScale(BinaryExpression expression, SqlType first, SqlType second)
    {
        if (first.Category != SqlTypeCategory.Decimal && second.Category != SqlTypeCategory.Decimal)
        {
            return null;
        }

        var result = ExpressionTypeInferencer.Resolve(
            expression, operand => ReferenceEquals(operand, expression.FirstExpression) ? first : second, typeAliases: null);
        return result is { Category: SqlTypeCategory.Decimal, Precision: 38, Scale: { } scale }
            && scale < Math.Max(first.Scale ?? 0, second.Scale ?? 0)
                ? result
                : null;
    }
}
