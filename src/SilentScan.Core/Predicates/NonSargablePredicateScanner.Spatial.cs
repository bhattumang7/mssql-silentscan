using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Lineage;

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
    };

    private sealed record SpatialComparison(
        ColumnReferenceExpression Column, string Method, bool ColumnIsTarget, ScalarExpression Argument, BooleanComparisonType Comparison, ScalarExpression Comparand, bool MethodFirst = true);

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
            ScalarExpression side, BooleanComparisonType comparison, ScalarExpression comparand, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (UnwrapParentheses(side) is not FunctionCall { Parameters: [var argument] } call)
            {
                return null;
            }

            var method = call.FunctionName.Value;
            if (call.CallTarget is MultiPartIdentifierCallTarget target)
            {
                var column = new ColumnReferenceExpression { MultiPartIdentifier = target.MultiPartIdentifier };
                return IsColumnFree(argument) && HasSpatialIndex(column, scopeChain, walker)
                    ? new SpatialComparison(column, method, true, argument, comparison, comparand)
                    : null;
            }

            return call.CallTarget is ExpressionCallTarget { Expression: var receiver }
                && IsColumnFree(receiver)
                && UnwrapParentheses(argument) is ColumnReferenceExpression passed
                && HasSpatialIndex(passed, scopeChain, walker)
                    ? new SpatialComparison(passed, method, false, receiver, comparison, comparand)
                    : null;
        }

        private bool HasSpatialIndex(ColumnReferenceExpression columnRef, ScopeChain scopeChain, ModuleWalker walker)
        {
            if (scopeChain.Count == 0
                || ColumnName(columnRef) is not { } columnName
                || ResolveIndexInfo(columnRef, scopeChain, walker).TableQualifiedName is not { } tableName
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
                return IsUpperBound(spatial.Comparison)
                    ? $"{column}.{method}({argument}) {(spatial.Comparison == BooleanComparisonType.LessThan ? "<" : "<=")} {Common.FragmentTextRenderer.Render(spatial.Comparand)}"
                    : null;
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
