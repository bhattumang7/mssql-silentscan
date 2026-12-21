using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

[Flags]
public enum ExpressionQueryOptions : byte
{
    None = 0,
    ConvertToTarget = 1,
    TargetIsColumn = 2,
    TrimBinary = 4,
    FitLengthToChild = 8,
}

public readonly record struct ExpressionQueryConversion(TypeInfo Target, byte CharacterMarker, bool TrimBinary, bool IsImprecise);

public static class ExpressionQueryTarget
{
    private const int FitFallbackLength = 8000;

    private const byte NoTrimFlag = 2;

    private const byte ForceTrimFlag = 4;

    private const byte EncryptedFlag = 0x10;

    private const byte CharacterMarkerValue = 2;

    private const int BinaryExtraBytes = 4;

    private const int BinaryFactor = 4;

    private const ushort VariantLength = 0x1f50;

    private const uint AnyColumnLength = 0xff;

    private static readonly int[] NarrowStringOrdinals = [ConversionTables.Char, ConversionTables.VarChar];

    private static readonly int[] BinaryOrdinals = [12, 15];

    private static readonly int[] StringOrBinaryOrdinals = [12, 13, 15, 16];

    private static readonly int[] StringOrWideOrBinaryOrdinals = [12, 13, 14, 15, 16, 17];

    private static readonly int[] FloatingOrdinals = [3, 4];

    public static ExpressionQueryConversion Plan(TypeInfo target, TypeInfo child, ExpressionQueryOptions options)
    {
        var resolved = options.HasFlag(ExpressionQueryOptions.FitLengthToChild) ? FitToChild(target, child) : target;
        var marker = IsCharacterOrEncryptedCharacter(resolved) ? CharacterMarkerValue : 0;
        var trimBinary = IsBinary(child) && options.HasFlag(ExpressionQueryOptions.TrimBinary);
        return new ExpressionQueryConversion(resolved, (byte)marker, trimBinary, IsFloating(target));
    }

    public static TypeInfo FitToChild(TypeInfo target, TypeInfo child)
    {
        if (child.Ordinal is not { } childOrdinal || !StringOrWideOrBinaryOrdinals.Contains(childOrdinal))
        {
            return target;
        }

        var length = child.Length == TypeInfo.UnlimitedLength ? FitFallbackLength : SafeConversion.MaxLength(child);
        if (NarrowStringOrdinals.Contains(childOrdinal))
        {
            length *= 2;
        }

        if (BinaryOrdinals.Contains(childOrdinal))
        {
            length = (length * BinaryFactor) + BinaryExtraBytes;
        }

        return Rebuild(target, (ushort)length);
    }

    public static bool ColumnTypeMatches(TypeInfo converted, TypeInfo columnType, bool columnFound) =>
        converted.Ordinal is { } ordinal
        && (ConversionTables.IsString(ordinal) || ConversionTables.IsWideString(ordinal))
        && !((converted.Flags & EncryptedFlag) != 0 && converted.Xvt != TdsTypeCode.UserDefined)
        && columnFound
        && TypeInfoEquality.IsEqual(columnType, converted, false, false, true);

    public static bool AnsiTrim(TypeInfo type) => (type.Flags & NoTrimFlag) != 0 || !IsStringOrBinary(type);

    public static bool ForcesTrim(TypeInfo type) => (type.Flags & ForceTrimFlag) != 0 && IsStringOrBinary(type);

    private static TypeInfo Rebuild(TypeInfo target, ushort length)
    {
        var collation = IsCharacterKind(target) && IsCharacterOrEncryptedCharacter(target with { Flags = 0 }) ? target.CollationWord : 0;
        var fresh = new TypeInfo(
            target.Xvt,
            (byte)(target.Flags & 1),
            target.Xvt == TdsTypeCode.SqlVariant ? VariantLength : length,
            target.Xvt == TdsTypeCode.UserDefined ? (byte)0 : (byte)SafeConversion.DefaultPrecisionOf(target),
            target.Xvt == TdsTypeCode.UserDefined ? (byte)0 : (byte)SafeConversion.DefaultScaleOf(target),
            collation)
        {
            Dword4 = target.Dword4 == AnyColumnLength ? AnyColumnLength : target.Xvt,
            Qword8 = ulong.MaxValue,
        };
        return fresh with { Flags = TrimFlags(fresh, target) };
    }

    private static byte TrimFlags(TypeInfo fresh, TypeInfo source)
    {
        var flags = fresh.Flags;
        if (AnsiTrim(source))
        {
            flags = fresh.Ordinal is { } ordinal && StringOrWideOrBinaryOrdinals.Contains(ordinal) ? (byte)(flags | NoTrimFlag) : flags;
        }
        else if (IsStringOrBinary(fresh))
        {
            flags = (byte)(flags & ~NoTrimFlag);
        }

        if (ForcesTrim(source))
        {
            return IsStringOrBinary(fresh) ? (byte)(flags | ForceTrimFlag) : flags;
        }

        return IsStringOrBinary(fresh) ? (byte)(flags & ~ForceTrimFlag) : flags;
    }

    private static bool IsCharacterKind(TypeInfo type) =>
        type.Ordinal is { } ordinal && (ConversionTables.IsString(ordinal) || ConversionTables.IsWideString(ordinal))
        || type.Xvt is TdsTypeCode.Text or TdsTypeCode.NText;

    private static bool IsCharacterOrEncryptedCharacter(TypeInfo type) =>
        type.IsCharacter || ((type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined && new TypeInfo(type.UnencryptedXvt, 0, 0, 0, 0, 0).IsCharacter);

    private static bool IsStringOrBinary(TypeInfo type) => type.Ordinal is { } ordinal && StringOrBinaryOrdinals.Contains(ordinal);

    private static bool IsBinary(TypeInfo type) => type.Ordinal is { } ordinal && BinaryOrdinals.Contains(ordinal);

    private static bool IsFloating(TypeInfo type) => type.Ordinal is { } ordinal && FloatingOrdinals.Contains(ordinal);
}
