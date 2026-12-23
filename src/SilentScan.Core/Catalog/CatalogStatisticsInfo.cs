namespace SilentScan.Core.Catalog;

public sealed record CatalogStatisticsProperties(
    long? Rows,
    long? RowsSampled,
    int? Steps,
    long? UnfilteredRows,
    long? ModificationCounter,
    DateTime? LastUpdated = null);

public sealed record CatalogHistogramStep(
    object? RangeHighKey,
    string? RangeHighKeyText,
    double RangeRows,
    double EqualRows,
    double DistinctRangeRows,
    double AverageRangeRows);

public sealed record CatalogDensityVectorEntry(
    IReadOnlyList<string> Columns,
    double AllDensity,
    double AverageLength);

public sealed record CatalogStatisticsInfo(
    string Name,
    bool NoRecompute,
    bool IsAutoCreated,
    IReadOnlyList<string>? KeyColumnsRaw = null,
    string? FilterDefinition = null,
    CatalogStatisticsProperties? Properties = null,
    IReadOnlyList<CatalogHistogramStep>? HistogramStepsRaw = null,
    IReadOnlyList<CatalogDensityVectorEntry>? DensityVectorRaw = null,
    byte[]? StatsStreamRaw = null,
    bool UniqueColumnRebuild = false)
{
    public IReadOnlyList<string> KeyColumns => KeyColumnsRaw ?? [];

    public IReadOnlyList<CatalogHistogramStep> HistogramSteps => HistogramStepsRaw ?? [];

    public IReadOnlyList<CatalogDensityVectorEntry> DensityVector => DensityVectorRaw ?? [];
}
