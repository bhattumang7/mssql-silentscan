using SilentScan.Core.Catalog;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

public static class VerdictClassifier
{
    private const string LikeOperator = "LIKE";

    private const string NoModelledOutcome = "no-probed-matrix-cell";

    private static readonly HashSet<string> OperatorsThatReachTheConversionRewrite = new(StringComparer.OrdinalIgnoreCase)
    {
        "=", "<", ">", "<=", ">=", "<>", "!<", "!>", "IN",
    };

    public static Verdict Classify(SqlType? columnType, SqlType? otherType, bool otherIsLiteral = false, string? operatorText = null, int? compatibilityLevel = null) =>
        ClassifyWithReason(columnType, otherType, otherIsLiteral, operatorText, otherIsColumn: false, compatibilityLevel: compatibilityLevel).Verdict;

    public static (Verdict Verdict, string? UnknownReason) ClassifyWithReason(
        SqlType? columnType, SqlType? otherType, bool otherIsLiteral = false, string? operatorText = null, bool otherIsColumn = false, int? compatibilityLevel = null)
    {
        if (columnType is null || otherType is null)
        {
            return (Verdict.Unknown, "operand-type-unresolved");
        }

        if (ClassifyOutsideTheModel(columnType, otherType) is { } outside)
        {
            return outside;
        }

        var isLike = string.Equals(operatorText, LikeOperator, StringComparison.OrdinalIgnoreCase);
        if (isLike && !(columnType.IsStringFamily && otherType.IsStringFamily))
        {
            return (columnType.IsStringFamily ? Verdict.SeekPreserved : Verdict.ScanForced, null);
        }

        if (!otherIsLiteral && HasGenuineCollationMismatch(columnType, otherType))
        {
            return (Verdict.OperandClash, null);
        }

        if (ExplicitlyAppliedCollation(columnType, otherType) is { } applied)
        {
            return ClassifyByModel(columnType, otherType, applied, operatorText, otherIsLiteral, compatibilityLevel, otherIsColumn);
        }

        return columnType.Category == otherType.Category
            ? ClassifySameCategory(columnType, otherType, operatorText, otherIsLiteral, otherIsColumn, compatibilityLevel)
            : ClassifyByModel(columnType, otherType, null, operatorText, otherIsLiteral, compatibilityLevel, otherIsColumn);
    }

    public static bool HasGenuineCollationMismatch(SqlType? columnType, SqlType? otherType) =>
        columnType is { IsStringFamily: true } && otherType is { IsStringFamily: true }
        && columnType.Collation is { } columnCollation && otherType.Collation is { } otherCollation
        && columnCollation.CoercibilityRank == otherCollation.CoercibilityRank
        && columnCollation.CoercibilityRank >= 2
        && !columnCollation.EqualsForType(otherCollation, columnType.IsUnicodeString && otherType.IsUnicodeString);

