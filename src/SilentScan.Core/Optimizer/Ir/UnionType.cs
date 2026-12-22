using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct UnionTypeResult(TypeInfo Type, byte Precision);

public static class UnionType
{
    private const byte NotNullBit = 1;

    private const byte UntypedCode = 0x1f;

    private const uint BuiltInTypeIdLimit = 0xff;

    private const byte IdentityCode = 0xf3;

    private const int LargeObjectByteLength = 0x1fa4;

    private const int WidestInRowBytes = 0x1f40;

    private const int MaxPrecision = 0x26;

    private static readonly int[] Ranks =
        [0, 14, 15, 20, 21, 18, 12, 13, 16, 7, 19, 19, 2, 4, 6, 1, 3, 5, 25, 24, 17, 8, 10, 9, 11, 29, 28, 30, 0, 31, 31, 23, 22, 26, 27, 0, 32];

    public static int Rank(TypeInfo type)
    {
        var ordinal = OrdinalOf(type);
        return ordinal < Ranks.Length ? Ranks[ordinal] : throw new NotSupportedException($"rank of type code {type.Xvt}");
    }

    public static int CompareForSetOperation(TypeInfo first, TypeInfo second)
    {
        var firstRank = Rank(first);
        var secondRank = Rank(second);
        if (firstRank == secondRank)
        {
            return 0;
        }

        var sign = firstRank > secondRank ? 1 : -1;
        return SameFamily(OrdinalOf(first), OrdinalOf(second)) ? -sign : sign;
    }

    private static bool SameFamily(int first, int second) =>
        (first is ConversionTables.Char or ConversionTables.VarChar && second is ConversionTables.Char or ConversionTables.VarChar)
        || (ConversionTables.IsWideString(first) && ConversionTables.IsWideString(second))
        || (first is ConversionTables.Binary or ConversionTables.VarBinary && second is ConversionTables.Binary or ConversionTables.VarBinary);

    public static int Compare(TypeInfo first, TypeInfo second)
    {
        var firstRank = Rank(first);
        var secondRank = Rank(second);
        if (firstRank != secondRank)
        {
            return firstRank < secondRank ? -1 : 1;
        }

        if (!IsStringOrBinary(OrdinalOf(first)) && first.Xvt != TdsTypeCode.Timestamp)
        {
            return 0;
        }

        var firstLength = (ushort)MaxBytes(first);
        var secondLength = (ushort)MaxBytes(second);
        if (firstLength < secondLength)
        {
            return -1;
        }

        return firstLength > secondLength ? 1 : 0;
    }

    public static UnionTypeResult Combine(TypeInfo first, TypeInfo second, byte firstPrecision, byte secondPrecision, bool keepsUnlimited, bool setOrdering = false)
    {
        var comparison = setOrdering ? CompareForSetOperation(first, second) : Compare(first, second);
        TypeInfo chosen;
        if (comparison != 0)
        {
            chosen = comparison > 0 ? first : second;
        }
        else
        {
            chosen = second.Xvt == 0 && first.Xvt == UntypedCode ? second : first;
        }

        if (chosen.Xvt is not (IdentityCode or TdsTypeCode.UserDefined)
            && chosen.Dword4 > BuiltInTypeIdLimit
            && first.Dword4 != second.Dword4
            && !(chosen.Xvt == TdsTypeCode.VarBinary && chosen.Dword4 == BuiltInTypeIdLimit))
        {
            chosen = chosen with { Dword4 = chosen.Xvt };
        }

        if (chosen.Xvt == TdsTypeCode.SqlInt)
        {
            return new UnionTypeResult(chosen, Math.Max(firstPrecision, secondPrecision));
        }

        var ordinal = OrdinalOf(chosen);
        if (IsExactNumeric(ordinal))
        {
            chosen = CombineNumeric(chosen, first, second, firstPrecision, secondPrecision);
        }
        else if (IsStringOrBinary(ordinal))
        {
            chosen = CombineSized(chosen, first, second, keepsUnlimited);
        }
        else if (ConversionTables.IsVariableTime(ordinal)
            && ConversionTables.IsVariableTime(OrdinalOf(first))
            && ConversionTables.IsVariableTime(OrdinalOf(second)))
        {
            var scale = Math.Max((byte)SafeConversion.Scale(first), (byte)SafeConversion.Scale(second));
            chosen = TypeInfoConstruction.CreateWithTimeScale(chosen.Xvt, (chosen.Flags & NotNullBit) == 0, scale);
        }

        return new UnionTypeResult(chosen, (byte)SafeConversion.Precision(chosen));
    }

