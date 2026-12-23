using System.Globalization;
using SilentScan.Core.Catalog;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LegacyConvertedColumn
{
    private const int MaximumRoundedScale = 15;

    private enum InMemoryType
    {
        None,
        Real8,
        Numeric,
        AnsiText,
        UnicodeText,
        Bytes,
        Identifier,
        Variant,
    }

    public static bool KeepsHistogram(SqlType source, SqlType target)
    {
        var from = HistogramTypeOf(source.Category);
        var to = HistogramTypeOf(target.Category);
        return to switch
        {
            InMemoryType.None => false,
            InMemoryType.Real8 or InMemoryType.Numeric => from is InMemoryType.Real8 or InMemoryType.Numeric,
            InMemoryType.AnsiText or InMemoryType.UnicodeText => from == to && SameCollation(source, target),
            _ => from == to,
        };
    }

    public static bool IsSingleValued(CatalogStatisticsInfo statistic, out bool onlyNulls)
    {
        var candidates = 0;
        var nulls = 0;
        foreach (var step in statistic.HistogramSteps)
        {
            if (step.RangeHighKey is null)
            {
                if (step.EqualRows + step.RangeRows > 0.0)
                {
                    nulls = 1;
                }

                continue;
            }

            if (step.RangeRows > 0.0)
            {
                onlyNulls = false;
                return false;
            }

            if (step.EqualRows > 0.0)
            {
                candidates++;
            }
        }

        onlyNulls = candidates == 0 && nulls == 1;
        return candidates + nulls == 1;
    }

    public static CatalogStatisticsInfo Converted(CatalogStatisticsInfo statistic, SqlType source, SqlType target)
    {
        if (HistogramTypeOf(target.Category) != InMemoryType.Numeric || HistogramTypeOf(source.Category) != InMemoryType.Real8)
        {
            return statistic;
        }

        var scale = Math.Clamp(target.Scale ?? 0, 0, MaximumRoundedScale);
        var steps = new List<CatalogHistogramStep>(statistic.HistogramSteps.Count);
        object? minimum = null;
        object? previous = null;
        foreach (var step in statistic.HistogramSteps)
        {
            if (step.RangeHighKey is null || Rounded(step.RangeHighKey, scale) is not { } key)
            {
                steps.Add(step);
                continue;
            }

            if (previous is double last && key <= last)
            {
                var kept = steps[^1];
                if (minimum is double low && low >= last)
                {
                    steps[^1] = kept with { EqualRows = kept.EqualRows + step.RangeRows + step.EqualRows };
                    continue;
                }

                if (step.RangeRows > 0.0)
                {
                    var range = kept.RangeRows + step.RangeRows;
                    var average = ((step.RangeRows * step.AverageRangeRows) + (kept.RangeRows * kept.AverageRangeRows)) / range;
                    kept = kept with { RangeRows = range, AverageRangeRows = Math.Max(1.0, average) };
                }

                steps[^1] = kept with { EqualRows = kept.EqualRows + step.EqualRows };
                continue;
            }

            var written = step with { RangeHighKey = key, RangeHighKeyText = key.ToString(CultureInfo.InvariantCulture) };
            if (previous is null)
            {
                minimum = key;
                written = written with { RangeRows = 0.0, AverageRangeRows = 1.0, EqualRows = step.EqualRows + step.RangeRows };
            }

            previous = key;
            steps.Add(written);
        }

        return minimum is not null
            ? statistic with { HistogramStepsRaw = steps, UniqueColumnRebuild = false }
            : statistic;
    }

    private static double? Rounded(object key, int scale) =>
        key is byte or short or int or long or float or double or decimal
            ? Math.Round(Convert.ToDouble(key, CultureInfo.InvariantCulture), scale, MidpointRounding.AwayFromZero)
            : null;

    private static bool SameCollation(SqlType source, SqlType target) =>
        source.Collation is null || target.Collation is null || Equals(source.Collation, target.Collation);

    private static InMemoryType HistogramTypeOf(SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.Date or SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset
            or SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime or SqlTypeCategory.Real or SqlTypeCategory.Float
            or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney or SqlTypeCategory.Bit => InMemoryType.Real8,
        SqlTypeCategory.Decimal => InMemoryType.Numeric,
        SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.Text => InMemoryType.AnsiText,
        SqlTypeCategory.NChar or SqlTypeCategory.NVarChar or SqlTypeCategory.NText => InMemoryType.UnicodeText,
        SqlTypeCategory.Binary or SqlTypeCategory.VarBinary or SqlTypeCategory.Image or SqlTypeCategory.Timestamp
            or SqlTypeCategory.UserDefined => InMemoryType.Bytes,
        SqlTypeCategory.UniqueIdentifier => InMemoryType.Identifier,
        SqlTypeCategory.SqlVariant => InMemoryType.Variant,
        _ => InMemoryType.None,
    };
}
