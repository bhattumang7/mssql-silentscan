using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal enum AliasOrder
{
    Unknown,
    Increasing,
    Decreasing,
    Constant,
    TextOfNumber,
    TextOfTemporal,
}

internal static class AliasOrderClassifier
{
    internal readonly record struct Result(AliasOrder Order, ColumnReferenceExpression? Column);

    private static readonly Result Unknown = new(AliasOrder.Unknown, null);

    public static (AliasOrder Order, ColumnReferenceExpression Column, SqlType Type)? Classify(
        ScalarExpression expression, Func<ColumnReferenceExpression, SqlType?> typeOf)
    {
        var result = ClassifyCore(expression, typeOf);
        if (result.Column is not { } column
            || result.Order is AliasOrder.Unknown or AliasOrder.Increasing
            || typeOf(column) is not { } type
            || !IsNumeric(type)
            || (result.Order == AliasOrder.TextOfNumber && type.Category == SqlTypeCategory.Bit))
        {
            return null;
        }

        return (result.Order, column, type);
    }

    private static Result ClassifyCore(ScalarExpression expression, Func<ColumnReferenceExpression, SqlType?> typeOf) =>
        expression switch
        {
            ParenthesisExpression parenthesis => ClassifyCore(parenthesis.Expression, typeOf),
            ColumnReferenceExpression { ColumnType: ColumnType.Regular } column => new Result(AliasOrder.Increasing, column),
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive } unary => ClassifyCore(unary.Expression, typeOf),
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } unary => Reverse(ClassifyCore(unary.Expression, typeOf)),
            BinaryExpression binary => ClassifyArithmetic(binary, typeOf),
            CastCall cast => ClassifyConversion(cast.DataType, cast.Parameter, typeOf),
            ConvertCall convert => ClassifyConversion(convert.DataType, convert.Parameter, typeOf),
            _ => Unknown,
        };

    private static Result Reverse(Result result) => result.Order switch
    {
        AliasOrder.Increasing => result with { Order = AliasOrder.Decreasing },
        AliasOrder.Decreasing => result with { Order = AliasOrder.Increasing },
        AliasOrder.Constant => result,
        _ => Unknown,
    };

    private static Result ClassifyArithmetic(BinaryExpression binary, Func<ColumnReferenceExpression, SqlType?> typeOf)
    {
        var kind = binary.BinaryExpressionType;
        if (kind is not (BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply or BinaryExpressionType.Divide))
        {
            return Unknown;
        }

        var (variable, constant, variableIsFirst) = ConstantSign(binary.SecondExpression) is { } second && ConstantSign(binary.FirstExpression) is null
            ? (ClassifyCore(binary.FirstExpression, typeOf), second, true)
            : ConstantSign(binary.FirstExpression) is { } first && ConstantSign(binary.SecondExpression) is null
                ? (ClassifyCore(binary.SecondExpression, typeOf), first, false)
                : (Unknown, 0, true);

        if (variable.Order is not (AliasOrder.Increasing or AliasOrder.Decreasing or AliasOrder.Constant))
        {
            return Unknown;
        }

        return kind switch
        {
            BinaryExpressionType.Add => variable,
            BinaryExpressionType.Subtract => variableIsFirst ? variable : Reverse(variable),
            BinaryExpressionType.Multiply => constant switch
            {
                < 0 => Reverse(variable),
                0 => variable with { Order = AliasOrder.Constant },
                _ => variable,
            },
            _ => variableIsFirst && constant != 0 ? (constant < 0 ? Reverse(variable) : variable) : Unknown,
        };
    }

    private static Result ClassifyConversion(DataTypeReference target, ScalarExpression operand, Func<ColumnReferenceExpression, SqlType?> typeOf)
    {
        var inner = ClassifyCore(operand, typeOf);
        if (inner.Order is not (AliasOrder.Increasing or AliasOrder.Decreasing) || target is not SqlDataTypeReference { SqlDataTypeOption: var option })
        {
            return Unknown;
        }

        if (option is SqlDataTypeOption.Char or SqlDataTypeOption.VarChar or SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar)
        {
            return inner with { Order = AliasOrder.TextOfNumber };
        }

        return IsNumericOption(option) && inner.Column is { } column && typeOf(column) is { } type && IsNumeric(type) ? inner : Unknown;
    }

    private static int? ConstantSign(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression parenthesis => ConstantSign(parenthesis.Expression),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive } unary => ConstantSign(unary.Expression),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } unary => -ConstantSign(unary.Expression),
        IntegerLiteral literal => SignOf(literal.Value),
        NumericLiteral literal => SignOf(literal.Value),
        _ => null,
    };

    private static int? SignOf(string text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? Math.Sign(value) : null;

    private static bool IsNumericOption(SqlDataTypeOption option) =>
        option is SqlDataTypeOption.TinyInt or SqlDataTypeOption.SmallInt or SqlDataTypeOption.Int or SqlDataTypeOption.BigInt
            or SqlDataTypeOption.Decimal or SqlDataTypeOption.Numeric or SqlDataTypeOption.Float or SqlDataTypeOption.Real
            or SqlDataTypeOption.Money or SqlDataTypeOption.SmallMoney;

    private static bool IsNumeric(SqlType type) =>
        type.Category is SqlTypeCategory.Bit or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.Decimal or SqlTypeCategory.Float or SqlTypeCategory.Real or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney;
}
