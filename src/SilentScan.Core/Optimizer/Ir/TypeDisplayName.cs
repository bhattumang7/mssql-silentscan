using System.Globalization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public abstract class TypeDisplayName
{
    private const byte UserTypeFlag = 0x10;

    private const uint VectorMarker = 0xff;

    private const int StringSuffixRoom = 7;

    private const int NumericSuffixRoom = 8;

    private const int TimeSuffixRoom = 4;

    protected abstract string NameOfFlaggedType(TypeInfo type, int capacity);

    protected abstract string NameFromTypeProvider(ushort word2, uint dword4, int capacity, bool appendSize, bool fourth, bool fifth);

    public string FormatAlias(TypeInfo type, int capacity, bool appendSize, bool fourth, bool fifth) =>
        TypeInfoEquality.IsAliasType(type)
            ? NameFromTypeProvider(type.Word2, type.Dword4, capacity, appendSize, fourth, fifth)
            : Format(type, capacity, appendSize, fourth, fifth, true, false);

    public string Format(TypeInfo type, int capacity, bool appendSize, bool fourth, bool fifth, bool deferFlaggedType, bool keepWrittenType)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        var shown = type;
        if ((type.Flags & UserTypeFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined)
        {
            if (deferFlaggedType)
            {
                return NameOfFlaggedType(type, capacity);
            }

            if (!keepWrittenType)
            {
                shown = UnderlyingType(type);
            }
        }

        if (shown.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Table)
        {
            return NameFromTypeProvider(shown.Word2, shown.Dword4, capacity, appendSize, fourth, fifth);
        }

        var ordinal = TypeClassPredicates.OrdinalOf(shown.Xvt);
        var suffix = (IsStringOrBinaryOrdinal(ordinal) && shown.Length == TypeInfo.UnlimitedLength) || appendSize;
        var name = type.Xvt == TdsTypeCode.VarBinary && type.Dword4 == VectorMarker ? "vector" : TypeCodeNames.Of(shown.Xvt);
        if ((uint)capacity < (uint)(name.Length + 1))
        {
            return "";
        }

        return suffix ? AppendSuffix(shown, ordinal, name, capacity - name.Length) : name;
    }

    private static TypeInfo UnderlyingType(TypeInfo type) =>
        new(type.UnencryptedXvt, (byte)(type.Flags & ~UserTypeFlag), type.EncryptionWord1C, type.EncryptionByte1E, type.EncryptionByte1F, type.CollationWord)
        {
            Dword4 = type.UnencryptedXvt,
            Qword8 = ulong.MaxValue,
        };

    private static bool IsStringOrBinaryOrdinal(int ordinal) => ordinal is >= ConversionTables.Binary and <= ConversionTables.NVarChar;

    private static string AppendSuffix(TypeInfo type, int ordinal, string name, int remaining)
    {
        if (IsStringOrBinaryOrdinal(ordinal))
        {
            return remaining < StringSuffixRoom ? "" : name + Bounded(StringSuffix(type, ordinal), remaining);
        }

        if (ordinal is ConversionTables.Decimal or ConversionTables.Numeric)
        {
            return remaining < NumericSuffixRoom
                ? ""
                : name + Bounded(string.Create(CultureInfo.InvariantCulture, $"({SafeConversion.Precision(type)},{SafeConversion.Scale(type)})"), remaining);
        }

        if (!ConversionTables.IsVariableTime(ordinal))
        {
            return name;
        }

        return remaining < TimeSuffixRoom ? "" : name + Bounded(string.Create(CultureInfo.InvariantCulture, $"({type.Scale})"), remaining);
    }

    private static string StringSuffix(TypeInfo type, int ordinal)
    {
        if (type.Length == TypeInfo.UnlimitedLength || ConversionTables.IsLargeObject(ordinal))
        {
            return "(max)";
        }

        if (ConversionTables.IsWideString(ordinal))
        {
            return string.Create(CultureInfo.InvariantCulture, $"({SafeConversion.MaxLength(type) >> 1})");
        }

        if (type.Xvt != TdsTypeCode.VarBinary || type.Dword4 != VectorMarker)
        {
            return string.Create(CultureInfo.InvariantCulture, $"({SafeConversion.MaxLength(type)})");
        }

        var dimensions = VectorDimensions.Capacity(type);
        var element = (byte)SafeConversion.Scale(type);
        return element == 0
            ? string.Create(CultureInfo.InvariantCulture, $"({dimensions})")
            : string.Create(CultureInfo.InvariantCulture, $"({dimensions},{TypeCodeNames.VectorElement(element)})");
    }

    private static string Bounded(string suffix, int remaining)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(suffix.Length, remaining, nameof(remaining));
        return suffix;
    }
}
