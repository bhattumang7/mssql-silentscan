using SilentScan.Core.Common;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

public enum ConvertSeek
{
    Kept,
    Dynamic,
    Scan,
}

internal readonly record struct ConvertSeekDecision(ConvertSeek Seek, bool NeedsRuntimeRange)
{
    internal static ConvertSeekDecision Kept { get; } = new(ConvertSeek.Kept, false);

    internal static ConvertSeekDecision Scan { get; } = new(ConvertSeek.Scan, false);

    internal bool KeepsSeek => Seek != ConvertSeek.Scan;

    internal static ConvertSeekDecision Dynamic(bool needsRuntimeRange) => new(ConvertSeek.Dynamic, needsRuntimeRange);
}

internal readonly record struct ComparisonOutcome(bool ImplicitConversionFails, bool ColumnConverted, ConvertSeekDecision? Decision, bool MismatchedTypes = false);

internal static class ConversionModel
{
    internal const int ExactDateTimeConversionCompatibilityLevel = 130;

    private const int LargestUnsafeFloatDigits = 16;

    private const int LargestUnsafeRealDigits = 8;

    private const int FractionDigitsOfDateTime = 3;

    internal static int PrecedenceRank(SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.HierarchyId or SqlTypeCategory.Geometry or SqlTypeCategory.Geography => ConversionTables.Precedence(ConversionTables.UserDefined),
        _ => ConversionType.OrdinalOf(category) is { } ordinal
            ? ConversionTables.Precedence(ordinal)
            : 0,
    };

    internal static int RelativePrecedence(int columnOrdinal, int otherOrdinal)
    {
        var column = ConversionTables.Precedence(columnOrdinal);
        var other = ConversionTables.Precedence(otherOrdinal);
        if (column > 11 || other > 11 || (column != other && !SameStringFamily(columnOrdinal, otherOrdinal)))
        {
            return column.CompareTo(other);
        }

        return 0;
    }

    internal static ComparisonOutcome? Compare(SqlType columnType, SqlType otherType, Collation? comparisonCollation, int? compatibilityLevel = null)
    {
        if (columnType.Category == otherType.Category && !IsSelfComparableCategory(columnType.Category))
        {
            return new ComparisonOutcome(true, false, null);
        }

        if (ConversionType.From(columnType, unknownLengthIsEmpty: true) is not { } column || ConversionType.From(otherType, unknownLengthIsEmpty: true) is not { } other)
        {
            return columnType.Category == otherType.Category ? new ComparisonOutcome(false, false, ConvertSeekDecision.Kept) : null;
        }

        if (column.Ordinal == other.Ordinal && ConversionTables.ComparableKind(column.Ordinal, other.Ordinal) == 0)
        {
            return new ComparisonOutcome(true, false, null);
        }

        var precedence = RelativePrecedence(column.Ordinal, other.Ordinal);
        if (ImplicitConversionFails(column.Ordinal, other.Ordinal, precedence))
        {
            return new ComparisonOutcome(true, false, null);
        }

        var recollated = IsRecollated(column, other, comparisonCollation);
        if (precedence < 0 || recollated)
        {
            var target = column.RetypedAs(precedence < 0 ? other.Ordinal : column.Ordinal, TargetCollation(column, other, comparisonCollation, recollated));
            var throughConvert = ThroughConvert(column, target, compatibilityLevel);
            return new ComparisonOutcome(
                false,
                !BothIntegers(column.Ordinal, target.Ordinal),
                throughConvert,
                (throughConvert is { Seek: ConvertSeek.Kept } || KeptAsTheyAre(column.Ordinal, other.Ordinal)) && AreMismatchedTypes(column, other));
        }

        var convertedOther = ConvertedOperand(column, other);
        var mismatched = KeptAsTheyAre(column.Ordinal, other.Ordinal) && !ConversionTables.IsExactDecimal(column.Ordinal)
            ? !IsSafeConvert(other, column, compatibilityLevel)
            : AreMismatchedTypes(column, convertedOther);
        return new ComparisonOutcome(false, false, WithMismatchedTypes(column, convertedOther), mismatched);
    }

    internal static ConvertSeekDecision? ExplicitConvert(SqlType columnType, SqlType targetType, int? compatibilityLevel = null)
    {
        if (ConversionType.From(columnType) is not { } column || ConversionType.From(targetType) is not { } target)
        {
            return columnType.Category == targetType.Category ? ConvertSeekDecision.Kept : ConvertSeekDecision.Scan;
        }

        return ThroughConvert(column, target with { Collation = target.Collation ?? column.Collation }, compatibilityLevel);
    }

