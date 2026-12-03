using SilentScan.Core.Catalog;
using SilentScan.Core.Predicates;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

public static class VerdictClassifier
{
    private const string LikeOperator = "LIKE";

    public static Verdict Classify(SqlType? columnType, SqlType? otherType, bool otherIsLiteral = false, string? operatorText = null) =>
        ClassifyWithReason(columnType, otherType, otherIsLiteral, operatorText).Verdict;

    public static (Verdict Verdict, string? UnknownReason) ClassifyWithReason(
        SqlType? columnType, SqlType? otherType, bool otherIsLiteral = false, string? operatorText = null, bool otherIsColumn = false)
    {
        if (columnType is null || otherType is null)
        {
            return (Verdict.Unknown, "operand-type-unresolved");
        }

        if (ClassifyOutsideTheModel(columnType, otherType) is { } outside)
        {
            return outside;
        }

        if (string.Equals(operatorText, LikeOperator, StringComparison.Ordinal) && !(columnType.IsStringFamily && otherType.IsStringFamily))
        {
            return (columnType.IsStringFamily ? Verdict.SeekPreserved : Verdict.ScanForced, null);
        }

        if (!string.Equals(operatorText, LikeOperator, StringComparison.Ordinal) && ClassifyUnderExplicitCollation(columnType, otherType) is { } collated)
        {
            return (collated, null);
        }

        if (!otherIsLiteral && HasGenuineCollationMismatch(columnType, otherType))
        {
            return (Verdict.OperandClash, null);
        }

        if (columnType.Category == otherType.Category)
        {
            return ClassifySameCategory(columnType, otherType, otherIsColumn);
        }

        return ClassifyCrossCategory(columnType, otherType, otherIsLiteral, operatorText);
    }

    private static (Verdict Verdict, string? UnknownReason)? ClassifyOutsideTheModel(SqlType columnType, SqlType otherType)
    {
        if (columnType.Category == SqlTypeCategory.SqlVariant && !IsOutOfModelCategory(otherType.Category))
        {
            return (Verdict.SeekPreserved, null);
        }

        if (otherType.Category == SqlTypeCategory.SqlVariant && !IsOutOfModelCategory(columnType.Category))
        {
            return (Verdict.ScanForced, null);
        }

        if (IsOutOfModelCategory(columnType.Category))
        {
            return (Verdict.Unknown, $"out-of-model-category:{columnType.Category}");
        }

        if (IsOutOfModelCategory(otherType.Category))
        {
            return (Verdict.Unknown, $"out-of-model-category:{otherType.Category}");
        }

        return null;
    }

