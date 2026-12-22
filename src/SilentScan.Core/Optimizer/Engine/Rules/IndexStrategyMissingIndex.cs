using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed record IndexStrategyMissingIndexPredicate(int Kind, ColRefId Column, ColRefSet Columns);

public sealed record IndexStrategyCoveringIndexState(double Rows, long Pages, IReadOnlySet<int>? ConsumedPredicates);

public sealed record IndexStrategyExistingIndex(
    IndexStrategyCoveringIndexState? Strategy,
    IReadOnlyList<ColRefId> KeyColumns,
    bool FlagBit0,
    ColRefSet CoveredColumns);

public sealed record IndexStrategyMissingIndexInput
{
    public bool AlreadySuggested { get; init; }

    public bool ContextBit39 { get; init; }

    public bool HasClusteredColumnstore { get; init; }

    public ColRefSet SargableColumns { get; init; }

    public ColRefSet EqualityColumns { get; init; }

    public byte TableFlagsD0 { get; init; }

    public byte TableFlagsD1 { get; init; }

    public byte TableFlagsD2 { get; init; }

    public byte TableFlagsD4 { get; init; }

    public bool HasBaseIndex { get; init; }

    public long BaseIndexPages { get; init; }

    public bool BaseIndexFlag8 { get; init; }

    public bool IsHeap { get; init; }

    public ColRefId UniquifierColumn { get; init; }

    public double TableCardinality { get; init; }

    public bool AlwaysCheckCoverage { get; init; }

    public double EqualityMatchingRows { get; init; }

    public ColRefSet TableColumns { get; init; }

    public ColRefSet ReferencedColumns { get; init; }

    public ColRefSet OutputColumns { get; init; }

    public ColRefSet ColumnsExcludedFromIncludes { get; init; }

    public IReadOnlyList<IndexStrategyExistingIndex> Indexes { get; init; } = [];

    public IReadOnlyList<IndexStrategyMissingIndexPredicate> Predicates { get; init; } = [];

    public Func<ColRefId, bool> IsNonDeterministicComputed { get; init; } = static _ => false;

    public Func<ColRefId, bool> IsDisallowedKeyType { get; init; } = static _ => false;

    public Func<ColRefSet, uint> KeyLength { get; init; } = static _ => 0;

    public Func<ColRefSet, uint> RowLength { get; init; } = static _ => 0;
}

public sealed record IndexStrategyMissingIndexSuggestion(
    long Pages,
    ColRefSet EqualityColumns,
    ColRefSet InequalityColumns,
    ColRefSet IncludedColumns);

public static class IndexStrategyMissingIndex
{
    private const long SmallTablePages = 0x20;
    private const double MinimumRows = 50.0;
    private const int MaximumKeyColumns = 32;
    private const uint MaximumKeyLength = 1700;
    private const int FirstSpecialColumn = 0x8000000;

    public static IndexStrategyMissingIndexSuggestion? Suggest(IndexStrategyMissingIndexInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!IsEligible(input))
        {
            return null;
        }

        var inequality = input.SargableColumns.Except(input.EqualityColumns);
        var checkCoverage = input.AlwaysCheckCoverage
            || input.EqualityColumns.IsEmpty
            || input.EqualityMatchingRows >= MinimumRows;

        foreach (var index in input.Indexes)
        {
            if (index.Strategy is { } strategy
                && (strategy.Rows < MinimumRows || (strategy.Pages <= 1 && (input.TableFlagsD2 & 2) == 0)))
            {
                return null;
            }

            if (Serves(input, index, checkCoverage))
            {
                return null;
            }
        }

