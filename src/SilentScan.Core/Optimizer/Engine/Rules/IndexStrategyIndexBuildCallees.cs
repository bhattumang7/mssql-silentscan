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
}

public sealed record IndexStrategyIndexBuildCallees
{
    private const byte TableColumnClass = 0x23;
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
            FilteredIndex = static _ => throw new NotSupportedException("FilteredIndex: the session options and filter implication"),
            StorageAcceptsSeek = static (_, _) => true,
            ColumnReferenceClass = static _ => TableColumnClass,
            ConvertedColumns = new IndexStrategyConvertedColumns(
                ImplicitConvertOfTableColumn,
                operand => SafeConvertOfTableColumn(operand, sources.CompatibilityLevel)),
            Intervals = new IndexStrategyIntervalFacts
            {
                Probe = static _ => throw new NotSupportedException("Intervals: the multiple disjoint interval probe"),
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
        var stats = sources.TableGroup.Stats;
        if (predicates.Count == 0)
        {
            return stats.RowCount;
        }

        var predicate = predicates.Count == 1
            ? predicates[0]
            : new ScaLogical(LogicalBoolOp.And, EquatableList.From(predicates));
        return SingleTableCeCalculator.EstimateSelect(
            stats,
            predicate,
            sources.ColRefs,
            sources.CeOptions,
            sources.TableGroup.Properties.EquivalenceClasses).EstimatedRows;
    }

    private static IndexStrategyDerivation Derive(IndexStrategyCalleeSources sources, IndexStrategyDerivationRequest request)
    {
        if (request.AppliesIndexFilter)
        {
            throw new NotSupportedException("Derive: the filter of a filtered index");
        }

        var rows = DerivedRows(sources, request.Conjuncts);
        return new IndexStrategyDerivation(rows, rows);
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