    private static TypeInfo CombineNumeric(TypeInfo chosen, TypeInfo first, TypeInfo second, byte firstPrecision, byte secondPrecision)
    {
        var left = first;
        var right = second;
        if (first.Xvt == TdsTypeCode.SqlInt)
        {
            left = TypeInfoConstruction.CreateWithPrecision(chosen.Xvt, (first.Flags & NotNullBit) == 0, firstPrecision, (byte)SafeConversion.Scale(first));
        }
        else if (second.Xvt == TdsTypeCode.SqlInt)
        {
            right = TypeInfoConstruction.CreateWithPrecision(chosen.Xvt, (second.Flags & NotNullBit) == 0, secondPrecision, (byte)SafeConversion.Scale(second));
        }

        return NumericResult(left, right, IsExactNumeric(OrdinalOf(left)));
    }

    public static TypeInfo NumericResult(TypeInfo first, TypeInfo second, bool firstIsNumeric)
    {
        var numeric = firstIsNumeric ? first : second;
        var other = firstIsNumeric ? second : first;
        var nullable = (numeric.Flags & NotNullBit) == 0;
        var otherOrdinal = OrdinalOf(other);
        TypeInfo widened;
        if (IsExactNumeric(otherOrdinal) && IsExactNumeric(OrdinalOf(numeric)))
        {
            widened = Numeric(numeric.Xvt, nullable, (byte)SafeConversion.Precision(other), (byte)SafeConversion.Scale(other));
        }
        else if (other.Xvt is TdsTypeCode.TinyInt or TdsTypeCode.SmallInt or TdsTypeCode.SqlInt)
        {
            widened = Numeric(numeric.Xvt, nullable, (byte)SafeConversion.Precision(other), 0);
        }
        else if (other.Xvt is TdsTypeCode.Money or TdsTypeCode.SmallMoney or TdsTypeCode.BigInt)
        {
            widened = Numeric(numeric.Xvt, nullable, (byte)SafeConversion.Precision(other), (byte)SafeConversion.Scale(other));
        }
        else
        {
            widened = Numeric(numeric.Xvt, nullable, (byte)SafeConversion.Precision(numeric), (byte)SafeConversion.Scale(numeric));
        }

        var numericPrecision = (byte)SafeConversion.Precision(numeric);
        var numericScale = (byte)SafeConversion.Scale(numeric);
        var computes = IsExactNumeric(otherOrdinal)
            || otherOrdinal is ConversionTables.Smallint or ConversionTables.Int or ConversionTables.Tinyint or ConversionTables.Bigint
            || otherOrdinal is ConversionTables.Money or ConversionTables.SmallMoney;
        if (!computes)
        {
            return Numeric(numeric.Xvt, nullable, numericPrecision, numericScale);
        }

        var widenedPrecision = (byte)SafeConversion.Precision(widened);
        var widenedScale = (byte)SafeConversion.Scale(widened);
        var numericDigits = (uint)(numericPrecision - numericScale);
        var widenedDigits = (uint)(widenedPrecision - widenedScale);
        var digits = (byte)(numericDigits > widenedDigits ? numericPrecision - numericScale : widenedPrecision - widenedScale);
        digits = digits > MaxPrecision ? (byte)MaxPrecision : digits;
        var scale = numericScale > widenedScale ? numericScale : widenedScale;
        scale = scale > MaxPrecision ? (byte)MaxPrecision : scale;
        var total = (byte)(scale + digits);
        var precision = total > MaxPrecision ? (byte)MaxPrecision : total;
        if (precision - digits < scale)
        {
            scale = (byte)(precision - digits);
        }

        return Numeric(numeric.Xvt, nullable, precision, scale);
    }