    internal static ConvertSeekDecision? ExplicitCompare(SqlType columnType, SqlType targetType, SqlType? otherType, int? compatibilityLevel = null)
    {
        if (ConversionType.From(columnType) is not { } column || ConversionType.From(targetType) is not { } target)
        {
            return columnType.Category == targetType.Category ? ConvertSeekDecision.Kept : ConvertSeekDecision.Scan;
        }

        var resolvedTarget = target with { Collation = target.Collation ?? column.Collation };
        var convertDecision = ThroughConvert(column, resolvedTarget, compatibilityLevel);
        if (convertDecision is not { KeepsSeek: true }
            || otherType is null
            || ConversionType.From(otherType, unknownLengthIsEmpty: true) is not { } other)
        {
            return convertDecision;
        }

        if (AreMismatchedTypes(resolvedTarget, other))
        {
            var precedence = RelativePrecedence(resolvedTarget.Ordinal, other.Ordinal);
            if (precedence < 0 && !ComparedWithoutConversion(resolvedTarget.Ordinal, other.Ordinal))
            {
                return ConvertSeekDecision.Scan;
            }

            if (precedence == 0)
            {
                var mismatch = WithMismatchedTypes(resolvedTarget, other);
                if (!mismatch.KeepsSeek)
                {
                    return mismatch;
                }
            }
        }

        return convertDecision;
    }

    internal static ConvertSeekDecision? ThroughConvert(ConversionType column, ConversionType target, int? compatibilityLevel = null)
    {
        if (column.IsLargeObject)
        {
            return ConvertSeekDecision.Scan;
        }

        return IsComparable(column, target) switch
        {
            true => ComparableThroughConvert(column, target, compatibilityLevel),
            false => StringThroughConvert(column, target),
            null => null,
        };
    }

    internal static bool IsSafeConvert(ConversionType from, ConversionType to, int? compatibilityLevel = null) =>
        ConversionTables.SafeConvertClass(from.Ordinal, to.Ordinal) switch
        {
            1 => true,
            2 => IsSafeNumericConvert(from, to),
            3 => IsSafeBinaryConvert(from, to),
            4 => IsSafeStringConvert(from, to),
            5 => from.Ordinal == to.Ordinal,
            6 => IsSafeTemporalConvert(from, to, compatibilityLevel),
            _ => false,
        };

    internal static bool CouldLosePrecision(ConversionType from, ConversionType to, int? compatibilityLevel = null)
    {
        if (ConversionTables.IsApproximate(from.Ordinal) || ConversionTables.IsApproximate(to.Ordinal))
        {
            return !IsSafeConvert(from, to, compatibilityLevel);
        }

        if (ConversionTables.IsNumber(from.Ordinal) && ConversionTables.IsNumber(to.Ordinal))
        {
            return from.Scale is not { } fromScale || to.Scale is not { } toScale || fromScale > toScale;
        }

        if (to.Ordinal == ConversionTables.Bit && ConversionTables.IsNumber(from.Ordinal))
        {
            return true;
        }

        return ConversionTables.HasTime(from.Ordinal) && TemporalCouldLosePrecision(from, to, compatibilityLevel);
    }

    private static bool BothIntegers(int firstOrdinal, int secondOrdinal) =>
        IsInteger(firstOrdinal) && IsInteger(secondOrdinal);

    private static bool IsInteger(int ordinal) =>
        ordinal is ConversionTables.Tinyint or ConversionTables.Smallint or ConversionTables.Int or ConversionTables.Bigint;

    private static bool SameStringFamily(int columnOrdinal, int otherOrdinal) =>
        (ConversionTables.IsString(columnOrdinal) && ConversionTables.IsString(otherOrdinal))
        || (ConversionTables.IsWideString(columnOrdinal) && ConversionTables.IsWideString(otherOrdinal))
        || (ConversionTables.IsBinary(columnOrdinal) && ConversionTables.IsBinary(otherOrdinal));

    private static bool ImplicitConversionFails(int columnOrdinal, int otherOrdinal, int precedence)
    {
        var (lower, higher) = precedence <= 0 ? (columnOrdinal, otherOrdinal) : (otherOrdinal, columnOrdinal);
        var allowed = ConversionTables.IsImplicitConversion(lower, higher)
            || (precedence == 0 && ConversionTables.IsImplicitConversion(higher, lower));
        return !allowed || (lower == ConversionTables.Time && ConversionTables.HasDate(higher));
    }

