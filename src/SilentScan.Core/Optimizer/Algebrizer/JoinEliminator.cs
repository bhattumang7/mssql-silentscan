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

                var child = EliminateWithRequired(proj.Child, req, colTable, catalog, duplicateInsensible && proj.Assignments.All(a => IsDeterministicProjectItem(a.Expression)));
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

                var childDuplicateInsensible = (!gb.HasAggregateExpressions || gb.AllAggregatesInvariantToDuplicates) && !gb.HasGroupingSets;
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
                    && CanEliminateByTrustedFk(join.Left, join.Right, leftProps, rightProps, join.Predicates, isRightParent: true, isSemi: true, catalog, colTable))
                {
                    return EliminateWithRequired(join.Left, requiredAbove, colTable, catalog, duplicateInsensible);
                }

                if (join.Kind == JoinKind.Inner)
                {
                    if (!rightNeeded && CanEliminateByTrustedFk(join.Left, join.Right, leftProps, rightProps, join.Predicates, isRightParent: true, isSemi: false, catalog, colTable))
                    {
                        return EliminateWithRequired(join.Left, requiredAbove, colTable, catalog, duplicateInsensible);
                    }

                    if (!leftNeeded && CanEliminateByTrustedFk(join.Right, join.Left, rightProps, leftProps, join.Predicates, isRightParent: false, isSemi: false, catalog, colTable))
                    {
                        return EliminateWithRequired(join.Right, requiredAbove, colTable, catalog, duplicateInsensible);
                    }
                }
            }
        }

        if (join.Kind == JoinKind.LeftOuter
            && !requiredAbove.IsEmpty
            && join.Predicates.Count == 0
            && (join.ResidualPredicate is null || ScalarOp.FlattenConjuncts(join.ResidualPredicate).All(QueryNormalizer.IsAlwaysTrueScalar))
            && !requiredAbove.Overlaps(rightProps.OutputCols)
            && (duplicateInsensible || AtMostOneRowPerOuterRow(join.Right, rightProps, colTable)))
        {
            return EliminateWithRequired(join.Left, requiredAbove, colTable, catalog, duplicateInsensible);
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

    private static readonly HashSet<string> PerRowNonDeterministicFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "NEWID",
        "NEWSEQUENTIALID",
        "CRYPT_GEN_RANDOM",
        "NEXT VALUE FOR",
        "APPLOCK_MODE",
        "APPLOCK_TEST",
        "GET_FILESTREAM_TRANSACTION_CONTEXT",
    };

    private static bool IsDeterministicProjectItem(ScalarOp expression) => !Flatten(expression).Any(IsPerRowNonDeterministic);

    private static bool IsPerRowNonDeterministic(ScalarOp node) => node switch
    {
        ScaIntrinsic i => PerRowNonDeterministicFunctions.Contains(i.FunctionName) || i.FunctionName.Contains('.', StringComparison.Ordinal),
        ScaUnsupported or ScaSubquery => true,
        _ => false,
    };

    private static IEnumerable<ScalarOp> Flatten(ScalarOp node)
    {
        yield return node;
        foreach (var child in Children(node).SelectMany(Flatten))
        {
            yield return child;
        }
    }

    private static IEnumerable<ScalarOp> Children(ScalarOp node) => node switch
    {
        ScaConvert c => [c.Child],
        ScaComp c => [c.Left, c.Right],
        ScaIsNull n => [n.Child],
        ScaLogical l => l.Children,
        ScaArithmetic a => [a.Left, a.Right],
        ScaIntrinsic i => i.Arguments,
        ScaCase c => c.Branches.SelectMany(b => new[] { b.When, b.Then }).Concat(c.Else is null ? [] : [c.Else]),
        ScaCollate c => [c.Child],
        ScaInList l => new[] { l.Column }.Concat(l.Values),
        ScaLike l => l.Escape is null ? [l.Column, l.Pattern] : [l.Column, l.Pattern, l.Escape],
        ScaBetween b => [b.Column, b.Low, b.High],
        _ => [],
    };

    private static bool AtMostOneRowPerOuterRow(RelOp right, LogicalProperties rightProps, ColRefTable colTable)
    {
        if (rightProps.MaxCardinality is <= 1)
        {
            return true;
        }

        var predicates = new List<ScalarOp>();
        var current = right;
        IReadOnlyList<ColRefId>? groupingCols = null;
        while (current is RelProject or RelSelect or RelGroupBy { HasGroupingSets: false, GroupByCols.Count: > 0 })
        {
            switch (current)
            {
                case RelSelect select:
                    predicates.AddRange(ScalarOp.FlattenConjuncts(select.Predicate));
                    current = select.Child;
                    break;
                case RelGroupBy groupBy:
                    groupingCols ??= groupBy.GroupByCols;
                    current = groupBy.Child;
                    break;
                default:
                    current = ((RelProject)current).Child;
                    break;
            }
        }

        var baseProps = LogicalPropertyDeriver.Derive(current, colTable);
        var bound = ColRefSet.Empty;
        var equivalences = baseProps.EquivalenceClasses;
        foreach (var predicate in predicates)
        {
            switch (predicate)
            {
                case ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaColRef inside, Right: ScaColRef outside }
                    when baseProps.OutputCols.Contains(inside.ColRef) && !baseProps.OutputCols.Contains(outside.ColRef):
                    bound = bound.Add(inside.ColRef);
                    break;
                case ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaColRef outside, Right: ScaColRef inside }
                    when baseProps.OutputCols.Contains(inside.ColRef) && !baseProps.OutputCols.Contains(outside.ColRef):
                    bound = bound.Add(inside.ColRef);
                    break;
                case ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaColRef a, Right: ScaColRef b }
                    when baseProps.OutputCols.Contains(a.ColRef) && baseProps.OutputCols.Contains(b.ColRef):
                    equivalences = equivalences.AddEquality(a.ColRef, b.ColRef);
                    break;
                case ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaColRef constBound, Right: ScaConst { IsNull: false } or ScaParam }:
                    bound = bound.Add(constBound.ColRef);
                    break;
                case ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaConst { IsNull: false } or ScaParam, Right: ScaColRef constBound }:
                    bound = bound.Add(constBound.ColRef);
                    break;
            }
        }

        return baseProps.MaxCardinality is <= 1
            || (groupingCols is not null && groupingCols.All(col => bound.ToList().Exists(b => b == col || equivalences.AreEquivalent(b, col))))
            || baseProps.UniqueKeys.Any(key => LogicalProperties.IsKeyCovered(key, bound, equivalences));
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

    private static bool CanEliminateByTrustedFk(
        RelOp childSide,
        RelOp parentSide,
        LogicalProperties childProps,
        LogicalProperties parentProps,
        EquatableList<JoinColPredicate> predicates,
        bool isRightParent,
        bool isSemi,
        DatabaseCatalog catalog,
        ColRefTable colTable)
    {
        var childColumns = predicates.Select(p => isRightParent ? p.LeftCol : p.RightCol).ToList();
        if (UnwrapChildGet(childSide, childColumns) is not { } childGet
            || UnwrapParentGet(parentSide) is not { } parentGet
            || childGet.TvfKind is not null
            || parentGet.TvfKind is not null
            || childGet.Table.Kind != CatalogTableKind.Table
            || parentGet.Table.Kind != CatalogTableKind.Table
            || childGet.Table.IsLedger
            || parentGet.Table.IsLedger
            || (!isSemi && predicates.Count != 1)
            || (!isSemi && string.Equals(catalog.CurrentDatabaseName, "tempdb", StringComparison.OrdinalIgnoreCase))
            || childGet.TableHints is { ForceSeek: true })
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

        if (!isSemi && !parentProps.HasUniqueKey(parentEqCols))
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

            var allMatch = fkCols.Select((fkCol, index) =>
                string.Equals(eqPairs[index].ChildCol, fkCol.ParentColumnName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(eqPairs[index].ParentCol, fkCol.ReferencedColumnName, StringComparison.OrdinalIgnoreCase)).All(match => match);
            if (allMatch)
            {
                return true;
            }
        }

        return false;
    }

    private static RelGet? UnwrapChildGet(RelOp op, List<ColRefId> childColumns) => op switch
    {
        RelGet get => get,
        RelSelect sel => UnwrapChildGet(sel.Child, childColumns),
        RelProject proj => UnwrapChildGet(proj.Child, childColumns),
        RelJoin { Kind: JoinKind.Inner, IsApply: false, IsNullAware: false } join =>
            OwningGet(join.Left, childColumns) ?? OwningGet(join.Right, childColumns),
        _ => null,
    };

    private static RelGet? OwningGet(RelOp op, List<ColRefId> childColumns) =>
        UnwrapChildGet(op, childColumns) is { } get && childColumns.TrueForAll(get.OutputCols.Contains) ? get : null;

    private static RelGet? UnwrapParentGet(RelOp op) => op switch
    {
        RelGet get => get,
        RelProject proj => UnwrapParentGet(proj.Child),
        _ => null,
    };
}
