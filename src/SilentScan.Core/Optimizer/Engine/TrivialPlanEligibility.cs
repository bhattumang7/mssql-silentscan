using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine;

public enum TrivialPlanVerdict
{
    Eligible,
    NotEligible,
    DataDependent,
}

internal static class TrivialPlanEligibility
{
    private enum Kind
    {
        Eq,
        Range,
        Ne,
        In,
        Or,
        IsNull,
        NotNull,
        Opaque,
    }

    private sealed record Conjunct(Kind Kind, HashSet<string> Columns);

    public static TrivialPlanVerdict Evaluate(RelOp root, ColRefTable colRefs, StringComparer comparer)
    {
        var predicates = new List<ScalarOp>();
        var referenced = new List<ColRefSet>();
        var hasProjection = false;
        var current = root;
        while (true)
        {
            switch (current)
            {
                case RelSelect select:
                    predicates.Add(select.Predicate);
                    referenced.Add(select.Predicate.UsedColRefs());
                    current = select.Child;
                    continue;
                case RelProject project:
                    hasProjection = true;
                    foreach (var assignment in project.Assignments)
                    {
                        referenced.Add(assignment.Expression.UsedColRefs());
                    }

                    referenced.Add(ColRefSet.From(project.OutputCols));
                    current = project.Child;
                    continue;
                case RelSort sort:
                    hasProjection = true;
                    referenced.Add(ColRefSet.From(sort.OrderBy.Select(k => k.ColRef)));
                    current = sort.Child;
                    continue;
                case RelTop { Percent: not null }:
                    return TrivialPlanVerdict.NotEligible;
                case RelTop top:
                    current = top.Child;
                    continue;
                case RelGroupBy { GroupByCols.Count: 0, HasAggregateExpressions: true, HasMinMaxOrDistinctAggregate: true }:
                    return TrivialPlanVerdict.NotEligible;
                case RelGroupBy { GroupByCols.Count: 0, HasAggregateExpressions: true } groupBy:
                    hasProjection = true;
                    referenced.Add(ColRefSet.From(groupBy.AggInputCols ?? EquatableList<ColRefId>.Empty));
                    current = groupBy.Child;
                    continue;
                case RelConstTableGet:
                    return TrivialPlanVerdict.Eligible;
                case RelGet get:
                    return EvaluateGet(get, predicates, referenced, hasProjection, colRefs, comparer);
                default:
                    return TrivialPlanVerdict.DataDependent;
            }
        }
    }

