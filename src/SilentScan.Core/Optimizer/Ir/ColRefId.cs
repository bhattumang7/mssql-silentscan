using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ColRefId(int Value) : IComparable<ColRefId>
{
    public int CompareTo(ColRefId other) => Value.CompareTo(other.Value);

    public static bool operator <(ColRefId left, ColRefId right) => left.Value < right.Value;

    public static bool operator <=(ColRefId left, ColRefId right) => left.Value <= right.Value;

    public static bool operator >(ColRefId left, ColRefId right) => left.Value > right.Value;

    public static bool operator >=(ColRefId left, ColRefId right) => left.Value >= right.Value;

    public override string ToString() => $"#{Value}";
}

public sealed record ColRefMetadata(
    ColRefId Id,
    string DebugName,
    SqlType? Type,
    bool IsNullable,
    CatalogTable? BaseTable = null,
    string? BaseColumnName = null,
    ScalarOp? DefiningExpression = null,
    ScaAggFunc? WindowCall = null)
{
    public int TableReference { get; init; }
}

public sealed record MergeProbeSides(ColRefSet Target, ColRefSet Source, bool ProbesTarget, bool ProbesSource)
{
    public int ProbeColumns(ColRefSet output)
    {
        var target = output.Overlaps(Target);
        var source = output.Overlaps(Source);
        if (target == source)
        {
            return 0;
        }

        return (target && ProbesTarget) || (source && ProbesSource) ? 1 : 0;
    }
}

public sealed class ColRefTable
{
    private readonly List<ColRefMetadata> _entries = [];

    private readonly HashSet<string> _referenceColumns = new(StringComparer.OrdinalIgnoreCase);

    private (CatalogTable Table, string? Alias)? _referenceSource;

    private int _references;

    public int Count => _entries.Count;

    public bool JoinOrderForced { get; set; }

    public int? HintError { get; set; }

    public bool HintsForceSearch { get; set; }

    public bool SearchDeclined { get; set; }

    public bool CompiledInModule { get; set; }

    public MergeProbeSides? MergeProbes { get; set; }

    public IReadOnlyList<ColRefMetadata> All => _entries;

    public IReadOnlyDictionary<string, SqlType?> VariableTypes { get; set; } = EmptyVariableTypes;

    private static readonly IReadOnlyDictionary<string, SqlType?> EmptyVariableTypes = new Dictionary<string, SqlType?>();

    public ColRefId AllocateBaseColumn(CatalogTable table, CatalogColumn column, string? alias = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(column);

        var id = new ColRefId(_entries.Count);
        var debugName = string.IsNullOrEmpty(alias)
            ? $"{table.QualifiedName}.{column.Name}"
            : $"{alias}.{column.Name}";
        if (_referenceSource is not { } source
            || !ReferenceEquals(source.Table, table)
            || !string.Equals(source.Alias, alias, StringComparison.Ordinal)
            || _referenceColumns.Contains(column.Name))
        {
            _referenceSource = (table, alias);
            _referenceColumns.Clear();
            _references++;
        }

        _referenceColumns.Add(column.Name);
        _entries.Add(new ColRefMetadata(id, debugName, column.Type, column.IsNullable, table, column.Name) { TableReference = _references });
        return id;
    }

    public ColRefId AllocateComputed(
        string debugName,
        SqlType? type,
        bool isNullable,
        ScalarOp? definingExpression = null)
    {
        var id = new ColRefId(_entries.Count);
        _entries.Add(new ColRefMetadata(id, debugName, type, isNullable, DefiningExpression: definingExpression));
        return id;
    }

    public void SetWindowCall(ColRefId id, ScaAggFunc call) => _entries[id.Value] = _entries[id.Value] with { WindowCall = call };

    public ColRefMetadata Get(ColRefId id) => _entries[id.Value];

    private readonly HashSet<ColRefId> _loadedStatistics = [];

    public void LoadStatistics(IEnumerable<ColRefId> ids) => _loadedStatistics.UnionWith(ids);

    public bool HasLoadedStatistics(ColRefId id) => _loadedStatistics.Contains(id);

    public (SqlType? Type, int? AverageLength) RowColumn(ColRefId id)
    {
        var entry = Get(id);
        if (!_loadedStatistics.Contains(id)
            || entry is not { BaseTable: { } table, BaseColumnName: { } column }
            || HistogramEvaluator.FindLeadingColumnStatistics(table, column) is not { DensityVector.Count: > 0 } statistics)
        {
            return (entry.Type, null);
        }

        return (entry.Type, (int)statistics.DensityVector[0].AverageLength);
    }
}
