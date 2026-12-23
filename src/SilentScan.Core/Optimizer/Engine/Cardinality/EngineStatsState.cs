using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

public sealed record ColRefStatInfo(
    ColRefId ColRef,
    CatalogTable? SourceTable,
    string? ColumnName,
    CatalogStatisticsInfo? LeadingStats,
    double DistinctCount,
    double NullFraction,
    double AvgLength,
    bool IsUnique,
    bool IsAscendingKey)
{
    internal WalkHistogram? AlignedHistogram { get; init; }

    internal ConstraintDomain? AlignedDomain { get; init; }

    internal double AlignedContextShare { get; init; } = 1.0;

    internal LegacyJoinedHistogram? LegacyJoined { get; init; }

    internal LegacyJoinedHistogram? LegacyPassed { get; init; }

    internal bool NullsFromOneOuterJoinOnly { get; init; }

    internal ContextStatistic? Context { get; init; }

    internal ConstraintDomain? OrderedRange { get; init; }
}

internal sealed record LegacyJoinedHistogram(LegacyHistogramWalk Histogram, double ColumnRows)
{
    private const double DensityEffectLimit = 0.9;

    public LegacyJoinedHistogram FilteredBy(double selectivity) =>
        selectivity > DensityEffectLimit ? this : this with { Histogram = Histogram.ReducedBy(selectivity, ColumnRows) };
}

internal sealed record UnionAllInputs(EngineStatsState Left, EngineStatsState Right, IReadOnlyList<UnionColumnMap> Mappings);

public sealed record MultiColDensity(
    EquatableList<ColRefId> Columns,
    double AllDensity,
    double AverageLength);

public sealed class EngineStatsState
{
    public EngineStatsState(
        double rowCount,
        double baseRowCount,
        IReadOnlyDictionary<ColRefId, ColRefStatInfo> columnStats,
        IReadOnlyList<MultiColDensity> multiColDensities,
        IReadOnlyList<CatalogStatisticsInfo> filteredStats,
        ConstraintProperty constraints)
    {
        RowCount = rowCount;
        BaseRowCount = baseRowCount;
        ColumnStats = columnStats;
        MultiColDensities = multiColDensities;
        FilteredStats = filteredStats;
        Constraints = constraints;
    }

    public double RowCount { get; }

    public bool IsFilteredLeaf { get; private init; }

    public bool HasFilterPredicate { get; private init; }

    public IReadOnlySet<ColRefId> NullExtendedColumns { get; private init; } = new HashSet<ColRefId>();

    public IReadOnlySet<ColRefId> KeyedNullExtendedColumns { get; private init; } = new HashSet<ColRefId>();

    public IReadOnlySet<ColRefId> ParameterBoundColumns { get; private init; } = new HashSet<ColRefId>();

    internal IReadOnlyDictionary<ColRefId, double> FilterColumnSelectivities { get; private init; } = new Dictionary<ColRefId, double>();

    internal IReadOnlyDictionary<ColRefId, double> ContextSelectivities { get; private init; } = new Dictionary<ColRefId, double>();

    public double BaseRowCount { get; }

    internal double? GuessRows { get; set; }

    internal double GuessCard => GuessRows ?? BaseRowCount;

    internal AggregateInput? AggregateInput { get; private init; }

    internal JoinShape? JoinShape { get; private init; }

    internal DensityGroup? LegacyDensities { get; private init; }

    internal UnionAllInputs? UnionInputs { get; init; }

    public IReadOnlyDictionary<ColRefId, ColRefStatInfo> ColumnStats { get; }

    public IReadOnlyList<MultiColDensity> MultiColDensities { get; }

    public IReadOnlyList<CatalogStatisticsInfo> FilteredStats { get; }

    public ConstraintProperty Constraints { get; }

