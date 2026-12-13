using SilentScan.Core.Common;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class ConvertSeekability
{
    internal readonly record struct CastSite(bool ColumnIsNotNull, bool HasStyle, string? ExplicitCollation, bool NonLiteralStyle = false)
    {
        public bool BlocksRemoval(int? compatibilityLevel) =>
            NonLiteralStyle
            || (HasStyle && OptimizerEnvironment.Compare(compatibilityLevel, ConversionModel.ExactDateTimeConversionCompatibilityLevel) != Knowledge.No);
    }

    internal readonly record struct ConvertLayer(SqlType Target, bool HasStyle, string? ExplicitCollation, bool NonLiteralStyle)
    {
        public bool BlocksRemoval(SqlType childType, int? compatibilityLevel) =>
            (ExplicitCollation is not null
                && !(childType.Collation is { } childCol && childCol.EqualsForType(new Collation(ExplicitCollation), childType.IsUnicodeString)))
            || NonLiteralStyle
            || (HasStyle && OptimizerEnvironment.Compare(compatibilityLevel, ConversionModel.ExactDateTimeConversionCompatibilityLevel) != Knowledge.No);
    }

    internal static bool IsSameOutputType(SqlType target, SqlType child) =>
        target.Category == child.Category
        && target.IsMax == child.IsMax
        && SameFacets(target, child)
        && (target.Collation is not { } applied
            || (child.Collation is { } childCol && applied.EqualsForType(childCol, target.IsUnicodeString && child.IsUnicodeString)));

    internal static IReadOnlyList<ConvertLayer> RemoveRedundantLayers(
        SqlType columnType, bool columnIsNotNull, IReadOnlyList<ConvertLayer> innermostFirst, int? compatibilityLevel = null)
    {
        var kept = new List<ConvertLayer>();
        var childType = columnType;
        var childIsNotNull = columnIsNotNull;
        foreach (var layer in innermostFirst)
        {
            if (!layer.BlocksRemoval(childType, compatibilityLevel)
                && (!childIsNotNull || layer.ExplicitCollation is not null)
                && IsSameOutputType(layer.Target, childType))
            {
                continue;
            }

            kept.Add(layer);
            childType = layer.Target is { IsStringFamily: true, Collation: null } && childType.IsStringFamily
                ? layer.Target with { Collation = childType.Collation }
                : layer.Target;
            childIsNotNull = childIsNotNull && layer.ExplicitCollation is not null;
        }

        return kept;
    }

    internal static bool RemainingLayersKeepSeek(
        SqlType columnType, bool columnIsNotNull, IReadOnlyList<ConvertLayer> remaining, SqlType? otherType = null, int? compatibilityLevel = null) =>
        remaining.Count switch
        {
            0 => true,
            1 => CastKeepsSeek(
                remaining[0].Target,
                columnType,
                new CastSite(columnIsNotNull, remaining[0].HasStyle, remaining[0].ExplicitCollation, remaining[0].NonLiteralStyle),
                otherType,
                compatibilityLevel),
            _ => false,
        };

    internal static bool ChainKeepsSeek(
        SqlType columnType, bool columnIsNotNull, IReadOnlyList<ConvertLayer> innermostFirst, SqlType? otherType = null, int? compatibilityLevel = null) =>
        RemainingLayersKeepSeek(columnType, columnIsNotNull, RemoveRedundantLayers(columnType, columnIsNotNull, innermostFirst, compatibilityLevel), otherType, compatibilityLevel);

    internal static bool CastKeepsSeek(SqlType targetType, SqlType sourceType, CastSite site, SqlType? otherType = null, int? compatibilityLevel = null)
    {
        if (site.NonLiteralStyle)
        {
            return false;
        }

        var resolvedTarget = site.ExplicitCollation is { } collation && targetType.IsStringFamily
            ? targetType with { Collation = new Collation(collation, CollationSource.ExplicitCollateClause) }
            : targetType;

        return ConversionModel.ExplicitCompare(sourceType, resolvedTarget, otherType, compatibilityLevel) is { KeepsSeek: true }
            || (site.ExplicitCollation is null && !site.ColumnIsNotNull && !site.BlocksRemoval(compatibilityLevel) && IsSameOutputType(targetType, sourceType));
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
}
