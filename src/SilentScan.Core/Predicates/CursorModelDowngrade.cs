using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

internal static class CursorModelDowngrade
{
    private static bool IsActiveBTreeIndex(CatalogIndex index) =>
        !index.IsDisabled
        && !index.IsFiltered
        && !index.IsColumnstore
        && !index.IsXmlIndex
        && !index.IsSpatialIndex
        && !index.IsJsonIndex
        && !index.IsVectorIndex;

    public static (string Declared, string Reason, string Becomes)? Find(CursorDefinition definition, DatabaseCatalog catalog)
    {
        var kinds = definition.Options.Select(option => option.OptionKind).ToHashSet();
        if (kinds.Overlaps([CursorOptionKind.Static, CursorOptionKind.Insensitive, CursorOptionKind.FastForward]))
        {
            return null;
        }

        var isKeyset = kinds.Contains(CursorOptionKind.Keyset);
        if (!isKeyset && !kinds.Contains(CursorOptionKind.Dynamic))
        {
            return null;
        }

        var reason = ReasonForStatic(definition.Select, catalog, isKeyset);
        var declared = isKeyset ? "KEYSET" : "DYNAMIC";
        if (reason is not null)
        {
            return (declared, reason, "STATIC read-only snapshot");
        }

        if (!isKeyset && OrdersWithoutSupportingIndex(definition.Select, catalog, out var heapWithoutKeyset))
        {
            return heapWithoutKeyset
                ? (declared, "an ORDER BY no index supports on a table with no unique index", "STATIC read-only snapshot")
                : (declared, "an ORDER BY no index supports", "KEYSET cursor");
        }

        return null;
    }

    private static bool OrdersWithoutSupportingIndex(SelectStatement select, DatabaseCatalog catalog, out bool heapWithoutKeyset)
    {
        heapWithoutKeyset = false;
        if (select.WithCtesAndXmlNamespaces is not null
            || select.QueryExpression is not QuerySpecification
            {
                TopRowFilter: null,
                OffsetClause: null,
                OrderByClause: { } order,
                FromClause.TableReferences: [NamedTableReference named],
            } spec
            || catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is not { Kind: CatalogTableKind.Table } table)
        {
            return false;
        }

        var ordered = order.OrderByElements
            .Select(element => element.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., var column] }
                ? (Name: (string?)column.Value, Descending: element.SortOrder == SortOrder.Descending)
                : (Name: (string?)null, Descending: false))
            .ToList();
        if (!ordered.All(col => col.Name is not null && table.Columns.Any(known => catalog.IdentifierComparer.Equals(known.Name, col.Name)))
            || table.Indexes.Any(index => IndexSupportsOrder(index, ordered, catalog.IdentifierComparer, allowPrefixSkip: spec.WhereClause is not null)))
        {
            return false;
        }

        heapWithoutKeyset = table.Indexes.All(index => !IsActiveBTreeIndex(index) || (!index.IsUnique && !index.IsClustered));
        return true;
    }

    private static bool IndexSupportsOrder(
        CatalogIndex index,
        List<(string? Name, bool Descending)> ordered,
        StringComparer comparer,
        bool allowPrefixSkip = false)
    {
        if (!IsActiveBTreeIndex(index) || index.KeyColumns.Count < ordered.Count)
        {
            return false;
        }

        if (allowPrefixSkip && ordered.All(o => index.KeyColumns.Any(k => comparer.Equals(k, o.Name))))
        {
            return true;
        }

        var forwardMatches = true;
        var backwardMatches = true;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (!comparer.Equals(index.KeyColumns[i], ordered[i].Name))
            {
                return false;
            }

            var keyDesc = i < index.KeyColumnIsDescending.Count && index.KeyColumnIsDescending[i];
            if (keyDesc != ordered[i].Descending)
            {
                forwardMatches = false;
            }

            if (keyDesc == ordered[i].Descending)
            {
                backwardMatches = false;
            }
        }

        return forwardMatches || backwardMatches;
    }

    private static string? ReasonForStatic(SelectStatement select, DatabaseCatalog catalog, bool isKeyset)
    {
        if (select.WithCtesAndXmlNamespaces is not null)
        {
            return null;
        }

        return ReasonForQuery(select.QueryExpression, catalog, isKeyset);
    }

    private static string? ReasonForQuery(QueryExpression query, DatabaseCatalog catalog, bool isKeyset) =>
        query switch
        {
            BinaryQueryExpression => "a set operator",
            QuerySpecification specification => ReasonForSpecification(specification, catalog, isKeyset),
            _ => null,
        };

    private static string? ReasonForSpecification(QuerySpecification specification, DatabaseCatalog catalog, bool isKeyset)
    {
        if (specification.UniqueRowFilter == UniqueRowFilter.Distinct)
        {
            return "DISTINCT";
        }

        if (specification.GroupByClause is not null || specification.HavingClause is not null)
        {
            return "GROUP BY or HAVING";
        }

        var collector = new AggregateCollector();
        foreach (var element in specification.SelectElements)
        {
            element.Accept(collector);
        }

        if (collector.Found)
        {
            return "an aggregate or window function";
        }

        if (specification.FromClause is null)
        {
            return "no FROM table source";
        }

        if (specification.FromClause is { TableReferences: [QueryDerivedTable { QueryExpression: { } inner }] })
        {
            return ReasonForQuery(inner, catalog, isKeyset);
        }

        return isKeyset && IsHeapWithoutUniqueIndex(specification, catalog) ? "a table with no unique index" : null;
    }

    private static bool IsHeapWithoutUniqueIndex(QuerySpecification specification, DatabaseCatalog catalog) =>
        specification.FromClause is { } from && from.TableReferences.SelectMany(JoinedTables).Any(named =>
            catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is { Kind: CatalogTableKind.Table } table
            && table.Indexes.All(index => !IsActiveBTreeIndex(index) || (!index.IsUnique && !index.IsClustered)));

    private static IEnumerable<NamedTableReference> JoinedTables(TableReference reference) => reference switch
    {
        NamedTableReference named => [named],
        QualifiedJoin join => JoinedTables(join.FirstTableReference).Concat(JoinedTables(join.SecondTableReference)),
        UnqualifiedJoin join => JoinedTables(join.FirstTableReference).Concat(JoinedTables(join.SecondTableReference)),
        JoinParenthesisTableReference parenthesis => JoinedTables(parenthesis.Join),
        _ => [],
    };

    private sealed class AggregateCollector : TSqlFragmentVisitor
    {
        private int _subqueryDepth;

        public bool Found { get; private set; }

        public override void ExplicitVisit(ScalarSubquery node)
        {
            _subqueryDepth++;
            base.ExplicitVisit(node);
            _subqueryDepth--;
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            Found |= _subqueryDepth == 0 && (node.OverClause is not null || AggregateFunctions.Names.Contains(node.FunctionName.Value));
            base.ExplicitVisit(node);
        }
    }
}