    private static bool IsRecollated(ConversionType column, ConversionType other, Collation? comparisonCollation) =>
        comparisonCollation is { } applied
        && column.Collation is { } own
        && column.IsCharacter
        && other.IsCharacter
        && !own.EqualsForType(applied, ConversionTables.IsWideString(column.Ordinal) && ConversionTables.IsWideString(other.Ordinal));

    private static Collation? TargetCollation(ConversionType column, ConversionType other, Collation? comparisonCollation, bool recollated)
    {
        if (recollated)
        {
            return comparisonCollation;
        }

        return other.IsCharacter ? column.Collation : other.Collation;
    }

    private static bool ComparedWithoutConversion(int left, int right) =>
        (IsExactNumber(left) && IsExactNumber(right)) || (IsCalendarValue(left) && IsCalendarValue(right));

    private static bool IsExactNumber(int ordinal) =>
        ConversionTables.IsExactDecimal(ordinal)
        || ordinal is ConversionTables.Tinyint or ConversionTables.Smallint or ConversionTables.Int
            or ConversionTables.Bigint or ConversionTables.Money or ConversionTables.SmallMoney;

    private static bool IsCalendarValue(int ordinal) =>
        ordinal is ConversionTables.Date or ConversionTables.SmallDateTime or ConversionTables.DateTime
            or ConversionTables.DateTime2 or ConversionTables.DateTimeOffset;

    private static readonly byte[] EquivalentType =
    [
        0x1f, 0x34, 0x38, 0x3b, 0x3e, 0x3c, 0x30, 0x30, 0x7f, 0x24, 0x6c, 0x6c, 0xa5, 0xa7, 0xe7, 0xa5, 0xa7, 0xe7,
        0x3d, 0x3a, 0x7a, 0xbd, 0x23, 0x23, 0x23, 0xfa, 0x62, 0xf0, 0x01, 0xf1, 0xf2, 0x28, 0x29, 0x2a, 0x2b, 0xf3, 0xf4,
    ];

    private static bool AreMismatchedTypes(ConversionType left, ConversionType right) =>
        EquivalentType[left.Ordinal] != EquivalentType[right.Ordinal]
        || left.IsLargeObject != right.IsLargeObject
        || (ConversionTables.IsExactDecimal(right.Ordinal) && (left.Precision != right.Precision || left.Scale != right.Scale))
        || (ConversionTables.IsVariableTime(right.Ordinal) && left.Scale != right.Scale);

    private static bool KeptAsTheyAre(int firstOrdinal, int secondOrdinal) =>
        (KeptDateOrdinals.Contains(firstOrdinal) && KeptDateOrdinals.Contains(secondOrdinal))
        || (KeptNumberOrdinals.Contains(firstOrdinal) && KeptNumberOrdinals.Contains(secondOrdinal));

    private static readonly HashSet<int> KeptDateOrdinals =
    [
        ConversionTables.Date, ConversionTables.DateTime2, ConversionTables.DateTimeOffset,
        ConversionTables.SmallDateTime, ConversionTables.DateTime,
    ];

    private static readonly HashSet<int> KeptNumberOrdinals =
    [
        ConversionTables.Bit, ConversionTables.Tinyint, ConversionTables.Smallint, ConversionTables.Int,
        ConversionTables.Bigint, ConversionTables.Money, ConversionTables.SmallMoney, ConversionTables.Decimal,
    ];

    private static ConversionType ConvertedOperand(ConversionType column, ConversionType other)
    {
        if (ConversionTables.IsExactDecimal(column.Ordinal) && ConversionTables.IsExactDecimal(other.Ordinal))
        {
            return other;
        }

        if (ConversionTables.IsExactDecimal(column.Ordinal)
            && !ConversionTables.IsExactDecimal(other.Ordinal)
            && other.Ordinal is not (ConversionTables.Real or ConversionTables.Float)
            && column.Precision is { } columnPrecision && column.Scale is { } columnScale
            && other.Precision is { } otherPrecision && other.Scale is { } otherScale)
        {
            var scale = Math.Max(columnScale, otherScale);
            var digits = Math.Max(columnPrecision - columnScale, otherPrecision - otherScale);
            var precision = Math.Min(digits + scale, 38);
            return other with { Ordinal = column.Ordinal, Precision = precision, Scale = Math.Min(scale, precision - digits) };
        }

        return HoldsUnlimitedLength(column.Ordinal) ? other with { Ordinal = column.Ordinal } : column;
    }

