using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Lineage;

namespace SilentScan.Core.Predicates;

internal static class SelfComparedColumnDetector
{
    internal readonly record struct Hit(ColumnReferenceExpression BareOperand, string ColumnName, string EnclosingQualifier);

    private static readonly HashSet<BooleanComparisonType> ComparedBySelf =
    [
        BooleanComparisonType.Equals,
        BooleanComparisonType.NotEqualToBrackets,
        BooleanComparisonType.NotEqualToExclamation,
        BooleanComparisonType.LessThan,
        BooleanComparisonType.GreaterThan,
        BooleanComparisonType.LessThanOrEqualTo,
        BooleanComparisonType.GreaterThanOrEqualTo,
    ];

    public static Hit? Detect(BooleanComparisonExpression node, ScopeChain scopeChain, StringComparer comparer)
    {
        if (scopeChain.Count < 2
            || !ComparedBySelf.Contains(node.ComparisonType)
            || node.FirstExpression is not ColumnReferenceExpression { ColumnType: ColumnType.Regular } first
            || node.SecondExpression is not ColumnReferenceExpression { ColumnType: ColumnType.Regular } second
            || BareAndQualified(first, second) is not var (bare, qualified))
        {
            return null;
        }

        var name = bare.MultiPartIdentifier.Identifiers[0].Value;
        var alias = qualified.MultiPartIdentifier.Identifiers[0].Value;
        if (!comparer.Equals(qualified.MultiPartIdentifier.Identifiers[1].Value, name)
            || OwnersOf(scopeChain[0].ByAlias, name, comparer) is not [var innerOwner]
            || !comparer.Equals(innerOwner, alias))
        {
            return null;
        }

        return EnclosingOwner(scopeChain, name, comparer) is { } enclosing ? new Hit(bare, name, enclosing) : null;
    }

    private static (ColumnReferenceExpression Bare, ColumnReferenceExpression Qualified)? BareAndQualified(ColumnReferenceExpression first, ColumnReferenceExpression second) =>
        (first.MultiPartIdentifier.Identifiers.Count, second.MultiPartIdentifier.Identifiers.Count) switch
        {
            (1, 2) => (first, second),
            (2, 1) => (second, first),
            _ => null,
        };

    private static string? EnclosingOwner(ScopeChain scopeChain, string name, StringComparer comparer)
    {
        foreach (var scope in scopeChain.Skip(1))
        {
            var owners = OwnersOf(scope.ByAlias, name, comparer);
            if (owners.Count > 0)
            {
                return owners is [var only] ? only : null;
            }
        }

        return null;
    }

    private static List<string> OwnersOf(IReadOnlyDictionary<string, ScopeEntry> byAlias, string name, StringComparer comparer) =>
        [.. byAlias.Where(pair => pair.Value.Relation.FindColumn(name, comparer) is not null).Select(pair => pair.Key)];
}