    private static TrivialPlanVerdict EvaluateGet(
        RelGet get,
        List<ScalarOp> predicates,
        List<ColRefSet> referenced,
        bool hasProjection,
        ColRefTable colRefs,
        StringComparer comparer)
    {
        var table = get.Table;
        if (get.TvfKind is not null
            || table.Kind != CatalogTableKind.Table
            || table.IsMemoryOptimized
            || table.PartitionSchemeName is not null
            || get.TableHints is { ForceScan: true } or { ForcedIndexes: not null })
        {
            return TrivialPlanVerdict.DataDependent;
        }

        if (get.TableHints is { ForceSeek: true } or { TableSample: true })
        {
            if (predicates.Count == 0 || table.Indexes.Count == 0)
            {
                return TrivialPlanVerdict.NotEligible;
            }

            if (!table.Indexes.Any(i => i is { IsClustered: true, IsDisabled: false }))
            {
                return TrivialPlanVerdict.DataDependent;
            }
        }

        var enabled = table.Indexes.Where(i => !i.IsDisabled).ToList();
        if (enabled.Any(i => i.IsFiltered || i.IsColumnstore || i.IsXmlIndex || i.IsSpatialIndex || i.IsJsonIndex || i.IsVectorIndex || i.IsHash || i.KeyColumns.Count == 0 && !i.IsClustered))
        {
            return TrivialPlanVerdict.DataDependent;
        }

        var nameOf = new Dictionary<ColRefId, string>();
        foreach (var binding in get.ColumnBindings)
        {
            nameOf[binding.ColRef] = binding.ColumnName;
        }

        var required = new HashSet<string>(comparer);
        foreach (var binding in get.ColumnBindings)
        {
            var needed = !hasProjection && get.OutputCols.Contains(binding.ColRef)
                || referenced.Any(r => r.Contains(binding.ColRef));
            if (needed)
            {
                required.Add(binding.ColumnName);
            }
        }

        var conjuncts = new List<Conjunct>();
        foreach (var predicate in predicates.SelectMany(Flatten))
        {
            if (Classify(predicate, nameOf, comparer) is not { } conjunct)
            {
                return TrivialPlanVerdict.DataDependent;
            }

            conjuncts.Add(conjunct);
        }

        foreach (var conjunct in conjuncts)
        {
            required.UnionWith(conjunct.Columns);
        }

        bool NotNull(string column) => table.FindColumn(column, comparer) is { IsNullable: false };

        if (conjuncts.Any(c => c.Kind == Kind.IsNull && c.Columns.All(NotNull)))
        {
            return TrivialPlanVerdict.Eligible;
        }

        conjuncts.RemoveAll(c => c.Kind == Kind.NotNull && c.Columns.All(NotNull));

        if (enabled.Count == 0)
        {
            return TrivialPlanVerdict.Eligible;
        }

        var clustered = enabled.FirstOrDefault(i => i.IsClustered);
        var withHeap = clustered is null;

        bool Covers(CatalogIndex index)
        {
            if (index.IsClustered)
            {
                return true;
            }

            var available = new HashSet<string>(index.KeyColumns.Concat(index.IncludedColumns), comparer);
            if (clustered is not null)
            {
                available.UnionWith(clustered.KeyColumns);
            }

            return required.IsSubsetOf(available);
        }

        List<Conjunct> SeekMatches(CatalogIndex index)
        {
            if (index.KeyColumns.Count == 0)
            {
                return [];
            }

            var lead = index.KeyColumns[0];
            var direct = conjuncts
                .Where(c => c.Kind is Kind.Eq or Kind.Range or Kind.In or Kind.IsNull or Kind.NotNull && c.Columns.Contains(lead))
                .ToList();
            if (direct.Count > 0)
            {
                return direct;
            }

            return [.. conjuncts.Where(c => c.Kind is Kind.Or or Kind.Ne && c.Columns.Count == 1 && c.Columns.Contains(lead))];
        }

        bool IsSingleRow(CatalogIndex index) =>
            index.IsUnique && index.KeyColumns.Count > 0
            && index.KeyColumns.All(key => conjuncts.Any(c => c.Kind == Kind.Eq && c.Columns.Contains(key)));

        var anySeek = enabled.Any(i => SeekMatches(i).Count > 0);
        var candidates = new List<(bool Covers, bool SingleRow)>();
        foreach (var index in enabled)
        {
            if (SeekMatches(index).Count == 0 && anySeek)
            {
                continue;
            }

            var covers = Covers(index);
            var singleRow = IsSingleRow(index);
            if (covers || singleRow)
            {
                candidates.Add((covers, singleRow));
            }
        }

        if (withHeap && !anySeek)
        {
            candidates.Add((true, false));
        }

        var leadingForNe = enabled.Where(i => i.KeyColumns.Count > 0).Select(i => i.KeyColumns[0]).ToList();
        if (conjuncts.Any(c => c.Kind == Kind.Ne && leadingForNe.Any(c.Columns.Contains)))
        {
            return TrivialPlanVerdict.DataDependent;
        }

        if (candidates.Count == 0)
        {
            return TrivialPlanVerdict.NotEligible;
        }

        var leadingColumns = enabled.Where(i => i.KeyColumns.Count > 0).Select(i => i.KeyColumns[0]).ToList();
        var unabsorbed = conjuncts.Any(c =>
            c.Kind is Kind.Or or Kind.Ne or Kind.In
            && !leadingColumns.Any(c.Columns.Contains));
        if (unabsorbed && !candidates.Any(c => c.SingleRow))
        {
            return TrivialPlanVerdict.NotEligible;
        }

        if (candidates.Any(c => c.SingleRow))
        {
            return TrivialPlanVerdict.Eligible;
        }

        return enabled.Count <= 1 && clustered is not null ? TrivialPlanVerdict.Eligible : TrivialPlanVerdict.DataDependent;
    }

    private static IEnumerable<ScalarOp> Flatten(ScalarOp predicate)
    {
        if (predicate is ScaLogical { Operator: LogicalBoolOp.And } and)
        {
            foreach (var child in and.Children)
            {
                foreach (var inner in Flatten(child))
                {
                    yield return inner;
                }
            }

            yield break;
        }

        yield return predicate;
    }

