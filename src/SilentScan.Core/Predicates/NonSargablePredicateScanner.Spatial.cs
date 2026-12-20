using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Lineage;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

public static partial class NonSargablePredicateScanner
{
    private const string SpatialDistanceMethod = "STDistance";

    private const string SpatialDisjointMethod = "STDisjoint";

    private const string SpatialIntersectsMethod = "STIntersects";

    private static readonly Dictionary<string, string> SpatialMethodWithArgumentsSwapped = new(StringComparer.Ordinal)
    {
        [SpatialIntersectsMethod] = SpatialIntersectsMethod,
        ["STEquals"] = "STEquals",
        ["STOverlaps"] = "STOverlaps",
        ["STTouches"] = "STTouches",
        ["STContains"] = "STWithin",
        ["STWithin"] = "STContains",
        [SpatialDistanceMethod] = SpatialDistanceMethod,
        ["Filter"] = "Filter",
    };

    private sealed record SpatialComparison(
        ColumnReferenceExpression Column, string Method, bool ColumnIsTarget, ScalarExpression Argument, BooleanComparisonType Comparison, ScalarExpression Comparand, bool MethodFirst = true);

    private sealed record SpatialCall(ColumnReferenceExpression Column, string Method, bool ColumnIsTarget, ScalarExpression Argument);

    private sealed partial class Rule
    {
        private bool TryAddSpatialFinding(BooleanComparisonExpression node, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (ReadSpatialComparison(node, scopeChain, walker) is not { } spatial
                || !_conjuncts.Contains(node)
                || IsServedBySpatialIndex(spatial)
                || SupportedForm(spatial) is not { } rewrite
                || _conjuncts.OfType<BooleanComparisonExpression>().Any(other =>
                    ReadSpatialComparison(other, scopeChain, walker) is { } sibling
                    && IsServedBySpatialIndex(sibling)
                    && SameSpatialColumn(sibling.Column, spatial.Column, scopeChain, walker)))
            {
                return false;
            }

            Add(SargabilityFindingKind.SpatialIndexBypassed, ColumnName(spatial.Column)!, rewrite, node, spatial.Column, scopeChain, walker);
            return true;
        }

        private SpatialComparison? ReadSpatialComparison(BooleanComparisonExpression node, ScopeChain scopeChain, ModuleWalker walker) =>
            ReadSpatialSide(node.FirstExpression, node.ComparisonType, node.SecondExpression, scopeChain, walker)
            ?? (ReadSpatialSide(node.SecondExpression, Mirrored(node.ComparisonType), node.FirstExpression, scopeChain, walker) is { } mirrored
                ? mirrored with { MethodFirst = false }
                : null);

        private SpatialComparison? ReadSpatialSide(
            ScalarExpression side, BooleanComparisonType comparison, ScalarExpression comparand, ScopeChain scopeChain, ModuleWalker walker) =>
            ReadSpatialCall(side, scopeChain, walker) is { } call
                ? new SpatialComparison(call.Column, call.Method, call.ColumnIsTarget, call.Argument, comparison, comparand)
                : null;

        private SpatialCall? ReadSpatialCall(ScalarExpression expression, ScopeChain scopeChain, ModuleWalker walker, Func<ScalarExpression, bool>? accepts = null)
        {
            if (UnwrapParentheses(expression) is not FunctionCall { Parameters: [var argument] } call)
            {
                return null;
            }

            var method = call.FunctionName.Value;
            accepts ??= IsColumnFree;
            if (UnwrapNullOnInvalidTarget(call.CallTarget) is { } target)
            {
                var column = new ColumnReferenceExpression { MultiPartIdentifier = target.MultiPartIdentifier };
                return accepts(argument) && HasSpatialIndexForMethod(column, method, scopeChain, walker)
                    ? new SpatialCall(column, method, true, argument)
                    : null;
            }

            return call.CallTarget is ExpressionCallTarget { Expression: var receiver }
                && accepts(receiver)
                && UnwrapNullOnInvalidColumn(argument) is { } passed
                && HasSpatialIndexForMethod(passed, method, scopeChain, walker)
                    ? new SpatialCall(passed, method, false, receiver)
                    : null;
        }

