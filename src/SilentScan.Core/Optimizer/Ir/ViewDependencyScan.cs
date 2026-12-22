namespace SilentScan.Core.Optimizer.Ir;

public sealed class ViewTableSet
{
    public byte Flags { get; set; }

    public IList<TableBinding> Tables { get; init; } = [];
}

public interface IDependentOperator
{
    bool ScanInView(TableBinding? parent, ViewTableSet view);
}

public abstract class ViewDependencyScan
{
    public const int NestingTooDeep = 217;

    private const int NestingLimit = 0x20;

    protected abstract bool MarksTableForQuery(QueryBindState query);

    protected abstract IEnumerable<IDependentOperator?> Dependents(TableBinding table);

    protected abstract uint LedgerColumnId(TableBinding table);

    protected abstract TableBinding CopyToScope(TableBinding parent, object? memoryScope);

    public bool RefreshBinding(TableBinding table, ICatalogAccess access)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(access);
        var current = table;
        while (true)
        {
            if (current.Remote is not null)
            {
                if (!RowsetClassification.IsOpenXml(current) || current.Remote.Inner is not { } inner)
                {
                    return true;
                }

                return RefreshBinding(inner, access);
            }

            var found = current.Found;
            if (found is null)
            {
                return true;
            }

            if (current.Kind != 9)
            {
                found = current.Version.Refresh(access) as ICatalogObject;
                if (found is null)
                {
                    current.Found = null;
                    current.Access = null;
                    current.Database = null;
                    current.AccessSnapshot = null;
                    return false;
                }
            }

            CatalogObjectAttach.Attach(current, access, found, access is Catalog.ScannedCatalogAccess { Catalog.CurrentDatabaseName: null }, LedgerColumnId);
            if (current.Enclosing is not { ScanChained: true } next)
            {
                return true;
            }

            current = next;
        }
    }

    public void SetParent(TableBinding table, TableBinding? parent)
    {
        ArgumentNullException.ThrowIfNull(table);
        var current = table;
        var candidate = parent;
        while (true)
        {
            var head = current.Enclosing;
            for (var link = head; link is not null; link = link.Enclosing)
            {
                if (link.ScanChained)
                {
                    candidate = head;
                    break;
                }
            }

            if (candidate is not null && !ReferenceEquals(candidate.MemoryScope, current.MemoryScope))
            {
                candidate = CopyToScope(candidate, current.MemoryScope);
            }

            current.Enclosing = candidate;
            if (current.Remote is not { SourceKind: 5, Inner: { } inner })
            {
                return;
            }

            candidate = current.Enclosing;
            current = inner;
        }
    }

    public bool ScanInView(
        TableBinding table,
        TableBinding? parent,
        QueryBindState query,
        ICatalogAccess access,
        ViewTableSet view,
        IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(errors);
        if (!RefreshBinding(table, access))
        {
            return false;
        }

        if (parent is not null && !parent.ScanChained)
        {
            table.NestLevel = unchecked(parent.NestLevel + 1);
            if (table.NestLevel > NestingLimit)
            {
                errors.Report(new EngineError(NestingTooDeep, 16, 2));
                errors.Report(new EngineError(NestingTooDeep, 25, 2));
            }
        }

        table.QueryMarked |= MarksTableForQuery(query);
        if (table.IsBoundViaSynonym)
        {
            if (!ScanInView(table.Enclosing!, parent, query, access, view, errors))
            {
                return false;
            }
        }
        else
        {
            SetParent(table, parent);
        }

        foreach (var dependent in Dependents(table))
        {
            if (dependent is not null && !dependent.ScanInView(parent, view))
            {
                return false;
            }
        }

        return true;
    }
}