    private static ConversionType ConvertedToColumnType(ConversionType other, ConversionType column) =>
        HoldsUnlimitedLength(column.Ordinal) ? other : column;

    private static bool HoldsUnlimitedLength(int ordinal) =>
        ConversionTables.IsString(ordinal) || ConversionTables.IsWideString(ordinal) || ConversionTables.IsBinary(ordinal);

    private static ConvertSeekDecision WithMismatchedTypes(ConversionType column, ConversionType other)
    {
        if (column.IsLargeObject)
        {
            return ConvertSeekDecision.Scan;
        }

        return other.IsLargeObject ? ConvertSeekDecision.Dynamic(true) : ConvertSeekDecision.Kept;
    }

    private static bool IsSelfComparableCategory(SqlTypeCategory category) =>
        category is not (SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image
            or SqlTypeCategory.Xml or SqlTypeCategory.Json or SqlTypeCategory.Vector
            or SqlTypeCategory.Geometry or SqlTypeCategory.Geography or SqlTypeCategory.UserDefined);

    private static bool? IsComparable(ConversionType column, ConversionType target) => ConversionTables.ComparableKind(column.Ordinal, target.Ordinal) switch
    {
        1 => true,
        2 => SameCollation(column, target),
        _ => false,
    };

    private static bool? SameCollation(ConversionType column, ConversionType target)
    {
        if (column.Collation is not { } left || target.Collation is not { } right)
        {
            return null;
        }

        return left.EqualsForType(right, ConversionTables.IsWideString(column.Ordinal) && ConversionTables.IsWideString(target.Ordinal));
    }

    private static ConvertSeekDecision ComparableThroughConvert(ConversionType column, ConversionType target, int? compatibilityLevel)
    {
        if (target.IsLargeObject)
        {
            return ConvertSeekDecision.Dynamic(true);
        }

        if (ConversionTables.IsDeep(column.Ordinal)
            || (target.Ordinal == ConversionTables.Bit && column.Ordinal != ConversionTables.Bit)
            || (column.Ordinal == ConversionTables.DateTimeOffset && target.Ordinal != ConversionTables.DateTimeOffset && ConversionTables.HasDate(target.Ordinal)))
        {
            return ConvertSeekDecision.Scan;
        }

        return IsSafeConvert(column, target, compatibilityLevel)
            ? ConvertSeekDecision.Kept
            : ConvertSeekDecision.Dynamic(CouldLosePrecision(column, target, compatibilityLevel));
    }

    private static ConvertSeekDecision? StringThroughConvert(ConversionType column, ConversionType target)
    {
        if (column.IsLimitedString && target.IsLimitedWideString && FitsWidened(column, target))
        {
            if (column.Collation is null || target.Collation is null)
            {
                return null;
            }

            if (SharesSortKind(column, target))
            {
                return ConvertSeekDecision.Dynamic(true);
            }
        }

        if (!column.IsLimitedWideString || !target.IsLimitedWideString || column.CbMax is not { } columnBytes || target.CbMax is not { } targetBytes || targetBytes < columnBytes)
        {
            return ConvertSeekDecision.Scan;
        }

        if (column.Collation is null || target.Collation is null)
        {
            return null;
        }

        var keepsSeek = column.Collation.KeepsSeekWhenComparedUnder(target.Collation) || MatchesCanonicalBinary(column, target);
        return keepsSeek ? ConvertSeekDecision.Dynamic(false) : ConvertSeekDecision.Scan;
    }

    private static bool MatchesCanonicalBinary(ConversionType column, ConversionType target)
    {
        if (target.Sort == CollationSort.Binary1)
        {
            return IsNamed(column, "Latin1_General_BIN");
        }

        return target.Sort == CollationSort.Binary2 && IsNamed(column, "Latin1_General_BIN2");
    }

    private static bool IsNamed(ConversionType type, string collationName) =>
        string.Equals(type.Collation?.Name, collationName, StringComparison.OrdinalIgnoreCase);

    private static bool FitsWidened(ConversionType column, ConversionType target) =>
        column.CbMax is { } columnBytes && target.CbMax is { } targetBytes && (long)columnBytes * 2 <= targetBytes;

