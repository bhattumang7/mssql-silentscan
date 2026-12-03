using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class ConvertSeekability
{
    internal readonly record struct CastSite(bool ColumnIsNotNull, bool HasStyle, string? ExplicitCollation, bool NonLiteralStyle = false);

    internal readonly record struct ConvertLayer(SqlType Target, bool HasStyle, string? ExplicitCollation, bool NonLiteralStyle)
    {
        public bool BlocksRemoval => HasStyle || ExplicitCollation is not null;
    }

    internal static bool IsSeekableThroughConvert(SqlType targetType, SqlType sourceType) =>
        (targetType.IsNumericFamily && (sourceType.IsNumericFamily || sourceType.Category == SqlTypeCategory.Bit))
        || (targetType.IsDateTimeFamily && sourceType.IsDateTimeFamily
            && sourceType.Category != SqlTypeCategory.DateTimeOffset
            && targetType.Category is not SqlTypeCategory.Time
            && sourceType.Category != SqlTypeCategory.Time);

    internal static bool IsSameOutputType(SqlType target, SqlType child) =>
        target.Category == child.Category
        && !target.IsMax
        && !child.IsMax
        && SameFacets(target, child)
        && (target.Collation is not { } applied || string.Equals(applied.Name, child.Collation?.Name, StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<ConvertLayer> RemoveRedundantLayers(SqlType columnType, bool columnIsNotNull, IReadOnlyList<ConvertLayer> innermostFirst)
    {
        var kept = new List<ConvertLayer>();
        var childType = columnType;
        var childIsNotNull = columnIsNotNull;
        foreach (var layer in innermostFirst)
        {
            if (!layer.BlocksRemoval && !childIsNotNull && IsSameOutputType(layer.Target, childType))
            {
                continue;
            }

            kept.Add(layer);
            childType = layer.Target;
            childIsNotNull = false;
        }

        return kept;
    }

    internal static bool RemainingLayersKeepSeek(SqlType columnType, bool columnIsNotNull, IReadOnlyList<ConvertLayer> remaining) =>
        remaining.Count switch
        {
            0 => true,
            1 => CastKeepsSeek(
                remaining[0].Target,
                columnType,
                new CastSite(columnIsNotNull, remaining[0].HasStyle, remaining[0].ExplicitCollation, remaining[0].NonLiteralStyle)),
            _ => false,
        };

    internal static bool ChainKeepsSeek(SqlType columnType, bool columnIsNotNull, IReadOnlyList<ConvertLayer> innermostFirst) =>
        RemainingLayersKeepSeek(columnType, columnIsNotNull, RemoveRedundantLayers(columnType, columnIsNotNull, innermostFirst));

    internal static bool CastKeepsSeek(SqlType targetType, SqlType sourceType, CastSite site)
    {
        if (site.NonLiteralStyle)
        {
            return false;
        }

        if (!sourceType.IsStringFamily && !sourceType.IsBinaryFamily)
        {
            return !targetType.NeedsConversionFrom(sourceType) || IsSeekableThroughConvert(targetType, sourceType);
        }

        if (site.ExplicitCollation is { } collation && !string.Equals(collation, sourceType.Collation?.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (site is { ExplicitCollation: null, HasStyle: false } && IsSeekableRecollation(targetType, sourceType))
        {
            return true;
        }

        return IsSeekableStringWidening(targetType, sourceType)
            || (!site.ColumnIsNotNull && !site.HasStyle && IsSameOutputType(targetType, sourceType));
    }

    private static bool SameFacets(SqlType target, SqlType child) => target.Category switch
    {
        SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
            or SqlTypeCategory.Binary or SqlTypeCategory.VarBinary => target.Length == child.Length,
        SqlTypeCategory.Decimal => target.Precision == child.Precision && target.Scale == child.Scale,
        SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset => target.Scale == child.Scale,
        SqlTypeCategory.Float => target.Precision is not { } targetPrecision || child.Precision is not { } childPrecision || targetPrecision == childPrecision,
        _ => true,
    };

    private static bool IsSeekableStringWidening(SqlType targetType, SqlType sourceType) =>
        targetType is { Category: SqlTypeCategory.NVarChar or SqlTypeCategory.NChar, IsMax: false, Length: { } targetLength }
        && sourceType is { Category: SqlTypeCategory.VarChar or SqlTypeCategory.Char, IsMax: false, Length: { } sourceLength, Collation: { IsSqlFamily: false } }
        && targetLength >= sourceLength;

    private static bool IsSeekableRecollation(SqlType targetType, SqlType sourceType) =>
        sourceType is { Category: SqlTypeCategory.NVarChar or SqlTypeCategory.NChar, IsMax: false, Collation: { } columnCollation }
        && targetType.Collation is { } appliedCollation
        && targetType with { Collation = columnCollation } == sourceType
        && columnCollation.KeepsSeekWhenComparedUnder(appliedCollation);
}
