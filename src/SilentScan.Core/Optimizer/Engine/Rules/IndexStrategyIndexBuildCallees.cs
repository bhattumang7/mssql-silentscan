using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyFilterMatch(bool Matched, bool StopsStrategy)
{
    public bool UnmatchedIndexWarning { get; init; }
}

public sealed record IndexStrategyDisjunctSeek(int KeyPosition, uint ColumnsAdded);

public sealed record IndexStrategyInequalityResult(IndexStrategyInequalitySeeks Seeks, bool ReferencesSeekSpecification);

public sealed record IndexStrategyCardinalityEstimate(double Cardinality, double TableRows);

public sealed record IndexStrategyRatioRequest(int Position, ColRefId? FirstColumn, ColRefId CompareOperand);

public sealed record IndexStrategyPartitionsUsed(int First, int Second, double Fraction);

public sealed record IndexStrategyCalleeSources(
    EngineGroup TableGroup,
    ColRefTable ColRefs,
    CardinalityModelOptions CeOptions,
    IReadOnlyList<ColumnBinding> ColumnBindings)
{
    public required IReadOnlyDictionary<int, CatalogIndex> IndexesByPosition { get; init; }

    public required IReadOnlyList<IndexStrategyConjunct> Conjuncts { get; init; }

    public required IReadOnlyList<ColRefSortKey> RequiredOrder { get; init; }

    public required double SelectRows { get; init; }

    public int CompatibilityLevel { get; init; }

    public IndexStrategySetOptions? SetOptions { get; init; }

    public ColRefSet? OutputColumns { get; init; }
}

public sealed record IndexStrategyIndexBuildCallees
{
    private const byte TableColumnClass = 0x23;
    private const int LogicalOperator = 0x59;
    private const int AndKind = 0;
    private const int ConversionOperator = 0x60;
    private const int ColumnReferenceOperator = 0x63;

    public IndexStrategySetOptions? SetOptions { get; init; }

    public required Func<int, IndexStrategyFilteredIndexFacts> FilteredIndex { get; init; }

    public required Func<int, ColRefSet, bool> StorageAcceptsSeek { get; init; }

    public required Func<int, byte> ColumnReferenceClass { get; init; }

    public required IndexStrategyConvertedColumns ConvertedColumns { get; init; }

    public required IndexStrategyIntervalFacts Intervals { get; init; }

    public required Func<IndexStrategyRatioRequest, double?> PagesTouchedRatio { get; init; }

    public required IndexStrategySortFacts Sort { get; init; }

    public required IndexStrategyCardinalityFacts Cardinality { get; init; }

    public required IndexStrategyPartitionFacts Partitions { get; init; }

    public static IndexStrategyIndexBuildCallees From(IndexStrategyCalleeSources sources)
    {
        ArgumentNullException.ThrowIfNull(sources);

        return new IndexStrategyIndexBuildCallees
        {
            SetOptions = sources.SetOptions,
            FilteredIndex = position => FilteredFacts(sources, position),
            StorageAcceptsSeek = static (_, _) => true,
            ColumnReferenceClass = static _ => TableColumnClass,
            ConvertedColumns = new IndexStrategyConvertedColumns(
                ImplicitConvertOfTableColumn,
                operand => SafeConvertOfTableColumn(operand, sources.CompatibilityLevel)),
            Intervals = new IndexStrategyIntervalFacts
            {
                Probe = request => ProbeIntervals(sources, request),
                Extracts = static _ => throw new NotSupportedException("Intervals: interval extraction"),
                SortsAfterPrevious = static (_, _) => throw new NotSupportedException("Intervals: interval ordering"),
            },
            PagesTouchedRatio = static _ => throw new NotSupportedException("PagesTouchedRatio: the outer input statistics"),
            Sort = new IndexStrategySortFacts
            {
                OrderPreservingPremap = new Dictionary<int, int>(),
                MatchRequiredOrder = (position, constants) => MatchRequiredOrder(sources, position, constants),
                SupportsReverseScan = position =>
                    sources.IndexesByPosition.TryGetValue(position, out var index) && !index.IsColumnstore,
            },
            Cardinality = new IndexStrategyCardinalityFacts
            {
                FullCardinality = sources.SelectRows,
                DeterminingColumns = null,
                Derive = request => Derive(sources, request),
                Join = null,
            },
            Partitions = new IndexStrategyPartitionFacts
            {
                SimplePartitionCount = static _ => throw new NotSupportedException("Partitions: simple partition count"),
                EvaluatedPartitionCount = static _ => throw new NotSupportedException("Partitions: evaluated partition count"),
                HasOuterInput = false,
                PartitionFunctionArgument = static _ => throw new NotSupportedException("Partitions: function argument"),
                OuterValueRange = static _ => throw new NotSupportedException("Partitions: outer value range"),
                CoveredByOuterReference = static (_, _) => throw new NotSupportedException("Partitions: outer references"),
            },
        };
    }

