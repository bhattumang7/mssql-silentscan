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
        table.MergeHints(operation.Hints?.Copy(), session);
        var access = session.Catalog.Access ?? throw new NotSupportedException("binding without catalog access");
        var metadata = new BoundTableMetadataBinder(operation.QualifiedName, session, lookup);
        metadata.Bind(table, query, new TableBindSession(), session);
        StopOnFatal();
        if (table.Found is null)
        {
            throw new NotSupportedException("binding after a missing table");
        }

        if (table.IsMemoryOptimized)
        {
            throw new NotSupportedException("expression checks for memory-optimized tables");
        }

        operation.Table = table;
        if (table.TypeCode == TableObjectKinds.View)
        {
            BindView(node, operation, metadata.BoundName, table, access, frame);
            return;
        }

        if (table.TypeCode != TableObjectKinds.UserTable)
        {
            throw new NotSupportedException($"table source of type {table.TypeCode}");
        }

        frame.NameSpace = new BoundTableNameSpace(lookup, table) { Alias = operation.Correlation };
        ProjectComputedColumns(node, operation, table, frame);
    }
}