        return Build(input, inequality, checkCoverage);
    }

    private static bool IsEligible(IndexStrategyMissingIndexInput input)
    {
        if (input.AlreadySuggested)
        {
            return false;
        }

        if (!input.ContextBit39 && input.HasClusteredColumnstore)
        {
            return false;
        }

        if (input.SargableColumns.IsEmpty)
        {
            return false;
        }

        if ((input.TableFlagsD4 & 0x20) != 0 || (input.TableFlagsD1 & 0xfc) != 0 || !input.HasBaseIndex)
        {
            return false;
        }

        if (input.BaseIndexPages <= SmallTablePages && (input.TableFlagsD2 & 2) == 0)
        {
            return false;
        }

        return !(input.TableCardinality < MinimumRows);
    }

    private static bool Serves(
        IndexStrategyMissingIndexInput input,
        IndexStrategyExistingIndex index,
        bool checkCoverage)
    {
        ColRefSet equality;
        ColRefSet inequality;
        ColRefSet referenced;

        if (index.Strategy?.ConsumedPredicates is { } consumed)
        {
            equality = ColRefSet.Empty;
            inequality = ColRefSet.Empty;
            referenced = ColRefSet.Empty;
            for (var i = 0; i < input.Predicates.Count; i++)
            {
                if (consumed.Contains(i))
                {
                    continue;
                }

                var predicate = input.Predicates[i];
                if (predicate.Kind is >= 2 and <= 9 and not 8)
                {
                    if (predicate.Kind == 2)
                    {
                        equality = equality.Add(predicate.Column);
                    }
                    else
                    {
                        inequality = inequality.Add(predicate.Column);
                    }
                }

                referenced = referenced.Union(predicate.Columns);
            }

            inequality = inequality.Except(equality);
        }
        else
        {
            equality = input.EqualityColumns;
            inequality = input.SargableColumns.Except(input.EqualityColumns);
            referenced = input.ReferencedColumns;
        }

        var prefix = 0;
        while (prefix < index.KeyColumns.Count && equality.Contains(index.KeyColumns[prefix]))
        {
            equality = equality.Remove(index.KeyColumns[prefix]);
            prefix++;
        }

        if (index.FlagBit0 && prefix != index.KeyColumns.Count)
        {
            return false;
        }

        if (!equality.IsEmpty)
        {
            return false;
        }

        if (!inequality.IsEmpty
            && (index.FlagBit0 || prefix == index.KeyColumns.Count || !inequality.Contains(index.KeyColumns[prefix])))
        {
            return false;
        }

        return !checkCoverage || input.OutputColumns.Union(referenced).IsSubsetOf(index.CoveredColumns);
    }

    private static IndexStrategyMissingIndexSuggestion? Build(
        IndexStrategyMissingIndexInput input,
        ColRefSet inequality,
        bool checkCoverage)
    {
        var tableColumns = input.TableColumns;
        if (!input.IsHeap && !input.BaseIndexFlag8 && !input.HasClusteredColumnstore)
        {
            tableColumns = tableColumns.Remove(input.UniquifierColumn);
        }

        var equality = input.EqualityColumns.Intersect(tableColumns);
        var keys = equality.Union(inequality);
        var all = keys.Union(input.ReferencedColumns).Intersect(tableColumns);

        var included = ColRefSet.Empty;
        if (checkCoverage && (input.TableFlagsD2 & 2) == 0)
        {
            included = all;
            if ((input.TableFlagsD0 & 4) != 0)
            {
                included = included.Except(input.ColumnsExcludedFromIncludes);
            }
        }

        inequality = inequality.Intersect(tableColumns);
        if (keys.Count > MaximumKeyColumns)
        {
            return null;
        }

        var keyLength = input.KeyLength(keys);
        if ((equality.IsEmpty && inequality.IsEmpty) || keyLength > MaximumKeyLength)
        {
            return null;
        }

        var allColumns = all.ToList();
        if (allColumns.Any(input.IsNonDeterministicComputed))
        {
            return null;
        }

        var rowColumns = keys;
        foreach (var column in allColumns)
        {
            if (input.IsDisallowedKeyType(column) || (uint)(column.Value - FirstSpecialColumn) <= 8)
            {
                return null;
            }

            rowColumns = rowColumns.Add(column);
        }

        var pages = EstimatePages(input, input.RowLength(rowColumns));
        return new IndexStrategyMissingIndexSuggestion(unchecked(pages + 1), equality, inequality, included);
    }

    private static long EstimatePages(IndexStrategyMissingIndexInput input, uint rowLength)
    {
        var bytes = Clamp(rowLength * input.TableCardinality);
        var pages = ToInt64Saturating(Clamp(bytes * 1.2) / 8192.0);
        if (input.EqualityColumns.IsEmpty)
        {
            return pages / 3;
        }

        var matching = Clamp(pages * input.EqualityMatchingRows);
        return ToInt64Saturating(matching / input.TableCardinality);
    }

    private static double Clamp(double value) =>
        double.IsNaN(value) ? 0.0 : Math.Clamp(value, -double.MaxValue, double.MaxValue);

    private static long ToInt64Saturating(double value)
    {
        if (double.IsNaN(value))
        {
            return 0;
        }

        if (value >= 9223372036854775808.0)
        {
            return long.MaxValue;
        }

        return value <= -9223372036854775808.0 ? long.MinValue : (long)value;
    }
}
