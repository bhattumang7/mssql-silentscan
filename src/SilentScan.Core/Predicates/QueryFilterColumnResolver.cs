using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;

namespace SilentScan.Core.Predicates;

internal sealed class QueryFilterColumnResolver(
    CatalogTable table,
    FilteredIndexFilter filter,
    string? instanceQualifier,
    Func<ColumnReferenceExpression, ColumnProvenance> provenanceOf,
    StringComparer comparer) : IFilterColumnResolver
{
    public ColumnTarget? Resolve(ColumnReferenceExpression column)
    {
        if (FilterColumn(column) is not { } found || !SameInstance(column))
        {
            return null;
        }

        var provenance = provenanceOf(column);
        if (provenance is ColumnProvenance.BaseColumn baseColumn && !comparer.Equals(baseColumn.TableQualifiedName, table.QualifiedName))
        {
            return null;
        }

        return new ColumnTarget(found.Name, found.Type);
    }

    public bool MayReference(ColumnReferenceExpression column) => FilterColumn(column) is not null && SameInstance(column);

    private CatalogColumn? FilterColumn(ColumnReferenceExpression column) =>
        table.FindColumn(column.MultiPartIdentifier.Identifiers[^1].Value, comparer) is { } found && filter.Columns.ContainsKey(found.Name) ? found : null;

    private bool SameInstance(ColumnReferenceExpression column)
    {
        var identifiers = column.MultiPartIdentifier.Identifiers;
        return instanceQualifier is null || identifiers.Count < 2 || comparer.Equals(identifiers[^2].Value, instanceQualifier);
    }
}