    private static bool SharesSortKind(ConversionType column, ConversionType target) =>
        (column.Sort, target.Sort) switch
        {
            (CollationSort.Binary1, CollationSort.Binary1) => true,
            (CollationSort.Binary2, CollationSort.Binary2) => true,
            (CollationSort.Windows, CollationSort.Windows) => column.Collation!.EqualsForType(target.Collation!, isUnicode: true),
            _ => false,
        };

    private static bool IsSafeNumericConvert(ConversionType from, ConversionType to)
    {
        if (from.Precision is not { } fromPrecision || from.Scale is not { } fromScale || to.Scale is not { } toScale || fromScale > toScale)
        {
            return false;
        }

        if (ConversionTables.IsExactDecimal(to.Ordinal))
        {
            return to.Precision is { } decimalPrecision && fromPrecision - fromScale <= decimalPrecision - toScale;
        }

        return to.Ordinal switch
        {
            ConversionTables.Tinyint => false,
            ConversionTables.Real => fromPrecision < LargestUnsafeRealDigits && fromScale == 0,
            ConversionTables.Float => fromPrecision < LargestUnsafeFloatDigits && fromScale == 0,
            _ => to.Precision is { } integerPrecision && fromPrecision - fromScale < integerPrecision - toScale,
        };
    }

    private static bool IsSafeBinaryConvert(ConversionType from, ConversionType to) =>
        from.CbMax is { } fromBytes && (to.IsMax || ConversionTables.IsLargeObject(to.Ordinal) || to.CbMax is { } toBytes && fromBytes <= toBytes);

    private static bool IsSafeStringConvert(ConversionType from, ConversionType to)
    {
        if (SameCollation(from, to) != true)
        {
            return false;
        }

        var nonUnicodeToUnicode = ConversionTables.IsString(from.Ordinal) && ConversionTables.IsWideString(to.Ordinal);
        if (nonUnicodeToUnicode && from.Sort != CollationSort.Windows)
        {
            return false;
        }

        if (to.IsMax || ConversionTables.IsLargeObject(to.Ordinal))
        {
            return true;
        }

        if (from.CbMax is not { } fromBytes || to.CbMax is not { } toBytes)
        {
            return false;
        }

        return nonUnicodeToUnicode ? (long)fromBytes * 2 <= toBytes : fromBytes <= toBytes;
    }

    private static bool CorrectConversionSemantics(int? compatibilityLevel) =>
        OptimizerEnvironment.Compare(compatibilityLevel, ExactDateTimeConversionCompatibilityLevel) != Knowledge.No;

    private static bool IsSafeTemporalConvert(ConversionType from, ConversionType to, int? compatibilityLevel)
    {
        if (from.Ordinal == ConversionTables.DateTime)
        {
            return !CorrectConversionSemantics(compatibilityLevel) && to.Scale >= FractionDigitsOfDateTime;
        }

        if (to.Ordinal == ConversionTables.SmallDateTime)
        {
            return from.Scale == 0;
        }

        if (to.Ordinal == ConversionTables.DateTime)
        {
            return !CorrectConversionSemantics(compatibilityLevel) && from.Scale < FractionDigitsOfDateTime;
        }

        return from.Scale is { } fromScale && to.Scale is { } toScale && fromScale <= toScale;
    }

    private static bool TemporalCouldLosePrecision(ConversionType from, ConversionType to, int? compatibilityLevel)
    {
        if (!ConversionTables.HasTime(to.Ordinal))
        {
            return true;
        }

        if (ConversionTables.IsVariableTime(from.Ordinal))
        {
            return VariableTimeCouldLosePrecision(from, to, compatibilityLevel);
        }

        if (!ConversionTables.IsVariableTime(to.Ordinal))
        {
            return from.Ordinal == ConversionTables.DateTime && to.Ordinal == ConversionTables.SmallDateTime;
        }

        return from.Ordinal == ConversionTables.DateTime && to.Scale < FractionDigitsOfDateTime;
    }

    private static bool VariableTimeCouldLosePrecision(ConversionType from, ConversionType to, int? compatibilityLevel)
    {
        return to.Ordinal switch
        {
            ConversionTables.DateTime => from.Scale > 2,
            ConversionTables.SmallDateTime => CorrectConversionSemantics(compatibilityLevel) || from.Scale > 0,
            _ => from.Scale > to.Scale,
        };
    }
}