    internal EngineStatsState WithColumns(IReadOnlyCollection<ColRefStatInfo> replaced)
    {
        if (replaced.Count == 0)
        {
            return this;
        }

        var columns = new Dictionary<ColRefId, ColRefStatInfo>(ColumnStats);
        foreach (var info in replaced)
        {
            columns[info.ColRef] = info;
        }

        return new EngineStatsState(RowCount, BaseRowCount, columns, MultiColDensities, FilteredStats, Constraints)
        {
            IsFilteredLeaf = IsFilteredLeaf,
            HasFilterPredicate = HasFilterPredicate,
            NullExtendedColumns = NullExtendedColumns,
            KeyedNullExtendedColumns = KeyedNullExtendedColumns,
            ParameterBoundColumns = ParameterBoundColumns,
            AggregateInput = AggregateInput,
            JoinShape = JoinShape,
            LegacyDensities = LegacyDensities,
            FilterColumnSelectivities = FilterColumnSelectivities,
            UnionInputs = UnionInputs,
        };
    }

    internal EngineStatsState WithFilterColumnSelectivities(IReadOnlyDictionary<ColRefId, double> selectivities) =>
        new(RowCount, BaseRowCount, ColumnStats, MultiColDensities, FilteredStats, Constraints)
        {
            IsFilteredLeaf = IsFilteredLeaf,
            HasFilterPredicate = HasFilterPredicate,
            NullExtendedColumns = NullExtendedColumns,
            KeyedNullExtendedColumns = KeyedNullExtendedColumns,
            ParameterBoundColumns = ParameterBoundColumns,
            AggregateInput = AggregateInput,
            JoinShape = JoinShape,
            FilterColumnSelectivities = selectivities,
        };

    internal double ContextSelectivity(ColRefId column) => ContextSelectivities.TryGetValue(column, out var selectivity) ? selectivity : 1.0;

    internal EngineStatsState WithContextSelectivities(IReadOnlyDictionary<ColRefId, double> selectivities) =>
        new(RowCount, BaseRowCount, ColumnStats, MultiColDensities, FilteredStats, Constraints)
        {
            IsFilteredLeaf = IsFilteredLeaf,
            HasFilterPredicate = HasFilterPredicate,
            NullExtendedColumns = NullExtendedColumns,
            KeyedNullExtendedColumns = KeyedNullExtendedColumns,
            ParameterBoundColumns = ParameterBoundColumns,
            AggregateInput = AggregateInput,
            JoinShape = JoinShape,
            LegacyDensities = LegacyDensities,
            FilterColumnSelectivities = FilterColumnSelectivities,
            ContextSelectivities = selectivities,
        };

    internal EngineStatsState? FilteredOuterJoin { get; init; }

    internal EngineStatsState WithFilteredOuterJoin(EngineStatsState joined) =>
        new(RowCount, BaseRowCount, ColumnStats, MultiColDensities, FilteredStats, Constraints)
        {
            IsFilteredLeaf = IsFilteredLeaf,
            HasFilterPredicate = HasFilterPredicate,
            NullExtendedColumns = NullExtendedColumns,
            KeyedNullExtendedColumns = KeyedNullExtendedColumns,
            ParameterBoundColumns = ParameterBoundColumns,
            AggregateInput = AggregateInput,
            JoinShape = JoinShape,
            LegacyDensities = LegacyDensities,
            FilterColumnSelectivities = FilterColumnSelectivities,
            ContextSelectivities = ContextSelectivities,
            UnionInputs = UnionInputs,
            FilteredOuterJoin = joined,
        };

    internal EngineStatsState WithConstantColumns(ColRefSet columns) =>
        columns.IsEmpty
            ? this
            : new EngineStatsState(RowCount, BaseRowCount, ColumnStats, MultiColDensities, FilteredStats, Constraints.AndConstantColumns(columns))
            {
                IsFilteredLeaf = IsFilteredLeaf,
                HasFilterPredicate = HasFilterPredicate,
                NullExtendedColumns = NullExtendedColumns,
                KeyedNullExtendedColumns = KeyedNullExtendedColumns,
                ParameterBoundColumns = ParameterBoundColumns,
                AggregateInput = AggregateInput,
                JoinShape = JoinShape,
                LegacyDensities = LegacyDensities,
                FilterColumnSelectivities = FilterColumnSelectivities,
                ContextSelectivities = ContextSelectivities,
                UnionInputs = UnionInputs,
                FilteredOuterJoin = FilteredOuterJoin,
            };

