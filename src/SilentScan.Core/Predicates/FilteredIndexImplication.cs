using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Predicates;

internal sealed class FilteredIndexImplication(FilteredIndexFilter filter, IFilterColumnResolver columns, StringComparer comparer)
{
    public bool IsBlockedByParameter(IReadOnlyList<BooleanExpression> conjuncts, TSqlFragment trigger, string triggerColumn)
    {
        var builder = new FilteredIndexConstraintBuilder(columns);
        var converted = conjuncts.Select(conjunct => (Conjunct: conjunct, Constraint: builder.Convert(conjunct))).ToList();
        if (converted.Any(c => c.Constraint.Kind == ConjunctKind.Opaque)
            || !filter.Columns.TryGetValue(triggerColumn, out var triggerFilter)
            || triggerFilter.Values.IsEmpty
            || !TriggerIsAParameterConstraint(converted, trigger, triggerColumn))
        {
            return false;
        }

        var constraints = converted.Select(c => c.Constraint).Where(c => c.Kind == ConjunctKind.Constraint).ToList();
        var query = Gather(constraints, skipParameter: false);
        var withoutParameter = Gather(constraints, skipParameter: true);
        if (query is null || withoutParameter is null || Implied(query, triggerColumn) != false)
        {
            return false;
        }

        return AllOtherColumnsMatchOnceTheParameterColumnsAreLiterals(query, withoutParameter, triggerColumn);
    }

    private bool TriggerIsAParameterConstraint(
        List<(BooleanExpression Conjunct, ConjunctConstraint Constraint)> converted, TSqlFragment trigger, string triggerColumn)
    {
        var holder = converted.FirstOrDefault(c => Encloses(c.Conjunct, trigger));
        return holder.Constraint is { Kind: ConjunctKind.Constraint, Set.UsesParameter: true } constraint
            && comparer.Equals(constraint.Column, triggerColumn);
    }

    private static bool Encloses(TSqlFragment outer, TSqlFragment inner) =>
        outer.StartOffset <= inner.StartOffset && inner.StartOffset + inner.FragmentLength <= outer.StartOffset + outer.FragmentLength;

    private Dictionary<string, ColumnSet>? Gather(IReadOnlyList<ConjunctConstraint> constraints, bool skipParameter)
    {
        var gathered = new Dictionary<string, ColumnSet>(comparer);
        foreach (var constraint in constraints.Where(c => !(skipParameter && c.Set!.UsesParameter)))
        {
            var column = constraint.Column!;
            var combined = gathered.TryGetValue(column, out var existing) ? existing.IntersectWith(constraint.Set!) : constraint.Set;
            if (combined is null || combined.IsContradiction)
            {
                return null;
            }

            gathered[column] = combined;
        }

        return gathered;
    }

    private bool? Implied(Dictionary<string, ColumnSet> query, string column) =>
        (query.GetValueOrDefault(column) ?? ColumnSet.Everything).Implies(filter.Columns[column]);

    private bool AllOtherColumnsMatchOnceTheParameterColumnsAreLiterals(
        Dictionary<string, ColumnSet> query, Dictionary<string, ColumnSet> withoutParameter, string triggerColumn)
    {
        var pinned = new Dictionary<string, ColumnSet>(query, comparer);
        var otherParameterColumns = query
            .Where(entry => entry.Value.UsesParameter && !comparer.Equals(entry.Key, triggerColumn))
            .Select(entry => entry.Key)
            .Where(filter.Columns.ContainsKey);
        foreach (var column in otherParameterColumns)
        {
            var literal = (withoutParameter.GetValueOrDefault(column) ?? ColumnSet.Everything).IntersectWith(filter.Columns[column]);
            if (literal is null || literal.IsContradiction)
            {
                return false;
            }

            pinned[column] = literal;
        }

        return filter.Columns.Keys.Where(column => !comparer.Equals(column, triggerColumn)).All(column => Implied(pinned, column) == true);
    }
}
