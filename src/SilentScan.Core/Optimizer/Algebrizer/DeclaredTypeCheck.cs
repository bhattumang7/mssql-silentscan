using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Common;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class DeclaredTypeCheck
{
    public const int SizeAboveMaximum = 131;

    public const int ScaleAbovePrecision = 192;

    public const int NotASystemType = 243;

    public const int SizeNotPositive = 1001;

    public const int ScaleOutOfRange = 1002;

    public const int ParameterAboveMaximum = 2717;

    private const int LargestSize = 8000;

    private const int LargestWideCharacters = 4000;

    private const int LargestPrecision = 38;

    private const uint LargestTimeScale = 7;

    private const int VectorElementBytes = 4;

    private const int VectorHeaderBytes = 8;

    public static int Check(DataTypeReference dataType, IReadOnlyDictionary<string, SqlType> aliases)
    {
        ArgumentNullException.ThrowIfNull(dataType);
        ArgumentNullException.ThrowIfNull(aliases);
        var written = CheckWritten(dataType);
        if (written != 0)
        {
            return written;
        }

        if (dataType is UserDataTypeReference user)
        {
            return aliases.ContainsKey(SchemaObjectNameHelper.Qualify(user.Name)) ? NotASystemType : 0;
        }

        return dataType is SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.NChar or SqlDataTypeOption.NVarChar } wide
            && wide.Parameters.Count == 1 && Number(wide.Parameters[0]) > LargestWideCharacters
                ? SizeAboveMaximum
                : 0;
    }

    private static int CheckWritten(DataTypeReference dataType)
    {
        if (dataType is VectorDataTypeReference { Dimension: { } dimension })
        {
            return CheckSize(Number(dimension), true);
        }

        if (dataType is not ParameterizedDataTypeReference parameterized)
        {
            return 0;
        }

        var parameters = parameterized.Parameters;
        if (parameters.Count == 2)
        {
            var precision = Number(parameters[0]);
            if (precision > LargestPrecision)
            {
                return ParameterAboveMaximum;
            }

            if (precision <= 0)
            {
                return SizeNotPositive;
            }

            return Number(parameters[1]) > precision ? ScaleAbovePrecision : 0;
        }

        if (parameters.Count != 1 || Number(parameters[0]) is not { } size)
        {
            return 0;
        }

        var option = (dataType as SqlDataTypeReference)?.SqlDataTypeOption;
        if (option is SqlDataTypeOption.Time or SqlDataTypeOption.DateTime2 or SqlDataTypeOption.DateTimeOffset)
        {
            return unchecked((uint)size) > LargestTimeScale ? ScaleOutOfRange : 0;
        }

        return CheckSize(size, option == SqlDataTypeOption.Vector);
    }

    private static int CheckSize(long? size, bool vector)
    {
        if (vector && (size * VectorElementBytes) + VectorHeaderBytes > LargestSize)
        {
            return ParameterAboveMaximum;
        }

        if (size > LargestSize)
        {
            return SizeAboveMaximum;
        }

        return size < 1 ? SizeNotPositive : 0;
    }

    private static long? Number(Literal literal) =>
        literal is IntegerLiteral && int.TryParse(literal.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
}