    internal EngineStatsState WithColumnDomains(IReadOnlyList<(ColRefId Column, ConstraintDomain Domain)> domains) =>
        domains.Count == 0
            ? this
            : new EngineStatsState(
                RowCount,
                BaseRowCount,
                ColumnStats,
                MultiColDensities,
                FilteredStats,
                domains.Aggregate(Constraints, static (constraints, entry) => constraints.Constrain(entry.Column, entry.Domain)))
            {
                IsFilteredLeaf = IsFilteredLeaf,
                HasFilterPredicate = HasFilterPredicate,
                NullExtendedColumns = NullExtendedColumns,
                KeyedNullExtendedColumns = KeyedNullExtendedColumns,
                ParameterBoundColumns = ParameterBoundColumns,
                AggregateInput = AggregateInput,
                JoinShape = JoinShape,
                LegacyDensities = LegacyDensities,
                FilterColumnSelectivities = FilterColumnSelectivities,
                ContextSelectivities = ContextSelectivities,
                UnionInputs = UnionInputs,
                FilteredOuterJoin = FilteredOuterJoin,
            };

    internal EngineStatsState WithJoinShape(JoinShape? shape) =>
        new(RowCount, BaseRowCount, ColumnStats, MultiColDensities, FilteredStats, Constraints)
        {
            IsFilteredLeaf = IsFilteredLeaf,
            HasFilterPredicate = HasFilterPredicate,
            NullExtendedColumns = NullExtendedColumns,
            KeyedNullExtendedColumns = KeyedNullExtendedColumns,
            ParameterBoundColumns = ParameterBoundColumns,
            AggregateInput = AggregateInput,
            JoinShape = shape,
            LegacyDensities = LegacyDensities,
            FilterColumnSelectivities = FilterColumnSelectivities,
        };

    internal EngineStatsState WithAggregateInput(AggregateInput input) =>
        new(RowCount, BaseRowCount, ColumnStats, MultiColDensities, FilteredStats, Constraints)
        {
            IsFilteredLeaf = IsFilteredLeaf,
            HasFilterPredicate = HasFilterPredicate,
            NullExtendedColumns = NullExtendedColumns,
            KeyedNullExtendedColumns = KeyedNullExtendedColumns,
            ParameterBoundColumns = ParameterBoundColumns,
            AggregateInput = input,
            JoinShape = JoinShape,
        };

    internal EngineStatsState WithLegacyDensities(DensityGroup? densities) =>
        densities is null
            ? this
            : new EngineStatsState(RowCount, BaseRowCount, ColumnStats, MultiColDensities, FilteredStats, Constraints)
            {
                IsFilteredLeaf = IsFilteredLeaf,
                HasFilterPredicate = HasFilterPredicate,
                NullExtendedColumns = NullExtendedColumns,
                KeyedNullExtendedColumns = KeyedNullExtendedColumns,
                ParameterBoundColumns = ParameterBoundColumns,
                AggregateInput = AggregateInput,
                JoinShape = JoinShape,
                FilterColumnSelectivities = FilterColumnSelectivities,
                ContextSelectivities = ContextSelectivities,
                LegacyDensities = densities,
                UnionInputs = UnionInputs,
            };

    internal EngineStatsState ScopedToHistogram(ColRefId column, CatalogStatisticsInfo statistic)
    {
        var rows = Math.Max(1.0, statistic.Properties?.Rows ?? BaseRowCount);
        var info = ColumnStats[column] with
        {
            LeadingStats = statistic,
            NullFraction = HistogramEvaluator.NullProbability(statistic, rows),
            IsUnique = false,
            AlignedHistogram = null,
            AlignedDomain = null,
            AlignedContextShare = 1.0,
            LegacyJoined = null, LegacyPassed = null,
            Context = null,
        };
        return new EngineStatsState(rows, rows, new Dictionary<ColRefId, ColRefStatInfo> { [column] = info }, [], [], ConstraintProperty.Empty);
    }

    public static EngineStatsState Empty(double rowCount = 0.0) =>
        new(rowCount, Math.Max(1.0, rowCount), new Dictionary<ColRefId, ColRefStatInfo>(), [], [], ConstraintProperty.Empty);

