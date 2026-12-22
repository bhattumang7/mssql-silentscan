using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class SelectBinder
{
    internal void BindGet(BoundExpression node, GetOperator operation, SelectFrame frame)
    {
        var table = new TableBinding
        {
            ParsedName = operation.Name,
            ReferenceName = new BindName(operation.Name.ObjectName!, operation.Name.Count),
            DisplayName = operation.Name.ObjectName!,
            ErrorLine = (int)operation.LineNumber,
            Enclosing = enclosing,
        };
        var access = session.Catalog.Access ?? throw new NotSupportedException("binding without catalog access");
        new BoundTableMetadataBinder(operation.QualifiedName, session, lookup).Bind(table, query, new TableBindSession(), session);
        StopOnFatal();
        if (table.Found is null)
        {
            throw new NotSupportedException("binding after a missing table");
        }

        operation.Table = table;
        if (table.TypeCode == TableObjectKinds.View)
        {
            BindView(node, operation, table, query, access, frame);
            return;
        }

        if (table.TypeCode != TableObjectKinds.UserTable)
        {
            throw new NotSupportedException($"table source of type {table.TypeCode}");
        }

        frame.NameSpace = new BoundTableNameSpace(lookup, table) { Alias = operation.Correlation };
    }

    private void BindView(BoundExpression node, GetOperator operation, TableBinding table, QueryBindState query, ICatalogAccess access, SelectFrame frame)
    {
        var binder = new BoundViewReferenceBinder(session, operation.QualifiedName, new SelectBinder(session, table));
        table.ColumnCount = 0;
        var resolution = binder.Resolve(new ViewAnchorState { Table = table }, query, access, new ViewBindSession(), session);
        StopOnFatal();
        var body = binder.Body;
        if (!resolution.Succeeded || body is null)
        {
            throw new NotSupportedException($"recompilation of view {operation.QualifiedName}");
        }

        throw new NotSupportedException("view name space construction");
    }
}
