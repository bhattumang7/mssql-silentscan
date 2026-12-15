using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;

namespace SilentScan.Core.Predicates;

public static class IndexHintScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<IndexHintFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<IndexHintFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.HintedIndexName, StringComparer.OrdinalIgnoreCase),
        ];


    internal sealed class Rule(string sourcePath, DatabaseCatalog catalog) : IModuleRule
    {
        public List<IndexHintFinding> Findings { get; } = [];

        private readonly Stack<List<BooleanExpression>> _outerConditions = new();

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (!IsUnsatisfiable(node.WhereClause?.SearchCondition, scopeChain, walker))
            {
                Inspect(node, node.FromClause, node.WhereClause?.SearchCondition, node.HavingClause?.SearchCondition, walker.CurrentCteRelations());
            }

            var pushed = new List<BooleanExpression>();
            if (node.WhereClause?.SearchCondition is { } w)
            {
                pushed.Add(w);
            }

            if (node.HavingClause?.SearchCondition is { } h)
            {
                pushed.Add(h);
            }

            _outerConditions.Push(pushed);
        }

        public void OnLeaveQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (_outerConditions.Count > 0)
            {
                _outerConditions.Pop();
            }
        }

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var spec = node.UpdateSpecification;
            if (IsUnsatisfiable(spec.WhereClause?.SearchCondition, scopeChain, walker))
            {
                return;
            }

            var (byAlias, ordered) = FromScopeResolver.ResolveForDataModification(spec.Target, spec.FromClause, ResolutionContext(walker));
            InspectResolved(spec, byAlias, ordered, spec.FromClause, spec.WhereClause?.SearchCondition, spec.Target);
        }

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker)
        {
            var spec = node.DeleteSpecification;
            if (IsUnsatisfiable(spec.WhereClause?.SearchCondition, scopeChain, walker))
            {
                return;
            }

            var (byAlias, ordered) = FromScopeResolver.ResolveForDataModification(spec.Target, spec.FromClause, ResolutionContext(walker));
            InspectResolved(spec, byAlias, ordered, spec.FromClause, spec.WhereClause?.SearchCondition, spec.Target);
        }

        private static bool IsUnsatisfiable(BooleanExpression? whereCondition, ScopeChain scopeChain, ModuleWalker walker) =>
            PredicateSurvivalAnalyzer.IsUnsatisfiable(whereCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain));

        private FromScopeResolver.ResolutionContext ResolutionContext(ModuleWalker walker) =>
            new(catalog, EmptyResolvedViews, sourcePath, Ledger: null, walker.CurrentCteRelations(), ProcScope: null);

        private void Inspect(
            TSqlFragment statement,
            FromClause? fromClause,
            BooleanExpression? whereCondition,
            BooleanExpression? havingCondition,
            IReadOnlyDictionary<string, ResolvedRelation> cteRelations)
        {
            if (fromClause is null)
            {
                return;
            }

            var (byAlias, ordered) = FromScopeResolver.Resolve(fromClause, catalog, EmptyResolvedViews, sourcePath, ledger: null, cteRelations, procScope: null);
            InspectResolved(statement, byAlias, ordered, fromClause, whereCondition, target: null, havingCondition);
        }

        private void InspectResolved(
            TSqlFragment statement,
            IReadOnlyDictionary<string, ScopeEntry> byAlias, IReadOnlyList<ScopeEntry> ordered,
            FromClause? fromClause, BooleanExpression? whereCondition, TableReference? target,
            BooleanExpression? havingCondition = null)
        {
            var scopeChain = new List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)> { (byAlias, ordered) };

            var joinNodes = fromClause is null ? [] : fromClause.TableReferences.SelectMany(PredicateTreeWalker.FlattenJoinNodes).ToList();

            var anyReferencedColumns = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(catalog));
            var referenceVisitor = new BaseColumnResolver.ColumnReferenceCollector(sourcePath, scopeChain, anyReferencedColumns, catalog);
            var seekableColumns = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(catalog));
            var seekableVisitor = new SeekableReferenceVisitor(
                new BaseColumnResolver.ColumnReferenceCollector(sourcePath, scopeChain, seekableColumns, catalog));
            foreach (var condition in joinNodes.Select(join => join.SearchCondition)
                .Append(whereCondition)
                .Append(havingCondition)
                .OfType<BooleanExpression>())
            {
                condition.Accept(referenceVisitor);
                condition.Accept(seekableVisitor);
            }

            if (_outerConditions.Count > 0)
            {
                var outerColumnNames = new HashSet<string>(catalog.IdentifierComparer);
                var outerNameVisitor = new SeekableReferenceVisitor(new OuterColumnNameCollector(outerColumnNames));
                foreach (var outerList in _outerConditions)
                {
                    foreach (var outerCond in outerList)
                    {
                        outerCond.Accept(outerNameVisitor);
                    }
                }

                if (outerColumnNames.Count > 0)
                {
                    foreach (var relation in ordered.Select(entry => entry.Relation))
                    {
                        if (relation.QualifiedName is not { } relName)
                        {
                            continue;
                        }

                        foreach (var colName in outerColumnNames.Where(colName => relation.FindColumn(colName, catalog.IdentifierComparer) is not null))
                        {
                            anyReferencedColumns.Add((relName, colName));
                            seekableColumns.Add((relName, colName));
                        }
                    }
                }
            }

            var statementColumns = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(catalog));
            statement.Accept(new BaseColumnResolver.ColumnReferenceCollector(sourcePath, scopeChain, statementColumns, catalog));
            var wildcardDetector = new WildcardDetector();
            statement.Accept(wildcardDetector);

            var namedTables = (fromClause is null ? [] : fromClause.TableReferences.SelectMany(PredicateTreeWalker.FlattenNamedTables))
                .Concat(target is NamedTableReference targetNamed ? [targetNamed] : [])
                .ToList();

            foreach (var namedTable in namedTables)
            {
                InspectNamedTable(
                    namedTable, byAlias, new References(anyReferencedColumns, seekableColumns), statementColumns, wildcardDetector.Found,
                    (statement as QuerySpecification)?.OrderByClause);
            }
        }

        private sealed class OuterColumnNameCollector(HashSet<string> names) : TSqlFragmentVisitor
        {
            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                if (node.MultiPartIdentifier?.Identifiers.Count > 0)
                {
                    names.Add(node.MultiPartIdentifier.Identifiers[^1].Value);
                }
            }
        }

        private sealed record References(
            HashSet<(string Table, string Column)> Any, HashSet<(string Table, string Column)> Seekable);

        private void InspectNamedTable(
            NamedTableReference namedTable, IReadOnlyDictionary<string, ScopeEntry> byAlias,
            References references, HashSet<(string Table, string Column)> statementColumns, bool hasWildcard,
            OrderByClause? orderBy)
        {
            var indexHints = namedTable.TableHints.OfType<IndexTableHint>().ToList();
            if (indexHints.Count == 0)
            {
                return;
            }

            var alias = Common.SchemaObjectNameHelper.AliasOf(namedTable);
            if (!byAlias.TryGetValue(alias, out var entry) || entry.IsViewLayer || entry.Relation.QualifiedName is not { } qualifiedName)
            {
                return;
            }

            var table = catalog.Find(qualifiedName);
            if (table is null || table.Kind != CatalogTableKind.Table)
            {
                return;
            }

            foreach (var hint in indexHints)
            {
                InspectHint(hint, table, references, statementColumns, hasWildcard, OrderingColumnOf(orderBy, alias, byAlias.Count == 1));
            }
        }

        private static string? OrderingColumnOf(OrderByClause? orderBy, string alias, bool isOnlySource)
        {
            if (orderBy is not { OrderByElements.Count: > 0 } || orderBy.OrderByElements[0].Expression is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers: var identifiers })
            {
                return null;
            }

            return identifiers.Count switch
            {
                >= 2 when string.Equals(identifiers[^2].Value, alias, StringComparison.OrdinalIgnoreCase) => identifiers[^1].Value,
                1 when isOnlySource => identifiers[0].Value,
                _ => null,
            };
        }

        private void InspectHint(
            IndexTableHint hint, CatalogTable table,
            References references, HashSet<(string Table, string Column)> statementColumns, bool hasWildcard,
            string? orderingColumn)
        {
            foreach (var value in hint.IndexValues)
            {
                var hintedId = value.ValueExpression is IntegerLiteral literal && int.TryParse(literal.Value, CultureInfo.InvariantCulture, out var id) ? id : (int?)null;
                if (FindKeyedIndex(table, value.Identifier?.Value, hintedId) is not { Name: { } indexName } matchedIndex)
                {
                    continue;
                }

                var leadingColumn = matchedIndex.KeyColumns[0];
                if (orderingColumn is not null && catalog.IdentifierComparer.Equals(orderingColumn, leadingColumn))
                {
                    continue;
                }

                if (SeekPrefixWalker.WalkBound(matchedIndex, column => references.Seekable.Contains((table.QualifiedName, column))).Accepted.Count == 0
                    && (references.Any.Contains((table.QualifiedName, leadingColumn))
                        ? table.FindColumn(leadingColumn, catalog.IdentifierComparer) is not { IsComputed: true }
                        : !IsCoveringScanWithNoPredicate(matchedIndex, table, references.Any, statementColumns, hasWildcard)))
                {
                    Findings.Add(new IndexHintFinding(
                        IndexHintFindingKind.HintedIndexNotSeekable, table.QualifiedName, indexName, leadingColumn,
                        sourcePath, hint.StartLine, hint.StartColumn, HintedIndexId: hintedId));
                }
            }
        }


        private CatalogIndex? FindKeyedIndex(CatalogTable table, string? hintedName, int? hintedId) =>
            table.Indexes.FirstOrDefault(i => i.KeyColumns.Count > 0 && !i.IsDisabled
                && (hintedId is { } id
                    ? i.IndexId == id || id == 1 && i.IsClustered && !i.IsColumnstore
                    : catalog.IdentifierComparer.Equals(i.Name, hintedName)));

        private bool IsCoveringScanWithNoPredicate(
            CatalogIndex index, CatalogTable table,
            HashSet<(string Table, string Column)> anyReferencedColumns, HashSet<(string Table, string Column)> statementColumns, bool hasWildcard)
        {
            var comparer = catalog.IdentifierComparer;
            if (hasWildcard || anyReferencedColumns.Any(c => comparer.Equals(c.Table, table.QualifiedName)))
            {
                return false;
            }

            var covered = index.KeyColumns
                .Concat(index.IncludedColumns)
                .Concat(table.Indexes.Where(i => i.IsClustered && !i.IsColumnstore).SelectMany(i => i.KeyColumns))
                .ToHashSet(comparer);

            return statementColumns
                .Where(c => comparer.Equals(c.Table, table.QualifiedName))
                .All(c => covered.Contains(c.Column));
        }

        private sealed class WildcardDetector : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }

            public override void ExplicitVisit(SelectStarExpression node) => Found = true;
        }
    }
}
