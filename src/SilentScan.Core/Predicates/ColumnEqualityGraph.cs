using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal readonly record struct ColumnNode(string Alias, string Column);

internal sealed class ColumnEqualityGraph(string sourcePath, DatabaseCatalog catalog, ScopeChain scopeChain)
{
    private readonly Dictionary<ColumnNode, List<ColumnNode>> _neighbours = new(new ColumnNodeComparer(catalog.IdentifierComparer));

    private readonly Dictionary<ColumnNode, SqlType?> _types = new(new ColumnNodeComparer(catalog.IdentifierComparer));

    private readonly DirectColumnResolver directColumns = new(catalog);

    public void Equate(ScalarExpression first, ScalarExpression second)
    {
        if (Identify(first) is { } left && Identify(second) is { } right)
        {
            Neighbours(left).Add(right);
            Neighbours(right).Add(left);
        }
    }

    public ColumnNode? Identify(ScalarExpression expression)
    {
        if (directColumns.NameParts(expression, scopeChain) is not { } parts)
        {
            return null;
        }

        var node = new ColumnNode(parts.Alias, parts.Column);
        _types.TryAdd(node, ScalarExpressionResolver.ResolveScalarType(
            expression, scopeChain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, TypeAliases: null, Catalog: catalog)));
        return node;
    }

    public bool KeepsKey(SqlType? keyType, ColumnNode node) =>
        keyType is null || _types.GetValueOrDefault(node) is not { } type || !KeyEqualityPreservation.ComparisonMergesKeys(keyType, type);

    public bool Connects(ColumnNode keyColumn, ColumnNode other, SqlType? keyType, string? withoutAlias = null)
    {
        var comparer = _neighbours.Comparer;
        var visited = new HashSet<ColumnNode>(comparer) { keyColumn };
        var pending = new Queue<ColumnNode>();
        pending.Enqueue(keyColumn);

        while (pending.TryDequeue(out var current))
        {
            foreach (var next in _neighbours.GetValueOrDefault(current) ?? [])
            {
                if (comparer.Equals(next, other))
                {
                    return true;
                }

                if (!directColumns.SameAlias(next.Alias, withoutAlias) && visited.Add(next) && KeepsKey(keyType, next))
                {
                    pending.Enqueue(next);
                }
            }
        }

        return comparer.Equals(keyColumn, other);
    }

    public bool Reaches(ColumnNode keyColumn, ColumnNode other, SqlType? keyType) =>
        _neighbours.Comparer.Equals(keyColumn, other) || (KeepsKey(keyType, other) && Connects(keyColumn, other, keyType));

    private List<ColumnNode> Neighbours(ColumnNode node)
    {
        if (!_neighbours.TryGetValue(node, out var neighbours))
        {
            neighbours = [];
            _neighbours[node] = neighbours;
        }

        return neighbours;
    }

    private sealed class ColumnNodeComparer(StringComparer identifierComparer) : IEqualityComparer<ColumnNode>
    {
        public bool Equals(ColumnNode x, ColumnNode y) =>
            identifierComparer.Equals(x.Alias, y.Alias) && identifierComparer.Equals(x.Column, y.Column);

        public int GetHashCode(ColumnNode obj) =>
            HashCode.Combine(identifierComparer.GetHashCode(obj.Alias), identifierComparer.GetHashCode(obj.Column));
    }
}
