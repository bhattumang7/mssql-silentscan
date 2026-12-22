using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public static class ColumnTypeParseCheck
{
    public const int SizeAboveMaximum = 131;

    public const int ScaleAbovePrecision = 183;

    public const int SizeNotPositive = 1001;

    public const int ScaleOutOfRange = 1002;

    public const int VectorAboveMaximum = 2717;

    private const int LargestSize = 8000;

    private const int LargestTimeScale = 7;

    private const int VectorElementBytes = 4;

    private const int VectorHeaderBytes = 8;

    public static (int Number, int State) Check(DataTypeReference dataType)
    {
        ArgumentNullException.ThrowIfNull(dataType);
        if (dataType is VectorDataTypeReference vector)
        {
            return vector.BaseType is null && vector.Dimension is { } dimension
                ? CheckOneSize(Number(dimension), vector: true)
                : throw new NotSupportedException("VectorBaseTypeParse is not ported.");
        }

        if (dataType is not ParameterizedDataTypeReference parameterized)
        {
            return default;
        }

        var parameters = parameterized.Parameters;
        if (parameters.Count == 2)
        {
            return CheckPrecisionAndScale(Number(parameters[0]), Number(parameters[1]));
        }

        if (parameters.Count != 1 || parameters[0] is MaxLiteral)
        {
            return default;
        }

        var option = (dataType as SqlDataTypeReference)?.SqlDataTypeOption;
        if (option is SqlDataTypeOption.Time or SqlDataTypeOption.DateTime2 or SqlDataTypeOption.DateTimeOffset)
        {
            var scale = Number(parameters[0]);
            return scale is < 0 or > LargestTimeScale ? (ScaleOutOfRange, 1) : default;
        }

        return CheckOneSize(Number(parameters[0]), option == SqlDataTypeOption.Vector);
    }

    private static (int Number, int State) CheckOneSize(int size, bool vector)
    {
        if (vector && ((long)size * VectorElementBytes) + VectorHeaderBytes > LargestSize)
        {
            return (VectorAboveMaximum, 4);
        }

        if (size > LargestSize)
        {
            return (SizeAboveMaximum, 2);
        }

        return size < 1 ? (SizeNotPositive, 1) : default;
    }

    private static (int Number, int State) CheckPrecisionAndScale(int precision, int scale)
    {
        if (precision > LargestSize)
        {
            return (SizeAboveMaximum, 2);
        }

        if (precision < 1)
        {
            return (SizeNotPositive, 1);
        }

        if (scale < 0)
        {
            return (ScaleOutOfRange, 1);
        }

        return scale > precision ? (ScaleAbovePrecision, 1) : default;
    }

    private static int Number(Literal literal) =>
        literal is IntegerLiteral && int.TryParse(literal.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new NotSupportedException($"The type argument {literal.Value} is not ported.");
}