    public static ColRefId? ImplicitConvertOfTableColumn(IndexStrategyOperand operand)
    {
        ArgumentNullException.ThrowIfNull(operand);

        return operand is
        {
            OperatorId: ConversionOperator,
            Implicit: true,
            Source: { OperatorId: ColumnReferenceOperator, Column: { OwnedByTable: true } column },
        }
            ? column.Column
            : null;
    }

    public static ColRefId? SafeConvertOfTableColumn(IndexStrategyOperand operand, int compatibilityLevel)
    {
        ArgumentNullException.ThrowIfNull(operand);

        if (operand is not
            {
                OperatorId: ConversionOperator,
                Type: { } target,
                Source: { OperatorId: ColumnReferenceOperator, Type: { } source, Column: { OwnedByTable: true } column },
            }
            || ConversionType.From(source, unknownLengthIsEmpty: true) is not { } from
            || ConversionType.From(target, unknownLengthIsEmpty: true) is not { } to)
        {
            return null;
        }

        int? level = compatibilityLevel == 0 ? null : compatibilityLevel;
        return ConversionModel.IsSafeConvert(from, to, level) ? column.Column : null;
    }

    public static double DerivedRows(IndexStrategyCalleeSources sources, IEnumerable<int> conjuncts)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(conjuncts);