    private static string? ColumnOf(ScalarOp op, Dictionary<ColRefId, string> nameOf) => op switch
    {
        ScaColRef c when nameOf.TryGetValue(c.ColRef, out var name) => name,
        ScaConvert { Child: var child } => ColumnOf(child, nameOf),
        _ => null,
    };

    private static bool IsExternal(ScalarOp op, Dictionary<ColRefId, string> nameOf)
    {
        if (op is ScaSubquery or ScaUnsupported)
        {
            return false;
        }

        var used = op.UsedColRefs();
        return !nameOf.Keys.Any(used.Contains);
    }

    private static Conjunct? Classify(ScalarOp predicate, Dictionary<ColRefId, string> nameOf, StringComparer comparer)
    {
        HashSet<string> Set(params string[] columns) => new(columns, comparer);

        switch (predicate)
        {
            case ScaComp { IsNullSafe: false } cmp:
            {
                var leftCol = ColumnOf(cmp.Left, nameOf);
                var rightCol = ColumnOf(cmp.Right, nameOf);
                if (leftCol is not null && rightCol is null && IsExternal(cmp.Right, nameOf))
                {
                    return new Conjunct(KindOf(cmp.Operator), Set(leftCol));
                }

                if (rightCol is not null && leftCol is null && IsExternal(cmp.Left, nameOf))
                {
                    return new Conjunct(KindOf(cmp.Operator), Set(rightCol));
                }

                return Opaque(predicate, nameOf, comparer);
            }

            case ScaIsNull { Child: var child } isNull when ColumnOf(child, nameOf) is { } column:
                return new Conjunct(isNull.IsNotNull ? Kind.NotNull : Kind.IsNull, Set(column));

            case ScaInList { IsNot: false } list when ColumnOf(list.Column, nameOf) is { } column && list.Values.All(v => IsExternal(v, nameOf)):
                return new Conjunct(list.Values.Count == 1 ? Kind.Eq : Kind.In, Set(column));

            case ScaBetween { IsNot: false } between
                when ColumnOf(between.Column, nameOf) is { } column && IsExternal(between.Low, nameOf) && IsExternal(between.High, nameOf):
                return new Conjunct(Kind.Range, Set(column));

            case ScaLike { IsNot: false, Escape: null, Pattern: ScaConst { Value: string pattern } } like
                when ColumnOf(like.Column, nameOf) is { } column && pattern.Length > 0 && pattern[0] is not ('%' or '_' or '['):
                return new Conjunct(Kind.Range, Set(column));

            case ScaLogical { Operator: LogicalBoolOp.Not, Children: [ScaComp { IsNullSafe: false, Operator: ComparisonOperator.Equal } inner] }:
                return Classify(inner, nameOf, comparer) is { Kind: Kind.Eq } eq ? new Conjunct(Kind.Ne, eq.Columns) : null;

            case ScaLogical { Operator: LogicalBoolOp.Or } or:
            {
                var columns = new HashSet<string>(comparer);
                foreach (var child in or.Children)
                {
                    if (Classify(child, nameOf, comparer) is not { Kind: Kind.Eq or Kind.Range or Kind.IsNull or Kind.In } leaf)
                    {
                        return null;
                    }

                    columns.UnionWith(leaf.Columns);
                }

                return new Conjunct(Kind.Or, columns);
            }

            case ScaLike:
                return null;

            default:
                return Opaque(predicate, nameOf, comparer);
        }
    }

    private static Conjunct? Opaque(ScalarOp predicate, Dictionary<ColRefId, string> nameOf, StringComparer comparer)
    {
        if (predicate is ScaSubquery or ScaUnsupported or ScaCase or ScaAggFunc)
        {
            return null;
        }

        var columns = new HashSet<string>(comparer);
        var used = predicate.UsedColRefs();
        foreach (var (colRef, name) in nameOf)
        {
            if (used.Contains(colRef))
            {
                columns.Add(name);
            }
        }

        return columns.Count == 0 ? null : new Conjunct(Kind.Opaque, columns);
    }

    private static Kind KindOf(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => Kind.Eq,
        ComparisonOperator.NotEqual => Kind.Ne,
        _ => Kind.Range,
    };
}
