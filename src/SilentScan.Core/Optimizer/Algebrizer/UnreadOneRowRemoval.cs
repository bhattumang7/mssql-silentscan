using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

internal static class UnreadOneRowRemoval
{
    internal static RelOp Apply(RelOp root, ColRefTable colTable) =>
        Walk(root, LogicalPropertyDeriver.Derive(root, colTable).OutputCols, aggregateRead: false, duplicateInsensitive: false, colTable);

    private static RelOp Walk(RelOp op, ColRefSet read, bool aggregateRead, bool duplicateInsensitive, ColRefTable colTable) => op switch
    {
        RelProject project => Project(project, read, duplicateInsensitive, colTable),
        RelSelect select => select with
        {
            Child = Walk(
                select.Child,
                read.Union(select.Predicate.UsedColRefs()),
                aggregateRead || UnusedAggregateRemoval.MayReadAggregate(select.Predicate),
                duplicateInsensitive,
                colTable),
        },
        RelSort sort => sort with
        {
            Child = Walk(
                sort.Child,
                sort.OrderBy.Aggregate(read, static (columns, key) => columns.Add(key.ColRef)),
                aggregateRead,
                duplicateInsensitive,
                colTable),
        },
        RelTop top => top with { Child = Walk(top.Child, read, aggregateRead, duplicateInsensitive: false, colTable) },
        RelSpool spool => spool with
        {
            Child = Walk(spool.Child, ColRefSet.From(spool.OutputCols), aggregateRead: true, duplicateInsensitive: false, colTable),
        },
        RelSequenceProject window => window with
        {
            Child = Walk(window.Child, ReadByWindow(window, read), aggregateRead: true, duplicateInsensitive: false, colTable),
        },
        RelUnionAll union => union with
        {
            Left = Walk(
                union.Left,
                ColRefSet.From(union.ColumnMappings.Select(static map => map.LeftCol)),
                aggregateRead,
                duplicateInsensitive,
                colTable),
            Right = Walk(
                union.Right,
                ColRefSet.From(union.ColumnMappings.Select(static map => map.RightCol)),
                aggregateRead,
                duplicateInsensitive,
                colTable),
        },
        RelGroupBy unread when IsUnreadScalarAggregate(unread, read, aggregateRead) => OneRowOf(unread, colTable),
        RelGroupBy groupBy => Aggregate(groupBy, colTable),
        RelJoin join => Join(join, read, aggregateRead, duplicateInsensitive, colTable),
        _ => op,
    };

    private static RelOp OneRowOf(RelGroupBy unread, ColRefTable colTable) => unread.EmptyGroupingList
        ? new RelTop(
            Walk(unread.Child, ColRefSet.Empty, aggregateRead: false, duplicateInsensitive: false, colTable),
            ConstantCount: 1,
            Percent: null,
            Offset: null,
            IsVariable: false)
        : new RelConstTableGet(1, EquatableList<ColRefId>.Empty);

    private static RelOp Project(RelProject project, ColRefSet read, bool duplicateInsensitive, ColRefTable colTable)
    {
        var columns = read;
        var aggregateRead = false;
        foreach (var assignment in project.Assignments.Where(assignment => read.Contains(assignment.OutputCol)))
        {
            columns = columns.Union(assignment.Expression.UsedColRefs());
            aggregateRead |= UnusedAggregateRemoval.MayReadAggregate(assignment.Expression);
        }

        var deterministic = project.Assignments.All(static assignment => JoinEliminator.IsDeterministicProjectItem(assignment.Expression));
        var child = Walk(project.Child, columns, aggregateRead, duplicateInsensitive && deterministic, colTable);
        if (child is not RelConstTableGet { OutputCols.Count: 0 } || aggregateRead)
        {
            return project with { Child = child };
        }

        if (!ColRefSet.From(project.OutputCols).Overlaps(read))
        {
            return child;
        }

        var dropped = ColRefSet.From(project.Assignments
            .Where(assignment => !read.Contains(assignment.OutputCol) && UnusedAggregateRemoval.MayReadAggregate(assignment.Expression))
            .Select(static assignment => assignment.OutputCol));
        return project with
        {
            Child = child,
            OutputCols = EquatableList.From(project.OutputCols.Where(column => !dropped.Contains(column))),
            Assignments = EquatableList.From(project.Assignments.Where(assignment => !dropped.Contains(assignment.OutputCol))),
        };
    }