        private static MultiPartIdentifierCallTarget? UnwrapNullOnInvalidTarget(CallTarget? target) => target switch
        {
            MultiPartIdentifierCallTarget direct => direct,
            ExpressionCallTarget { Expression: var expr } when UnwrapParentheses(expr) is FunctionCall { Parameters.Count: 0, FunctionName.Value: var fn, CallTarget: var inner }
                && string.Equals(fn, "NullOnInvalid", StringComparison.OrdinalIgnoreCase) => UnwrapNullOnInvalidTarget(inner),
            _ => null,
        };

        private static ColumnReferenceExpression? UnwrapNullOnInvalidColumn(ScalarExpression expression)
        {
            var unwrapped = UnwrapParentheses(expression);
            if (unwrapped is ColumnReferenceExpression column)
            {
                return column;
            }

            if (unwrapped is FunctionCall { Parameters.Count: 0, FunctionName.Value: var fn, CallTarget: var inner }
                && string.Equals(fn, "NullOnInvalid", StringComparison.OrdinalIgnoreCase)
                && UnwrapNullOnInvalidTarget(inner) is { } target)
            {
                return new ColumnReferenceExpression { MultiPartIdentifier = target.MultiPartIdentifier };
            }

            return null;
        }

        private bool IsOuterReference(ScalarExpression expression, QuerySpecification node)
        {
            if (UnwrapParentheses(expression) is not ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [.., var qualifier, _] })
            {
                return false;
            }

            var local = new LocalSourceNames();
            node.FromClause?.Accept(local);
            return !local.Names.Contains(qualifier.Value, catalog.IdentifierComparer);
        }

        private sealed class LocalSourceNames : TSqlFragmentVisitor
        {
            public List<string> Names { get; } = [];

            public override void Visit(NamedTableReference node) => Names.Add(node.Alias?.Value ?? node.SchemaObject.BaseIdentifier.Value);

            public override void Visit(QueryDerivedTable node) => Names.Add(node.Alias?.Value ?? string.Empty);

            public override void Visit(VariableTableReference node) => Names.Add(node.Alias?.Value ?? node.Variable.Name);
        }

        private void InspectNearestNeighbor(QuerySpecification node, ScopeChain scopeChain, ModuleWalker walker)
        {
            bool Accepts(ScalarExpression expression) => IsColumnFree(expression) || IsOuterReference(expression, node);

            if (node.TopRowFilter is not { Percent: false, WithTies: false }
                || node.UniqueRowFilter == UniqueRowFilter.Distinct
                || node.GroupByClause is not null
                || node.FromClause?.TableReferences is not { Count: > 0 }
                || node.OrderByClause?.OrderByElements is not [var first, ..]
                || first.SortOrder == SortOrder.Descending
                || ReadSpatialCall(SortedExpression(node, first.Expression), scopeChain, walker, Accepts) is not { Method: SpatialDistanceMethod } distance)
            {
                return;
            }

            var sorted = Common.FragmentTextRenderer.Render(SortedExpression(node, first.Expression));
            var target = UnwrapParentheses(distance.Argument);
            if (!IsOuterReference(target, node))
            {
                var columnType = ResolveIndexInfo(distance.Column, scopeChain, walker).Type?.Category;
                var targetType = target is ScalarSubquery ? null : ScalarExpressionResolver.ResolveScalarType(
                    target, scopeChain, sourcePath, new ScalarExpressionResolver.ScalarTypeContext(walker.Ledger, catalog.TypeAliases, catalog, VariableTypes))?.Category;
                if (target is Literal or FunctionCall || target is VariableReference && targetType is not null && targetType != columnType)
                {
                    var typeName = columnType == SqlTypeCategory.Geography ? "geography" : "geometry";
                    Add(SargabilityFindingKind.SpatialNearestNeighborTargetNotConstant, ColumnName(distance.Column)!, $"{sorted} as {typeName}", first, distance.Column, scopeChain, walker);
                    return;
                }

                if (target is not VariableReference)
                {
                    return;
                }
            }

            if (InnerFilters(node).Any(filter => RejectsNullDistance(filter, distance, scopeChain, walker, Accepts)))
            {
                return;
            }

            Add(SargabilityFindingKind.SpatialNearestNeighborNotIndexed, ColumnName(distance.Column)!, sorted, first, distance.Column, scopeChain, walker);
        }

