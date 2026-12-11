using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates.Normalization;

internal static class NumericLiteralFolding
{
    private const int MaxExactDigits = 28;

    public static decimal? TryGetNumericLiteral(ScalarExpression expression, bool skipParentheses = false)
    {
        if (skipParentheses)
        {
            while (expression is ParenthesisExpression parenthesis)
            {
                expression = parenthesis.Expression;
            }
        }

        return expression switch
        {
            IntegerLiteral lit => ParseDecimal(lit.Value),
            NumericLiteral lit => ParseDecimal(lit.Value),
            MoneyLiteral lit => ParseDecimal(StripCurrencySymbol(lit.Value)),

            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } unary =>
                TryGetNumericLiteral(unary.Expression, skipParentheses) is { } v ? -v : null,
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive } unary =>
                TryGetNumericLiteral(unary.Expression, skipParentheses),
            _ => null,
        };
    }

    public static bool IsIntegerSpelling(ScalarExpression literal) =>
        literal is UnaryExpression unary ? IsIntegerSpelling(unary.Expression) : literal is IntegerLiteral;

    public static int FractionDigits(ScalarExpression literal) => literal switch
    {
        UnaryExpression unary => FractionDigits(unary.Expression),
        NumericLiteral { Value: var text } when text.IndexOf('.', StringComparison.Ordinal) is >= 0 and var point => text.Length - point - 1,
        _ => 0,
    };

    public static bool HoldsNearlyEqualValues(IEnumerable<decimal> values, decimal tolerance)
    {
        var ordered = values.Distinct().Order().ToList();
        return ordered.Zip(ordered.Skip(1)).Any(pair =>
            Math.Sign(pair.First) == Math.Sign(pair.Second)
            && pair.Second - pair.First <= Math.Max(Math.Abs(pair.First), Math.Abs(pair.Second)) * tolerance);
    }

    public static NumericValueRangeSet ToRangeSet(CmpOp op, decimal value) => op switch
    {
        CmpOp.Eq => NumericValueRangeSet.ForEquals(value),
        CmpOp.Ne => NumericValueRangeSet.ForNotEquals(value),
        CmpOp.Lt => NumericValueRangeSet.ForLessThan(value),
        CmpOp.Le => NumericValueRangeSet.ForLessThanOrEqual(value),
        CmpOp.Gt => NumericValueRangeSet.ForGreaterThan(value),
        CmpOp.Ge => NumericValueRangeSet.ForGreaterThanOrEqual(value),
        _ => NumericValueRangeSet.Universal,
    };

    private static string StripCurrencySymbol(string value) =>
        string.Concat(value.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.CurrencySymbol));

    private static decimal? ParseDecimal(string value) =>
        HoldsExactly(value) && decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static bool HoldsExactly(string value)
    {
        var point = value.IndexOf('.', StringComparison.Ordinal);
        var whole = (point < 0 ? value : value[..point]).TrimStart('0');
        var fraction = point < 0 ? string.Empty : value[(point + 1)..].TrimEnd('0');
        var significant = whole.Length > 0 ? whole.Length + fraction.Length : fraction.TrimStart('0').Length;
        return significant <= MaxExactDigits && fraction.Length <= MaxExactDigits;
    }
}
