using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Ir;

public static class LogicalPropertyDeriver
{
    public static LogicalProperties Derive(RelOp op, ColRefTable colTable)
    {
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(colTable);

        return op switch
        {
            RelGet get => DeriveGet(
                get.Table,
                get.ColumnBindings.ToDictionary(b => b.ColumnName, b => b.ColRef, StringComparer.OrdinalIgnoreCase),
                ColRefSet.From(get.OutputCols),
                colTable),
            RelConstTableGet c => DeriveConstTableGet(c.RowCount, ColRefSet.From(c.OutputCols)),
            RelSelect sel => DeriveSelect(Derive(sel.Child, colTable), sel.Predicate),
            RelProject proj => DeriveProject(
                Derive(proj.Child, colTable),
                ColRefSet.From(proj.OutputCols),
                proj.Assignments.Select(a => (a.OutputCol, a.Expression)).ToList()),
            RelJoin join => DeriveJoin(
                Derive(join.Left, colTable),
                Derive(join.Right, colTable),
                join.Kind,
                join.Predicates,
                join.ResidualPredicate,
                join.IsApply),
            RelGroupBy gb => DeriveGroupBy(
                Derive(gb.Child, colTable),
                ColRefSet.From(gb.GroupByCols),
                ColRefSet.From(gb.OutputCols),
                gb.HasGroupingSets),
            RelSort sort => Derive(sort.Child, colTable),
            RelSequenceProject seq => DeriveSequenceProject(
                Derive(seq.Child, colTable),
                ColRefSet.From(seq.OutputCols)),
            RelTop top => DeriveTop(Derive(top.Child, colTable), top.ConstantCount, top.WithTies),
            RelUnionAll unionAll => DeriveUnionAll(
                Derive(unionAll.Left, colTable),
                Derive(unionAll.Right, colTable),
                unionAll.ColumnMappings.Select(m => (m.OutputCol, m.LeftCol, m.RightCol)).ToList()),
            RelSpool spool => DeriveSpool(Derive(spool.Child, colTable), ColRefSet.From(spool.OutputCols), spool.IsRecursive),
            RelRecRef recRef => new LogicalProperties(
                ColRefSet.From(recRef.OutputCols),
                ColRefSet.Empty,
                ColRefSet.Empty,
                [],
                ColRefEquivalenceClasses.Empty,
                null,
                []),
            _ => new LogicalProperties(
                ColRefSet.Empty,
                ColRefSet.Empty,
                ColRefSet.Empty,
                [],
                ColRefEquivalenceClasses.Empty,
                null,
                []),
        };
    }

    public static LogicalProperties DeriveConstTableGet(long rowCount, ColRefSet outputCols) =>
        new(
            OutputCols: outputCols,
            OuterRefs: ColRefSet.Empty,
            NotNullCols: ColRefSet.Empty,
            UniqueKeys: [],
            EquivalenceClasses: ColRefEquivalenceClasses.Empty,
            MaxCardinality: rowCount <= 0 ? 0L : rowCount == 1 ? 1L : null,
            Tables: []);

    public static LogicalProperties DeriveSpool(LogicalProperties child, ColRefSet outputCols, bool isRecursive)
    {
        ArgumentNullException.ThrowIfNull(child);
        return new LogicalProperties(
            OutputCols: outputCols,
            OuterRefs: child.OuterRefs,
            NotNullCols: child.NotNullCols.Intersect(outputCols),
            UniqueKeys: isRecursive ? [] : child.UniqueKeys.Where(k => k.IsSubsetOf(outputCols)).ToList(),
            EquivalenceClasses: child.EquivalenceClasses,
            MaxCardinality: isRecursive ? null : child.MaxCardinality,
            Tables: child.Tables);
    }

    public static LogicalProperties DeriveGet(
        CatalogTable table,
        IReadOnlyDictionary<string, ColRefId> columnMap,
        ColRefSet outputCols,
        ColRefTable colTable)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(columnMap);
        ArgumentNullException.ThrowIfNull(colTable);

