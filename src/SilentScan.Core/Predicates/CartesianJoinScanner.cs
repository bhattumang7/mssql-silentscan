using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Common;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class CartesianJoinScanner
{
    public static IReadOnlyList<CartesianJoinFinding> Scan(SqlParseResult parseResult, DatabaseCatalog? catalog = null)
    {
        var rule = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog ?? new DatabaseCatalog(), EmptyResolvedViews, rules: [rule]);
        parseResult.Fragment.Accept(walker);
    return Harvest(rule);
    }
    internal static Rule CreateRule(string sourcePath, DatabaseCatalog? catalog = null, IReadOnlyDictionary<string, ResolvedRelation>? views = null) =>
        new(sourcePath, catalog ?? new DatabaseCatalog(), views ?? EmptyResolvedViews);

    internal static IReadOnlyList<CartesianJoinFinding> Harvest(Rule rule) =>
            [
            .. rule.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column),
        ];


    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    internal sealed class Rule(string sourcePath, DatabaseCatalog databaseCatalog, IReadOnlyDictionary<string, ResolvedRelation> views) : VariableTrackingModuleRule(databaseCatalog), IModuleRule
    {
        private readonly StringComparer identifierComparer = databaseCatalog.IdentifierComparer;

        private HashSet<string> _pinnedAliases = new(StringComparer.OrdinalIgnoreCase);

        public List<CartesianJoinFinding> Findings { get; } = [];

        public void OnEnterSelectStatementScope(SelectStatement node, ModuleWalker walker)
        {
            var bound = SqlAlgebrizer.Bind(node, Catalog);
            bound.ColRefs.VariableTypes = VariableTypes;
            if (bound.Root is not RelUnmodeled)
            {
                var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, Catalog, walker.LiteralBindingOf(node), bound.QueryHints);
                _currentStatementContradictory = normalized is RelConstTableGet { RowCount: 0 };
                return;
            }

            _currentStatementContradictory = false;
        }

        public void OnLeaveSelectStatementScope(SelectStatement node, ModuleWalker walker) =>
            _currentStatementContradictory = false;

        private bool _currentStatementContradictory;

        public void OnEnterQuerySpecificationScope(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (node.FromClause is not { } from)
            {
                return;
            }

            if (!_currentStatementContradictory)
            {
                AnalyzeFromClause(from, node.WhereClause, scopeChain, walker);
            }
            else if (!PredicateSurvivalAnalyzer.IsUnsatisfiable(
                node.WhereClause?.SearchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
            {
                ReportAlwaysFalseInnerJoinPredicates(from.TableReferences, scopeChain, walker, sourcePath);
                ReportJoinPredicateEmptyWithWhereClause(from.TableReferences, node.WhereClause, scopeChain, walker, sourcePath);
            }
        }

        private void AnalyzeFromClause(FromClause from, WhereClause? whereClause, ScopeChain scopeChain, ModuleWalker walker)
        {
            var topLevel = from.TableReferences;

            ReportAlwaysFalseInnerJoinPredicates(topLevel, scopeChain, walker, sourcePath);
            ReportNullTestArmsWithoutAJoinKey(topLevel, whereClause, scopeChain);
            ReportJoinPredicateEmptyWithWhereClause(topLevel, whereClause, scopeChain, walker, sourcePath);
            var allNamed = topLevel.SelectMany(PredicateTreeWalker.FlattenNamedTables).ToList();
            if (allNamed.Count < 2
                || PredicateSurvivalAnalyzer.IsUnsatisfiable(
                    whereClause?.SearchCondition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
            {
                return;
            }

            var allJoinOnConditions = topLevel
                .SelectMany(PredicateTreeWalker.FlattenJoinNodes)
                .Select(j => j.SearchCondition)
                .ToList();

            var allPredicates = new List<BooleanExpression>(allJoinOnConditions);
            if (whereClause?.SearchCondition is { } where)
            {
                allPredicates.Add(where);
            }

            if (allPredicates.Any(p => FlattenLeaves(p).Any(HasUnqualifiedColumnReference)))
            {
                return;
            }

            var whereConjuncts = PredicateTreeWalker.FlattenAnd(whereClause?.SearchCondition).ToList();
            _pinnedAliases = new HashSet<string>(
                allNamed
                    .Where(named => SingleRowKeyPinning.PinsAtMostOneRow([named], whereConjuncts.Select(conjunct => new PinningConjunct(conjunct)), [], Catalog))
                    .Select(AliasKey),
                identifierComparer);

            var unionFind = BuildConnectivity(allNamed, allPredicates, identifierComparer);

            ReportExplicitCrossJoinGaps(topLevel, unionFind, sourcePath);

            ReportCommaJoinGap(topLevel, unionFind, sourcePath);
        }

        private static AliasUnionFind BuildConnectivity(
            List<NamedTableReference> allNamed, List<BooleanExpression> allPredicates, StringComparer identifierComparer)
        {
            var unionFind = new AliasUnionFind(allNamed.Select(AliasKey), identifierComparer);
            foreach (var leaf in allPredicates.SelectMany(FlattenLeaves))
            {
                var qualifiers = CollectQualifiers(leaf).Concat(CollectGraphMatchAliases(leaf)).Where(unionFind.Contains).ToList();
                for (var i = 1; i < qualifiers.Count; i++)
                {
                    unionFind.Union(qualifiers[0], qualifiers[i]);
                }
            }

            return unionFind;
        }

        private static List<string> CollectGraphMatchAliases(BooleanExpression leaf)
        {
            if (!leaf.GetType().Name.StartsWith("GraphMatch", StringComparison.Ordinal))
            {
                return [];
            }

            var collector = new IdentifierCollector();
            leaf.Accept(collector);
            return collector.Values;
        }

        private sealed class IdentifierCollector : TSqlFragmentVisitor
        {
            public List<string> Values { get; } = [];

            public override void ExplicitVisit(Identifier node) => Values.Add(node.Value);
        }

        private void ReportAlwaysFalseInnerJoinPredicates(
            IList<TableReference> topLevel, ScopeChain scopeChain, ModuleWalker walker, string sourcePath)
        {
            foreach (var join in topLevel.SelectMany(PredicateTreeWalker.FlattenJoinNodes))
            {
                if (join.QualifiedJoinType != QualifiedJoinType.Inner
                    || join.SearchCondition is not { } condition
                    || join.FirstTableReference is not NamedTableReference first
                    || join.SecondTableReference is not NamedTableReference second)
                {
                    continue;
                }

                if (PredicateSurvivalAnalyzer.IsUnsatisfiable(
                        condition, columnRef => FactsIncludingViewTypes(columnRef, [first, second], scopeChain, walker)))
                {
                    Findings.Add(new CartesianJoinFinding(
                        CartesianJoinKind.AlwaysFalseInnerJoinPredicate,
                        SchemaObjectNameHelper.Qualify(first.SchemaObject),
                        SchemaObjectNameHelper.Qualify(second.SchemaObject),
                        sourcePath, condition.StartLine, condition.StartColumn,
                        FindingConfidence.High));
                }
            }
        }

        private void ReportNullTestArmsWithoutAJoinKey(
            IList<TableReference> topLevel, WhereClause? whereClause, ScopeChain scopeChain)
        {
            foreach (var join in topLevel.SelectMany(PredicateTreeWalker.FlattenJoinNodes))
            {
                if (join.FirstTableReference is not NamedTableReference first || join.SecondTableReference is not NamedTableReference second)
                {
                    continue;
                }

                var aliases = (AliasKey(first), AliasKey(second));
                var conjuncts = PredicateTreeWalker.FlattenAnd(join.SearchCondition).ToList();
                if (conjuncts.Concat(PredicateTreeWalker.FlattenAnd(whereClause?.SearchCondition)).Any(c => IsJoinKey(c, aliases))
                    || !conjuncts.Exists(c => IsEqualityBesideNullTest(c, aliases, scopeChain)))
                {
                    continue;
                }

                Findings.Add(new CartesianJoinFinding(
                    CartesianJoinKind.NullTestArmLeavesNoJoinKey,
                    SchemaObjectNameHelper.Qualify(first.SchemaObject),
                    SchemaObjectNameHelper.Qualify(second.SchemaObject),
                    sourcePath, join.SearchCondition.StartLine, join.SearchCondition.StartColumn));
            }
        }

        private bool IsJoinKey(BooleanExpression conjunct, (string First, string Second) aliases) =>
            IsCrossEquality(conjunct, aliases)
            || NullSafeEqualityIdiom.TryMatch(conjunct, identifierComparer, out var left, out var right) && Connects(left, right, aliases);

        private bool IsCrossEquality(BooleanExpression expression, (string First, string Second) aliases) =>
            expression switch
            {
                BooleanParenthesisExpression parenthesis => IsCrossEquality(parenthesis.Expression, aliases),
                BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } comparison =>
                    Connects(comparison.FirstExpression, comparison.SecondExpression, aliases),
                _ => false,
            };

        private bool Connects(ScalarExpression left, ScalarExpression right, (string First, string Second) aliases) =>
            Qualifier(left) is { } a && Qualifier(right) is { } b
            && (identifierComparer.Equals(a, aliases.First) && identifierComparer.Equals(b, aliases.Second)
                || identifierComparer.Equals(a, aliases.Second) && identifierComparer.Equals(b, aliases.First));

        private static string? Qualifier(ScalarExpression expression) =>
            expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: >= 2 } identifiers } ? identifiers[^2].Value : null;

        private bool IsEqualityBesideNullTest(
            BooleanExpression conjunct, (string First, string Second) aliases, ScopeChain scopeChain)
        {
            var arms = Disjuncts(conjunct).ToList();
            return arms.Count > 1
                && arms.Exists(arm => IsCrossEquality(arm, aliases))
                && arms.Exists(arm => arm is BooleanIsNullExpression { IsNot: false, Expression: ColumnReferenceExpression tested }
                    && BaseColumnResolver.ResolveBaseColumn(tested, sourcePath, scopeChain, Catalog) is { } column
                    && Catalog.Find(column.TableQualifiedName)?.FindColumn(column.ColumnName, identifierComparer) is { IsNullable: true });
        }

        private static IEnumerable<BooleanExpression> Disjuncts(BooleanExpression expression) => expression switch
        {
            BooleanParenthesisExpression parenthesis => Disjuncts(parenthesis.Expression),
            BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or =>
                Disjuncts(or.FirstExpression).Concat(Disjuncts(or.SecondExpression)),
            _ => [expression],
        };

        private void ReportJoinPredicateEmptyWithWhereClause(
            IList<TableReference> topLevel, WhereClause? whereClause, ScopeChain scopeChain, ModuleWalker walker, string sourcePath)
        {
            foreach (var join in topLevel.SelectMany(PredicateTreeWalker.FlattenJoinNodes))
            {
                if (join.QualifiedJoinType != QualifiedJoinType.Inner
                    || join.SearchCondition is not { } condition
                    || join.SecondTableReference is not NamedTableReference second
                    || PredicateSurvivalAnalyzer.IsUnsatisfiable(condition, columnRef => walker.ResolveColumnFacts(columnRef, scopeChain)))
                {
                    continue;
                }

                var onConjuncts = PredicateTreeWalker.FlattenAnd(condition).ToList();
                var allConjuncts = onConjuncts.Concat(PredicateTreeWalker.FlattenAnd(whereClause?.SearchCondition)).ToList();
                var emptyWith = PredicateTreeWalker.FlattenNamedTables(join.FirstTableReference).FirstOrDefault(first =>
                    FindEquiJoinEdge(onConjuncts, AliasKey(first), AliasKey(second)) is { } edge
                    && JoinedColumnRanges.CannotMatch(
                        allConjuncts, Joined(edge.First, first, scopeChain, walker), Joined(edge.Second, second, scopeChain, walker)));
                if (emptyWith is null)
                {
                    continue;
                }

                Findings.Add(new CartesianJoinFinding(
                    CartesianJoinKind.JoinPredicateEmptyWithWhereClause,
                    SchemaObjectNameHelper.Qualify(emptyWith.SchemaObject),
                    SchemaObjectNameHelper.Qualify(second.SchemaObject),
                    sourcePath, condition.StartLine, condition.StartColumn,
                    FindingConfidence.High));
            }
        }

        private readonly record struct EquiJoinEdge(ColumnReferenceExpression First, ColumnReferenceExpression Second);

        private JoinedColumnRanges.JoinedColumn Joined(
            ColumnReferenceExpression reference, NamedTableReference table, ScopeChain scopeChain, ModuleWalker walker)
        {
            var identifiers = reference.MultiPartIdentifier.Identifiers;
            var type = ScalarExpressionResolver.ResolveScalarType(
                    reference, scopeChain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(Ledger: null, Catalog.TypeAliases, Catalog))
                ?? ViewColumnType(table, identifiers[^1].Value, walker);
            return new JoinedColumnRanges.JoinedColumn(identifiers[^2].Value, identifiers[^1].Value, type);
        }

        private PredicateSurvivalAnalyzer.ColumnFacts FactsIncludingViewTypes(
            ColumnReferenceExpression reference, IReadOnlyList<NamedTableReference> tables, ScopeChain scopeChain, ModuleWalker walker)
        {
            var facts = walker.ResolveColumnFacts(reference, scopeChain);
            if (facts.ValueType is not null || reference.MultiPartIdentifier?.Identifiers is not [.., { } qualifier, { } column])
            {
                return facts;
            }

            var table = tables.FirstOrDefault(candidate => identifierComparer.Equals(AliasKey(candidate), qualifier.Value));
            return table is not null && ViewColumnType(table, column.Value, walker) is { } type
                ? ModuleWalker.FactsOfComputedType(type)
                : facts;
        }

        private SqlType? ViewColumnType(NamedTableReference table, string column, ModuleWalker walker)
        {
            if (Common.CteNameHelper.IsCteReference(table.SchemaObject, walker.CurrentCteRelations()))
            {
                return null;
            }

            var name = Catalog.StripSelfReferencingDatabasePrefix(Catalog.ResolveSynonymName(SchemaObjectNameHelper.Qualify(table.SchemaObject)));
            return views.TryGetValue(name, out var view) && view.FindColumn(column, identifierComparer) is { } viewColumn
                ? ColumnProvenanceAnalysis.TryGetScalarType(viewColumn.Provenance)
                : null;
        }

        private static EquiJoinEdge? FindEquiJoinEdge(IEnumerable<BooleanExpression> conjuncts, string firstAlias, string secondAlias)
        {
            foreach (var conjunct in conjuncts)
            {
                if (conjunct is not BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } cmp
                    || cmp.FirstExpression is not ColumnReferenceExpression leftReference
                    || cmp.SecondExpression is not ColumnReferenceExpression rightReference
                    || QualifierOf(leftReference) is not { } left
                    || QualifierOf(rightReference) is not { } right)
                {
                    continue;
                }

                if (string.Equals(left, firstAlias, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(right, secondAlias, StringComparison.OrdinalIgnoreCase))
                {
                    return new EquiJoinEdge(leftReference, rightReference);
                }

                if (string.Equals(left, secondAlias, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(right, firstAlias, StringComparison.OrdinalIgnoreCase))
                {
                    return new EquiJoinEdge(rightReference, leftReference);
                }
            }

            return null;
        }

        private static string? QualifierOf(ColumnReferenceExpression reference) =>
            reference.MultiPartIdentifier?.Identifiers is { Count: >= 2 } ids ? ids[^2].Value : null;

        private void ReportExplicitCrossJoinGaps(
            IList<TableReference> topLevel, AliasUnionFind unionFind, string sourcePath)
        {
            foreach (var top in topLevel)
            {
                foreach (var unqualified in PredicateTreeWalker.FlattenUnqualifiedJoins(top))
                {
                    if (unqualified.UnqualifiedJoinType != UnqualifiedJoinType.CrossJoin)
                    {
                        continue;
                    }

                    if (unqualified.FirstTableReference is NamedTableReference crossFirst
                        && unqualified.SecondTableReference is NamedTableReference crossSecond
                        && !unionFind.SameComponent(AliasKey(crossFirst), AliasKey(crossSecond))
                        && !_pinnedAliases.Contains(AliasKey(crossFirst))
                        && !_pinnedAliases.Contains(AliasKey(crossSecond)))
                    {
                        Findings.Add(new CartesianJoinFinding(
                            CartesianJoinKind.ExplicitCrossJoin,
                            SchemaObjectNameHelper.Qualify(crossFirst.SchemaObject),
                            SchemaObjectNameHelper.Qualify(crossSecond.SchemaObject),
                            sourcePath, crossSecond.StartLine, crossSecond.StartColumn,
                            FindingConfidence.Medium));
                    }
                }
            }
        }

        private void ReportCommaJoinGap(
            IList<TableReference> topLevel, AliasUnionFind unionFind, string sourcePath)
        {
            for (var i = 0; i < topLevel.Count; i++)
            {
                if (topLevel[i] is not NamedTableReference firstNamed)
                {
                    continue;
                }

                for (var j = i + 1; j < topLevel.Count; j++)
                {
                    if (topLevel[j] is not NamedTableReference secondNamed
                        || unionFind.SameComponent(AliasKey(firstNamed), AliasKey(secondNamed))
                        || _pinnedAliases.Contains(AliasKey(firstNamed))
                        || _pinnedAliases.Contains(AliasKey(secondNamed)))
                    {
                        continue;
                    }

                    Findings.Add(new CartesianJoinFinding(
                        CartesianJoinKind.CommaJoin,
                        SchemaObjectNameHelper.Qualify(firstNamed.SchemaObject),
                        SchemaObjectNameHelper.Qualify(secondNamed.SchemaObject),
                        sourcePath, firstNamed.StartLine, firstNamed.StartColumn));
                    return;
                }
            }
        }

        private static string AliasKey(NamedTableReference named) =>
            Common.SchemaObjectNameHelper.AliasOf(named);

        private static bool HasUnqualifiedColumnReference(BooleanExpression leaf) =>

            CollectColumnReferences(leaf).Any(c => c.MultiPartIdentifier is not { Identifiers.Count: >= 2 });

        private static HashSet<string> CollectQualifiers(BooleanExpression leaf) =>
            [.. CollectColumnReferences(leaf)
                .Where(c => c.MultiPartIdentifier is { Identifiers.Count: >= 2 })
                .Select(c => c.MultiPartIdentifier.Identifiers[^2].Value)];

        private static List<ColumnReferenceExpression> CollectColumnReferences(TSqlFragment fragment)
        {
            var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
            fragment.Accept(collector);
            return collector.References;
        }

        private static IEnumerable<BooleanExpression> FlattenLeaves(BooleanExpression? expression)
        {
            switch (expression)
            {
                case null:
                    yield break;

                case BooleanBinaryExpression binary:
                    foreach (var e in FlattenLeaves(binary.FirstExpression))
                    {
                        yield return e;
                    }

                    foreach (var e in FlattenLeaves(binary.SecondExpression))
                    {
                        yield return e;
                    }

                    break;

                case BooleanParenthesisExpression paren:
                    foreach (var e in FlattenLeaves(paren.Expression))
                    {
                        yield return e;
                    }

                    break;

                case BooleanNotExpression not:
                    foreach (var e in FlattenLeaves(not.Expression))
                    {
                        yield return e;
                    }

                    break;

                default:
                    yield return expression;
                    break;
            }
        }

        private sealed class AliasUnionFind
        {
            private readonly Dictionary<string, string> _parent;

            private readonly StringComparer _identifierComparer;

            public AliasUnionFind(IEnumerable<string> aliases, StringComparer identifierComparer)
            {
                _identifierComparer = identifierComparer;
                _parent = new Dictionary<string, string>(identifierComparer);
                foreach (var alias in aliases)
                {
                    _parent.TryAdd(alias, alias);
                }
            }

            public bool Contains(string alias) => _parent.ContainsKey(alias);

            public void Union(string a, string b)
            {
                var rootA = Find(a);
                var rootB = Find(b);
                if (!_identifierComparer.Equals(rootA, rootB))
                {
                    _parent[rootA] = rootB;
                }
            }

            public bool SameComponent(string a, string b) =>
                _identifierComparer.Equals(Find(a), Find(b));

            private string Find(string alias)
            {
                while (!_identifierComparer.Equals(_parent[alias], alias))
                {
                    _parent[alias] = _parent[_parent[alias]];
                    alias = _parent[alias];
                }

                return alias;
            }
        }

    }
}
