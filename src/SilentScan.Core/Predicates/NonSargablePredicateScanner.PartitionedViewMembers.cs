using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates.Normalization;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class NonSargablePredicateScanner
{
    private const int MaxCheckConstraintsPerMember = 8;

    private sealed record PartitionedViewColumn(string ViewName, SqlType? Type, IReadOnlyList<NumericValueRangeSet> MemberDomains);

    private sealed partial class Rule
    {
        private readonly Dictionary<(string View, string Column), PartitionedViewColumn?> _partitionedViewColumns = [];

        private Dictionary<(string Table, string Column), List<(string ConstraintName, NumericValueRangeSet Domain)>>? _checkDomains;

        private void RecordPartitionedViewCandidate(
            ScalarExpression expression, (ColumnReferenceExpression Ref, string Name) wrapped, ScopeChain scopeChain)
        {
            if (_partitionLeaf is not BooleanExpression leaf
                || !_partitionTopLevel.Contains(leaf)
                || ResolvePartitionedViewColumn(wrapped.Ref, scopeChain) is not { } view
                || IsSameTypeConversion(expression, view.Type)
                || !BareFormEliminatesMembers(view, leaf, expression))
            {
                return;
            }

            _partitionCandidates.Add(new PartitionCandidate(
                expression, wrapped.Name, view.ViewName, WrapperDetail(expression), SargabilityFindingKind.PartitionedViewMemberEliminationLost));
        }

        private PartitionedViewColumn? ResolvePartitionedViewColumn(ColumnReferenceExpression reference, ScopeChain scopeChain)
        {
            if (ScalarExpressionResolver.TryResolveImmediateRelation(reference, scopeChain, catalog) is not { } relation)
            {
                return null;
            }

            var key = (relation.RelationQualifiedName, relation.ExposedColumnName);
            if (!_partitionedViewColumns.TryGetValue(key, out var resolved))
            {
                resolved = BuildPartitionedViewColumn(relation.RelationQualifiedName, relation.ExposedColumnName);
                _partitionedViewColumns[key] = resolved;
            }

            return resolved;
        }

        private PartitionedViewColumn? BuildPartitionedViewColumn(string viewName, string columnName)
        {
            if (!catalog.TryGetViewDefinitionText(viewName, out var definition)
                || ViewBranches(definition) is not { Count: >= 2 } branches
                || ColumnPosition(branches[0], columnName) is not { } position)
            {
                return null;
            }

            _checkDomains ??= CheckConstraintPredicateContradictionScanner.Rule.BuildDomains(catalog);
            List<NumericValueRangeSet> domains = [];
            HashSet<string> members = new(catalog.IdentifierComparer);
            SqlTypeCategory? category = null;
            SqlType? type = null;
            foreach (var branch in branches)
            {
                if (MemberColumn(branch, position) is not { } member
                    || !members.Add(member.Table)
                    || catalog.Find(member.Table) is not { Kind: CatalogTableKind.Table, IsMemoryOptimized: false } table
                    || table.FindColumn(member.Column, catalog.IdentifierComparer)?.Type is not { } memberType
                    || (category is { } known && known != memberType.Category)
                    || catalog.CheckConstraints.Count(c => catalog.IdentifierComparer.Equals(c.TableQualifiedName, member.Table)) > MaxCheckConstraintsPerMember)
                {
                    return null;
                }

                category = memberType.Category;
                type ??= memberType;
                domains.Add(_checkDomains.TryGetValue(member, out var constraints)
                    ? constraints.Select(c => c.Domain).Aggregate((all, next) => all.Intersect(next))
                    : NumericValueRangeSet.Universal);
            }

            return domains.Any(d => !d.HasFullCoverage) ? new PartitionedViewColumn(viewName, type, domains) : null;
        }

        private static List<QuerySpecification>? ViewBranches(string definition)
        {
            var parsed = SqlScriptParser.ParseText("view.sql", definition);
            var body = parsed.Fragment is TSqlScript { Batches: [{ Statements: [ViewStatementBody view] }] } ? view.SelectStatement?.QueryExpression : null;
            List<QuerySpecification> branches = [];
            return body is not null && !parsed.HasErrors && CollectUnionAllBranches(body, branches) ? branches : null;
        }

        private static bool CollectUnionAllBranches(QueryExpression expression, List<QuerySpecification> branches)
        {
            switch (expression)
            {
                case BinaryQueryExpression { BinaryQueryExpressionType: BinaryQueryExpressionType.Union, All: true } union:
                    return CollectUnionAllBranches(union.FirstQueryExpression, branches) && CollectUnionAllBranches(union.SecondQueryExpression, branches);

                case QueryParenthesisExpression parenthesis:
                    return CollectUnionAllBranches(parenthesis.QueryExpression, branches);

                case QuerySpecification { TopRowFilter: null, GroupByClause: null, HavingClause: null, UniqueRowFilter: UniqueRowFilter.NotSpecified } specification
                    when MemberTable(specification) is not null:
                    branches.Add(specification);
                    return true;

                default:
                    return false;
            }
        }

        private static NamedTableReference? MemberTable(QuerySpecification branch)
        {
            if (branch.FromClause?.TableReferences is not [{ } reference])
            {
                return null;
            }

            List<TableReference> operands = [];
            return CollectCrossJoinOperands(reference, operands) && operands.OfType<NamedTableReference>().Count() == 1
                && operands.All(operand => operand is NamedTableReference || IsSingleRowConstant(operand))
                ? operands.OfType<NamedTableReference>().Single()
                : null;
        }

        private static bool CollectCrossJoinOperands(TableReference reference, List<TableReference> operands)
        {
            if (reference is UnqualifiedJoin { UnqualifiedJoinType: UnqualifiedJoinType.CrossJoin } join)
            {
                return CollectCrossJoinOperands(join.FirstTableReference, operands) && CollectCrossJoinOperands(join.SecondTableReference, operands);
            }

            operands.Add(reference);
            return true;
        }

        private static bool IsSingleRowConstant(TableReference reference) =>
            reference is QueryDerivedTable { QueryExpression: QuerySpecification { FromClause: null, WhereClause: null, TopRowFilter: null, GroupByClause: null, HavingClause: null } query }
            && query.SelectElements.All(element => element is SelectScalarExpression { Expression: Literal });

        private int? ColumnPosition(QuerySpecification branch, string columnName)
        {
            for (var index = 0; index < branch.SelectElements.Count; index++)
            {
                if (branch.SelectElements[index] is not SelectScalarExpression scalar)
                {
                    return null;
                }

                var name = scalar.ColumnName?.Value ?? (scalar.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers[^1].Value;
                if (name is not null && catalog.IdentifierComparer.Equals(name, columnName))
                {
                    return index;
                }
            }

            return null;
        }

        private (string Table, string Column)? MemberColumn(QuerySpecification branch, int position) =>
            MemberTable(branch) is { } named
            && position < branch.SelectElements.Count
            && branch.SelectElements[position] is SelectScalarExpression { Expression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers: var identifiers } }
            && (identifiers.Count == 1 || QualifierNamesTable(identifiers[^2].Value, named))
                ? (SchemaObjectNameHelper.Qualify(named.SchemaObject), identifiers[^1].Value)
                : null;

        private bool QualifierNamesTable(string qualifier, NamedTableReference table) =>
            catalog.IdentifierComparer.Equals(qualifier, table.Alias?.Value ?? table.SchemaObject.BaseIdentifier.Value);

        private static bool BareFormEliminatesMembers(PartitionedViewColumn view, BooleanExpression leaf, ScalarExpression wrapper)
        {
            List<ScalarExpression> others;
            Func<decimal[], NumericValueRangeSet?> bareRange;
            switch (leaf)
            {
                case BooleanComparisonExpression comparison when IsSide(comparison.FirstExpression, wrapper):
                    others = [comparison.SecondExpression];
                    bareRange = values => ComparisonRange(comparison.ComparisonType, values[0]);
                    break;

                case BooleanComparisonExpression comparison when IsSide(comparison.SecondExpression, wrapper):
                    others = [comparison.FirstExpression];
                    bareRange = values => ComparisonRange(Mirrored(comparison.ComparisonType), values[0]);
                    break;

                case BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between when IsSide(between.FirstExpression, wrapper):
                    others = [between.SecondExpression, between.ThirdExpression];
                    bareRange = values => NumericValueRangeSet.ForGreaterThanOrEqual(values[0]).Intersect(NumericValueRangeSet.ForLessThanOrEqual(values[1]));
                    break;

                case InPredicate { NotDefined: false, Subquery: null } inList when IsSide(inList.Expression, wrapper) && inList.Values.Count > 0:
                    others = [.. inList.Values];
                    bareRange = values => values.Select(NumericValueRangeSet.ForEquals).Aggregate((all, next) => all.Union(next));
                    break;

                default:
                    return false;
            }

            var literals = others.Select(IntegerLiteralValue).ToList();
            if (literals.All(v => v is null))
            {
                return others.All(o => UnwrapParentheses(o) is VariableReference);
            }

            return literals.All(v => v is not null)
                && bareRange([.. literals.Select(v => v!.Value)]) is { } range
                && view.MemberDomains.Any(domain => range.Intersect(domain).IsEmpty);
        }

        private static decimal? IntegerLiteralValue(ScalarExpression expression) => UnwrapParentheses(expression) switch
        {
            IntegerLiteral { Value: var text } when decimal.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) => value,
            UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral { Value: var text } }
                when decimal.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) => -value,
            _ => null,
        };

        private static BooleanComparisonType Mirrored(BooleanComparisonType comparison) => comparison switch
        {
            BooleanComparisonType.LessThan => BooleanComparisonType.GreaterThan,
            BooleanComparisonType.GreaterThan => BooleanComparisonType.LessThan,
            BooleanComparisonType.LessThanOrEqualTo => BooleanComparisonType.GreaterThanOrEqualTo,
            BooleanComparisonType.GreaterThanOrEqualTo => BooleanComparisonType.LessThanOrEqualTo,
            _ => comparison,
        };

        private static NumericValueRangeSet? ComparisonRange(BooleanComparisonType comparison, decimal value) => comparison switch
        {
            BooleanComparisonType.Equals => NumericValueRangeSet.ForEquals(value),
            BooleanComparisonType.LessThan => NumericValueRangeSet.ForLessThan(value),
            BooleanComparisonType.LessThanOrEqualTo => NumericValueRangeSet.ForLessThanOrEqual(value),
            BooleanComparisonType.GreaterThan => NumericValueRangeSet.ForGreaterThan(value),
            BooleanComparisonType.GreaterThanOrEqualTo => NumericValueRangeSet.ForGreaterThanOrEqual(value),
            _ => null,
        };
    }
}