    private static Verdict? ClassifyUnderExplicitCollation(SqlType columnType, SqlType otherType)
    {
        if (!columnType.IsStringFamily || !otherType.IsStringFamily || columnType.IsLegacyLob || otherType.IsLegacyLob
            || columnType.Collation is not { } columnCollation
            || otherType.Collation is not { Source: CollationSource.ExplicitCollateClause } applied
            || string.Equals(columnCollation.Name, applied.Name, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var target = columnType.IsNonUnicodeString && otherType.IsUnicodeString ? otherType : columnType with { Collation = applied };
        if (!StringConvertSeekability.Seekable(columnType, target))
        {
            return Verdict.ScanForced;
        }

        return columnType.IsUnicodeString == target.IsUnicodeString ? Verdict.SeekPreserved : Verdict.RangeSeek;
    }

    public static bool HasGenuineCollationMismatch(SqlType? columnType, SqlType? otherType) =>
        columnType is { IsStringFamily: true } && otherType is { IsStringFamily: true }
        && columnType.Collation is { } columnCollation && otherType.Collation is { } otherCollation
        && !string.Equals(columnCollation.Name, otherCollation.Name, StringComparison.OrdinalIgnoreCase);

    private static (Verdict Verdict, string? UnknownReason) ClassifyCrossCategory(SqlType columnType, SqlType otherType, bool otherIsLiteral, string? operatorText)
    {

        if (IsLengthTriggeredUnicodePromotion(columnType, otherType))
        {
            return (Verdict.ScanForced, null);
        }

        if (IsIntegralDecimalExactlyConvertibleToApproximate(columnType, otherType, operatorText))
        {
            return (Verdict.SeekPreserved, null);
        }

        var outcome = columnType.IsStringFamily
            ? TypePairMatrix.Instance.TryGetOutcomeForColumnCollation(columnType.Category, otherType.Category, columnType.Collation)
            : TypePairMatrix.Instance.TryGetOutcome(columnType.Category, otherType.Category, collationName: null);

        if (outcome is null)
        {
            return (Verdict.Unknown, "no-probed-matrix-cell");
        }

        if (outcome.CompileFailed)
        {

            return (Verdict.OperandClash, null);
        }

        if (!outcome.ColumnConverts)
        {
            return (Verdict.SeekPreserved, null);
        }

        if (!outcome.DynamicRangeSeekAvailable)
        {
            return (Verdict.ScanForced, null);
        }

        var isNonLiteralLike = string.Equals(operatorText, LikeOperator, StringComparison.Ordinal) && !otherIsLiteral;
        return (isNonLiteralLike ? Verdict.ScanForced : Verdict.RangeSeek, null);
    }

    private const int MaxDecimalDigitsExactInFloat = 15;

    private const int MaxDecimalDigitsExactInReal = 7;

    private static readonly HashSet<string> OperatorsThatLeaveASafelyConvertibleColumnAlone = new(StringComparer.Ordinal)
    {
        "=", "<", ">", "<=", ">=", "<>", "!<", "!>", "IN",
    };

    private static bool IsIntegralDecimalExactlyConvertibleToApproximate(SqlType columnType, SqlType otherType, string? operatorText) =>
        columnType is { Category: SqlTypeCategory.Decimal, Scale: 0, Precision: { } precision }
        && operatorText is not null
        && OperatorsThatLeaveASafelyConvertibleColumnAlone.Contains(operatorText)
        && otherType.Category switch
        {
            SqlTypeCategory.Float => precision <= MaxDecimalDigitsExactInFloat,
            SqlTypeCategory.Real => precision <= MaxDecimalDigitsExactInReal,
            _ => false,
        };

    private static bool IsLengthTriggeredUnicodePromotion(SqlType columnType, SqlType otherType) =>
        columnType.IsNonUnicodeString && !columnType.IsMax && columnType.Length is > 4000
        && otherType.IsUnicodeString;

    private static bool IsOutOfModelCategory(SqlTypeCategory category) =>
        category is SqlTypeCategory.SqlVariant or SqlTypeCategory.Xml or SqlTypeCategory.UserDefined
            or SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image or SqlTypeCategory.Json
            or SqlTypeCategory.Vector or SqlTypeCategory.Geometry or SqlTypeCategory.Geography;

    private static (Verdict Verdict, string? UnknownReason) ClassifySameCategory(SqlType columnType, SqlType otherType, bool otherIsColumn)
    {
        if (!columnType.IsStringFamily)
        {

            return (Verdict.SeekPreserved, null);
        }

        if (columnType.IsMax != otherType.IsMax)
        {
            if (columnType.IsMax)
            {
                return (Verdict.SeekPreserved, null);
            }

            return otherIsColumn ? (Verdict.Unknown, "max-length-column-comparison") : (Verdict.RangeSeek, null);
        }

        if (columnType.Collation is null)
        {

            return (Verdict.Unknown, "collation-unresolved");
        }

        if (otherType.Collation is null)
        {

            return (Verdict.SeekPreserved, null);
        }

        if (string.Equals(columnType.Collation.Name, otherType.Collation.Name, StringComparison.OrdinalIgnoreCase))
        {
            return (Verdict.SeekPreserved, null);
        }

        return (Verdict.ScanForced, null);
    }
}