    private static (Verdict Verdict, string? UnknownReason)? ClassifyOutsideTheModel(SqlType columnType, SqlType otherType)
    {
        if (columnType.Category == SqlTypeCategory.SqlVariant && IsIncompatibleWithSqlVariant(otherType)
            || otherType.Category == SqlTypeCategory.SqlVariant && IsIncompatibleWithSqlVariant(columnType))
        {
            return (Verdict.OperandClash, null);
        }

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

    private static bool IsIncompatibleWithSqlVariant(SqlType type) =>
        type.IsMax || type.Category == SqlTypeCategory.Timestamp;

    private static Collation? ExplicitlyAppliedCollation(SqlType columnType, SqlType otherType)
    {
        if (!columnType.IsStringFamily || !otherType.IsStringFamily || columnType.IsLegacyLob || otherType.IsLegacyLob
            || columnType.Collation is not { } columnCollation
            || otherType.Collation is not { Source: CollationSource.ExplicitCollateClause } applied
            || columnCollation.Source == CollationSource.ExplicitCollateClause
            || columnCollation.EqualsForType(applied, columnType.IsUnicodeString && otherType.IsUnicodeString))
        {
            return null;
        }

        return applied;
    }

    private static bool IsOutOfModelCategory(SqlTypeCategory category) =>
        category is SqlTypeCategory.SqlVariant or SqlTypeCategory.Xml or SqlTypeCategory.UserDefined
            or SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image or SqlTypeCategory.Json
            or SqlTypeCategory.Vector or SqlTypeCategory.Geometry or SqlTypeCategory.Geography;

    private static (Verdict Verdict, string? UnknownReason) ClassifySameCategory(
        SqlType columnType, SqlType otherType, string? operatorText, bool otherIsLiteral, bool otherIsColumn, int? compatibilityLevel = null)
    {
        if (!columnType.IsStringFamily)
        {
            return ClassifyByModel(columnType, otherType, null, operatorText, otherIsLiteral, compatibilityLevel, otherIsColumn);
        }

        if (columnType.IsMax != otherType.IsMax)
        {
            return (columnType.IsMax, otherIsColumn) switch
            {
                (true, _) => (Verdict.SeekPreserved, null),
                (false, true) => (Verdict.Unknown, "max-length-column-comparison"),
                _ => (NeverSeeks(operatorText) ? Verdict.SeekPreserved : Verdict.RangeSeek, null),
            };
        }

        if (columnType.Collation is null)
        {
            return (Verdict.Unknown, "collation-unresolved");
        }

        var comparisonCollation = ExpressionTypeInferencer.DominantCollation(columnType.Collation, otherType.Collation);
        return ClassifyByModel(columnType, otherType, comparisonCollation, operatorText, otherIsLiteral, compatibilityLevel, otherIsColumn);
    }

    private static (Verdict Verdict, string? UnknownReason) ClassifyByModel(
        SqlType columnType, SqlType otherType, Collation? comparisonCollation, string? operatorText, bool otherIsLiteral, int? compatibilityLevel = null, bool otherIsColumn = false)
    {
        if (ConversionModel.Compare(columnType, otherType, comparisonCollation, compatibilityLevel) is not { } outcome)
        {
            return (Verdict.Unknown, NoModelledOutcome);
        }

        if (outcome.ImplicitConversionFails)
        {
            return (Verdict.OperandClash, null);
        }

        if (outcome.Decision is not { } decision)
        {
            return (Verdict.Unknown, NoModelledOutcome);
        }

        var verdict = VerdictOf(outcome.ColumnConverted, decision, operatorText, otherIsLiteral, columnType.IsMax);
        if (verdict == Verdict.RangeSeek && !outcome.ColumnConverted && NeverSeeks(operatorText))
        {
            verdict = Verdict.SeekPreserved;
        }

        if (verdict == Verdict.SeekPreserved
            && IsRangeOperator(operatorText)
            && outcome.MismatchedTypes)
        {
            verdict = Verdict.RangeSeek;
        }

        if (verdict == Verdict.SeekPreserved
            && !columnType.IsMax
            && otherType.IsMax
            && ((columnType.IsStringFamily && otherType.IsStringFamily) || (columnType.IsBinaryFamily && otherType.IsBinaryFamily)))
        {
            return otherIsColumn
                ? (Verdict.Unknown, "max-length-column-comparison")
                : (NeverSeeks(operatorText) ? Verdict.SeekPreserved : Verdict.RangeSeek, null);
        }

        return (verdict, null);
    }

    private static bool NeverSeeks(string? operatorText) =>
        operatorText is "<>" or "!=";

    private static bool IsRangeOperator(string? operatorText) =>
        operatorText is "<" or "<=" or ">" or ">=" or "!<" or "!>";

    private static Verdict VerdictOf(bool columnConverted, ConvertSeekDecision decision, string? operatorText, bool otherIsLiteral, bool columnIsLargeObject)
    {
        if (columnIsLargeObject)
        {
            return Verdict.SeekPreserved;
        }

        if (decision.Seek == ConvertSeek.Scan)
        {
            return columnConverted ? Verdict.ScanForced : Verdict.SeekPreserved;
        }

        if (decision.Seek == ConvertSeek.Dynamic
            && columnConverted
            && string.Equals(operatorText, LikeOperator, StringComparison.OrdinalIgnoreCase)
            && !otherIsLiteral)
        {
            return Verdict.ScanForced;
        }

        if (decision.NeedsRuntimeRange)
        {
            return Verdict.RangeSeek;
        }

        return columnConverted && operatorText is not null && !OperatorsThatReachTheConversionRewrite.Contains(operatorText)
            ? Verdict.RangeSeek
            : Verdict.SeekPreserved;
    }
}
