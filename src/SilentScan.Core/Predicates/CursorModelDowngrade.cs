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

        if (isKeyset || definition.Select is not { WithCtesAndXmlNamespaces: null, QueryExpression: QuerySpecification specification })
        {
            return null;
        }

        if (specification.FromClause?.TableReferences.SelectMany(JoinedSources).Select(RowSourceName)
                .FirstOrDefault(name => name is not null and not "VALUES") is { } generator)
        {
            return IsHeapWithoutUniqueIndex(specification, catalog)
                ? (declared, $"{generator} joined to a table with no unique index", "STATIC read-only snapshot")
                : (declared, $"{generator} joined into the query", "KEYSET cursor");
        }

        var ordering = OrdersWithoutSupportingIndex(specification, catalog) ? "an ORDER BY no index supports" : null;
        var operation = LimitsRows(specification) ? "TOP or OFFSET" : ordering;
        if (operation is null)
        {
            return null;
        }

        return IsHeapWithoutUniqueIndex(specification, catalog)
            ? (declared, $"{operation} on a table with no unique index", "STATIC read-only snapshot")
            : (declared, operation, "KEYSET cursor");
    }

    private static bool LimitsRows(QuerySpecification specification) =>
        specification.OffsetClause is not null
        || specification.TopRowFilter is { } top && !(top.Percent && TopPercentLiteralHelper.IsHundredPercentLiteral(top.Expression))
        || specification.FromClause is { TableReferences: [QueryDerivedTable { QueryExpression: QuerySpecification inner }] } && LimitsRows(inner);

    private static bool OrdersWithoutSupportingIndex(QuerySpecification specification, DatabaseCatalog catalog)
    {
        if (specification is not { TopRowFilter: null, OffsetClause: null, OrderByClause: { } order, FromClause.TableReferences: [var source] })
        {
            return false;
        }

        var references = JoinedTables(source).ToList();
        var tables = references
            .Select(named => (Reference: named, Table: catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject)))))
            .Where(pair => pair.Table is { Kind: CatalogTableKind.Table })
            .ToList();
        if (tables.Count == 0 || tables.Count != references.Count || (source is not NamedTableReference && tables.Count < 2))
        {
            return false;
        }

        var conjuncts = PinningConjunct.From(specification.WhereClause?.SearchCondition);
        var pinnable = new List<NamedTableReference>();
        if (SingleRowKeyPinning.CollectPinnableTables(source, pinnable, conjuncts, catalog.IdentifierComparer)
            && SingleRowKeyPinning.PinsAtMostOneRow(pinnable, conjuncts, new HashSet<string>(catalog.IdentifierComparer), catalog))
        {
            return false;
        }

        var equalities = new EqualityCollector(catalog.IdentifierComparer);
        source.Accept(equalities);
        specification.WhereClause?.Accept(equalities);

        var ordered = new List<(int Table, string Name, bool Descending)>();
        foreach (var element in order.OrderByElements)
        {
            if (element.Expression is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., var column] } reference)
            {
                return false;
            }

            var owners = Enumerable.Range(0, tables.Count)
                .Where(i => Qualifies(reference, tables[i].Reference, catalog.IdentifierComparer)
                    && tables[i].Table!.Columns.Any(known => catalog.IdentifierComparer.Equals(known.Name, column.Value)))
                .ToList();
            if (owners is not [var owner])
            {
                return false;
            }

            if (equalities.Fixed.Contains(column.Value))
            {
                continue;
            }

            if (tables.Count > 1 && equalities.Joined.Contains(column.Value))
            {
                return false;
            }

            ordered.Add((owner, column.Value, element.SortOrder == SortOrder.Descending));
        }

        if (ordered.Count == 0 || ordered.Exists(column => column.Table != ordered[0].Table))
        {
            return false;
        }

        var columns = ordered.Select(column => (Name: (string?)column.Name, column.Descending)).ToList();
        var indexes = tables[ordered[0].Table].Table!.Indexes;
        return tables.Count == 1
            ? !indexes.Any(index => IndexSupportsOrder(index, columns, catalog.IdentifierComparer, allowPrefixSkip: specification.WhereClause is not null))
            : !indexes.Any(index => IsActiveBTreeIndex(index) && index.KeyColumns.Count > 0 && catalog.IdentifierComparer.Equals(index.KeyColumns[0], ordered[0].Name));
    }

    private static bool Qualifies(ColumnReferenceExpression reference, NamedTableReference table, StringComparer comparer) =>
        reference.MultiPartIdentifier.Identifiers is not [.., var qualifier, _]
        || comparer.Equals(qualifier.Value, table.Alias?.Value ?? table.SchemaObject.BaseIdentifier.Value);

    private sealed class EqualityCollector(StringComparer comparer) : TSqlFragmentVisitor
    {
        public HashSet<string> Fixed { get; } = new(comparer);

        public HashSet<string> Joined { get; } = new(comparer);

        public override void Visit(BooleanComparisonExpression node)
        {
            if (node.ComparisonType != BooleanComparisonType.Equals)
            {
                return;
            }

            Record(node.FirstExpression, node.SecondExpression);
            Record(node.SecondExpression, node.FirstExpression);
        }

        private void Record(ScalarExpression column, ScalarExpression other)
        {
            if (column is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., var name] })
            {
                (other is Literal or VariableReference ? Fixed : Joined).Add(name.Value);
            }
        }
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
        if (select.WithCtesAndXmlNamespaces is { } with)
        {
            return select.QueryExpression is QuerySpecification { FromClause.TableReferences: [NamedTableReference { SchemaObject: { SchemaIdentifier: null, BaseIdentifier.Value: var name } }] } outer
                && with.CommonTableExpressions is [{ QueryExpression: QuerySpecification { FromClause.TableReferences: [var source] } } only]
                && catalog.IdentifierComparer.Equals(only.ExpressionName.Value, name)
                && RowSourceName(source) is { } generator
                && outer.WhereClause is null
                    ? $"{generator} as the row source"
                    : null;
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

        if (specification.FromClause.TableReferences is [var source] && RowSourceName(source) is { } generator)
        {
            return $"{generator} as the row source";
        }

        if (specification.FromClause.TableReferences.SelectMany(JoinedTables).Any(named => IsTriggerPseudoTable(named, catalog)))
        {
            return "the inserted or deleted table";
        }

        return isKeyset && IsHeapWithoutUniqueIndex(specification, catalog) ? "a table with no unique index" : null;
    }

    private static bool IsTriggerPseudoTable(NamedTableReference named, DatabaseCatalog catalog) =>
        named.SchemaObject is { SchemaIdentifier: null, BaseIdentifier.Value: var name }
        && (name.Equals("inserted", StringComparison.OrdinalIgnoreCase) || name.Equals("deleted", StringComparison.OrdinalIgnoreCase))
        && catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is null;

    private static string? RowSourceName(TableReference source)
    {
        if (source is OpenJsonTableReference)
        {
            return "OPENJSON";
        }

        if (source is InlineDerivedTable)
        {
            return "VALUES";
        }

        var function = source switch
        {
            GlobalFunctionTableReference global => global.Name.Value,
            SchemaObjectFunctionTableReference { SchemaObject: { SchemaIdentifier: null } name } => name.BaseIdentifier.Value,
            BuiltInFunctionTableReference builtIn => builtIn.Name.Value,
            _ => null,
        };

        return RowGeneratorFunctions.FirstOrDefault(generator => generator.Equals(function, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] RowGeneratorFunctions = ["STRING_SPLIT", "GENERATE_SERIES"];

    private static bool IsHeapWithoutUniqueIndex(QuerySpecification specification, DatabaseCatalog catalog) =>
        specification.FromClause is { } from && from.TableReferences.SelectMany(JoinedTables).Any(named =>
            catalog.Find(catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(named.SchemaObject))) is { Kind: CatalogTableKind.Table } table
            && table.Indexes.All(index => !IsActiveBTreeIndex(index) || (!index.IsUnique && !index.IsClustered)));

    private static IEnumerable<NamedTableReference> JoinedTables(TableReference reference) => JoinedSources(reference).OfType<NamedTableReference>();

    private static IEnumerable<TableReference> JoinedSources(TableReference reference) => reference switch
    {
        QualifiedJoin join => JoinedSources(join.FirstTableReference).Concat(JoinedSources(join.SecondTableReference)),
        UnqualifiedJoin join => JoinedSources(join.FirstTableReference).Concat(JoinedSources(join.SecondTableReference)),
        JoinParenthesisTableReference parenthesis => JoinedSources(parenthesis.Join),
        _ => [reference],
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
