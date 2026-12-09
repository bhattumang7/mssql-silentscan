using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

internal static class CursorModelDowngrade
{
    private static readonly HashSet<string> AggregateNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "COUNT_BIG", "SUM", "AVG", "MIN", "MAX", "STDEV", "STDEVP", "VAR", "VARP", "STRING_AGG", "CHECKSUM_AGG",
    };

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

        return !isKeyset && OrdersWithoutSupportingIndex(definition.Select, catalog)
            ? (declared, "an ORDER BY no index supports", "KEYSET cursor")
            : null;
    }

    private static bool OrdersWithoutSupportingIndex(SelectStatement select, DatabaseCatalog catalog)
    {
        if (select.WithCtesAndXmlNamespaces is not null
            || select.QueryExpression is not QuerySpecification
            {
                WhereClause: null,
                TopRowFilter: null,
                OffsetClause: null,
                OrderByClause: { } order,
                FromClause.TableReferences: [NamedTableReference named],
            }
            || catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is not { Kind: CatalogTableKind.Table } table
            || !table.Indexes.Any(index => index.IsUnique))
        {
            return false;
        }

        var ordered = order.OrderByElements
            .Select(element => element.Expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., var column] }
                ? column.Value
                : null)
            .ToList();
        return ordered.All(column => column is not null && table.Columns.Any(known => catalog.IdentifierComparer.Equals(known.Name, column)))
            && !table.Indexes.Any(index => index.KeyColumns.Count >= ordered.Count
                && ordered.Select((column, position) => catalog.IdentifierComparer.Equals(index.KeyColumns[position], column)).All(matches => matches));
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

        if (specification.FromClause is { TableReferences: [QueryDerivedTable { QueryExpression: { } inner }] })
        {
            return ReasonForQuery(inner, catalog, isKeyset);
        }

        return isKeyset && IsHeapWithoutUniqueIndex(specification, catalog) ? "a table with no unique index" : null;
    }

    private static bool IsHeapWithoutUniqueIndex(QuerySpecification specification, DatabaseCatalog catalog) =>
        specification.FromClause is { } from && from.TableReferences.SelectMany(JoinedTables).Any(named =>
            catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is { Kind: CatalogTableKind.Table } table
            && table.Indexes.All(index => !index.IsUnique && !index.IsClustered));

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
            Found |= _subqueryDepth == 0 && (node.OverClause is not null || AggregateNames.Contains(node.FunctionName.Value));
            base.ExplicitVisit(node);
        }
    }
}
