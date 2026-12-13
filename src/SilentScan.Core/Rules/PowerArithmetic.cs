using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal static class PowerArithmetic
{
    private const double ResultTolerance = 1e-9;

    public static bool TruncatesResult(SqlType baseType, ScalarExpression baseExpression, ScalarExpression exponentExpression)
    {
        if (ResultScale(baseType) is not { } scale
            || LiteralValue(exponentExpression) is not { } exponent
            || (exponent >= 0
                && double.IsInteger(exponent)
                && (Math.Abs(exponent) < ResultTolerance
                    || ((Math.Abs(exponent - 1.0) < ResultTolerance || scale == 0) && !ExceedsFloatPrecision(baseType)))))
        {
            return false;
        }

        if (LiteralValue(baseExpression) is not { } literalBase)
        {
            return true;
        }

        var scaled = Math.Pow(literalBase, exponent) * Math.Pow(10, scale);
        return double.IsFinite(scaled) && Math.Abs(scaled - Math.Round(scaled)) > ResultTolerance;
    }

    public static string? LiteralText(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesized => LiteralText(parenthesized.Expression),
        CastCall cast => LiteralText(cast.Parameter),
        ConvertCall convert => LiteralText(convert.Parameter),
        IntegerLiteral literal => literal.Value,
        NumericLiteral literal => literal.Value,
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral or NumericLiteral } negated =>
            "-" + ((Literal)negated.Expression).Value,
        _ => null,
    };

    private static int? ResultScale(SqlType baseType) => baseType.Category switch
    {
        SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt => 0,
        SqlTypeCategory.Decimal => baseType.Scale ?? 0,
        SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => 4,
        _ => null,
    };

    private static bool ExceedsFloatPrecision(SqlType baseType) =>
        baseType.Category is SqlTypeCategory.BigInt or SqlTypeCategory.Money
        || (baseType.Category == SqlTypeCategory.Decimal && (baseType.Precision ?? 18) > 15);

    private static double? LiteralValue(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesized => LiteralValue(parenthesized.Expression),
        CastCall cast => LiteralValue(cast.Parameter) is { } inner ? ApplyCast(inner, cast.DataType) : null,
        ConvertCall convert => LiteralValue(convert.Parameter) is { } inner ? ApplyCast(inner, convert.DataType) : null,
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } negated => -LiteralValue(negated.Expression),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive } positive => LiteralValue(positive.Expression),
        IntegerLiteral or NumericLiteral or RealLiteral =>
            double.TryParse(((Literal)expression).Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null,
        _ => null,
    };

    private static double? ApplyCast(double value, DataTypeReference dataType)
    {
        var target = SqlTypeReferenceResolver.Resolve(dataType, columnCollation: null);
        if (target is null)
        {
            return value;
        }

        return target.Category switch
        {
            SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt => Math.Truncate(value),
            SqlTypeCategory.Bit => Math.Abs(value) > 0.0 ? 1.0 : 0.0,
            SqlTypeCategory.Decimal => Math.Round(value, target.Scale ?? 0, MidpointRounding.AwayFromZero),
            _ => value,
        };
    }
}
