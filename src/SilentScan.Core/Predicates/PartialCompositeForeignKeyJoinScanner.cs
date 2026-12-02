using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class PartialCompositeForeignKeyJoinScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public sealed record CompositeForeignKey(
        string ConstraintName,
        string ParentTableQualifiedName,
        string ReferencedTableQualifiedName,
        IReadOnlyList<ForeignKeyColumnPair> Pairs);

    public static IReadOnlyList<CompositeForeignKey> BuildCompositeForeignKeys(DatabaseCatalog catalog) =>
        [.. catalog.ForeignKeys
            .GroupBy(fk => $"{fk.ParentTableQualifiedName}\u001f{fk.ConstraintName}", catalog.IdentifierComparer)
            .Where(g => g.Count() >= 2)
            .Select(g => new CompositeForeignKey(
                g.First().ConstraintName,
                g.First().ParentTableQualifiedName,
                g.First().ReferencedTableQualifiedName,
                [.. g.Select(fk => new ForeignKeyColumnPair(fk.ParentColumnName, fk.ReferencedColumnName))]))];

    public static IReadOnlyList<PartialCompositeForeignKeyJoinFinding> Scan(
        SqlParseResult parseResult, DatabaseCatalog catalog, IReadOnlyList<CompositeForeignKey> compositeForeignKeys)
    {
        if (compositeForeignKeys.Count == 0)
        {
            return [];
        }

        var rule = CreateRule(parseResult.SourcePath, catalog, compositeForeignKeys);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
        return Harvest(rule);
    }

    internal static Rule CreateRule(string sourcePath, DatabaseCatalog catalog, IReadOnlyList<CompositeForeignKey> compositeForeignKeys) =>
        new(sourcePath, catalog, compositeForeignKeys);

    internal static IReadOnlyList<PartialCompositeForeignKeyJoinFinding> Harvest(Rule rule) =>
        [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];

    internal sealed record Equality(ScalarExpression FirstExpression, ScalarExpression SecondExpression);

    private sealed record FromScope(
        ScopeChain ScopeChain, RestrictingJoinConditions Restrictions, IReadOnlyList<Equality> StatementWide, IReadOnlyList<Equality> Filtering,
        IReadOnlyList<(string Alias, string Table)> BaseTables);

    private sealed record Orientation(bool Honoured, PartialCompositeForeignKeyJoinFinding? Partial);

    internal sealed class Rule(string sourcePath, DatabaseCatalog databaseCatalog, IReadOnlyList<CompositeForeignKey> compositeForeignKeys) : VariableTrackingModuleRule(databaseCatalog), IModuleRule
    {
        private readonly DatabaseCatalog catalog = databaseCatalog;

        private readonly ChildRowPinning pinning = new(sourcePath, databaseCatalog);

        private readonly DirectColumnResolver directColumns = new(databaseCatalog);

        public List<PartialCompositeForeignKeyJoinFinding> Findings { get; } = [];

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker) =>
            InspectFromClause(node.FromClause, node.WhereClause, walker.CurrentCteRelations(), walker);

        public void OnEnterUpdateStatementScope(UpdateStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            InspectFromClause(node.UpdateSpecification.FromClause, node.UpdateSpecification.WhereClause, walker.CurrentCteRelations(), walker);

        public void OnEnterDeleteStatementScope(DeleteStatement node, ScopeChain scopeChain, ModuleWalker walker) =>
            InspectFromClause(node.DeleteSpecification.FromClause, node.DeleteSpecification.WhereClause, walker.CurrentCteRelations(), walker);

        private void InspectFromClause(FromClause? fromClause, WhereClause? whereClause, IReadOnlyDictionary<string, ResolvedRelation> cteRelations, ModuleWalker walker)
        {
            if (fromClause is null)
            {
                return;
            }

            var (byAlias, ordered) = FromScopeResolver.Resolve(fromClause, catalog, EmptyResolvedViews, sourcePath, ledger: null, cteRelations, procScope: null);
            if (byAlias.Count == 0)
            {
                return;
            }

            var scopeChain = new List<(IReadOnlyDictionary<string, ScopeEntry> ByAlias, IReadOnlyList<ScopeEntry> Ordered)>
            {
                (byAlias, ordered),
            };
            scopeChain.AddRange(walker.CurrentScopeChain().Skip(1));

            if (PredicateSurvivalAnalyzer.IsUnsatisfiable(whereClause?.SearchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
            {
                return;
            }

            var joinNodes = fromClause.TableReferences.SelectMany(PredicateTreeWalker.FlattenJoinNodes).ToList();
            if (joinNodes.Count == 0 && fromClause.TableReferences.Count < 2)
            {
                return;
            }

            var statementWideEqualities = Equalities(joinNodes
                .SelectMany(j => PredicateTreeWalker.FlattenAnd(j.SearchCondition))
                .Concat(PredicateTreeWalker.FlattenAnd(whereClause?.SearchCondition)));

            var filteringEqualities = Equalities(joinNodes
                .Where(j => j.QualifiedJoinType == QualifiedJoinType.Inner)
                .SelectMany(j => PredicateTreeWalker.FlattenAnd(j.SearchCondition))
                .Concat(PredicateTreeWalker.FlattenAnd(whereClause?.SearchCondition)));

            var scope = new FromScope(
                scopeChain,
                new RestrictingJoinConditions(catalog, scopeChain, joinNodes, whereClause?.SearchCondition),
                statementWideEqualities,
                filteringEqualities,
                BaseTablesOf(byAlias));

            var directlyJoinedTablePairs = new HashSet<(string, string)>(TableColumnKeyComparer.For(catalog));
            foreach (var join in joinNodes)
            {
                InspectJoin(join, byAlias, scope, directlyJoinedTablePairs);
            }

            InspectCommaJoins(scope, directlyJoinedTablePairs, fromClause);
        }

        private List<(string Alias, string Table)> BaseTablesOf(IReadOnlyDictionary<string, ScopeEntry> byAlias) =>
            [.. byAlias
                .Where(e => !e.Value.IsViewLayer && e.Value.Relation.QualifiedName is { } name && catalog.Find(name)?.Kind == CatalogTableKind.Table)
                .Select(e => (Alias: e.Key, Table: e.Value.Relation.QualifiedName!))];

        private List<Equality> Equalities(IEnumerable<BooleanExpression> conjuncts) =>
            [.. conjuncts.Select(AsEquality).OfType<Equality>()];

        private Equality? AsEquality(BooleanExpression conjunct) => conjunct switch
        {
            BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } comparison =>
                new Equality(comparison.FirstExpression, comparison.SecondExpression),
            DistinctPredicate { IsNot: true } distinct => new Equality(distinct.FirstExpression, distinct.SecondExpression),
            BooleanBinaryExpression when NullSafeEqualityIdiom.TryMatch(conjunct, catalog.IdentifierComparer, out var first, out var second) =>
                new Equality(first, second),
            _ => null,
        };

        private void InspectJoin(
            QualifiedJoin join,
            IReadOnlyDictionary<string, ScopeEntry> byAlias,
            FromScope scope,
            HashSet<(string, string)> directlyJoinedTablePairs)
        {
            var joinEqualities = Equalities(PredicateTreeWalker.FlattenAnd(join.SearchCondition));
            var direct = join.FirstTableReference is NamedTableReference && join.SecondTableReference is NamedTableReference;

            var secondTables = BaseTablesUnder(join.SecondTableReference, byAlias).ToList();
            var tablePairs = BaseTablesUnder(join.FirstTableReference, byAlias)
                .SelectMany(_ => secondTables, (first, second) => (First: first, Second: second))
                .Where(pair => direct || IsCoveredBy(pair.First, pair.Second, scope, joinEqualities))
                .ToList();

            foreach (var (first, second) in tablePairs)
            {
                directlyJoinedTablePairs.Add(NormalizedPair(first.Table, second.Table));

                foreach (var fk in FindCandidateForeignKeys(first.Table, second.Table))
                {
                    var orientations = Orient(fk, first, second)
                        .Select(sides => Evaluate(fk, sides, scope, joinEqualities, [.. joinEqualities, .. scope.Filtering], join.StartLine, join.StartColumn));
                    if (PartialUnlessHonoured(orientations) is { } finding)
                    {
                        Findings.Add(finding);
                    }
                }
            }
        }

        private IEnumerable<(string Alias, string Table)> BaseTablesUnder(
            TableReference tableReference, IReadOnlyDictionary<string, ScopeEntry> byAlias) => tableReference switch
            {
                JoinTableReference nested => BaseTablesUnder(nested.FirstTableReference, byAlias)
                    .Concat(BaseTablesUnder(nested.SecondTableReference, byAlias)),
                JoinParenthesisTableReference parenthesis => BaseTablesUnder(parenthesis.Join, byAlias),
                NamedTableReference named when ResolveDirectBaseTable(named, byAlias) is { } table =>
                    [(named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value, table)],
                _ => [],
            };

        private bool IsCoveredBy(
            (string Alias, string Table) first, (string Alias, string Table) second, FromScope scope, IReadOnlyList<Equality> equalities) =>
            FindCandidateForeignKeys(first.Table, second.Table)
                .Any(fk => Orient(fk, first, second).Any(sides => CoveredPairs(fk, sides, scope, equalities).Count > 0));

        private List<ForeignKeyColumnPair> CoveredPairs(
            CompositeForeignKey fk, JoinSides sides, FromScope scope, IReadOnlyList<Equality> equalities) =>
            [.. fk.Pairs.Where(p => equalities.Any(equality => PredicateCoversPair(equality, scope.ScopeChain, sides, p)))];

        private static PartialCompositeForeignKeyJoinFinding? PartialUnlessHonoured(IEnumerable<Orientation> orientations)
        {
            var evaluated = orientations.ToList();
            return evaluated.Exists(o => o.Honoured)
                ? null
                : evaluated.Select(o => o.Partial).OfType<PartialCompositeForeignKeyJoinFinding>().MaxBy(f => f.MatchedColumnPairs.Count);
        }

        private IEnumerable<JoinSides> Orient(CompositeForeignKey fk, (string Alias, string Table) first, (string Alias, string Table) second)
        {
            if (Eq(fk.ParentTableQualifiedName, first.Table) && Eq(fk.ReferencedTableQualifiedName, second.Table))
            {
                yield return new JoinSides(first.Alias, first.Table, second.Alias, second.Table);
            }

            if (Eq(fk.ParentTableQualifiedName, second.Table) && Eq(fk.ReferencedTableQualifiedName, first.Table))
            {
                yield return new JoinSides(second.Alias, second.Table, first.Alias, first.Table);
            }
        }

        private void InspectCommaJoins(
            FromScope scope,
            HashSet<(string, string)> directlyJoinedTablePairs,
            FromClause fromClause)
        {
            var baseTables = scope.BaseTables;
            var aliasPairs =
                from i in Enumerable.Range(0, baseTables.Count)
                from j in Enumerable.Range(i + 1, baseTables.Count - i - 1)
                where !directlyJoinedTablePairs.Contains(NormalizedPair(baseTables[i].Table, baseTables[j].Table))
                select (First: baseTables[i], Second: baseTables[j]);

            foreach (var sameTables in aliasPairs.GroupBy(p => NormalizedPair(p.First.Table, p.Second.Table), TableColumnKeyComparer.For(catalog)))
            {
                foreach (var fk in FindCandidateForeignKeys(sameTables.Key.Item1, sameTables.Key.Item2))
                {
                    var finding = sameTables
                        .Select(pair => PartialUnlessHonoured(Orient(fk, pair.First, pair.Second)
                            .Select(sides => Evaluate(fk, sides, scope, scope.StatementWide, scope.Filtering, fromClause.StartLine, fromClause.StartColumn))))
                        .FirstOrDefault(f => f is not null);
                    if (finding is not null)
                    {
                        Findings.Add(finding);
                    }
                }
            }
        }

        private Orientation Evaluate(
            CompositeForeignKey fk,
            JoinSides sides,
            FromScope scope,
            IReadOnlyList<Equality> localEqualities,
            IReadOnlyList<Equality> pinningEqualities,
            int line, int column)
        {
            var equalities = GraphBetween(sides, scope);
            var notEquated = fk.Pairs.Where(p => !IsEquated(fk, sides, p, equalities)).ToList();
            var pinned = notEquated.Where(p => IsPinnedByChildRowExpression(fk, sides, p, equalities, pinningEqualities, scope.ScopeChain)).ToList();
            var missingEverywhere = notEquated.Except(pinned).ToList();
            if (missingEverywhere.Count == 0)
            {
                return new Orientation(Honoured: true, Partial: null);
            }

            var coveredLocally = CoveredPairs(fk, sides, scope, localEqualities);
            if (coveredLocally.Count == 0)
            {
                return new Orientation(Honoured: false, Partial: null);
            }

            if (IsSuppressedByUniqueIndex(fk, sides, [.. coveredLocally, .. pinned], equalities, scope.StatementWide))
            {
                return new Orientation(Honoured: true, Partial: null);
            }

            if (LinksAnotherChildToTheKey(fk, sides, scope))
            {
                return new Orientation(Honoured: false, Partial: null);
            }

            return new Orientation(Honoured: false, new PartialCompositeForeignKeyJoinFinding(
                fk.ConstraintName, fk.ParentTableQualifiedName, fk.ReferencedTableQualifiedName,
                fk.Pairs, coveredLocally, missingEverywhere, sourcePath, line, column));
        }

        private ColumnEqualityGraph GraphBetween(JoinSides sides, FromScope scope)
        {
            var graph = new ColumnEqualityGraph(sourcePath, catalog, scope.ScopeChain);
            foreach (var equality in Equalities(scope.Restrictions.Between(sides.ParentAlias, sides.ReferencedAlias)))
            {
                graph.Equate(equality.FirstExpression, equality.SecondExpression);
            }

            return graph;
        }

        private bool IsEquated(
            CompositeForeignKey fk, JoinSides sides, ForeignKeyColumnPair pair, ColumnEqualityGraph graph, string? withoutAlias = null) =>
            graph.Connects(
                new ColumnNode(sides.ReferencedAlias, pair.ReferencedColumnName), new ColumnNode(sides.ParentAlias, pair.ParentColumnName),
                ReferencedType(fk, pair.ReferencedColumnName), withoutAlias);

        private bool LinksAnotherChildToTheKey(CompositeForeignKey fk, JoinSides sides, FromScope scope) =>
            scope.BaseTables
                .Where(t => Eq(t.Table, sides.ParentTable)
                    && !directColumns.SameAlias(t.Alias, sides.ParentAlias)
                    && !directColumns.SameAlias(t.Alias, sides.ReferencedAlias))
                .Select(other => sides with { ParentAlias = other.Alias })
                .Any(other =>
                {
                    var graph = GraphBetween(other, scope);
                    return fk.Pairs.All(p => IsEquated(fk, other, p, graph))
                        && !fk.Pairs.All(p => IsEquated(fk, other, p, graph, sides.ParentAlias));
                });

        private SqlType? ReferencedType(CompositeForeignKey fk, string column) =>
            catalog.Find(fk.ReferencedTableQualifiedName)?.Columns.FirstOrDefault(c => catalog.IdentifierComparer.Equals(c.Name, column))?.Type;

        private bool IsPinnedByChildRowExpression(
            CompositeForeignKey fk, JoinSides sides, ForeignKeyColumnPair pair, ColumnEqualityGraph equalities,
            IReadOnlyList<Equality> pinningEqualities, ScopeChain scopeChain)
        {
            var key = new ColumnNode(sides.ReferencedAlias, pair.ReferencedColumnName);
            var keyType = ReferencedType(fk, pair.ReferencedColumnName);
            var context = new ChildRowPinning.Context(
                sides.ParentAlias, keyType, scopeChain, VariableTypes, NeedsAChildColumn: Eq(sides.ParentTable, sides.ReferencedTable));
            return pinningEqualities.Any(e => pinning.Pins(
                e.FirstExpression, e.SecondExpression,
                expression => equalities.Identify(expression) is { } node && equalities.Reaches(key, node, keyType),
                context));
        }

        private bool IsSuppressedByUniqueIndex(
            CompositeForeignKey fk,
            JoinSides sides,
            IReadOnlyList<ForeignKeyColumnPair> coveredLocally,
            ColumnEqualityGraph equalities,
            IReadOnlyList<Equality> statementWideEqualities)
        {
            var referencedTable = catalog.Find(fk.ReferencedTableQualifiedName);
            if (referencedTable is null)
            {
                return false;
            }

            var uniqueIndexes = referencedTable.Indexes.Where(i => i.IsUnique && !i.IsFiltered && !i.IsDisabled && i.KeyColumns.Count > 0).ToList();
            var fixedValues = FixedValueColumns(statementWideEqualities, equalities);
            var usedReferencedColumns = new HashSet<string>(coveredLocally.Select(p => p.ReferencedColumnName), catalog.IdentifierComparer);
            foreach (var keyColumn in uniqueIndexes.SelectMany(i => i.KeyColumns).Distinct(catalog.IdentifierComparer))
            {
                var key = new ColumnNode(sides.ReferencedAlias, keyColumn);
                var keyType = ReferencedType(fk, keyColumn);
                if (fixedValues.Exists(f => equalities.Reaches(key, f.Column, keyType) && ChildRowPinning.ValueKeepsKeyEquality(keyType, f.Value, VariableTypes)))
                {
                    usedReferencedColumns.Add(keyColumn);
                }
            }

            return uniqueIndexes.Exists(i => i.KeyColumns.All(usedReferencedColumns.Contains));
        }

        private static List<(ColumnNode Column, ScalarExpression Value)> FixedValueColumns(
            IReadOnlyList<Equality> equalities, ColumnEqualityGraph graph)
        {
            var fixedValues = new List<(ColumnNode Column, ScalarExpression Value)>();
            foreach (var equality in equalities)
            {
                foreach (var (columnSide, valueSide) in new[] { (equality.FirstExpression, equality.SecondExpression), (equality.SecondExpression, equality.FirstExpression) })
                {
                    if (valueSide is VariableReference or Literal && graph.Identify(columnSide) is { } column)
                    {
                        fixedValues.Add((column, valueSide));
                    }
                }
            }

            return fixedValues;
        }

        private bool PredicateCoversPair(Equality predicate, ScopeChain scopeChain, JoinSides sides, ForeignKeyColumnPair pair)
        {
            var left = directColumns.Resolve(predicate.FirstExpression, scopeChain);
            var right = directColumns.Resolve(predicate.SecondExpression, scopeChain);
            if (left is null || right is null)
            {
                return false;
            }

            return (Matches(left, sides.ParentAlias, pair.ParentColumnName) && Matches(right, sides.ReferencedAlias, pair.ReferencedColumnName))
                || (Matches(left, sides.ReferencedAlias, pair.ReferencedColumnName) && Matches(right, sides.ParentAlias, pair.ParentColumnName));
        }

        private bool Matches(DirectColumn resolved, string alias, string column) =>
            directColumns.SameAlias(resolved.Alias, alias)
            && catalog.IdentifierComparer.Equals(resolved.Column, column);

        private string? ResolveDirectBaseTable(TableReference tableReference, IReadOnlyDictionary<string, ScopeEntry> byAlias)
        {
            if (tableReference is not NamedTableReference named)
            {
                return null;
            }

            var alias = named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value;
            return byAlias.TryGetValue(alias, out var entry)
                && !entry.IsViewLayer
                && entry.Relation.QualifiedName is { } qualifiedName
                && catalog.Find(qualifiedName) is { Kind: CatalogTableKind.Table }
                ? qualifiedName
                : null;
        }

        private IEnumerable<CompositeForeignKey> FindCandidateForeignKeys(string tableA, string tableB) =>
            compositeForeignKeys.Where(fk =>
                (Eq(fk.ParentTableQualifiedName, tableA) && Eq(fk.ReferencedTableQualifiedName, tableB))
                || (Eq(fk.ParentTableQualifiedName, tableB) && Eq(fk.ReferencedTableQualifiedName, tableA)));

        private bool Eq(string a, string b) => catalog.IdentifierComparer.Equals(a, b);

        private (string, string) NormalizedPair(string a, string b) =>
            catalog.IdentifierComparer.Compare(a, b) <= 0 ? (a, b) : (b, a);

    }
}