    private static TypeInfo Numeric(byte xvt, bool nullable, byte precision, byte scale) =>
        TypeInfoConstruction.CreateWithPrecision(xvt, nullable, precision, scale);

    private static TypeInfo CombineSized(TypeInfo chosen, TypeInfo first, TypeInfo second, bool keepsUnlimited)
    {
        var unlimited = first.Length == TypeInfo.UnlimitedLength || CastCheck.IsLargeObject(first)
            || second.Length == TypeInfo.UnlimitedLength || CastCheck.IsLargeObject(second);
        if (unlimited && keepsUnlimited)
        {
            var variable = SetVariable(chosen);
            return variable with { Length = TypeInfo.UnlimitedLength };
        }

        var firstLength = CharactersOf(first);
        var secondLength = CharactersOf(second);
        var length = Math.Max(firstLength, secondLength);
        var ordinal = OrdinalOf(chosen);
        var variableKind = IsVariableKind(ordinal);
        if (!variableKind && (IsVariableType(first) || IsVariableType(second)))
        {
            chosen = SetVariable(chosen);
            ordinal = OrdinalOf(chosen);
        }

        if (ordinal is ConversionTables.Char or ConversionTables.VarChar or ConversionTables.Binary or ConversionTables.VarBinary)
        {
            return HeldStringLength.SetLength(chosen, length);
        }

        return ConversionTables.IsWideString(ordinal)
            ? HeldStringLength.SetLength(chosen, Math.Min(length * 2, WidestInRowBytes))
            : chosen;
    }

    private static TypeInfo SetVariable(TypeInfo type) => type.Xvt switch
    {
        TdsTypeCode.Binary => type with { Xvt = TdsTypeCode.VarBinary, Dword4 = TdsTypeCode.VarBinary },
        TdsTypeCode.SqlChar => type with { Xvt = TdsTypeCode.VarChar, Dword4 = TdsTypeCode.VarChar },
        TdsTypeCode.NChar => type with { Xvt = TdsTypeCode.NVarChar, Dword4 = TdsTypeCode.NVarChar },
        _ => type with { Dword4 = type.Xvt },
    };

    private static bool IsVariableType(TypeInfo type) =>
        type.Xvt == TdsTypeCode.UserDefined ? ((~type.Flags >> 4) & 1) != 0 : IsVariableKind(OrdinalOf(type));

    private static bool IsVariableKind(int ordinal) =>
        ordinal is ConversionTables.VarBinary or ConversionTables.VarChar or ConversionTables.NVarChar or ConversionTables.Text
            or ConversionTables.Image or ConversionTables.NText or ConversionTables.SqlVariant or ConversionTables.UserDefined
            or ConversionTables.Xml or 30 or 35 or ConversionTables.Json;

    private static int CharactersOf(TypeInfo type)
    {
        var bytes = (ushort)MaxBytes(type);
        return ConversionTables.IsWideString(OrdinalOf(type)) ? bytes >> 1 : bytes;
    }

    private static int MaxBytes(TypeInfo type) =>
        CastCheck.IsLargeObject(type) ? LargeObjectByteLength : type.Length;

    private static bool IsExactNumeric(int ordinal) => ordinal is ConversionTables.Decimal or ConversionTables.Numeric;

    private static bool IsStringOrBinary(int ordinal) => ordinal is >= ConversionTables.Binary and <= ConversionTables.NVarChar;

    private static int OrdinalOf(TypeInfo type) => type.Ordinal ?? throw new NotSupportedException($"ordinal of type code {type.Xvt}");
}
