using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static class IndexCoverageScanner
{
    private static readonly IReadOnlyDictionary<string, ResolvedRelation> EmptyResolvedViews = new Dictionary<string, ResolvedRelation>();

    public static IReadOnlyList<IndexCoverageFinding> Scan(SqlParseResult parseResult, DatabaseCatalog catalog)
    {
        var visitor = CreateRule(parseResult.SourcePath, catalog);
        var walker = new ModuleWalker(parseResult.SourcePath, catalog, EmptyResolvedViews, rules: [visitor]);
        parseResult.Fragment.Accept(walker);
    return Harvest(visitor);
    }
    internal static Visitor CreateRule(string sourcePath, DatabaseCatalog catalog) => new(sourcePath, catalog);

    internal static IReadOnlyList<IndexCoverageFinding> Harvest(Visitor visitor) =>
            [
            .. visitor.Findings
                .OrderBy(f => f.SourcePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ThenBy(f => f.Column)
                .ThenBy(f => f.IndexName, StringComparer.OrdinalIgnoreCase),
        ];


    internal sealed class Visitor(string sourcePath, DatabaseCatalog catalog)
        : ConstrainedColumnStatementVisitor(sourcePath, catalog)
    {
        public List<IndexCoverageFinding> Findings { get; } = [];

        protected override void InspectStatement(ConstrainedStatement statement)
        {

            var allReferencedColumns = new HashSet<(string Table, string Column)>(TableColumnKeyComparer.For(Catalog));
            var referenceVisitor = new BaseColumnResolver.ColumnReferenceCollector(
                SourcePath, statement.ScopeChain, allReferencedColumns, Catalog, skipOverwrittenColumns: true,
                ignoredReferences: FoldedNotNullReferences(statement));
            statement.Node.Accept(referenceVisitor);

            foreach (var table in statement.BaseTables)
            {
                InspectTable(table, statement.RowFilterEqualityColumns, allReferencedColumns, statement.Node);
            }
        }

        private HashSet<ColumnReferenceExpression> FoldedNotNullReferences(ConstrainedStatement statement)
        {
            var folded = new HashSet<ColumnReferenceExpression>();
            if (statement.Node is not (QuerySpecification or SelectStatement)
                || statement.BaseTables.Count != 1
                || statement.JoinNodes.Count != 0
                || statement.ScopeChain is not [{ Ordered.Count: 1 }])
            {
                return folded;
            }

            var collected = new ColumnAliasHelpers.RawColumnReferenceCollector();
            foreach (var conjunct in PredicateTreeWalker.FlattenAnd(statement.WhereCondition))
            {
                collected.References.Clear();
                conjunct.Accept(collected);
                if (collected.References.Count == 0 || !FoldsToTrue(conjunct, collected.References, statement))
                {
                    continue;
                }

                folded.UnionWith(collected.References);
            }

            var cases = new CaseFinder();
            statement.Node.Accept(cases);
            foreach (var deadBranch in cases.Cases.SelectMany(c => c.WhenClauses).Where(w => IsConstantFalse(w.WhenExpression)))
            {
                collected.References.Clear();
                deadBranch.ThenExpression.Accept(collected);
                folded.UnionWith(collected.References);
            }

            return folded;
        }

        private sealed class CaseFinder : TSqlFragmentVisitor
        {
            public List<SearchedCaseExpression> Cases { get; } = [];

            public override void ExplicitVisit(SearchedCaseExpression node)
            {
                Cases.Add(node);
                base.ExplicitVisit(node);
            }
        }

        private static bool IsConstantFalse(BooleanExpression condition) =>
            condition is BooleanComparisonExpression
            {
                FirstExpression: IntegerLiteral { Value: var first },
                SecondExpression: IntegerLiteral { Value: var second },
            } comparison
            && long.TryParse(first, System.Globalization.CultureInfo.InvariantCulture, out var left)
            && long.TryParse(second, System.Globalization.CultureInfo.InvariantCulture, out var right)
            && comparison.ComparisonType switch
            {
                BooleanComparisonType.Equals => left != right,
                BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation => left == right,
                BooleanComparisonType.LessThan => left >= right,
                BooleanComparisonType.GreaterThan => left <= right,
                BooleanComparisonType.LessThanOrEqualTo => left > right,
                BooleanComparisonType.GreaterThanOrEqualTo => left < right,
                _ => false,
            };

        private static bool IsTrue(
            BooleanExpression expression, bool columnIsNotNull, bool singleColumn, Func<ColumnReferenceExpression, PredicateSurvivalAnalyzer.ColumnFacts> facts)
        {
            while (expression is BooleanParenthesisExpression parenthesized)
            {
                expression = parenthesized.Expression;
            }

            switch (expression)
            {
                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and:
                    return IsTrue(and.FirstExpression, columnIsNotNull, singleColumn, facts) && IsTrue(and.SecondExpression, columnIsNotNull, singleColumn, facts);

                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or }:
                    var disjuncts = FlattenOr(expression).ToList();
                    if (disjuncts.Any(d => IsTrue(d, columnIsNotNull, singleColumn, facts)))
                    {
                        return true;
                    }

                    var nullTests = disjuncts.Where(d => IsNullTest(d, isNot: false)).ToList();
                    if (nullTests.Count == 0 || !singleColumn)
                    {
                        return PredicateSurvivalAnalyzer.IsAlwaysTrue(expression, facts);
                    }

                    var rest = disjuncts.Except(nullTests).ToList();
                    return rest.Count > 0 && PredicateSurvivalAnalyzer.IsTautology(rest, reference => facts(reference) with { IsNotNull = true });

                default:
                    return IsNullTest(expression, isNot: true) ? columnIsNotNull : PredicateSurvivalAnalyzer.IsAlwaysTrue(expression, facts);
            }
        }

        private static IEnumerable<BooleanExpression> FlattenOr(BooleanExpression expression)
        {
            while (expression is BooleanParenthesisExpression parenthesized)
            {
                expression = parenthesized.Expression;
            }

            if (expression is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } or)
            {
                foreach (var member in FlattenOr(or.FirstExpression).Concat(FlattenOr(or.SecondExpression)))
                {
                    yield return member;
                }

                yield break;
            }

            yield return expression;
        }

        private static bool IsNullTest(BooleanExpression expression, bool isNot)
        {
            while (expression is BooleanParenthesisExpression parenthesized)
            {
                expression = parenthesized.Expression;
            }

            return expression switch
            {
                BooleanIsNullExpression { Expression: ColumnReferenceExpression } test => test.IsNot == isNot,
                BooleanNotExpression { Expression: var inner } => IsNullTest(inner, !isNot),
                _ => false,
            };
        }

        private bool FoldsToTrue(BooleanExpression conjunct, List<ColumnReferenceExpression> references, ConstrainedStatement statement)
        {
            var columns = new List<(string Table, CatalogColumn Column)>();
            foreach (var reference in references)
            {
                if (BaseColumnResolver.ResolveBaseColumn(reference, SourcePath, statement.ScopeChain, Catalog) is not { Depth: 0, IsNullableSide: false } column
                    || Catalog.Find(column.TableQualifiedName)?.FindColumn(column.ColumnName, Catalog.IdentifierComparer) is not { } catalogColumn)
                {
                    return false;
                }

                columns.Add((column.TableQualifiedName, catalogColumn));
            }

            PredicateSurvivalAnalyzer.ColumnFacts Facts(ColumnReferenceExpression reference)
            {
                var facts = statement.Walker.ResolveColumnFacts(reference, statement.ScopeChain);
                var column = columns[references.IndexOf(reference)];
                return facts.IsNotNull == true || !CheckConstraintNullability.IsEffectivelyNotNull(Catalog, column.Table, column.Column.Name)
                    ? facts
                    : facts with { IsNotNull = true };
            }

            var singleColumn = columns.Select(c => (c.Table, c.Column.Name)).Distinct().Count() == 1;
            var notNull = singleColumn
                && (!columns[0].Column.IsNullable || CheckConstraintNullability.IsEffectivelyNotNull(Catalog, columns[0].Table, columns[0].Column.Name));

            return IsTrue(conjunct, notNull, singleColumn, Facts);
        }

        private void InspectTable(
            CatalogTable table,
            HashSet<ColumnProvenance.BaseColumn> andConstrainedColumns,
            HashSet<(string Table, string Column)> allReferencedColumns,
            TSqlFragment node)
        {
            var constrainedColumnsOnTable = andConstrainedColumns
                .Where(c => Catalog.IdentifierComparer.Equals(c.TableQualifiedName, table.QualifiedName))
                .Select(c => c.ColumnName)
                .ToHashSet(Catalog.IdentifierComparer);

            if (constrainedColumnsOnTable.Count == 0)
            {
                return;
            }

            var usableNonclusteredIndexes = table.Indexes
                .Where(i => !i.IsFiltered && !i.IsColumnstore && !i.IsDisabled && !i.IsClustered && !i.IsJsonIndex && i.KeyColumns.Count > 0)
                .ToList();

            var candidateIndexes = usableNonclusteredIndexes
                .Where(i => constrainedColumnsOnTable.Contains(i.KeyColumns[0]))
                .ToList();

            if (candidateIndexes.Count != 1)
            {
                return;
            }

            var index = candidateIndexes[0];

            if (table.FindColumn(index.KeyColumns[0], Catalog.IdentifierComparer)?.Type?.Category == SqlTypeCategory.Bit)
            {
                return;
            }

            if (index.IsUnique && index.KeyColumns.All(constrainedColumnsOnTable.Contains))
            {
                return;
            }

            var clusteringKeyColumns =
                table.Indexes.FirstOrDefault(i => i.IsClustered && !i.IsColumnstore)?.KeyColumns
                ?? [];

            if (clusteringKeyColumns.Count > 0 && constrainedColumnsOnTable.Contains(clusteringKeyColumns[0]))
            {
                return;
            }

            var indexColumns = index.KeyColumns
                .Concat(index.IncludedColumns)
                .Concat(clusteringKeyColumns)
                .ToHashSet(Catalog.IdentifierComparer);

            var uncoveredColumns = allReferencedColumns
                .Where(c => Catalog.IdentifierComparer.Equals(c.Table, table.QualifiedName))
                .Select(c => c.Column)
                .Distinct(Catalog.IdentifierComparer)
                .Where(c => !indexColumns.Contains(c))
                .OrderBy(c => c, Catalog.IdentifierComparer)
                .ToList();

            if (uncoveredColumns.Count == 0)
            {
                return;
            }

            Findings.Add(new IndexCoverageFinding(
                IndexCoverageFindingKind.KeyLookupProneIndex,
                table.QualifiedName, index.Name, index.KeyColumns, index.IncludedColumns, uncoveredColumns,
                SourcePath, node.StartLine, node.StartColumn));
        }
    }
}
