namespace SilentScan.Core.Optimizer.Ir.Normalization;

public sealed class ColumnRegistry : GroupColumnDirectory
{
    private readonly Dictionary<(TableBinding Table, int Ordinal), ColRefId> tableColumns = [];

    private readonly Dictionary<ValueReference, ColRefId> computedColumns = new(ReferenceEqualityComparer.Instance);

    private readonly List<(TableBinding? Table, ValueReference? Reference)> entries = [];

    public ColRefId OfTable(TableBinding table, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (!tableColumns.TryGetValue((table, ordinal), out var id))
        {
            id = Add(table, null);
            tableColumns.Add((table, ordinal), id);
        }

        return id;
    }

    public ColRefId Of(ValueReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (reference is TableColumnValueReference column)
        {
            var known = OfTable(column.Table, column.Ordinal);
            entries[known.Value] = (column.Table, reference);
            return known;
        }

        if (reference is ComputedValueReference { Element: { } element } && ProjectElementBinding.SimpleColumn(element.Children[0]!) is { } source)
        {
            return Of(source);
        }

        if (!computedColumns.TryGetValue(reference, out var id))
        {
            id = Add(null, reference);
            computedColumns.Add(reference, id);
        }

        return id;
    }

    public ValueReference ReferenceOf(ColRefId column) =>
        entries[column.Value].Reference ?? throw new NotSupportedException($"a reference to column {column} that no expression names");

    public override bool IsRegistered(ColRefId column) => column.Value >= 0 && column.Value < entries.Count;

    public override object? OwningTable(ColRefId column) => entries[column.Value].Table;

    private ColRefId Add(TableBinding? table, ValueReference? reference)
    {
        entries.Add((table, reference));
        return new ColRefId(entries.Count - 1);
    }
}
