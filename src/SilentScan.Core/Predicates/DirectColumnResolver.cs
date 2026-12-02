using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;

namespace SilentScan.Core.Predicates;

internal sealed record DirectColumn(string Alias, string Table, string Column);

internal sealed record JoinSides(string ParentAlias, string ParentTable, string ReferencedAlias, string ReferencedTable);

internal sealed class DirectColumnResolver(DatabaseCatalog catalog)
{
    private const string UnresolvedAlias = "";

    public DirectColumn? Resolve(ScalarExpression expression, ScopeChain scopeChain) =>
        NameParts(expression, scopeChain) is { } parts
        && scopeChain[0].ByAlias.TryGetValue(parts.Alias, out var entry)
        && !entry.IsViewLayer
        && entry.Relation.QualifiedName is { } table
        && catalog.Find(table) is { Kind: CatalogTableKind.Table }
        && entry.Relation.FindColumn(parts.Column, catalog.IdentifierComparer) is not null
            ? new DirectColumn(parts.Alias, table, parts.Column)
            : null;

    public (string Alias, string Column)? NameParts(ScalarExpression expression, ScopeChain scopeChain)
    {
        if (scopeChain.Count == 0
            || expression is not ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null, MultiPartIdentifier.Identifiers: { Count: > 0 } identifiers })
        {
            return null;
        }

        return (QualifierOf(identifiers, scopeChain) ?? UnresolvedAlias, identifiers[^1].Value);
    }

    public string? QualifierOf(IList<Identifier> identifiers, ScopeChain scopeChain) =>
        identifiers.Count >= 2 ? identifiers[^2].Value : SoleExposingAlias(scopeChain[0].ByAlias, identifiers[^1].Value);

    public bool SameAlias(string first, string? second) =>catalog.IdentifierComparer.Equals(first, second);

    private string? SoleExposingAlias(IReadOnlyDictionary<string, ScopeEntry> byAlias, string column)
    {
        string? found = null;
        foreach (var (alias, entry) in byAlias)
        {
            if (entry.Relation.QualifiedName is null && entry.Relation.Columns.Count == 0)
            {
                return null;
            }

            if (entry.Relation.FindColumn(column, catalog.IdentifierComparer) is null)
            {
                continue;
            }

            if (found is not null)
            {
                return null;
            }

            found = alias;
        }

        return found;
    }
}
