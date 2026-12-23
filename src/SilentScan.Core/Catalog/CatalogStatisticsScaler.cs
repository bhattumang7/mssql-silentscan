namespace SilentScan.Core.Catalog;

public static class CatalogStatisticsScaler
{
    public static DatabaseCatalog ScaleCatalog(DatabaseCatalog catalog, double scaleFactor, bool scaleDistinctValues = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ValidateScaleFactor(scaleFactor);

        return catalog.WithTransformedTables(table =>
            table.Kind == CatalogTableKind.Table
                ? ScaleTable(table, scaleFactor, scaleDistinctValues)
                : table);
    }

    public static CatalogTable ScaleTable(CatalogTable table, double scaleFactor, bool scaleDistinctValues = false)
    {
        ArgumentNullException.ThrowIfNull(table);
        ValidateScaleFactor(scaleFactor);

        var scaledIndexes = table.Indexes.Count == 0
            ? table.Indexes
            : table.Indexes.Select(index => index with
            {
                PageCount = ScaleNullableCount(index.PageCount, scaleFactor),
            }).ToList();

        var scaledStatistics = table.Statistics is not { Count: > 0 }
            ? table.Statistics
            : table.Statistics.Select(stat =>
            {
                var scaleStatDistinct = scaleDistinctValues || IsUniqueKeyStat(table, stat);
                return ScaleStatistics(stat, scaleFactor, scaleStatDistinct);
            }).ToList();

        return table with
        {
            RowCount = ScaleNullableCount(table.RowCount, scaleFactor),
            DataPageCount = ScaleNullableCount(table.DataPageCount, scaleFactor),
            Indexes = scaledIndexes,
            Statistics = scaledStatistics,
        };
    }

    private static bool IsUniqueKeyStat(CatalogTable table, CatalogStatisticsInfo stat) =>
        stat.FilterDefinition is null
        && stat.KeyColumns.Count > 0
        && table.Indexes.Any(idx =>
            idx.IsUnique
            && !idx.IsDisabled
            && !idx.IsFiltered
            && idx.KeyColumns.Count == 1
            && string.Equals(idx.KeyColumns[0], stat.KeyColumns[0], StringComparison.OrdinalIgnoreCase));

    private static CatalogStatisticsInfo ScaleStatistics(
        CatalogStatisticsInfo stat,
        double scaleFactor,
        bool scaleDistinctValues)
    {
        var scaledProperties = stat.Properties is null
            ? null
            : new CatalogStatisticsProperties(
                Rows: ScaleNullableCount(stat.Properties.Rows, scaleFactor),
                RowsSampled: ScaleNullableCount(stat.Properties.RowsSampled, scaleFactor),
                Steps: stat.Properties.Steps,
                UnfilteredRows: ScaleNullableCount(stat.Properties.UnfilteredRows, scaleFactor),
                ModificationCounter: ScaleNullableCount(stat.Properties.ModificationCounter, scaleFactor),
                LastUpdated: stat.Properties.LastUpdated);

        var scaledSteps = stat.HistogramStepsRaw is not { Count: > 0 }
            ? stat.HistogramStepsRaw
            : stat.HistogramStepsRaw.Select(step => ScaleHistogramStep(step, scaleFactor, scaleDistinctValues)).ToList();

        var scaledDensityVector = stat.DensityVectorRaw is not { Count: > 0 } || !scaleDistinctValues
            ? stat.DensityVectorRaw
            : stat.DensityVectorRaw.Select(entry => entry with
            {
                AllDensity = Math.Clamp(entry.AllDensity / scaleFactor, double.Epsilon, 1.0),
            }).ToList();

        return stat with
        {
            Properties = scaledProperties,
            HistogramStepsRaw = scaledSteps,
            DensityVectorRaw = scaledDensityVector,
        };
    }

    private static CatalogHistogramStep ScaleHistogramStep(
        CatalogHistogramStep step,
        double scaleFactor,
        bool scaleDistinctValues)
    {
        var scaledRangeRows = step.RangeRows * scaleFactor;
        var scaledEqualRows = step.EqualRows * scaleFactor;
        var scaledDistinct = scaleDistinctValues
            ? Math.Min(scaledRangeRows, step.DistinctRangeRows * scaleFactor)
            : step.DistinctRangeRows;
        double scaledAverage = 0.0;
        if (scaledDistinct > 0)
        {
            scaledAverage = scaledRangeRows / scaledDistinct;
        }
        else if (scaledRangeRows > 0)
        {
            scaledAverage = scaledRangeRows;
        }

        return step with
        {
            RangeRows = scaledRangeRows,
            EqualRows = scaledEqualRows,
            DistinctRangeRows = scaledDistinct,
            AverageRangeRows = scaledAverage,
        };
    }

    private static long? ScaleNullableCount(long? count, double scaleFactor)
    {
        if (count is not { } value)
        {
            return null;
        }

        if (value <= 0)
        {
            return 0;
        }

        return Math.Max(1L, (long)Math.Round(value * scaleFactor, MidpointRounding.AwayFromZero));
    }

    private static void ValidateScaleFactor(double scaleFactor)
    {
        if (!double.IsFinite(scaleFactor) || scaleFactor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scaleFactor), scaleFactor, "Scale factor must be a positive finite number.");
        }
    }
}
