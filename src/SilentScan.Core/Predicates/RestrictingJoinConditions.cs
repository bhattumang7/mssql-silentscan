using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Predicates.Normalization;

namespace SilentScan.Core.Predicates;

internal sealed class RestrictingJoinConditions(
    DatabaseCatalog catalog, ScopeChain scopeChain, IReadOnlyList<QualifiedJoin> joins, BooleanExpression? whereCondition)
{
    private readonly DirectColumnResolver directColumns = new(catalog);

    public IReadOnlyList<BooleanExpression> Between(string firstAlias, string secondAlias)
    {
        var connecting = joins.FirstOrDefault(j => Splits(j, firstAlias, secondAlias));
        var restricting = joins
            .Where(j => j.QualifiedJoinType == QualifiedJoinType.Inner || j == connecting)
            .SelectMany(j => PredicateTreeWalker.FlattenAnd(j.SearchCondition))
            .Concat(PredicateTreeWalker.FlattenAnd(whereCondition))
            .ToList();
        var undecided = joins.Where(j => j.QualifiedJoinType != QualifiedJoinType.Inner && j != connecting).ToList();
        var added = restricting.ToList();

        while (added.Count > 0)
        {
            var rejecting = undecided.Where(j => added.Exists(condition => RejectsNullRowsOf(condition, NullSuppliedAliases(j)))).ToList();
            added = [.. rejecting.SelectMany(j => PredicateTreeWalker.FlattenAnd(j.SearchCondition))];
            restricting.AddRange(added);
            undecided = [.. undecided.Except(rejecting)];
        }

        return restricting;
    }

    private bool RejectsNullRowsOf(BooleanExpression condition, IEnumerable<string?> aliases) => condition switch
    {
        BooleanParenthesisExpression parenthesis => RejectsNullRowsOf(parenthesis.Expression, aliases),
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and =>
            RejectsNullRowsOf(and.FirstExpression, aliases) || RejectsNullRowsOf(and.SecondExpression, aliases),
        BooleanBinaryExpression or =>
            RejectsNullRowsOf(or.FirstExpression, aliases) && RejectsNullRowsOf(or.SecondExpression, aliases),
        BooleanIsNullExpression { IsNot: false, Expression: ColumnReferenceExpression } => false,
        _ => ReferencesAny(condition, aliases),
    };

    private bool ReferencesAny(BooleanExpression condition, IEnumerable<string?> aliases)
    {
        var referenced = ReferencedAliases(condition);
        return aliases.Any(a => a is null || referenced.Contains(null) || referenced.Contains(a));
    }

    private HashSet<string?> ReferencedAliases(BooleanExpression condition)
    {
        var collector = new ColumnAliasHelpers.RawColumnReferenceCollector();
        condition.Accept(collector);

        return new HashSet<string?>(
            collector.References
                .Where(r => r.MultiPartIdentifier is { Identifiers.Count: > 0 })
                .Select(r => directColumns.QualifierOf(r.MultiPartIdentifier.Identifiers, scopeChain)),
            catalog.IdentifierComparer);
    }

    private bool Splits(QualifiedJoin join, string firstAlias, string secondAlias) =>
        (Exposes(join.FirstTableReference, firstAlias) && Exposes(join.SecondTableReference, secondAlias))
        || (Exposes(join.FirstTableReference, secondAlias) && Exposes(join.SecondTableReference, firstAlias));

    private bool Exposes(TableReference tableReference, string alias) =>
        ExposedNames(tableReference).Any(name => name is not null && catalog.IdentifierComparer.Equals(name, alias));

    private static IEnumerable<string?> NullSuppliedAliases(QualifiedJoin join) => join.QualifiedJoinType switch
    {
        QualifiedJoinType.LeftOuter => ExposedNames(join.SecondTableReference),
        QualifiedJoinType.RightOuter => ExposedNames(join.FirstTableReference),
        _ => ExposedNames(join.FirstTableReference).Concat(ExposedNames(join.SecondTableReference)),
    };

    private static IEnumerable<string?> ExposedNames(TableReference tableReference) => tableReference switch
    {
        JoinTableReference join => ExposedNames(join.FirstTableReference).Concat(ExposedNames(join.SecondTableReference)),
        JoinParenthesisTableReference parenthesis => ExposedNames(parenthesis.Join),
        TableReferenceWithAlias { Alias: { } alias } => [alias.Value],
        NamedTableReference named => [named.SchemaObject.BaseIdentifier.Value],
        VariableTableReference variable => [variable.Variable.Name],
        _ => [null],
    };
}