    public static EngineStatsState FromTable(
        CatalogTable table,
        IReadOnlyList<ColumnBinding> bindings,
        ColRefTable colRefs,
        DatabaseCatalog? catalog,
        CardinalityModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(options);

        var rowCount = GroupByAndTopCardinalityEstimator.EstimateTableSource(table, null, options);
        var baseRowCount = Math.Max(1.0, table.RowCount is > 0 ? table.RowCount.Value : rowCount);
        var colStats = new Dictionary<ColRefId, ColRefStatInfo>(bindings.Count);
        var colMap = new Dictionary<string, ColRefId>(StringComparer.OrdinalIgnoreCase);

        foreach (var b in bindings)
        {
            colMap[b.ColumnName] = b.ColRef;
            var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, b.ColumnName);
            var distinctCount = EstimateColumnDistinctCount(table, b.ColumnName, stat, baseRowCount);
            var colSchema = table.Columns.FirstOrDefault(c => string.Equals(c.Name, b.ColumnName, StringComparison.OrdinalIgnoreCase));
            var nullFraction = colSchema is { IsNullable: false } || stat is null || stat.HistogramSteps.Count == 0 || baseRowCount <= 0.0
                ? 0.0
                : HistogramEvaluator.NullProbability(stat, baseRowCount);
            var avgLength = stat?.DensityVector is { Count: > 0 } ? stat.DensityVector[0].AverageLength : 8.0;
            var isUnique = table.Indexes.Any(idx =>
                idx.IsUnique && !idx.IsFiltered && !idx.IsDisabled
                && idx.KeyColumns.Count == 1
                && string.Equals(idx.KeyColumns[0], b.ColumnName, StringComparison.OrdinalIgnoreCase));
            var isAsc = stat?.Properties?.ModificationCounter is > 0;

            colStats[b.ColRef] = new ColRefStatInfo(
                b.ColRef,
                table,
                b.ColumnName,
                WalkHistogram.ForUniqueColumn(table, b.ColumnName, stat, baseRowCount, options),
                distinctCount,
                nullFraction,
                avgLength,
                isUnique,
                isAsc);
        }

        var multiDensities = new List<MultiColDensity>();
        var filteredStats = new List<CatalogStatisticsInfo>();

        foreach (var stat in table.EffectiveStatistics)
        {
            if (!string.IsNullOrWhiteSpace(stat.FilterDefinition))
            {
                filteredStats.Add(stat);
                continue;
            }

            foreach (var dv in stat.DensityVector)
            {
                if (dv.Columns.Count < 2 || dv.AllDensity <= 0.0)
                {
                    continue;
                }

                var colRefsList = new List<ColRefId>(dv.Columns.Count);
                var allBound = true;
                foreach (var cName in dv.Columns)
                {
                    if (colMap.TryGetValue(cName, out var cid))
                    {
                        colRefsList.Add(cid);
                    }
                    else
                    {
                        allBound = false;
                        break;
                    }
                }

                if (allBound)
                {
                    multiDensities.Add(new MultiColDensity(EquatableList.From(colRefsList), dv.AllDensity, dv.AverageLength));
                }
            }
        }

        var constraints = catalog is not null
            ? ConstraintProperty.ExtractFromTableConstraints(catalog, table, bindings, colRefs)
            : ConstraintProperty.Empty;