        var notNull = ColRefSet.Empty;
        foreach (var colId in outputCols.ToList())
        {
            if (!colTable.Get(colId).IsNullable)
            {
                notNull = notNull.Add(colId);
            }
        }

        var keys = new List<ColRefSet>();
        foreach (var index in table.Indexes)
        {
            if (!index.IsUnique || index.IsFiltered || index.IsDisabled || index.KeyColumns.Count == 0)
            {
                continue;
            }

            var keySet = ColRefSet.Empty;
            var allInOutput = true;
            foreach (var keyCol in index.KeyColumns)
            {
                if (columnMap.TryGetValue(keyCol, out var colId) && outputCols.Contains(colId))
                {
                    keySet = keySet.Add(colId);
                }
                else
                {
                    allInOutput = false;
                    break;
                }
            }

            if (allInOutput && !keySet.IsEmpty)
            {
                keys.Add(keySet);
            }
        }

        return new LogicalProperties(
            OutputCols: outputCols,
            OuterRefs: ColRefSet.Empty,
            NotNullCols: notNull,
            UniqueKeys: keys,
            EquivalenceClasses: ColRefEquivalenceClasses.Empty,
            MaxCardinality: null,
            Tables: [table]);
    }

    public static LogicalProperties DeriveSelect(LogicalProperties child, ScalarOp predicate)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(predicate);

        var outerRefs = child.OuterRefs.Union(predicate.UsedColRefs().Except(child.OutputCols));
        var notNull = child.NotNullCols;
        foreach (var colId in child.OutputCols.ToList())
        {
            if (predicate.IsNullRejecting(colId))
            {
                notNull = notNull.Add(colId);
            }
        }

        var eqClasses = child.EquivalenceClasses;
        var constBoundCols = ColRefSet.Empty;
        var hasContradiction = false;

        foreach (var conjunct in FlattenConjuncts(predicate))
        {
            switch (conjunct)
            {
                case ScaConst { IsNull: false, Value: bool b } when !b:
                    hasContradiction = true;
                    break;
                case ScaIsNull { IsNotNull: false, Child: ScaColRef colRef } when child.NotNullCols.Contains(colRef.ColRef):
                    hasContradiction = true;
                    break;
                case ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaColRef lCol, Right: ScaColRef rCol }:
                    eqClasses = eqClasses.AddEquality(lCol.ColRef, rCol.ColRef);
                    break;
                case ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaColRef lCol, Right: ScaConst { IsNull: false } or ScaParam }:
                    constBoundCols = constBoundCols.Add(lCol.ColRef);
                    break;
                case ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaConst { IsNull: false } or ScaParam, Right: ScaColRef rCol }:
                    constBoundCols = constBoundCols.Add(rCol.ColRef);
                    break;
                case ScaIsNull { IsNotNull: false, Child: ScaColRef isNullCol }:
                    constBoundCols = constBoundCols.Add(isNullCol.ColRef);
                    break;
            }
        }

        var maxCard = child.MaxCardinality;
        if (hasContradiction || maxCard == 0L)
        {
            maxCard = 0L;
        }
        else if (maxCard != 1L && child.UniqueKeys.Any(k => LogicalProperties.IsKeyCovered(k, constBoundCols, eqClasses)))
        {
            maxCard = 1L;
        }

        return new LogicalProperties(
            OutputCols: child.OutputCols,
            OuterRefs: outerRefs,
            NotNullCols: notNull,
            UniqueKeys: child.UniqueKeys,
            EquivalenceClasses: eqClasses,
            MaxCardinality: maxCard,
            Tables: child.Tables);
    }

    public static LogicalProperties DeriveProject(
        LogicalProperties child,
        ColRefSet outputCols,
        IReadOnlyList<(ColRefId Output, ScalarOp Expr)> computed)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(computed);

        var outerRefs = child.OuterRefs;
        var notNull = child.NotNullCols.Intersect(outputCols);
        var eqClasses = child.EquivalenceClasses;

        foreach (var (outCol, expr) in computed)
        {
            outerRefs = outerRefs.Union(expr.UsedColRefs().Except(child.OutputCols));
            if (!outputCols.Contains(outCol))
            {
                continue;
            }

            if (expr is ScaConst { IsNull: false })
            {
                notNull = notNull.Add(outCol);
            }
            else if (expr is ScaColRef colRef)
            {
                eqClasses = eqClasses.AddEquality(outCol, colRef.ColRef);
                if (child.NotNullCols.Contains(colRef.ColRef))
                {
                    notNull = notNull.Add(outCol);
                }
            }
        }

        var keys = child.UniqueKeys.Where(k => k.IsSubsetOf(outputCols)).ToList();

        return new LogicalProperties(
            OutputCols: outputCols,
            OuterRefs: outerRefs,
            NotNullCols: notNull,
            UniqueKeys: keys,
            EquivalenceClasses: eqClasses,
            MaxCardinality: child.MaxCardinality,
            Tables: child.Tables);
    }

    public static LogicalProperties DeriveJoin(
        LogicalProperties left,
        LogicalProperties right,
        JoinKind kind,
        IReadOnlyList<(ColRefId LeftCol, ColRefId RightCol)> equiPairs,
        ScalarOp? residual,
        bool isApply)
    {
        var joinPreds = equiPairs
            .Select(p => new JoinColPredicate(p.LeftCol, p.RightCol, ComparisonOperator.Equal, IsNullSafeEqual: false))
            .ToList();
        return DeriveJoin(left, right, kind, joinPreds, residual, isApply);
    }

    public static LogicalProperties DeriveJoin(
        LogicalProperties left,
        LogicalProperties right,
        JoinKind kind,
        IReadOnlyList<JoinColPredicate> predicates,
        ScalarOp? residual,
        bool isApply)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(predicates);

        var outputCols = kind switch
        {
            JoinKind.LeftSemi or JoinKind.LeftAntiSemi => left.OutputCols,
            JoinKind.RightSemi or JoinKind.RightAntiSemi => right.OutputCols,
            _ => left.OutputCols.Union(right.OutputCols),
        };

        var outerRefs = left.OuterRefs.Union(isApply ? right.OuterRefs.Except(left.OutputCols) : right.OuterRefs);
        foreach (var pred in predicates)
        {
            if (!left.OutputCols.Contains(pred.LeftCol))
            {
                outerRefs = outerRefs.Add(pred.LeftCol);
            }

            if (!right.OutputCols.Contains(pred.RightCol))
            {
                outerRefs = outerRefs.Add(pred.RightCol);
            }
        }

        if (residual is not null)
        {
            var combinedInputs = left.OutputCols.Union(right.OutputCols);
            outerRefs = outerRefs.Union(residual.UsedColRefs().Except(combinedInputs));
        }

        var notNull = kind switch
        {
            JoinKind.Inner => DeriveInnerJoinNotNull(left, right, predicates, residual),
            JoinKind.LeftOuter => left.NotNullCols,
            JoinKind.RightOuter => right.NotNullCols,
            JoinKind.FullOuter => ColRefSet.Empty,
            JoinKind.LeftSemi or JoinKind.LeftAntiSemi => left.NotNullCols,
            JoinKind.RightSemi or JoinKind.RightAntiSemi => right.NotNullCols,
            _ => ColRefSet.Empty,
        };

        var eqClasses = kind == JoinKind.Inner
            ? DeriveInnerJoinEquivalence(left, right, predicates, residual)
            : left.EquivalenceClasses.Merge(right.EquivalenceClasses);

        var keys = DeriveJoinKeys(left, right, kind, predicates, outputCols, out var leftKeyMatched, out var rightKeyMatched);
        var maxCard = DeriveJoinMaxCardinality(left, right, kind, leftKeyMatched, rightKeyMatched);

        var tables = new List<CatalogTable>(left.Tables.Count + right.Tables.Count);
        tables.AddRange(left.Tables);
        tables.AddRange(right.Tables);

        return new LogicalProperties(
            OutputCols: outputCols,
            OuterRefs: outerRefs,
            NotNullCols: notNull,
            UniqueKeys: keys,
            EquivalenceClasses: eqClasses,
            MaxCardinality: maxCard,
            Tables: tables);
    }

    public static LogicalProperties DeriveGroupBy(
        LogicalProperties child,
        ColRefSet groupByCols,
        ColRefSet outputCols,
        bool hasGroupingSets)
    {
        ArgumentNullException.ThrowIfNull(child);

        var keys = new List<ColRefSet>();
        long? maxCard = child.MaxCardinality;
        var notNull = child.NotNullCols.Intersect(outputCols);

        if (hasGroupingSets)
        {
            notNull = notNull.Except(groupByCols);
        }
        else if (groupByCols.IsEmpty)
        {
            maxCard = 1L;
        }
        else if (groupByCols.IsSubsetOf(outputCols))
        {
            keys.Add(groupByCols);
        }

        return new LogicalProperties(
            OutputCols: outputCols,
            OuterRefs: child.OuterRefs,
            NotNullCols: notNull,
            UniqueKeys: keys,
            EquivalenceClasses: child.EquivalenceClasses,
            MaxCardinality: maxCard,
            Tables: child.Tables);
    }

    public static LogicalProperties DeriveSequenceProject(LogicalProperties child, ColRefSet outputCols)
    {
        ArgumentNullException.ThrowIfNull(child);

        return child with
        {
            OutputCols = outputCols,
            UniqueKeys = child.UniqueKeys.Where(k => k.IsSubsetOf(outputCols)).ToList(),
        };
    }

    public static LogicalProperties DeriveTop(LogicalProperties child, long? constantCount, bool withTies)
    {
        ArgumentNullException.ThrowIfNull(child);

        var maxCard = constantCount switch
        {
            0L => 0L,
            1L when !withTies => child.MaxCardinality == 0L ? 0L : 1L,
            _ => child.MaxCardinality,
        };

        return child with { MaxCardinality = maxCard };
    }

    public static LogicalProperties DeriveUnionAll(
        LogicalProperties left,
        LogicalProperties right,
        IReadOnlyList<(ColRefId Output, ColRefId LeftCol, ColRefId RightCol)> columnMappings)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(columnMappings);

        var outputCols = ColRefSet.Empty;
        var notNull = ColRefSet.Empty;
        foreach (var (output, leftCol, rightCol) in columnMappings)
        {
            outputCols = outputCols.Add(output);
            if (left.NotNullCols.Contains(leftCol) && right.NotNullCols.Contains(rightCol))
            {
                notNull = notNull.Add(output);
            }
        }

        long? maxCard = left.MaxCardinality == 0L && right.MaxCardinality == 0L ? 0L : null;
        var tables = new List<CatalogTable>(left.Tables.Count + right.Tables.Count);
        tables.AddRange(left.Tables);
        tables.AddRange(right.Tables);

        return new LogicalProperties(
            OutputCols: outputCols,
            OuterRefs: left.OuterRefs.Union(right.OuterRefs),
            NotNullCols: notNull,
            UniqueKeys: [],
            EquivalenceClasses: ColRefEquivalenceClasses.Empty,
            MaxCardinality: maxCard,
            Tables: tables);
    }

    private static ColRefSet DeriveInnerJoinNotNull(
        LogicalProperties left,
        LogicalProperties right,
        IReadOnlyList<JoinColPredicate> predicates,
        ScalarOp? residual)
    {
        var notNull = left.NotNullCols.Union(right.NotNullCols);
        foreach (var pred in predicates)
        {
            if (!pred.IsNullSafeEqual)
            {
                notNull = notNull.Add(pred.LeftCol).Add(pred.RightCol);
            }
        }

        if (residual is not null)
        {
            foreach (var col in left.OutputCols.Union(right.OutputCols).ToList())
            {
                if (residual.IsNullRejecting(col))
                {
                    notNull = notNull.Add(col);
                }
            }
        }

        return notNull;
    }

    private static ColRefEquivalenceClasses DeriveInnerJoinEquivalence(
        LogicalProperties left,
        LogicalProperties right,
        IReadOnlyList<JoinColPredicate> predicates,
        ScalarOp? residual)
    {
        var eq = left.EquivalenceClasses.Merge(right.EquivalenceClasses);
        foreach (var pred in predicates)
        {
            if (pred.Operator == ComparisonOperator.Equal && !pred.IsNullSafeEqual)
            {
                eq = eq.AddEquality(pred.LeftCol, pred.RightCol);
            }
        }

        if (residual is not null)
        {
            foreach (var conj in ScalarOp.FlattenConjuncts(residual))
            {
                if (conj is ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaColRef lCol, Right: ScaColRef rCol })
                {
                    eq = eq.AddEquality(lCol.ColRef, rCol.ColRef);
                }
            }
        }

        return eq;
    }

    private static List<ColRefSet> DeriveJoinKeys(
        LogicalProperties left,
        LogicalProperties right,
        JoinKind kind,
        IReadOnlyList<JoinColPredicate> predicates,
        ColRefSet outputCols,
        out bool leftKeyMatched,
        out bool rightKeyMatched)
    {
        if (kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi)
        {
            leftKeyMatched = false;
            rightKeyMatched = false;
            return [.. left.UniqueKeys];
        }

        if (kind is JoinKind.RightSemi or JoinKind.RightAntiSemi)
        {
            leftKeyMatched = false;
            rightKeyMatched = false;
            return [.. right.UniqueKeys];
        }

        var keys = new List<ColRefSet>();
        var eqPreds = predicates.Where(p => p.Operator == ComparisonOperator.Equal && !p.IsNullSafeEqual).ToList();
        var rightEquiCols = ColRefSet.From(eqPreds.Select(p => p.RightCol));
        var leftEquiCols = ColRefSet.From(eqPreds.Select(p => p.LeftCol));

        rightKeyMatched = right.HasUniqueKey(rightEquiCols);
        leftKeyMatched = left.HasUniqueKey(leftEquiCols);

        if (kind is JoinKind.Inner or JoinKind.LeftOuter && (rightKeyMatched || right.MaxCardinality <= 1L))
        {
            keys.AddRange(left.UniqueKeys.Where(k => k.IsSubsetOf(outputCols)));
        }

        if (kind is JoinKind.Inner or JoinKind.RightOuter && (leftKeyMatched || left.MaxCardinality <= 1L))
        {
            keys.AddRange(right.UniqueKeys.Where(k => k.IsSubsetOf(outputCols)));
        }

        if (keys.Count == 0 && kind == JoinKind.Inner)
        {
            foreach (var lk in left.UniqueKeys)
            {
                foreach (var rk in right.UniqueKeys)
                {
                    var combined = lk.Union(rk);
                    if (combined.IsSubsetOf(outputCols))
                    {
                        keys.Add(combined);
                    }
                }
            }
        }

        return keys;
    }

    private static long? DeriveJoinMaxCardinality(
        LogicalProperties left,
        LogicalProperties right,
        JoinKind kind,
        bool leftKeyMatched,
        bool rightKeyMatched) =>
        kind switch
        {
            JoinKind.LeftSemi or JoinKind.LeftAntiSemi => left.MaxCardinality,
            JoinKind.RightSemi or JoinKind.RightAntiSemi => right.MaxCardinality,
            JoinKind.Inner when left.MaxCardinality == 0L || right.MaxCardinality == 0L => 0L,
            JoinKind.Inner when (left.MaxCardinality == 1L && (right.MaxCardinality == 1L || rightKeyMatched))
                || (right.MaxCardinality == 1L && leftKeyMatched) => 1L,
            JoinKind.LeftOuter when left.MaxCardinality == 0L => 0L,
            JoinKind.LeftOuter when left.MaxCardinality == 1L && (right.MaxCardinality == 1L || rightKeyMatched) => 1L,
            JoinKind.RightOuter when right.MaxCardinality == 0L => 0L,
            JoinKind.RightOuter when right.MaxCardinality == 1L && (left.MaxCardinality == 1L || leftKeyMatched) => 1L,
            JoinKind.FullOuter when left.MaxCardinality == 0L && right.MaxCardinality == 0L => 0L,
            _ => null,
        };

    private static IEnumerable<ScalarOp> FlattenConjuncts(ScalarOp expr) =>
        ScalarOp.FlattenConjuncts(expr);
}