    private static ColRefSet ReadByWindow(RelSequenceProject window, ColRefSet read)
    {
        var columns = read.Union(ColRefSet.From(window.PartitionByCols));
        foreach (var key in window.OrderBy)
        {
            columns = columns.Add(key.ColRef);
        }

        return window.AggInputCols is { Count: > 0 } inputs ? columns.Union(ColRefSet.From(inputs)) : columns;
    }

    private static bool IsUnreadScalarAggregate(RelGroupBy groupBy, ColRefSet read, bool aggregateRead) =>
        !aggregateRead
        && groupBy.GroupByCols.Count == 0
        && !groupBy.HasGroupingSets
        && !ColRefSet.From(groupBy.OutputCols).Overlaps(read);

    private static RelGroupBy Aggregate(RelGroupBy groupBy, ColRefTable colTable)
    {
        var below = ColRefSet.From(groupBy.GroupByCols);
        if (groupBy.AggInputCols is { Count: > 0 } inputs)
        {
            below = below.Union(ColRefSet.From(inputs));
        }

        foreach (var aggregate in groupBy.Aggregates ?? EquatableList<GroupByAggregate>.Empty)
        {
            if (aggregate.Argument is { } argument)
            {
                below = below.Union(argument.UsedColRefs());
            }
        }

        var duplicateInsensitive = !groupBy.HasAggregateExpressions || groupBy.AllAggregatesInvariantToDuplicates;
        return groupBy with { Child = Walk(groupBy.Child, below, aggregateRead: false, duplicateInsensitive, colTable) };
    }

    private static RelOp Join(RelJoin join, ColRefSet read, bool aggregateRead, bool duplicateInsensitive, ColRefTable colTable)
    {
        var below = read;
        foreach (var predicate in join.Predicates)
        {
            below = below.Add(predicate.LeftCol).Add(predicate.RightCol);
        }

        if (join.ResidualPredicate is { } residual)
        {
            below = below.Union(residual.UsedColRefs());
            aggregateRead |= UnusedAggregateRemoval.MayReadAggregate(residual);
        }

        var leftBelow = join.IsApply ? below.Union(ScalarOp.CollectRelOuterRefs(join.Right)) : below;
        var reduced = join with
        {
            Left = Walk(
                join.Left,
                leftBelow,
                aggregateRead || join.IsApply,
                duplicateInsensitive || join.Kind is JoinKind.RightSemi or JoinKind.RightAntiSemi,
                colTable),
            Right = Walk(
                join.Right,
                below,
                aggregateRead,
                duplicateInsensitive || join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi,
                colTable),
        };
        if (reduced.IsApply
            || reduced.Kind is not (JoinKind.Inner or JoinKind.LeftSemi)
            || reduced.Predicates.Count > 0
            || (reduced.ResidualPredicate is { } condition && !QueryNormalizer.IsAlwaysTrueScalar(condition)))
        {
            return reduced;
        }

        var leftMayGo = reduced.Kind != JoinKind.LeftSemi || duplicateInsensitive;
        if (leftMayGo && IsUnreadSingleRow(reduced.Left, read, colTable))
        {
            return reduced.Right;
        }

        return IsUnreadSingleRow(reduced.Right, read, colTable) ? reduced.Left : reduced;
    }

    private static bool IsUnreadSingleRow(RelOp input, ColRefSet read, ColRefTable colTable) =>
        IsSingleRow(input) && !LogicalPropertyDeriver.Derive(input, colTable).OutputCols.Overlaps(read);

    private static bool IsSingleRow(RelOp op) => op switch
    {
        RelConstTableGet constant => constant.RowCount == 1,
        RelProject project => IsSingleRow(project.Child),
        RelSort sort => IsSingleRow(sort.Child),
        RelTop { ConstantCount: >= 1, Offset: null, IsVariable: false, IsNullTop: false } top => IsSingleRow(top.Child),
        _ => false,
    };
}