        private ScalarExpression SortedExpression(QuerySpecification node, ScalarExpression sorted) =>
            sorted is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [var alias] }
                ? node.SelectElements.OfType<SelectScalarExpression>()
                    .FirstOrDefault(element => catalog.IdentifierComparer.Equals(element.ColumnName?.Value, alias.Value))?.Expression ?? sorted
                : sorted;

        private static IEnumerable<BooleanExpression> InnerFilters(QuerySpecification node)
        {
            if (node.WhereClause?.SearchCondition is { } where)
            {
                yield return where;
            }

            var joins = new Stack<TableReference>(node.FromClause.TableReferences);
            while (joins.TryPop(out var reference))
            {
                if (reference is not QualifiedJoin join)
                {
                    continue;
                }

                joins.Push(join.FirstTableReference);
                joins.Push(join.SecondTableReference);
                if (join.QualifiedJoinType == QualifiedJoinType.Inner)
                {
                    yield return join.SearchCondition;
                }
            }
        }

        private bool RejectsNullDistance(BooleanExpression filter, SpatialCall distance, ScopeChain scopeChain, ModuleWalker walker, Func<ScalarExpression, bool> accepts) =>
            PredicateTreeWalker.FlattenAnd(filter).Any(conjunct => UnwrapBooleanParentheses(conjunct) switch
            {
                BooleanIsNullExpression { IsNot: true } isNotNull => MatchesDistanceCall(isNotNull.Expression, distance, scopeChain, walker, accepts),
                BooleanComparisonExpression comparison => MatchesDistanceCall(comparison.FirstExpression, distance, scopeChain, walker, accepts)
                    || MatchesDistanceCall(comparison.SecondExpression, distance, scopeChain, walker, accepts),
                BooleanTernaryExpression { TernaryExpressionType: BooleanTernaryExpressionType.Between } between =>
                    MatchesDistanceCall(between.FirstExpression, distance, scopeChain, walker, accepts),
                BooleanNotExpression negated => UnwrapBooleanParentheses(negated.Expression) switch
                {
                    BooleanIsNullExpression { IsNot: false } isNull => MatchesDistanceCall(isNull.Expression, distance, scopeChain, walker, accepts),
                    BooleanComparisonExpression inner => MatchesDistanceCall(inner.FirstExpression, distance, scopeChain, walker, accepts)
                        || MatchesDistanceCall(inner.SecondExpression, distance, scopeChain, walker, accepts),
                    _ => false,
                },
                _ => false,
            });

        private bool MatchesDistanceCall(ScalarExpression expression, SpatialCall target, ScopeChain scopeChain, ModuleWalker walker, Func<ScalarExpression, bool> accepts) =>
            ReadSpatialCall(expression, scopeChain, walker, accepts) is { Method: SpatialDistanceMethod } candidate
            && candidate.ColumnIsTarget == target.ColumnIsTarget
            && SameSpatialColumn(candidate.Column, target.Column, scopeChain, walker)
            && string.Equals(
                Common.FragmentTextRenderer.Render(candidate.Argument),
                Common.FragmentTextRenderer.Render(target.Argument),
                StringComparison.OrdinalIgnoreCase);

        private bool HasSpatialIndexForMethod(ColumnReferenceExpression columnRef, string method, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (scopeChain.Count == 0
                || ColumnName(columnRef) is not { } columnName)
            {
                return false;
            }

            var info = ResolveIndexInfo(columnRef, scopeChain, walker);
            if (info.Type?.Category == SqlTypeCategory.Geography
                && (string.Equals(method, "STOverlaps", StringComparison.Ordinal) || string.Equals(method, "STTouches", StringComparison.Ordinal)))
            {
                return false;
            }

            if (info.TableQualifiedName is not { } tableName
                || catalog.Find(tableName, walker.CurrentProcScope) is not { } table)
            {
                return false;
            }

            return table.Indexes.Any(i => i.IsSpatialIndex && !i.IsDisabled
                && i.KeyColumns.Concat(i.IncludedColumns).Contains(columnName, catalog.IdentifierComparer));
        }

        private bool SameSpatialColumn(ColumnReferenceExpression first, ColumnReferenceExpression second, ScopeChain scopeChain, ModuleWalker walker) =>
            catalog.IdentifierComparer.Equals(ColumnName(first), ColumnName(second))
            && IsSameRelation(first, ResolveIndexInfo(first, scopeChain, walker).TableQualifiedName, second, scopeChain, walker);

        private static bool IsServedBySpatialIndex(SpatialComparison spatial)
        {
            if (!spatial.MethodFirst)
            {
                return false;
            }

            if (spatial.Method == SpatialDistanceMethod)
            {
                return IsUpperBound(spatial.Comparison);
            }

            return SpatialMethodWithArgumentsSwapped.ContainsKey(spatial.Method)
                && spatial.Comparison == BooleanComparisonType.Equals
                && IsIntegerValue(spatial.Comparand, "1");
        }

        private static string? SupportedForm(SpatialComparison spatial)
        {
            var column = Common.FragmentTextRenderer.Render(spatial.Column.MultiPartIdentifier);
            var argument = Common.FragmentTextRenderer.Render(spatial.Argument);

            if (spatial.Method == SpatialDisjointMethod)
            {
                return spatial.Comparison == BooleanComparisonType.Equals && IsIntegerValue(spatial.Comparand, "0")
                    ? $"{column}.{SpatialIntersectsMethod}({argument}) = 1"
                    : null;
            }

            if (!SpatialMethodWithArgumentsSwapped.TryGetValue(spatial.Method, out var swapped))
            {
                return null;
            }

            var method = spatial.ColumnIsTarget ? spatial.Method : swapped;
            if (spatial.Method == SpatialDistanceMethod)
            {
                if (!IsUpperBound(spatial.Comparison))
                {
                    return null;
                }

                var bound = spatial.Comparison == BooleanComparisonType.LessThan ? "<" : "<=";
                return $"{column}.{method}({argument}) {bound} {Common.FragmentTextRenderer.Render(spatial.Comparand)}";
            }

            return AsksForTrue(spatial) ? $"{column}.{method}({argument}) = 1" : null;
        }

        private static bool AsksForTrue(SpatialComparison spatial) => spatial.Comparison switch
        {
            BooleanComparisonType.Equals => IsIntegerValue(spatial.Comparand, "1"),
            BooleanComparisonType.GreaterThan or BooleanComparisonType.NotEqualToBrackets or BooleanComparisonType.NotEqualToExclamation =>
                IsIntegerValue(spatial.Comparand, "0"),
            _ => false,
        };

        private static bool IsIntegerValue(ScalarExpression expression, string value) =>
            UnwrapParentheses(expression) is IntegerLiteral literal && literal.Value == value;

        private static bool IsUpperBound(BooleanComparisonType comparison) =>
            comparison is BooleanComparisonType.LessThan or BooleanComparisonType.LessThanOrEqualTo;
    }
}
