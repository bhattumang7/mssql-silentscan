using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Common;

internal static class IntegerLiterals
{
    public static long? ValueOf(ScalarExpression number) => number switch
    {
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } negated => -ValueOf(negated.Expression),
        ParenthesisExpression parenthesized => ValueOf(parenthesized.Expression),
        IntegerLiteral literal when int.TryParse(literal.Value, CultureInfo.InvariantCulture, out var value) => value,
        _ => null,
    };
}
