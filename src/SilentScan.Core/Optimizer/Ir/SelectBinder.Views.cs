using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    internal IReadOnlyList<(bool Identity, bool Filestream)> OutputColumnFlags(ColumnNameSpace space)
    {
        space.StartColumns();
        var flags = new List<(bool, bool)>();
        for (var index = space.ColumnCount(); index > 0; index--)
        {
            var value = space.NextColumn() as ComputedValueReference
                ?? throw new NotSupportedException("identity of a view column that is not a select list element");
            flags.Add(value.Element?.Children[0]?.Operator is IdentifierOperator { Value: TableColumnValueReference column }
                && lookup.Declared.TryGetValue(column.Table, out var declared)
                    ? (declared[column.Ordinal].IsIdentity, declared[column.Ordinal].IsFilestream)
                    : (false, false));
        }

        return flags;
    }

    private void BindView(BoundExpression node, GetOperator operation, TableBinding table, ICatalogAccess access, SelectFrame frame)
    {
        if (!lookup.Declared.TryGetValue(table, out var stored))
        {
            throw new NotSupportedException("LoadViewColumns: stored view column descriptors");
        }

        table.ColumnCount = (uint)stored.Count;
        var anchor = new ViewAnchorState { Table = table };
        ViewResolution Resolve() =>
            new BoundViewReferenceBinder(session, operation.QualifiedName, new SelectBinder(session, table), query, lookup)
                .Resolve(anchor, query, access, new ViewBindSession(), session);

        var resolution = Resolve();
        StopOnFatal();
        if (!resolution.Succeeded)
        {
            throw HasErrors
                ? new EngineErrorException(session.Errors.Raised[0].Number)
                : new NotSupportedException($"recompilation of view {operation.QualifiedName}");
        }

        frame.NameSpace = new BoundViewNameSpace(lookup, table) { Alias = operation.Correlation };
        node.Replacement = new BoundExpression(
            new ViewAnchorOperator(Arena, table, anchor, Resolve, operation.LineNumber),
            ((BoundViewNode)resolution.Body!).Tree);
    }
}
