using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class JoinEliminator
{
    public static RelOp Eliminate(RelOp root, ColRefTable colTable, DatabaseCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(colTable);

        var rootReq = LogicalPropertyDeriver.Derive(root, colTable).OutputCols;
        return EliminateWithRequired(root, rootReq, colTable, catalog);
    }

    private static RelOp EliminateWithRequired(RelOp op, ColRefSet requiredAbove, ColRefTable colTable, DatabaseCatalog? catalog, bool duplicateInsensible = false)
    {
        switch (op)
        {
            case RelProject proj:
            {
                var req = ColRefSet.From(proj.OutputCols);
                foreach (var a in proj.Assignments)
                {
                    req = req.Union(a.Expression.UsedColRefs());
                }

                var child = EliminateWithRequired(proj.Child, req, colTable, catalog, duplicateInsensible);
                return proj with { Child = child };
            }

            case RelSelect sel:
            {
                var req = requiredAbove.Union(sel.Predicate.UsedColRefs());
                var child = EliminateWithRequired(sel.Child, req, colTable, catalog, duplicateInsensible);
                return sel with { Child = child };
            }

            case RelSort sort:
            {
                var req = requiredAbove;
                foreach (var k in sort.OrderBy)
                {
                    req = req.Add(k.ColRef);
                }

                return sort with { Child = EliminateWithRequired(sort.Child, req, colTable, catalog) };
            }

            case RelTop top:
                return top with { Child = EliminateWithRequired(top.Child, requiredAbove, colTable, catalog) };

            case RelSpool spool:
                return spool with { Child = EliminateWithRequired(spool.Child, ColRefSet.From(spool.OutputCols), colTable, catalog) };

            case RelGroupBy gb:
            {
                var req = ColRefSet.From(gb.GroupByCols).Union(ColRefSet.From(gb.OutputCols));
                if (gb.AggInputCols is { Count: > 0 } aggInputs)
                {
                    req = req.Union(ColRefSet.From(aggInputs));
                }

                var childDuplicateInsensible = !gb.HasAggregateExpressions && !gb.HasGroupingSets;
                var child = EliminateWithRequired(gb.Child, req, colTable, catalog, childDuplicateInsensible);

                if (child is RelConstTableGet { RowCount: 0 } && gb.GroupByCols.Count > 0 && !gb.HasGroupingSets)
                {
                    return new RelConstTableGet(0, gb.OutputCols);
                }

                if (!gb.HasAggregateExpressions && !gb.HasGroupingSets && gb.GroupByCols.Count > 0)
                {
                    var childProps = LogicalPropertyDeriver.Derive(child, colTable);
                    if (childProps.HasUniqueKey(ColRefSet.From(gb.GroupByCols)))
                    {
                        var gbOutputs = ColRefSet.From(gb.OutputCols);
                        return childProps.OutputCols.IsSubsetOf(gbOutputs)
                            ? child
                            : new RelProject(child, gb.OutputCols, EquatableList<ProjectAssignment>.Empty);
                    }
                }

                return gb with { Child = child };
            }

            case RelSequenceProject seq:
            {
                var req = requiredAbove.Union(ColRefSet.From(seq.PartitionByCols));
                foreach (var k in seq.OrderBy)
                {
                    req = req.Add(k.ColRef);
                }

                return seq with { Child = EliminateWithRequired(seq.Child, req, colTable, catalog) };
            }

            case RelUnionAll union:
            {
                var leftReq = ColRefSet.Empty;
                var rightReq = ColRefSet.Empty;
                foreach (var map in union.ColumnMappings)
                {
                    if (requiredAbove.IsEmpty || requiredAbove.Contains(map.OutputCol))
                    {
                        leftReq = leftReq.Add(map.LeftCol);
                        rightReq = rightReq.Add(map.RightCol);
                    }
                }

                return union with
                {
                    Left = EliminateWithRequired(union.Left, leftReq, colTable, catalog),
                    Right = EliminateWithRequired(union.Right, rightReq, colTable, catalog),
                };
            }

            case RelJoin join:
                return EliminateJoin(join, requiredAbove, colTable, catalog, duplicateInsensible);

            default:
                return op;
        }
    }

    private static RelOp EliminateJoin(RelJoin join, ColRefSet requiredAbove, ColRefTable colTable, DatabaseCatalog? catalog, bool duplicateInsensible)
    {
        var leftProps = LogicalPropertyDeriver.Derive(join.Left, colTable);
        var rightProps = LogicalPropertyDeriver.Derive(join.Right, colTable);

        if (!requiredAbove.IsEmpty && !join.IsApply)
        {
            var rightNeeded = requiredAbove.Overlaps(rightProps.OutputCols);
            var leftNeeded = requiredAbove.Overlaps(leftProps.OutputCols);

            if (join.Kind == JoinKind.LeftOuter && !rightNeeded)
            {
                var rightEqCols = ColRefSet.From(
                    join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal && !p.IsNullSafeEqual).Select(p => p.RightCol));
                if (duplicateInsensible || rightProps.HasUniqueKey(rightEqCols))
                {
                    return EliminateWithRequired(join.Left, requiredAbove, colTable, catalog, duplicateInsensible);
                }
            }

            if (join.Kind == JoinKind.RightOuter && !leftNeeded)
            {
                var leftEqCols = ColRefSet.From(
                    join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal && !p.IsNullSafeEqual).Select(p => p.LeftCol));
                if (duplicateInsensible || leftProps.HasUniqueKey(leftEqCols))
                {
                    return EliminateWithRequired(join.Right, requiredAbove, colTable, catalog, duplicateInsensible);
                }
            }

            if (join.ResidualPredicate is null && catalog is not null && join.Predicates.Count > 0)
            {
                if (join.Kind == JoinKind.LeftSemi
                    && CanEliminateByTrustedFk(join.Left, join.Right, new JoinSideProperties(leftProps, rightProps), join.Predicates, isRightParent: true, catalog, colTable))
                {
                    return EliminateWithRequired(join.Left, requiredAbove, colTable, catalog, duplicateInsensible);
                }

                if (join.Kind == JoinKind.Inner)
                {
                    if (!rightNeeded && CanEliminateByTrustedFk(join.Left, join.Right, new JoinSideProperties(leftProps, rightProps), join.Predicates, isRightParent: true, catalog, colTable))
                    {
                        return EliminateWithRequired(join.Left, requiredAbove, colTable, catalog, duplicateInsensible);
                    }

                    if (!leftNeeded && CanEliminateByTrustedFk(join.Right, join.Left, new JoinSideProperties(rightProps, leftProps), join.Predicates, isRightParent: false, catalog, colTable))
                    {
                        return EliminateWithRequired(join.Right, requiredAbove, colTable, catalog, duplicateInsensible);
                    }
                }
            }
        }

        var leftReq = requiredAbove;
        foreach (var p in join.Predicates)
        {
            leftReq = leftReq.Add(p.LeftCol).Add(p.RightCol);
        }

        if (join.ResidualPredicate is not null)
        {
            leftReq = leftReq.Union(join.ResidualPredicate.UsedColRefs());
        }

        var rightReq = leftReq;
        if (join.IsApply)
        {
            leftReq = leftReq.Union(rightProps.OuterRefs);
        }

        var newLeft = EliminateWithRequired(join.Left, leftReq, colTable, catalog);
        var newRight = EliminateWithRequired(join.Right, rightReq, colTable, catalog);

        if (newLeft is RelConstTableGet { RowCount: 0 })
        {
            return join.Kind switch
            {
                JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi or JoinKind.RightSemi =>
                    new RelConstTableGet(0, EquatableList.From(LogicalPropertyDeriver.Derive(join, colTable).OutputCols.ToList())),
                JoinKind.RightOuter or JoinKind.FullOuter =>
                    ProjectNullsForEmptyOuterSide(newRight, newLeft, requiredAbove, colTable),
                JoinKind.RightAntiSemi => newRight,
                _ => join with { Left = newLeft, Right = newRight },
            };
        }

        if (newRight is RelConstTableGet { RowCount: 0 })
        {
            return join.Kind switch
            {
                JoinKind.Inner or JoinKind.RightOuter or JoinKind.LeftSemi or JoinKind.RightSemi or JoinKind.RightAntiSemi =>
                    new RelConstTableGet(0, EquatableList.From(LogicalPropertyDeriver.Derive(join, colTable).OutputCols.ToList())),
                JoinKind.LeftOuter or JoinKind.FullOuter =>
                    ProjectNullsForEmptyOuterSide(newLeft, newRight, requiredAbove, colTable),
                JoinKind.LeftAntiSemi => newLeft,
                _ => join with { Left = newLeft, Right = newRight },
            };
        }

        return join with { Left = newLeft, Right = newRight };
    }

    private static RelOp ProjectNullsForEmptyOuterSide(RelOp surviving, RelOp emptySide, ColRefSet requiredAbove, ColRefTable colTable)
    {
        var survivingCols = LogicalPropertyDeriver.Derive(surviving, colTable).OutputCols;
        var neededFromEmpty = LogicalPropertyDeriver.Derive(emptySide, colTable).OutputCols
            .Intersect(requiredAbove)
            .ToList()
            .Where(c => !survivingCols.Contains(c))
            .ToList();

        if (neededFromEmpty.Count == 0)
        {
            return surviving;
        }

        var outputCols = new List<ColRefId>(survivingCols.ToList());
        outputCols.AddRange(neededFromEmpty);
        var assignments = neededFromEmpty
            .Select(c => new ProjectAssignment(c, new ScaConst(null, colTable.Get(c).Type, true)))
            .ToList();
        return new RelProject(surviving, EquatableList.From(outputCols), EquatableList.From(assignments));
    }

    private readonly record struct JoinSideProperties(LogicalProperties ChildProps, LogicalProperties ParentProps);

    private static bool CanEliminateByTrustedFk(
        RelOp childSide,
        RelOp parentSide,
        JoinSideProperties sideProperties,
        IReadOnlyList<JoinColPredicate> predicates,
        bool isRightParent,
        DatabaseCatalog catalog,
        ColRefTable colTable)
    {
        var (childProps, parentProps) = sideProperties;

        if (UnwrapChildGet(childSide) is not { } childGet
            || UnwrapParentGet(parentSide) is not { } parentGet
            || childGet.TvfKind is not null
            || parentGet.TvfKind is not null
            || childGet.Table.Kind != CatalogTableKind.Table
            || parentGet.Table.Kind != CatalogTableKind.Table
            || HasRestrictiveHint(childGet.TableHints)
            || HasRestrictiveHint(parentGet.TableHints))
        {
            return false;
        }

        var parentEqCols = ColRefSet.Empty;
        var eqPairs = new List<(string ChildCol, string ParentCol, ColRefId ChildRef)>();

        foreach (var p in predicates)
        {
            if (p.Operator != ComparisonOperator.Equal || p.IsNullSafeEqual)
            {
                return false;
            }

            var childRef = isRightParent ? p.LeftCol : p.RightCol;
            var parentRef = isRightParent ? p.RightCol : p.LeftCol;

            if (!childProps.NotNullCols.Contains(childRef))
            {
                return false;
            }

            var childMeta = colTable.Get(childRef);
            var parentMeta = colTable.Get(parentRef);
            if (childMeta.BaseColumnName is not { } childName
                || parentMeta.BaseColumnName is not { } parentName
                || childMeta.DefiningExpression is not null
                || parentMeta.DefiningExpression is not null
                || childMeta.BaseTable is null
                || parentMeta.BaseTable is null
                || !string.Equals(childMeta.BaseTable.QualifiedName, childGet.Table.QualifiedName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(parentMeta.BaseTable.QualifiedName, parentGet.Table.QualifiedName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            parentEqCols = parentEqCols.Add(parentRef);
            eqPairs.Add((childName, parentName, childRef));
        }

        if (!parentProps.HasUniqueKey(parentEqCols))
        {
            return false;
        }

        var fksByConstraint = catalog.ForeignKeys
            .Where(fk => !fk.IsDisabled
                && !fk.IsNotTrusted
                && string.Equals(fk.ParentTableQualifiedName, childGet.Table.QualifiedName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(fk.ReferencedTableQualifiedName, parentGet.Table.QualifiedName, StringComparison.OrdinalIgnoreCase))
            .GroupBy(fk => fk.ConstraintName, StringComparer.OrdinalIgnoreCase);

        foreach (var group in fksByConstraint)
        {
            var fkCols = group.ToList();
            if (fkCols.Count != eqPairs.Count)
            {
                continue;
            }

            var allMatch = fkCols.All(fkCol =>
                eqPairs.Any(pair =>
                    string.Equals(pair.ChildCol, fkCol.ParentColumnName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(pair.ParentCol, fkCol.ReferencedColumnName, StringComparison.OrdinalIgnoreCase)));
            if (allMatch)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRestrictiveHint(LogGetTableHints? hints) =>
        hints is { ForceSeek: true } or { ForceScan: true }
        || hints?.ForcedIndexes is { Count: > 0 };

    private static RelGet? UnwrapChildGet(RelOp op) => op switch
    {
        RelGet get => get,
        RelSelect sel => UnwrapChildGet(sel.Child),
        RelProject proj => UnwrapChildGet(proj.Child),
        _ => null,
    };

    private static RelGet? UnwrapParentGet(RelOp op) => op switch
    {
        RelGet get => get,
        RelProject proj => UnwrapParentGet(proj.Child),
        _ => null,
    };
}
