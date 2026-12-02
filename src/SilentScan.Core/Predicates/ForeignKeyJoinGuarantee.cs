using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;

namespace SilentScan.Core.Predicates;

internal static class ForeignKeyJoinGuarantee
{
    public static bool MatchesEveryPreservedRow(QualifiedJoin join, DatabaseCatalog catalog, Func<string, bool> isNullSupplied)
    {
        var (preservedReference, suppliedReference) = join.QualifiedJoinType switch
        {
            QualifiedJoinType.LeftOuter => (join.FirstTableReference, join.SecondTableReference),
            QualifiedJoinType.RightOuter => (join.SecondTableReference, join.FirstTableReference),
            _ => (null, null),
        };
        if (preservedReference is not NamedTableReference preserved
            || suppliedReference is not NamedTableReference supplied
            || isNullSupplied(AliasOf(preserved))
            || OnPairs(join.SearchCondition, AliasOf(preserved), AliasOf(supplied), catalog.IdentifierComparer) is not { Count: > 0 } pairs)
        {
            return false;
        }

        var preservedName = SchemaObjectNameHelper.Qualify(preserved.SchemaObject);
        var suppliedName = SchemaObjectNameHelper.Qualify(supplied.SchemaObject);
        return catalog.ForeignKeys
            .Where(key => catalog.IdentifierComparer.Equals(key.ParentTableQualifiedName, preservedName)
                && catalog.IdentifierComparer.Equals(key.ReferencedTableQualifiedName, suppliedName))
            .GroupBy(key => key.ConstraintName, catalog.IdentifierComparer)
            .Any(constraint => IsGuarantee([.. constraint], pairs, preservedName, catalog));
    }

    private static bool IsGuarantee(IReadOnlyList<ForeignKeyRelationship> columns, List<(string Preserved, string Supplied)> pairs, string preservedName, DatabaseCatalog catalog)
    {
        var comparer = catalog.IdentifierComparer;
        return columns.All(key => !key.IsNotTrusted && !key.IsDisabled)
            && columns.Count == pairs.Count
            && columns.All(key => pairs.Exists(pair => comparer.Equals(pair.Preserved, key.ParentColumnName) && comparer.Equals(pair.Supplied, key.ReferencedColumnName)))
            && columns.All(key => catalog.Find(preservedName)?.FindColumn(key.ParentColumnName, comparer) is { IsNullable: false });
    }

    private static string AliasOf(NamedTableReference named) => named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value;

    private static List<(string Preserved, string Supplied)>? OnPairs(BooleanExpression? condition, string preservedAlias, string suppliedAlias, StringComparer comparer)
    {
        var pairs = new List<(string, string)>();
        foreach (var conjunct in PredicateTreeWalker.FlattenAnd(condition))
        {
            if (conjunct is not BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals, FirstExpression: ColumnReferenceExpression first, SecondExpression: ColumnReferenceExpression second }
                || PairOf(first, second, preservedAlias, suppliedAlias, comparer) is not { } pair)
            {
                return null;
            }

            pairs.Add(pair);
        }

        return pairs;
    }

    private static (string, string)? PairOf(ColumnReferenceExpression first, ColumnReferenceExpression second, string preservedAlias, string suppliedAlias, StringComparer comparer)
    {
        var (firstQualifier, firstColumn) = Split(first);
        var (secondQualifier, secondColumn) = Split(second);
        if (firstQualifier is null || secondQualifier is null)
        {
            return null;
        }

        if (comparer.Equals(firstQualifier, preservedAlias) && comparer.Equals(secondQualifier, suppliedAlias))
        {
            return (firstColumn, secondColumn);
        }

        return comparer.Equals(firstQualifier, suppliedAlias) && comparer.Equals(secondQualifier, preservedAlias) ? (secondColumn, firstColumn) : null;
    }

    private static (string? Qualifier, string Column) Split(ColumnReferenceExpression reference) =>
        reference.MultiPartIdentifier?.Identifiers is { Count: >= 2 } ids ? (ids[^2].Value, ids[^1].Value) : (null, string.Empty);
}