        return new EngineStatsState(rowCount, baseRowCount, colStats, multiDensities, filteredStats, constraints) { IsFilteredLeaf = true };
    }

    public EngineStatsState ScaleRowsForFilter(
        double newRowCount,
        ConstraintProperty? additionalConstraints,
        ColRefSet predicateColumns,
        CardinalityModelOptions options,
        IReadOnlySet<ColRefId>? parameterBound = null)
    {
        var scaled = ScaleRows(newRowCount, additionalConstraints, byFilter: true, parameterBound: parameterBound);
        if (options.Estimator == CardinalityEstimator.Legacy && newRowCount > 0.0 && RowCount > 0.0)
        {
            return scaled.WithColumns(ColumnStats.Values
                .Where(info => (info.LegacyJoined ?? info.LegacyPassed) is not null && !predicateColumns.Contains(info.ColRef))
                .Select(info => scaled.ColumnStats[info.ColRef] with
                {
                    LegacyJoined = info.LegacyJoined?.FilteredBy(newRowCount / RowCount),
                    LegacyPassed = info.LegacyPassed?.FilteredBy(newRowCount / RowCount),
                })
                .ToList());
        }

        if (options.Estimator != CardinalityEstimator.New || newRowCount <= 0.0 || RowCount <= 0.0 || newRowCount >= RowCount)
        {
            return scaled;
        }

        var selectivity = newRowCount / RowCount;
        var refined = new Dictionary<ColRefId, ColRefStatInfo>(scaled.ColumnStats.Count);
        foreach (var (colId, info) in scaled.ColumnStats)
        {
            if (!predicateColumns.Contains(colId)
                && info.LeadingStats is { } stat
                && HistogramDistinctSampler.TryDistinctAtSelectivity(stat, RowCount, selectivity, out var distinct))
            {
                refined[colId] = info with { DistinctCount = Math.Clamp(distinct, Math.Min(1.0, newRowCount), newRowCount) };
            }
            else
            {
                refined[colId] = info;
            }
        }

        return new EngineStatsState(
            scaled.RowCount,
            scaled.BaseRowCount,
            refined,
            scaled.MultiColDensities,
            scaled.FilteredStats,
            scaled.Constraints)
        {
            IsFilteredLeaf = scaled.IsFilteredLeaf,
            HasFilterPredicate = scaled.HasFilterPredicate,
            NullExtendedColumns = scaled.NullExtendedColumns,
            KeyedNullExtendedColumns = scaled.KeyedNullExtendedColumns,
            ParameterBoundColumns = scaled.ParameterBoundColumns,
            JoinShape = scaled.JoinShape,
        };
    }

    public EngineStatsState ScaleRows(double newRowCount, ConstraintProperty? additionalConstraints = null, bool byFilter = false, IReadOnlySet<ColRefId>? parameterBound = null)
    {
        var safeNewRows = Math.Max(0.0, newRowCount);
        var scaledCols = new Dictionary<ColRefId, ColRefStatInfo>(ColumnStats.Count);

        foreach (var (colId, info) in ColumnStats)
        {
            var scaledDistinct = ScaleDistinctCount(info.DistinctCount, safeNewRows, RowCount);
            scaledCols[colId] = info with { DistinctCount = scaledDistinct, LegacyJoined = null, LegacyPassed = null };
        }

        var nextConstraints = additionalConstraints is not null
            ? Constraints.Intersect(additionalConstraints)
            : Constraints;

        return new EngineStatsState(
            safeNewRows,
            BaseRowCount,
            scaledCols,
            MultiColDensities,
            FilteredStats,
            nextConstraints)
        {
            IsFilteredLeaf = byFilter && IsFilteredLeaf,
            HasFilterPredicate = byFilter || HasFilterPredicate,
            NullExtendedColumns = NullExtendedColumns,
            KeyedNullExtendedColumns = KeyedNullExtendedColumns,
            ParameterBoundColumns = parameterBound is { Count: > 0 } ? new HashSet<ColRefId>(ParameterBoundColumns.Concat(parameterBound)) : ParameterBoundColumns,
            JoinShape = JoinShape,
            LegacyDensities = !byFilter && additionalConstraints is null && safeNewRows == RowCount ? LegacyDensities : null,
        };
    }

    public EngineStatsState CombineForJoin(
        EngineStatsState right,
        double joinRowCount,
        JoinKind kind,
        double leftNullExtendedFraction = 0.0,
        double rightNullExtendedFraction = 0.0,
        ColRefSet leftOutputCols = default,
        ColRefSet rightOutputCols = default)
    {
        ArgumentNullException.ThrowIfNull(right);

        var safeJoinRows = Math.Max(0.0, joinRowCount);
        var mergedCols = new Dictionary<ColRefId, ColRefStatInfo>(ColumnStats.Count + right.ColumnStats.Count);
        var nullExtended = new HashSet<ColRefId>(NullExtendedColumns);
        nullExtended.UnionWith(right.NullExtendedColumns);
        var keyedNullExtended = new HashSet<ColRefId>(KeyedNullExtendedColumns);
        keyedNullExtended.UnionWith(right.KeyedNullExtendedColumns);
        var parameterBound = new HashSet<ColRefId>(ParameterBoundColumns);
        parameterBound.UnionWith(right.ParameterBoundColumns);

        if (kind is JoinKind.RightOuter or JoinKind.FullOuter && leftNullExtendedFraction > 0.0)
        {
            nullExtended.UnionWith(leftOutputCols.ToList());
        }

        if (kind is JoinKind.LeftOuter or JoinKind.FullOuter && rightNullExtendedFraction > 0.0)
        {
            nullExtended.UnionWith(rightOutputCols.ToList());
        }

        if (kind is not (JoinKind.RightSemi or JoinKind.RightAntiSemi))
        {
            var adjustLeftNull = kind is JoinKind.RightOuter or JoinKind.FullOuter && leftNullExtendedFraction > 0.0;
            foreach (var (colId, info) in ColumnStats)
            {
                if (adjustLeftNull)
                {
                    nullExtended.Add(colId);
                }

                var nextNull = adjustLeftNull
                    ? Math.Clamp(CardUtilSql12.ProbOr(info.NullFraction, leftNullExtendedFraction), 0.0, 1.0)
                    : info.NullFraction;
                mergedCols[colId] = info with
                {
                    DistinctCount = ScaleDistinctCount(info.DistinctCount, safeJoinRows, RowCount),
                    NullFraction = nextNull,
                    NullsFromOneOuterJoinOnly = adjustLeftNull && kind == JoinKind.RightOuter && !NullExtendedColumns.Contains(colId) && IsDeclaredNotNull(info),
                    LegacyJoined = null, LegacyPassed = null,
                    Context = null,
                };
            }
        }

        if (kind is not (JoinKind.LeftSemi or JoinKind.LeftAntiSemi))
        {
            var adjustRightNull = kind is JoinKind.LeftOuter or JoinKind.FullOuter && rightNullExtendedFraction > 0.0;
            foreach (var (colId, info) in right.ColumnStats)
            {
                if (adjustRightNull)
                {
                    nullExtended.Add(colId);
                }

                var nextNull = adjustRightNull
                    ? Math.Clamp(CardUtilSql12.ProbOr(info.NullFraction, rightNullExtendedFraction), 0.0, 1.0)
                    : info.NullFraction;
                mergedCols[colId] = info with
                {
                    DistinctCount = ScaleDistinctCount(info.DistinctCount, safeJoinRows, right.RowCount),
                    NullFraction = nextNull,
                    NullsFromOneOuterJoinOnly = adjustRightNull && kind == JoinKind.LeftOuter && !right.NullExtendedColumns.Contains(colId) && IsDeclaredNotNull(info),
                    LegacyJoined = null, LegacyPassed = null,
                    Context = null,
                };
            }
        }

        var mergedDensities = new List<MultiColDensity>(MultiColDensities.Count + right.MultiColDensities.Count);
        if (kind is not (JoinKind.RightSemi or JoinKind.RightAntiSemi))
        {
            mergedDensities.AddRange(MultiColDensities);
        }

        if (kind is not (JoinKind.LeftSemi or JoinKind.LeftAntiSemi))
        {
            mergedDensities.AddRange(right.MultiColDensities);
        }

        var mergedFiltered = kind switch
        {
            JoinKind.LeftSemi or JoinKind.LeftAntiSemi => FilteredStats,
            JoinKind.RightSemi or JoinKind.RightAntiSemi => right.FilteredStats,
            _ => [.. FilteredStats, .. right.FilteredStats],
        };

        var mergedConstraints = kind switch
        {
            JoinKind.Inner => Constraints.Intersect(right.Constraints),
            JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi => Constraints,
            JoinKind.RightOuter or JoinKind.RightSemi or JoinKind.RightAntiSemi => right.Constraints,
            _ => ConstraintProperty.Empty,
        };

        return new EngineStatsState(
            safeJoinRows,
            Math.Max(BaseRowCount, right.BaseRowCount),
            mergedCols,
            mergedDensities,
            mergedFiltered,
            mergedConstraints)
        {
            NullExtendedColumns = nullExtended,
            KeyedNullExtendedColumns = keyedNullExtended,
            ParameterBoundColumns = parameterBound,
        };
    }

    private static bool IsDeclaredNotNull(ColRefStatInfo info) =>
        info.SourceTable?.Columns.FirstOrDefault(c => string.Equals(c.Name, info.ColumnName, StringComparison.OrdinalIgnoreCase)) is { IsNullable: false };

    public bool TryFindMultiColDensity(IReadOnlyList<ColRefId> cols, out double allDensity)
    {
        if (cols.Count == 0)
        {
            allDensity = 0.0;
            return false;
        }

        var targetSet = ColRefSet.From(cols);
        MultiColDensity? best = null;
        foreach (var dv in MultiColDensities)
        {
            if (dv.Columns.Count == cols.Count && ColRefSet.From(dv.Columns).Equals(targetSet)
                && (best is null || dv.AllDensity < best.AllDensity))
            {
                best = dv;
            }
        }

        if (best is not null)
        {
            allDensity = best.AllDensity;
            return true;
        }

        allDensity = 0.0;
        return false;
    }

    public (IReadOnlyList<MultiColDensity> Matched, IReadOnlyList<ColRefId> Remaining) PartitionMultiColDensities(IReadOnlyList<ColRefId> cols)
    {
        if (cols.Count == 0)
        {
            return ([], []);
        }

        var distinctCols = cols.Distinct().ToList();
        if (TryFindMultiColDensity(distinctCols, out var exactDensity))
        {
            return ([new MultiColDensity(EquatableList.From(distinctCols), exactDensity, 0.0)], []);
        }

        var remaining = new HashSet<ColRefId>(distinctCols);
        var matched = new List<MultiColDensity>();
        foreach (var dv in MultiColDensities
            .Where(d => d.Columns.Count >= 2 && d.AllDensity > 0.0)
            .OrderByDescending(d => d.Columns.Count)
            .ThenBy(d => d.AllDensity))
        {
            if (dv.Columns.All(remaining.Contains))
            {
                matched.Add(dv);
                foreach (var c in dv.Columns)
                {
                    remaining.Remove(c);
                }
            }
        }

        var remainingList = distinctCols.Where(remaining.Contains).ToList();
        return (matched, remainingList);
    }

    public static double ScaleDistinctCount(double baseDistinct, double targetRows, double baseRows = 0.0, CardinalityModelOptions? options = null)
    {
        if (targetRows <= 0.0)
        {
            return 0.0;
        }

        if (baseRows > 0.0)
        {
            return GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(
                baseRows,
                Math.Max(1.0, baseDistinct),
                targetRows,
                options?.Estimator ?? CardinalityEstimator.New);
        }

        var d = Math.Max(1.0, baseDistinct);
        if (targetRows >= d * 20.0)
        {
            return d;
        }

        var pZero = Math.Pow(1.0 - (1.0 / d), targetRows);
        var scaled = d * (1.0 - pZero);
        return Math.Clamp(scaled, 1.0, targetRows);
    }

    private static double EstimateColumnDistinctCount(
        CatalogTable table,
        string columnName,
        CatalogStatisticsInfo? stat,
        double baseRows)
    {
        if (table.Indexes.Any(i => i.IsUnique && !i.IsFiltered && !i.IsDisabled && i.KeyColumns.Count == 1
                && string.Equals(i.KeyColumns[0], columnName, StringComparison.OrdinalIgnoreCase)))
        {
            return Math.Max(1.0, baseRows);
        }

        if (stat is not null)
        {
            var leadingDensity = stat.DensityVector.FirstOrDefault(d =>
                d.Columns.Count == 1 && string.Equals(d.Columns[0], columnName, StringComparison.OrdinalIgnoreCase));
            if (leadingDensity is { AllDensity: > 0.0 })
            {
                return Math.Clamp(1.0 / leadingDensity.AllDensity, 1.0, Math.Max(1.0, baseRows));
            }

            if (stat.HistogramSteps.Count > 0)
            {
                var distinct = stat.HistogramSteps.Sum(s => s.DistinctRangeRows + (s.EqualRows > 0 ? 1.0 : 0.0));
                if (distinct > 0.0)
                {
                    return Math.Clamp(distinct, 1.0, Math.Max(1.0, baseRows));
                }
            }
        }

        return Math.Clamp(Math.Sqrt(Math.Max(1.0, baseRows)), 1.0, Math.Max(1.0, baseRows));
    }
}
