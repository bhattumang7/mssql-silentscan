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

internal readonly record struct ComparisonOutcome(bool ImplicitConversionFails, bool ColumnConverted, ConvertSeekDecision? Decision);

internal static class ConversionModel
{
    private const int LargestUnsafeFloatDigits = 16;

    private const int LargestUnsafeRealDigits = 8;

    private const int FractionDigitsOfDateTime = 3;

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

    internal static ComparisonOutcome? Compare(SqlType columnType, SqlType otherType, Collation? comparisonCollation)
    {
        if (ConversionType.From(columnType, unknownLengthIsEmpty: true) is not { } column || ConversionType.From(otherType, unknownLengthIsEmpty: true) is not { } other)
        {
            return columnType.Category == otherType.Category ? new ComparisonOutcome(false, false, ConvertSeekDecision.Kept) : null;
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
            return new ComparisonOutcome(false, !BothIntegers(column.Ordinal, target.Ordinal), ThroughConvert(column, target));
        }

        return new ComparisonOutcome(false, false, WithMismatchedTypes(column, other));
    }

    internal static ConvertSeekDecision? ExplicitConvert(SqlType columnType, SqlType targetType)
    {
        if (ConversionType.From(columnType) is not { } column || ConversionType.From(targetType) is not { } target)
        {
            return columnType.Category == targetType.Category ? ConvertSeekDecision.Kept : ConvertSeekDecision.Scan;
        }

        return ThroughConvert(column, target with { Collation = target.Collation ?? column.Collation });
    }

    internal static ConvertSeekDecision? ThroughConvert(ConversionType column, ConversionType target)
    {
        if (column.IsLargeObject)
        {
            return ConvertSeekDecision.Scan;
        }

        return IsComparable(column, target) switch
        {
            true => ComparableThroughConvert(column, target),
            false => StringThroughConvert(column, target),
            null => null,
        };
    }

    internal static bool IsSafeConvert(ConversionType from, ConversionType to) => ConversionTables.SafeConvertClass(from.Ordinal, to.Ordinal) switch
    {
        1 => true,
        2 => IsSafeNumericConvert(from, to),
        6 => IsSafeTemporalConvert(from, to),
        _ => false,
    };

    internal static bool CouldLosePrecision(ConversionType from, ConversionType to)
    {
        if (ConversionTables.IsApproximate(from.Ordinal) || ConversionTables.IsApproximate(to.Ordinal))
        {
            return !IsSafeConvert(from, to);
        }

        if (ConversionTables.IsNumber(from.Ordinal) && ConversionTables.IsNumber(to.Ordinal))
        {
            return from.Scale is not { } fromScale || to.Scale is not { } toScale || fromScale > toScale;
        }

        if (to.Ordinal == ConversionTables.Bit && ConversionTables.IsNumber(from.Ordinal))
        {
            return true;
        }

        return ConversionTables.HasTime(from.Ordinal) && TemporalCouldLosePrecision(from, to);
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
        && !string.Equals(own.Name, applied.Name, StringComparison.OrdinalIgnoreCase);

    private static Collation? TargetCollation(ConversionType column, ConversionType other, Collation? comparisonCollation, bool recollated)
    {
        if (recollated)
        {
            return comparisonCollation;
        }

        return other.IsCharacter ? column.Collation : other.Collation;
    }

    private static ConvertSeekDecision WithMismatchedTypes(ConversionType column, ConversionType other)
    {
        if (column.IsLargeObject && !other.IsLargeObject)
        {
            return ConvertSeekDecision.Scan;
        }

        return !column.IsLargeObject && other.IsLargeObject ? ConvertSeekDecision.Dynamic(true) : ConvertSeekDecision.Kept;
    }

    private static bool? IsComparable(ConversionType column, ConversionType target) => ConversionTables.ComparableKind(column.Ordinal, target.Ordinal) switch
    {
        1 => true,
        2 => SameCollation(column, target),
        _ => false,
    };

    private static bool? SameCollation(ConversionType column, ConversionType target)
    {
        if (column.IsMax || target.IsMax)
        {
            return false;
        }

        if (column.Collation is not { } left || target.Collation is not { } right)
        {
            return null;
        }

        return string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
    }

    private static ConvertSeekDecision ComparableThroughConvert(ConversionType column, ConversionType target)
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

        return IsSafeConvert(column, target) ? ConvertSeekDecision.Kept : ConvertSeekDecision.Dynamic(CouldLosePrecision(column, target));
    }

    private static bool IsBinaryRecollation(ConversionType column, ConversionType target)
    {
        if (column.Collation is not { } left || target.Collation is not { } right || string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IsBinaryClass(column) || !IsBinaryClass(target))
        {
            return false;
        }

        if (IsSqlBinary2(right))
        {
            return column.Sort == CollationSort.Binary2;
        }

        return IsSqlBinary2(left) ? target.Sort == CollationSort.Binary1 : column.Sort == target.Sort;
    }

    private static bool IsBinaryClass(ConversionType type) =>
        type.Sort is CollationSort.Binary1 or CollationSort.Binary2 || (type.Collation is { } collation && IsSqlBinary2(collation));

    private static bool IsSqlBinary2(Collation collation) =>
        collation.Name.StartsWith("SQL_", StringComparison.OrdinalIgnoreCase)
        && collation.Name.EndsWith("_BIN2", StringComparison.OrdinalIgnoreCase);

    private static ConvertSeekDecision? StringThroughConvert(ConversionType column, ConversionType target)
    {
        if (column.IsLimitedString && target.IsLimitedWideString && FitsWidened(column, target))
        {
            if (column.Collation is null || target.Collation is null)
            {
                return null;
            }

            if (SharesSortKind(column, target) || IsBinaryRecollation(column, target))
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

        return (target.Sort == CollationSort.Binary2 || IsSqlBinary2(target.Collation!))
            && IsNamed(column, "Latin1_General_BIN2");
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
            (CollationSort.Windows, CollationSort.Windows) => string.Equals(column.Collation!.Name, target.Collation!.Name, StringComparison.OrdinalIgnoreCase),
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

    private static bool IsSafeTemporalConvert(ConversionType from, ConversionType to) => (from.Ordinal, to.Ordinal) switch
    {
        (ConversionTables.DateTime, _) => false,
        (_, ConversionTables.DateTime) => false,
        (_, ConversionTables.SmallDateTime) => from.Scale == 0,
        _ => from.Scale is { } fromScale && to.Scale is { } toScale && fromScale <= toScale,
    };

    private static bool TemporalCouldLosePrecision(ConversionType from, ConversionType to)
    {
        if (!ConversionTables.HasTime(to.Ordinal))
        {
            return true;
        }

        if (ConversionTables.IsVariableTime(from.Ordinal))
        {
            return VariableTimeCouldLosePrecision(from, to);
        }

        if (!ConversionTables.IsVariableTime(to.Ordinal))
        {
            return from.Ordinal == ConversionTables.DateTime && to.Ordinal == ConversionTables.SmallDateTime;
        }

        return from.Ordinal == ConversionTables.DateTime && to.Scale < FractionDigitsOfDateTime;
    }

    private static bool VariableTimeCouldLosePrecision(ConversionType from, ConversionType to)
    {
        return to.Ordinal switch
        {
            ConversionTables.DateTime => from.Scale > 2,
            ConversionTables.SmallDateTime => true,
            _ => from.Scale > to.Scale,
        };
    }
}