        var predicates = conjuncts
            .Order()
            .Select(position => sources.Conjuncts[position].Source
                ?? throw new NotSupportedException("Derive: a conjunct without its scalar expression"))
            .ToList();
        return EstimatedRows(sources, predicates);
    }

    private static double EstimatedRows(IndexStrategyCalleeSources sources, List<ScalarOp> predicates)
    {
        var stats = sources.TableGroup.Stats;
        return predicates.Count == 0
            ? stats.RowCount
            : SingleTableCeCalculator.EstimateSelect(
                stats,
                Conjunction(predicates),
                sources.ColRefs,
                sources.CeOptions,
                sources.TableGroup.Properties.EquivalenceClasses).EstimatedRows;
    }

    private static IndexStrategyDerivation Derive(IndexStrategyCalleeSources sources, IndexStrategyDerivationRequest request)
    {
        var rows = request.AppliesIndexFilter
            ? FilteredDerivedRows(sources, request.Position, request.Conjuncts)
            : DerivedRows(sources, request.Conjuncts);
        return new IndexStrategyDerivation(rows, rows);
    }

    private static double FilteredDerivedRows(IndexStrategyCalleeSources sources, int position, IReadOnlySet<int> conjuncts)
    {
        var (bound, filter) = IndexFilter(sources, position);
        var kept = conjuncts
            .Order()
            .Select(conjunct => sources.Conjuncts[conjunct].Source
                ?? throw new NotSupportedException("Derive: a conjunct without its scalar expression"))
            .Where(predicate => !Implied(sources, filter, predicate))
            .ToList();
        if (kept.Count == 0 || !QueryConstraint(sources, kept).Implies(filter))
        {
            kept.Add(bound);
        }

        return EstimatedRows(sources, kept);
    }

    private static (ScalarOp Bound, ConstraintProperty Constraint) IndexFilter(IndexStrategyCalleeSources sources, int position)
    {
        var definition = sources.IndexesByPosition[position].FilterDefinition;
        var bound = ConstraintProperty.BindFilterDefinition(definition, sources.ColumnBindings, sources.ColRefs)
            ?? throw new NotSupportedException("FilteredIndex: the filter definition cannot be bound");
        return (bound, ConstraintProperty.ExtractFromFilterDefinition(definition, sources.ColumnBindings, sources.ColRefs));
    }

    private static ConstraintProperty QueryConstraint(IndexStrategyCalleeSources sources, IReadOnlyList<ScalarOp> predicates) =>
        ConstraintProperty.ExtractWithResidual(
            Conjunction(predicates),
            ColRefSet.From(sources.ColumnBindings.Select(static binding => binding.ColRef)),
            null,
            sources.ColRefs,
            out _);

    private static bool Implied(IndexStrategyCalleeSources sources, ConstraintProperty filter, ScalarOp predicate)
    {
        var constraint = ConstraintProperty.ExtractWithResidual(
            predicate,
            ColRefSet.From(sources.ColumnBindings.Select(static binding => binding.ColRef)),
            null,
            sources.ColRefs,
            out var residual);
        return residual.Count == 0 && constraint.Domains.Count > 0 && filter.Implies(constraint);
    }

    private static IndexStrategyFilteredIndexFacts FilteredFacts(IndexStrategyCalleeSources sources, int position)
    {
        var definition = sources.IndexesByPosition[position].FilterDefinition;
        var filter = ConstraintProperty.ExtractFromFilterDefinition(definition, sources.ColumnBindings, sources.ColRefs, out var hasResidual);
        if (!hasResidual && filter.Domains.Count == 0)
        {
            throw new NotSupportedException("FilteredIndex: the filter predicate has no modelled value domain");
        }

        var predicates = sources.Conjuncts
            .Select(static conjunct => conjunct.Source
                ?? throw new NotSupportedException("FilteredIndex: a conjunct without its scalar expression"))
            .ToList();
        return new IndexStrategyFilteredIndexFacts
        {
            FilterColumns = ColRefSet.From(filter.Domains.Keys),
            ConsumedColumns = ConsumedColumns(sources, filter, predicates),
            FilterLeavesResidualPredicate = hasResidual,
            QueryImpliesFilter = !hasResidual && predicates.Count > 0 && QueryConstraint(sources, predicates).Implies(filter),
            NormalizesToTrue = conjunct => Implied(sources, filter, predicates[conjunct]),
            UnmatchedStopsStrategy = false,
        };
    }

    private static ColRefSet ConsumedColumns(
        IndexStrategyCalleeSources sources,
        ConstraintProperty filter,
        IReadOnlyList<ScalarOp> predicates)
    {
        if (sources.OutputColumns is not { } output)
        {
            return ColRefSet.Empty;
        }

        var consumed = ColRefSet.Empty;
        var kept = output;
        foreach (var predicate in predicates)
        {
            var used = predicate.UsedColRefs();
            if (Implied(sources, filter, predicate))
            {
                consumed = consumed.Union(used);
            }
            else
            {
                kept = kept.Union(used);
            }
        }

        return consumed.Except(kept);
    }

    private static ScalarOp Conjunction(IReadOnlyList<ScalarOp> predicates) =>
        predicates.Count == 1 ? predicates[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(predicates));

    private static IndexStrategyIntervalProbe? ProbeIntervals(
        IndexStrategyCalleeSources sources,
        IndexStrategyIntervalRequest request)
    {
        if (!sources.IndexesByPosition.TryGetValue(request.Position, out var index))
        {
            return null;
        }

        var bindings = sources.ColumnBindings.ToDictionary(
            static binding => binding.ColumnName,
            static binding => binding.ColRef,
            StringComparer.OrdinalIgnoreCase);
        var tableColumns = ColRefSet.From(bindings.Values);
        var keys = index.KeyColumns.Select(name => bindings[name]).ToList();
        if (IndexStrategyDisjointIntervals.Probe(request.Disjunction, tableColumns, keys, request.PrefixLength) is { } probe)
        {
            return probe;
        }

        if (index.IsClustered)
        {
            return null;
        }

        var sortColumns = keys
            .Concat(sources.IndexesByPosition.Values
                .Where(static candidate => candidate.IsClustered)
                .SelectMany(static candidate => candidate.KeyColumns)
                .Select(name => bindings[name]))
            .Distinct()
            .ToList();
        if (IndexStrategyDisjointIntervals.Probe(request.Disjunction, tableColumns, sortColumns, request.PrefixLength) is not { } extended
            || !request.Disjunction.Operands.All(disjunct => BoundsSortPrefix(disjunct, sortColumns, extended.KeyPosition)))
        {
            return null;
        }

        throw new NotSupportedException("Intervals: interval extraction over the clustering key of a nonclustered index");
    }

    private static bool BoundsSortPrefix(IndexStrategyConjunct disjunct, List<ColRefId> sortColumns, int position)
    {
        var count = disjunct is { OperatorId: LogicalOperator, LogicalKind: AndKind } ? disjunct.Operands.Count : 1;
        return ColRefSet.From(disjunct.UsedColumns.Select(static column => column.Column))
            .Equals(ColRefSet.From(sortColumns.Skip(position).Take(count)));
    }

    private static IndexStrategyOrderMatch MatchRequiredOrder(
        IndexStrategyCalleeSources sources,
        int position,
        IReadOnlySet<int> constants)
    {
        IReadOnlyList<ColRefSortKey> delivered = sources.IndexesByPosition.TryGetValue(position, out var index)
            ? EngineAccessHelper.GetIndexOrder(index, sources.ColumnBindings)
            : [];
        var bound = ColRefSet.From(constants.Select(static column => new ColRefId(column)));
        var equivalences = sources.TableGroup.Properties.EquivalenceClasses;
        var forward = RequiredProperties.OrderSatisfies(delivered, sources.RequiredOrder, bound, equivalences, allowBackwardScan: false);
        var either = forward || RequiredProperties.OrderSatisfies(delivered, sources.RequiredOrder, bound, equivalences);
        return new IndexStrategyOrderMatch(either, either && !forward);
    }
}
