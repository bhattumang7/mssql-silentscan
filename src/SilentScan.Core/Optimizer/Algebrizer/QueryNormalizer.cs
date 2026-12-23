using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Algebrizer;

public static class QueryNormalizer
{
    public static RelOp Normalize(RelOp root, ColRefTable colTable, DatabaseCatalog? catalog = null, LiteralBinding literals = LiteralBinding.Constants, IReadOnlyList<Microsoft.SqlServer.TransactSql.ScriptDom.OptimizerHint>? hints = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(colTable);

        var current = LowerSubqueries(root, colTable);
        current = SimplifyOuterJoins(current, colTable);
        if (hints?.Any(hint => hint.HintKind == Microsoft.SqlServer.TransactSql.ScriptDom.OptimizerHintKind.Recompile) == true)
        {
            current = RecompileNullTestFold.Apply(current, colTable);
        }

        current = PushDownPredicates(current, colTable);
        current = SimplifyOuterJoins(current, colTable);
        current = PushDownPredicates(current, colTable);
        if (catalog is not null
            && (StatementHints.CompatibilityLevelOverride([.. hints ?? []], catalog.EngineMajorVersion) ?? catalog.CompatibilityLevel) >= FirstCompatibilityLevelWithAntiSemiReduction)
        {
            current = ReduceToAntiSemiJoins(current, colTable.JoinOrderForced || OuterJoinDelay.HasJoinHint(current), colTable);
        }

        if (literals == LiteralBinding.SimpleParameterized
            && TrivialPlanEligibility.Evaluate(current, colTable, catalog?.IdentifierComparer ?? StringComparer.OrdinalIgnoreCase) == TrivialPlanVerdict.NotEligible)
        {
            literals = LiteralBinding.Constants;
        }

        using (LiteralBindingScope.Enter(literals))
        {
            current = FoldContradictions(current, colTable, catalog);
        }

        current = JoinEliminator.Eliminate(current, colTable, catalog);
        if (ImpliedJoinFilters.Apply(current, colTable, catalog, hints ?? []) is { } derived)
        {
            using (LiteralBindingScope.Enter(literals))
            {
                current = FoldContradictions(derived, colTable, catalog);
            }
        }

        current = PruneUnusedColumns(current, LogicalPropertyDeriver.Derive(current, colTable).OutputCols, colTable);
        current = UnusedAggregateRemoval.Apply(current, colTable);
        current = UnreadOneRowRemoval.Apply(current, colTable);
        current = PruneUnusedColumns(current, LogicalPropertyDeriver.Derive(current, colTable).OutputCols, colTable);
        current = SimplifyRedundantOps(current, colTable);
        return OuterJoinDelay.Apply(current, colTable);
    }

    private static RelOp LowerSubqueries(RelOp op, ColRefTable colTable)
    {
        switch (op)
        {
            case RelSelect sel:
            {
                var child = LowerSubqueries(sel.Child, colTable);
                var remaining = new List<ScalarOp>();
                foreach (var conj in SplitConjuncts(sel.Predicate))
                {
                    if (conj is ScaSubquery { Kind: SubqueryKind.Exists } existsSub)
                    {
                        var sub = LowerSubqueries(existsSub.Subquery, colTable);
                        child = PushBelowInnerJoins(child, BuildExistenceJoin(child, sub, JoinKind.LeftSemi, colTable, []), colTable);
                    }
                    else if (conj is ScaSubquery { Kind: SubqueryKind.NotExists } notExistsSub)
                    {
                        var sub = LowerSubqueries(notExistsSub.Subquery, colTable);
                        child = PushBelowInnerJoins(child, BuildExistenceJoin(child, sub, JoinKind.LeftAntiSemi, colTable, []), colTable);
                    }
                    else if (conj is ScaSubquery { Kind: SubqueryKind.In, LeftExpr: ScaColRef leftCol } inSub)
                    {
                        var sub = LowerSubqueries(inSub.Subquery, colTable);
                        var subProps = LogicalPropertyDeriver.Derive(sub, colTable);
                        var rightCols = subProps.OutputCols.ToList();
                        if (rightCols.Count == 1)
                        {
                            var pred = new JoinColPredicate(leftCol.ColRef, rightCols[0], ComparisonOperator.Equal);
                            child = PushBelowInnerJoins(child, BuildExistenceJoin(child, sub, JoinKind.LeftSemi, colTable, [pred]), colTable);
                        }
                        else
                        {
                            remaining.Add(conj);
                        }
                    }
                    else if (conj is ScaSubquery { Kind: SubqueryKind.NotIn, LeftExpr: ScaColRef notInLeftCol } notInSub)
                    {
                        var sub = LowerSubqueries(notInSub.Subquery, colTable);
                        var subProps = LogicalPropertyDeriver.Derive(sub, colTable);
                        var rightCols = subProps.OutputCols.ToList();
                        if (rightCols.Count == 1)
                        {
                            var childProps = LogicalPropertyDeriver.Derive(child, colTable);
                            var isNullAware = !childProps.NotNullCols.Contains(notInLeftCol.ColRef)
                                || !subProps.NotNullCols.Contains(rightCols[0]);
                            var pred = new JoinColPredicate(notInLeftCol.ColRef, rightCols[0], ComparisonOperator.Equal);
                            var antiJoin = isNullAware
                                ? new RelJoin(
                                    child,
                                    sub,
                                    JoinKind.LeftAntiSemi,
                                    EquatableList.Of(pred),
                                    IsApply: !subProps.OuterRefs.IsEmpty,
                                    IsNullAware: true)
                                : BuildExistenceJoin(child, sub, JoinKind.LeftAntiSemi, colTable, [pred]);
                            child = PushBelowInnerJoins(child, antiJoin, colTable);
                        }
                        else
                        {
                            remaining.Add(conj);
                        }
                    }
                    else
                    {
                        var rewritten = RewriteScalarSubqueries(conj, ref child, colTable);
                        remaining.Add(rewritten);
                    }
                }

                return remaining.Count == 0
                    ? child
                    : new RelSelect(child, CombineConjuncts(remaining));
            }

            case RelProject proj:
            {
                var child = LowerSubqueries(proj.Child, colTable);
                var newAssigns = new List<ProjectAssignment>(proj.Assignments.Count);
                foreach (var a in proj.Assignments)
                {
                    var rewrittenExpr = RewriteScalarSubqueries(a.Expression, ref child, colTable);
                    newAssigns.Add(a with { Expression = rewrittenExpr });
                }

                return proj with { Child = child, Assignments = EquatableList.From(newAssigns) };
            }
            case RelJoin join:
            {
                var lowered = join with { Left = LowerSubqueries(join.Left, colTable), Right = LowerSubqueries(join.Right, colTable) };
                return lowered.IsApply ? PushBelowInnerJoins(lowered.Left, DecorrelateApply(lowered, colTable), colTable) : lowered;
            }

            case RelGroupBy gb:
                return gb with { Child = LowerSubqueries(gb.Child, colTable) };
            case RelSort sort:
                return sort with { Child = LowerSubqueries(sort.Child, colTable) };
            case RelSequenceProject seq:
                return seq with { Child = LowerSubqueries(seq.Child, colTable) };
            case RelTop top:
                return top with { Child = LowerSubqueries(top.Child, colTable) };
            case RelUnionAll union:
                return union with { Left = LowerSubqueries(union.Left, colTable), Right = LowerSubqueries(union.Right, colTable) };
            case RelSpool spool:
                return spool with { Child = LowerSubqueries(spool.Child, colTable) };
            default:
                return op;
        }
    }

    private static RelOp PushBelowInnerJoins(RelOp target, RelJoin apply, ColRefTable colTable)
    {
        if (target is RelSelect { Child: RelJoin { Kind: JoinKind.Inner, IsApply: false, IsNullAware: false } } select)
        {
            return select with { Child = PushBelowInnerJoins(select.Child, apply, colTable) };
        }

        if (target is not RelJoin { Kind: JoinKind.Inner, IsApply: false, IsNullAware: false } join)
        {
            return apply with { Left = target };
        }

        var referenced = ColRefSet.From(apply.Predicates.Select(p => p.LeftCol))
            .Union(LogicalPropertyDeriver.Derive(apply.Right, colTable).OuterRefs);
        if (apply.ResidualPredicate is { } residual)
        {
            referenced = referenced.Union(residual.UsedColRefs());
        }

        if (!referenced.Overlaps(LogicalPropertyDeriver.Derive(join.Right, colTable).OutputCols))
        {
            return join with { Left = PushBelowInnerJoins(join.Left, apply, colTable) };
        }

        return referenced.Overlaps(LogicalPropertyDeriver.Derive(join.Left, colTable).OutputCols)
            ? apply with { Left = target }
            : join with { Right = PushBelowInnerJoins(join.Right, apply, colTable) };
    }

    private static RelJoin DecorrelateApply(RelJoin join, ColRefTable colTable)
    {
        if (join.Kind is not (JoinKind.Inner or JoinKind.LeftOuter) || join.ResidualPredicate is not null)
        {
            return join;
        }

        var leftCols = LogicalPropertyDeriver.Derive(join.Left, colTable).OutputCols;
        var pulled = new List<JoinColPredicate>();
        var spanning = new List<ScalarOp>();
        var inner = PullCorrelatedComparisons(join.Right, leftCols, colTable, false, pulled, spanning);
        if (pulled.Count == 0 || spanning.Count > 0)
        {
            return join;
        }

        inner = ExposeColumns(inner, pulled.Select(p => p.RightCol).ToList());
        var stillCorrelated = !LogicalPropertyDeriver.Derive(inner, colTable).OuterRefs.IsEmpty;
        return join with
        {
            Right = inner,
            Predicates = EquatableList.From(join.Predicates.Concat(pulled)),
            IsApply = stillCorrelated,
        };
    }

    private static RelOp ExposeColumns(RelOp op, IReadOnlyList<ColRefId> columns)
    {
        if (op is not RelProject project)
        {
            return op;
        }

        var child = ExposeColumns(project.Child, columns);
        var outputs = new List<ColRefId>(project.OutputCols);
        foreach (var column in columns.Where(column => !outputs.Contains(column)))
        {
            outputs.Add(column);
        }

        return project with { Child = child, OutputCols = EquatableList.From(outputs) };
    }

    private static RelJoin BuildExistenceJoin(RelOp outer, RelOp sub, JoinKind kind, ColRefTable colTable, List<JoinColPredicate> comparisons)
    {
        var outerCols = LogicalPropertyDeriver.Derive(outer, colTable).OutputCols;
        var compared = ColRefSet.From(comparisons.Select(p => p.RightCol));
        var input = PruneExistenceProjections(sub, compared);
        var pulled = new List<JoinColPredicate>();
        var spanning = new List<ScalarOp>();
        var inner = PullCorrelatedComparisons(input, outerCols, colTable, true, pulled, spanning);
        if (spanning.Any(EngineImplementationPromise.ContainsSubquery)
            || LogicalPropertyDeriver.Derive(inner, colTable).OuterRefs.Overlaps(outerCols))
        {
            pulled.Clear();
            spanning.Clear();
            inner = input;
        }

        var residual = spanning.Count == 0 ? null : CombineConjuncts(spanning);
        var required = compared.Union(ColRefSet.From(pulled.Select(p => p.RightCol)));
        if (residual is not null)
        {
            required = required.Union(residual.UsedColRefs().Except(outerCols));
        }

        inner = PruneExistenceProjections(inner, required);
        if (inner is RelProject project && (pulled.Count > 0 || residual is not null))
        {
            var available = LogicalPropertyDeriver.Derive(project.Child, colTable).OutputCols;
            inner = ExposeColumns(inner, required.ToList().Where(available.Contains).ToList());
        }

        var isCorrelated = !LogicalPropertyDeriver.Derive(inner, colTable).OuterRefs.IsEmpty;
        return new RelJoin(outer, inner, kind, EquatableList.From(comparisons.Concat(pulled)), residual, IsApply: isCorrelated);
    }

    private static RelOp PruneExistenceProjections(RelOp op, ColRefSet required)
    {
        switch (op)
        {
            case RelSelect select:
                var selectInput = PruneExistenceProjections(select.Child, required.Union(select.Predicate.UsedColRefs()));
                return ReferenceEquals(selectInput, select.Child) ? select : select with { Child = selectInput };
            case RelTop top:
                var topInput = PruneExistenceProjections(top.Child, required);
                return ReferenceEquals(topInput, top.Child) ? top : top with { Child = topInput };
            case RelProject project:
                var kept = project.Assignments.Where(a => required.Contains(a.OutputCol)).ToList();
                var inputRequired = kept.Aggregate(required, static (set, a) => set.Union(a.Expression.UsedColRefs()));
                var input = PruneExistenceProjections(project.Child, inputRequired);
                if (kept.Count == project.Assignments.Count)
                {
                    return ReferenceEquals(input, project.Child) ? project : project with { Child = input };
                }

                if (kept.Count == 0)
                {
                    return input;
                }

                var removed = ColRefSet.From(project.Assignments.Where(a => !required.Contains(a.OutputCol)).Select(a => a.OutputCol));
                return new RelProject(input, EquatableList.From(project.OutputCols.Where(col => !removed.Contains(col))), EquatableList.From(kept));
            default:
                return op;
        }
    }

    private static RelOp PullCorrelatedComparisons(RelOp sub, ColRefSet outerCols, ColRefTable colTable, bool everyReference, List<JoinColPredicate> pulled, List<ScalarOp> spanning)
    {
        if (sub is RelProject project)
        {
            if (everyReference && project.Assignments.Any(a => a.Expression.UsedColRefs().Overlaps(outerCols)))
            {
                return sub;
            }

            var newChild = PullCorrelatedComparisons(project.Child, outerCols, colTable, everyReference, pulled, spanning);
            return ReferenceEquals(newChild, project.Child) ? sub : project with { Child = newChild };
        }

        if (everyReference && sub is RelJoin { Kind: JoinKind.Inner, IsApply: false, IsNullAware: false } join)
        {
            return PullCorrelatedJoinConditions(join, outerCols, colTable, pulled, spanning);
        }

        if (sub is not RelSelect select)
        {
            return sub;
        }

        var child = everyReference
            ? PullCorrelatedComparisons(select.Child, outerCols, colTable, everyReference, pulled, spanning)
            : select.Child;
        var innerCols = LogicalPropertyDeriver.Derive(child, colTable).OutputCols;
        var remaining = new List<ScalarOp>();
        var any = false;
        foreach (var conj in SplitConjuncts(select.Predicate))
        {
            if (TryPullConjunct(conj, outerCols, innerCols, everyReference, pulled, spanning))
            {
                any = true;
            }
            else
            {
                remaining.Add(conj);
            }
        }

        if (!any)
        {
            return ReferenceEquals(child, select.Child) ? sub : select with { Child = child };
        }

        return remaining.Count == 0 ? child : new RelSelect(child, CombineConjuncts(remaining));
    }

    private static RelJoin PullCorrelatedJoinConditions(RelJoin join, ColRefSet outerCols, ColRefTable colTable, List<JoinColPredicate> pulled, List<ScalarOp> spanning)
    {
        var left = PullCorrelatedComparisons(join.Left, outerCols, colTable, true, pulled, spanning);
        var right = PullCorrelatedComparisons(join.Right, outerCols, colTable, true, pulled, spanning);
        var innerCols = LogicalPropertyDeriver.Derive(left, colTable).OutputCols
            .Union(LogicalPropertyDeriver.Derive(right, colTable).OutputCols);
        var comparisons = new List<JoinColPredicate>();
        var moved = false;
        foreach (var comparison in join.Predicates)
        {
            if (outerCols.Contains(comparison.LeftCol) || outerCols.Contains(comparison.RightCol))
            {
                var condition = new ScaComp(comparison.Operator, new ScaColRef(comparison.LeftCol), new ScaColRef(comparison.RightCol), comparison.IsNullSafeEqual);
                moved |= TryPullConjunct(condition, outerCols, innerCols, true, pulled, spanning);
            }
            else
            {
                comparisons.Add(comparison);
            }
        }

        var remaining = new List<ScalarOp>();
        foreach (var conj in join.ResidualPredicate is { } residual ? SplitConjuncts(residual) : [])
        {
            if (TryPullConjunct(conj, outerCols, innerCols, true, pulled, spanning))
            {
                moved = true;
            }
            else
            {
                remaining.Add(conj);
            }
        }

        if (!moved)
        {
            return ReferenceEquals(left, join.Left) && ReferenceEquals(right, join.Right)
                ? join
                : join with { Left = left, Right = right };
        }

        return join with
        {
            Left = left,
            Right = right,
            Predicates = EquatableList.From(comparisons),
            ResidualPredicate = remaining.Count == 0 ? null : CombineConjuncts(remaining),
        };
    }

    private static bool TryPullConjunct(ScalarOp conj, ColRefSet outerCols, ColRefSet innerCols, bool everyReference, List<JoinColPredicate> pulled, List<ScalarOp> spanning)
    {
        if (conj is ScaComp { Left: ScaColRef lCol, Right: ScaColRef rCol } cmp)
        {
            if (outerCols.Contains(lCol.ColRef) && innerCols.Contains(rCol.ColRef))
            {
                pulled.Add(new JoinColPredicate(lCol.ColRef, rCol.ColRef, cmp.Operator, cmp.IsNullSafe));
                return true;
            }

            if (outerCols.Contains(rCol.ColRef) && innerCols.Contains(lCol.ColRef))
            {
                pulled.Add(new JoinColPredicate(rCol.ColRef, lCol.ColRef, ScalarOp.FlipComparison(cmp.Operator), cmp.IsNullSafe));
                return true;
            }
        }

        var used = conj.UsedColRefs();
        if (used.Overlaps(outerCols) && (everyReference || used.Overlaps(innerCols)))
        {
            spanning.Add(conj);
            return true;
        }

        return false;
    }

    private static RelOp SimplifyOuterJoins(RelOp op, ColRefTable colTable) =>
        SimplifyOuterJoins(op, colTable, ColRefSet.Empty);

    private static RelOp SimplifyOuterJoins(RelOp op, ColRefTable colTable, ColRefSet rejectedAbove)
    {
        switch (op)
        {
            case RelSelect sel:
            {
                var nextRejected = rejectedAbove;
                var childProps = LogicalPropertyDeriver.Derive(sel.Child, colTable);
                foreach (var col in childProps.OutputCols.ToList().Where(col => sel.Predicate.IsNullRejecting(col)))
                {
                    nextRejected = nextRejected.Add(col);
                }

                return sel with { Child = SimplifyOuterJoins(sel.Child, colTable, nextRejected) };
            }

            case RelProject proj:
            {
                var childProps = LogicalPropertyDeriver.Derive(proj.Child, colTable);
                var assignMap = new Dictionary<ColRefId, ScalarOp>(proj.Assignments.Count);
                foreach (var a in proj.Assignments)
                {
                    assignMap[a.OutputCol] = a.Expression;
                }

                var childRejected = ColRefSet.Empty;
                foreach (var col in rejectedAbove.ToList())
                {
                    if (assignMap.TryGetValue(col, out var expr))
                    {
                        foreach (var childCol in childProps.OutputCols.ToList().Where(childCol => expr.IsNullRejecting(childCol)))
                        {
                            childRejected = childRejected.Add(childCol);
                        }
                    }
                    else if (childProps.OutputCols.Contains(col))
                    {
                        childRejected = childRejected.Add(col);
                    }
                }

                return proj with { Child = SimplifyOuterJoins(proj.Child, colTable, childRejected) };
            }

            case RelJoin join:
            {
                var leftProps = LogicalPropertyDeriver.Derive(join.Left, colTable);
                var rightProps = LogicalPropertyDeriver.Derive(join.Right, colTable);
                var rejectsLeft = rejectedAbove.Overlaps(leftProps.OutputCols);
                var rejectsRight = rejectedAbove.Overlaps(rightProps.OutputCols);

                var simplifiedKind = (join.Kind, rejectsLeft, rejectsRight) switch
                {
                    (JoinKind.LeftOuter, _, true) => JoinKind.Inner,
                    (JoinKind.RightOuter, true, _) => JoinKind.Inner,
                    (JoinKind.FullOuter, true, true) => JoinKind.Inner,
                    (JoinKind.FullOuter, true, false) => JoinKind.LeftOuter,
                    (JoinKind.FullOuter, false, true) => JoinKind.RightOuter,
                    _ => join.Kind,
                };

                var leftRejected = simplifiedKind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi
                    ? rejectedAbove.Intersect(leftProps.OutputCols)
                    : ColRefSet.Empty;
                var rightRejected = simplifiedKind is JoinKind.Inner or JoinKind.RightOuter or JoinKind.RightSemi or JoinKind.RightAntiSemi
                    ? rejectedAbove.Intersect(rightProps.OutputCols)
                    : ColRefSet.Empty;

                if (simplifiedKind is JoinKind.Inner or JoinKind.RightOuter)
                {
                    leftRejected = leftRejected.Union(CollectJoinConditionRejected(join, leftProps.OutputCols, isLeft: true));
                }

                if (simplifiedKind is JoinKind.Inner or JoinKind.LeftOuter)
                {
                    rightRejected = rightRejected.Union(CollectJoinConditionRejected(join, rightProps.OutputCols, isLeft: false));
                }

                return join with
                {
                    Kind = simplifiedKind,
                    Left = SimplifyOuterJoins(join.Left, colTable, leftRejected),
                    Right = SimplifyOuterJoins(join.Right, colTable, rightRejected),
                };
            }

            case RelGroupBy gb:
                return gb with { Child = SimplifyOuterJoins(gb.Child, colTable, rejectedAbove.Intersect(ColRefSet.From(gb.GroupByCols))) };
            case RelSort sort:
                return sort with { Child = SimplifyOuterJoins(sort.Child, colTable, rejectedAbove) };
            case RelSequenceProject seq:
                return seq with { Child = SimplifyOuterJoins(seq.Child, colTable, rejectedAbove.Intersect(ColRefSet.From(seq.PartitionByCols))) };
            case RelTop top:
                return top with { Child = SimplifyOuterJoins(top.Child, colTable) };
            case RelUnionAll union:
            {
                var leftRejected = ColRefSet.Empty;
                var rightRejected = ColRefSet.Empty;
                foreach (var map in union.ColumnMappings.Where(map => rejectedAbove.Contains(map.OutputCol)))
                {
                    leftRejected = leftRejected.Add(map.LeftCol);
                    rightRejected = rightRejected.Add(map.RightCol);
                }

                return union with
                {
                    Left = SimplifyOuterJoins(union.Left, colTable, leftRejected),
                    Right = SimplifyOuterJoins(union.Right, colTable, rightRejected),
                };
            }

            case RelSpool spool:
                return spool with { Child = SimplifyOuterJoins(spool.Child, colTable, rejectedAbove) };
            default:
                return op;
        }
    }

    internal const int FirstCompatibilityLevelWithAntiSemiReduction = 170;

    private static RelOp ReduceToAntiSemiJoins(RelOp op, bool orderForced, ColRefTable colTable) => op switch
    {
        RelSelect select => ReduceToAntiSemiJoin(select with { Child = ReduceToAntiSemiJoins(select.Child, orderForced, colTable) }, orderForced, colTable),
        RelProject project => project with { Child = ReduceToAntiSemiJoins(project.Child, orderForced, colTable) },
        RelGroupBy groupBy => groupBy with { Child = ReduceToAntiSemiJoins(groupBy.Child, orderForced, colTable) },
        RelSort sort => sort with { Child = ReduceToAntiSemiJoins(sort.Child, orderForced, colTable) },
        RelTop top => top with { Child = ReduceToAntiSemiJoins(top.Child, orderForced, colTable) },
        RelSequenceProject sequence => sequence with { Child = ReduceToAntiSemiJoins(sequence.Child, orderForced, colTable) },
        RelJoin join => join with { Left = ReduceToAntiSemiJoins(join.Left, orderForced, colTable), Right = ReduceToAntiSemiJoins(join.Right, orderForced, colTable) },
        RelUnionAll union => union with { Left = ReduceToAntiSemiJoins(union.Left, orderForced, colTable), Right = ReduceToAntiSemiJoins(union.Right, orderForced, colTable) },
        _ => op,
    };

    private static RelOp ReduceToAntiSemiJoin(RelSelect select, bool orderForced, ColRefTable colTable)
    {
        if (select.Child is not RelJoin { Kind: JoinKind.LeftOuter or JoinKind.RightOuter, IsApply: false } join
            || (orderForced && join.Kind == JoinKind.RightOuter))
        {
            return select;
        }

        var rightOuter = join.Kind == JoinKind.RightOuter;
        var extendedProps = LogicalPropertyDeriver.Derive(rightOuter ? join.Left : join.Right, colTable);
        var tested = new List<ColRefId>();
        var remaining = new List<ScalarOp>();
        foreach (var conjunct in SplitConjuncts(select.Predicate))
        {
            if (NullTestedColumn(conjunct) is { } column && extendedProps.OutputCols.Contains(column))
            {
                tested.Add(column);
            }
            else
            {
                remaining.Add(conjunct);
            }
        }

        var neverNullWhenMatched = extendedProps.NotNullCols.Union(CollectJoinConditionRejected(join, extendedProps.OutputCols, isLeft: rightOuter));
        if (!tested.Exists(neverNullWhenMatched.Contains))
        {
            return select;
        }

        var joinOutputCols = EquatableList.From(LogicalPropertyDeriver.Derive(join, colTable).OutputCols.ToList());
        var unhinted = join with { Hint = JoinHint.None, ReplacedHint = join.Hint == JoinHint.None ? join.ReplacedHint : join.Hint };
        var antiJoin = rightOuter
            ? unhinted with
            {
                Kind = JoinKind.LeftAntiSemi,
                Left = join.Right,
                Right = join.Left,
                Predicates = EquatableList.From(join.Predicates
                    .Select(p => new JoinColPredicate(p.RightCol, p.LeftCol, ScalarOp.FlipComparison(p.Operator), p.IsNullSafeEqual))
                    .ToList()),
            }
            : unhinted with { Kind = JoinKind.LeftAntiSemi };
        var reduced = ProjectEmptySideAsNulls(
            antiJoin, LogicalPropertyDeriver.Derive(antiJoin, colTable), extendedProps, joinOutputCols, colTable);
        return remaining.Count == 0 ? reduced : new RelSelect(reduced, CombineConjuncts(remaining));
    }

    private static ColRefId? NullTestedColumn(ScalarOp conjunct) => conjunct switch
    {
        ScaIsNull { IsNotNull: false, Child: ScaColRef column } => column.ColRef,
        ScaComp { IsNullSafe: true, Operator: ComparisonOperator.Equal, Left: ScaColRef column, Right: ScaConst { IsNull: true } } => column.ColRef,
        ScaComp { IsNullSafe: true, Operator: ComparisonOperator.Equal, Left: ScaConst { IsNull: true }, Right: ScaColRef column } => column.ColRef,
        _ => null,
    };

    private static ColRefSet CollectJoinConditionRejected(RelJoin join, ColRefSet sideCols, bool isLeft)
    {
        var result = ColRefSet.Empty;
        foreach (var pred in join.Predicates)
        {
            if (!pred.IsNullSafeEqual)
            {
                result = result.Add(isLeft ? pred.LeftCol : pred.RightCol);
            }
        }

        if (join.ResidualPredicate is not null)
        {
            foreach (var c in sideCols.ToList().Where(c => join.ResidualPredicate.IsNullRejecting(c)))
            {
                result = result.Add(c);
            }
        }

        return result;
    }

    internal static RelOp PushDownPredicates(RelOp op, ColRefTable colTable)
    {
        switch (op)
        {
            case RelSelect sel:
            {
                var child = PushDownPredicates(sel.Child, colTable);
                var conjuncts = SplitConjuncts(sel.Predicate);

                if (child is RelSelect innerSel)
                {
                    var merged = new List<ScalarOp>(SplitConjuncts(innerSel.Predicate));
                    merged.AddRange(conjuncts);
                    return PushDownPredicates(new RelSelect(innerSel.Child, CombineConjuncts(merged)), colTable);
                }

                if (child is RelProject proj)
                {
                    var assignMap = new Dictionary<ColRefId, ScalarOp>();
                    foreach (var a in proj.Assignments)
                    {
                        assignMap[a.OutputCol] = a.Expression;
                    }

                    var pushable = new List<ScalarOp>();
                    var keepAbove = new List<ScalarOp>();
                    foreach (var c in conjuncts)
                    {
                        if (CanPushConjunctThroughProject(c, assignMap))
                        {
                            pushable.Add(assignMap.Count > 0 ? RewriteColRefs(c, assignMap) : c);
                        }
                        else
                        {
                            keepAbove.Add(c);
                        }
                    }

                    RelOp result = proj;
                    if (pushable.Count > 0)
                    {
                        var pushedChild = PushDownPredicates(new RelSelect(proj.Child, CombineConjuncts(pushable)), colTable);
                        result = proj with { Child = pushedChild };
                    }

                    return keepAbove.Count > 0
                        ? new RelSelect(result, CombineConjuncts(keepAbove))
                        : result;
                }

                if (child is RelSequenceProject window)
                {
                    var partition = ColRefSet.From(window.PartitionByCols).ToList();
                    var below = conjuncts.Where(c => IsSafeProjectExpressionForPushdown(c)
                        && !c.UsedColRefs().IsEmpty
                        && c.UsedColRefs().ToList().All(partition.Contains)).ToList();
                    if (below.Count > 0)
                    {
                        var above = conjuncts.Except(below).ToList();
                        RelOp lowered = window with { Child = PushDownPredicates(new RelSelect(window.Child, CombineConjuncts(below)), colTable) };
                        return above.Count > 0 ? new RelSelect(lowered, CombineConjuncts(above)) : lowered;
                    }
                }

                if (child is RelJoin join)
                {
                    return PushDownJoinWithPredicates(join, conjuncts, colTable);
                }

                if (child is RelUnionAll union)
                {
                    var leftMap = new Dictionary<ColRefId, ScalarOp>(union.ColumnMappings.Count);
                    var rightMap = new Dictionary<ColRefId, ScalarOp>(union.ColumnMappings.Count);
                    foreach (var m in union.ColumnMappings)
                    {
                        leftMap[m.OutputCol] = new ScaColRef(m.LeftCol);
                        rightMap[m.OutputCol] = new ScaColRef(m.RightCol);
                    }

                    var leftPush = new List<ScalarOp>();
                    var rightPush = new List<ScalarOp>();
                    var keepAbove = new List<ScalarOp>();
                    foreach (var c in conjuncts)
                    {
                        var used = c.UsedColRefs();
                        if (IsSafeProjectExpressionForPushdown(c)
                            && !used.IsEmpty
                            && used.ToList().All(leftMap.ContainsKey))
                        {
                            leftPush.Add(RewriteColRefs(c, leftMap));
                            rightPush.Add(RewriteColRefs(c, rightMap));
                        }
                        else
                        {
                            keepAbove.Add(c);
                        }
                    }

                    RelOp updatedUnion = leftPush.Count > 0
                        ? union with
                        {
                            Left = PushDownPredicates(new RelSelect(union.Left, CombineConjuncts(leftPush)), colTable),
                            Right = PushDownPredicates(new RelSelect(union.Right, CombineConjuncts(rightPush)), colTable),
                        }
                        : union;

                    return keepAbove.Count == 0
                        ? updatedUnion
                        : new RelSelect(updatedUnion, CombineConjuncts(keepAbove));
                }

                if (child is RelGroupBy gb && gb.GroupByCols.Count > 0 && !gb.HasGroupingSets)
                {
                    var gbSet = ColRefSet.From(gb.GroupByCols);
                    var push = new List<ScalarOp>();
                    var keep = new List<ScalarOp>();
                    foreach (var c in conjuncts)
                    {
                        var used = c.UsedColRefs();
                        if (!used.IsEmpty && used.IsSubsetOf(gbSet) && IsSafeProjectExpressionForPushdown(c)
                            && CanCrossGroupBy(c, gb, gbSet, colTable))
                        {
                            push.Add(c);
                        }
                        else
                        {
                            keep.Add(c);
                        }
                    }

                    if (push.Count > 0)
                    {
                        var pushedChild = PushDownPredicates(new RelSelect(gb.Child, CombineConjuncts(push)), colTable);
                        var newGb = gb with { Child = pushedChild };
                        return keep.Count == 0
                            ? newGb
                            : new RelSelect(newGb, CombineConjuncts(keep));
                    }
                }

                return sel with { Child = child };
            }

            case RelProject proj:
                return proj with { Child = PushDownPredicates(proj.Child, colTable) };
            case RelJoin join:
            {
                var recJoin = join with { Left = PushDownPredicates(join.Left, colTable), Right = PushDownPredicates(join.Right, colTable) };
                return recJoin.ResidualPredicate is not null && !recJoin.IsApply
                    ? PushDownJoinWithPredicates(recJoin, [], colTable)
                    : recJoin;
            }
            case RelGroupBy gb:
                return gb with { Child = PushDownPredicates(gb.Child, colTable) };
            case RelSort sort:
                return sort with { Child = PushDownPredicates(sort.Child, colTable) };
            case RelSequenceProject seq:
                return seq with { Child = PushDownPredicates(seq.Child, colTable) };
            case RelTop top:
                return top with { Child = PushDownPredicates(top.Child, colTable) };
            case RelUnionAll union:
                return union with { Left = PushDownPredicates(union.Left, colTable), Right = PushDownPredicates(union.Right, colTable) };
            case RelSpool spool:
                return spool with { Child = PushDownPredicates(spool.Child, colTable) };
            default:
                return op;
        }
    }

    private static RelOp FoldContradictions(RelOp op, ColRefTable colTable, DatabaseCatalog? catalog)
    {
        var props = LogicalPropertyDeriver.Derive(op, colTable);
        if (props.MaxCardinality == 0L && op is not RelConstTableGet)
        {
            return EmptyConstTable(props.OutputCols);
        }

        switch (op)
        {
            case RelSelect sel:
            {
                var child = FoldContradictions(sel.Child, colTable, catalog);
                var childProps = LogicalPropertyDeriver.Derive(child, colTable);
                if (childProps.MaxCardinality == 0L)
                {
                    return EmptyConstTable(props.OutputCols);
                }

                var predProp = ConstraintProperty.ExtractFromScalar(sel.Predicate, childProps.OutputCols, childProps.EquivalenceClasses, colTable);
                if (predProp.IsContradiction)
                {
                    return EmptyConstTable(props.OutputCols);
                }

                var childConstraints = ExtractSubtreeConstraints(child, colTable, catalog);
                if (childConstraints.Intersect(predProp).PropagateEquivalences(childProps.EquivalenceClasses).IsContradiction)
                {
                    return EmptyConstTable(props.OutputCols);
                }

                return sel with { Child = child, Predicate = ImpliedConjuncts.Drop(sel.Predicate, colTable) };
            }

            case RelProject proj:
            {
                var child = FoldContradictions(proj.Child, colTable, catalog);
                return IsEmptyOp(child, colTable)
                    ? EmptyConstTable(props.OutputCols)
                    : proj with { Child = child };
            }

            case RelSort sort:
            {
                var child = FoldContradictions(sort.Child, colTable, catalog);
                return IsEmptyOp(child, colTable)
                    ? EmptyConstTable(props.OutputCols)
                    : sort with { Child = child };
            }

            case RelSequenceProject seq:
            {
                var child = FoldContradictions(seq.Child, colTable, catalog);
                return IsEmptyOp(child, colTable)
                    ? EmptyConstTable(props.OutputCols)
                    : seq with { Child = child };
            }

            case RelTop top:
            {
                var child = FoldContradictions(top.Child, colTable, catalog);
                return IsEmptyOp(child, colTable)
                    ? EmptyConstTable(props.OutputCols)
                    : top with { Child = child };
            }

            case RelSpool spool:
            {
                var child = FoldContradictions(spool.Child, colTable, catalog);
                return IsEmptyOp(child, colTable)
                    ? EmptyConstTable(props.OutputCols)
                    : spool with { Child = child };
            }

            case RelGroupBy gb:
            {
                var child = FoldContradictions(gb.Child, colTable, catalog);
                if (IsEmptyOp(child, colTable) && (gb.GroupByCols.Count > 0 || gb.EmptyGroupingList) && !gb.HasGroupingSets)
                {
                    return EmptyConstTable(props.OutputCols);
                }

                return gb with { Child = child };
            }

            case RelJoin join:
                return FoldJoinOnEmpty(join, props, colTable, catalog);

            case RelUnionAll union:
            {
                var left = FoldContradictions(union.Left, colTable, catalog);
                var right = FoldContradictions(union.Right, colTable, catalog);
                var leftEmpty = IsEmptyOp(left, colTable);
                var rightEmpty = IsEmptyOp(right, colTable);
                if (leftEmpty && rightEmpty)
                {
                    return EmptyConstTable(props.OutputCols);
                }

                if (leftEmpty)
                {
                    return ProjectUnionSide(right, union.ColumnMappings, isLeft: false);
                }

                if (rightEmpty)
                {
                    return ProjectUnionSide(left, union.ColumnMappings, isLeft: true);
                }

                return union with { Left = left, Right = right };
            }

            default:
                return op;
        }
    }

    private static RelConstTableGet EmptyConstTable(ColRefSet outputCols) =>
        new(0, EquatableList.From(outputCols.ToList()));

    private static bool IsEmptyOp(RelOp op, ColRefTable colTable) =>
        LogicalPropertyDeriver.Derive(op, colTable).MaxCardinality == 0L;

    private static bool IsEmptyJoin(RelOp left, RelOp right, RelJoin join, ColRefTable colTable, DatabaseCatalog? catalog)
    {
        var rightSide = join.Kind == JoinKind.LeftSemi ? WithoutExistenceProjections(right) : right;
        var leftColumns = LogicalPropertyDeriver.Derive(left, colTable).OutputCols;
        var rightColumns = LogicalPropertyDeriver.Derive(rightSide, colTable).OutputCols;
        var leftConstraints = ExtractSubtreeConstraints(left, colTable, catalog);
        var rightConstraints = ExtractSubtreeConstraints(rightSide, colTable, catalog);
        var combined = join.IsApply
            ? ConstraintProperty.DeriveApply(leftConstraints, rightConstraints, JoinKind.Inner, leftColumns, rightColumns)
            : leftConstraints.Intersect(rightConstraints);
        if (combined.IsContradiction)
        {
            return true;
        }

        var eq = ColRefEquivalenceClasses.Empty;
        foreach (var p in join.Predicates)
        {
            if (p.Operator == ComparisonOperator.Equal && !p.IsNullSafeEqual)
            {
                eq = eq.AddEquality(p.LeftCol, p.RightCol);
            }
        }

        if (join.ResidualPredicate is { } residual)
        {
            combined = combined.Intersect(ConstraintProperty.ExtractFromScalar(
                residual,
                leftColumns.Union(rightColumns),
                eq,
                colTable));
        }

        return combined.PropagateEquivalences(eq).IsContradiction;
    }

    internal static ConstraintProperty ExtractSubtreeConstraints(RelOp op, ColRefTable colTable, DatabaseCatalog? catalog) => op switch
    {
        RelGet get when catalog is not null =>
            ConstraintProperty.ExtractFromTableConstraints(catalog, get.Table, get.ColumnBindings, colTable),
        RelSelect sel =>
            ExtractSubtreeConstraints(sel.Child, colTable, catalog)
                .Intersect(ConstraintProperty.ExtractFromScalar(
                    sel.Predicate,
                    LogicalPropertyDeriver.Derive(sel.Child, colTable).OutputCols,
                    LogicalPropertyDeriver.Derive(sel.Child, colTable).EquivalenceClasses,
                    colTable)),
        RelProject proj => ExtractProjectConstraints(proj, colTable, catalog),
        RelSort sort => ExtractSubtreeConstraints(sort.Child, colTable, catalog),
        RelTop top => ExtractSubtreeConstraints(top.Child, colTable, catalog),
        RelSpool spool => ExtractSubtreeConstraints(spool.Child, colTable, catalog),
        RelJoin { IsApply: true, Kind: JoinKind.Inner or JoinKind.LeftSemi or JoinKind.LeftOuter or JoinKind.LeftAntiSemi } apply =>
            ExtractApplyConstraints(apply, colTable, catalog),
        RelJoin { Kind: JoinKind.Inner or JoinKind.LeftSemi or JoinKind.RightSemi } join =>
            ExtractSubtreeConstraints(join.Left, colTable, catalog)
                .Intersect(ExtractSubtreeConstraints(join.Right, colTable, catalog)),
        RelJoin { Kind: JoinKind.LeftOuter or JoinKind.LeftAntiSemi } join =>
            ExtractSubtreeConstraints(join.Left, colTable, catalog),
        RelJoin { Kind: JoinKind.RightOuter or JoinKind.RightAntiSemi } join =>
            ExtractSubtreeConstraints(join.Right, colTable, catalog),
        RelGroupBy gb when !gb.HasGroupingSets =>
            ExtractSubtreeConstraints(gb.Child, colTable, catalog).KeepOnly(ColRefSet.From(gb.GroupByCols)),
        RelUnionAll union =>
            ExtractUnionConstraints(union, colTable, catalog),
        _ => ConstraintProperty.Empty,
    };

    private static RelOp WithoutExistenceProjections(RelOp op) => op switch
    {
        RelProject project => WithoutExistenceProjections(project.Child),
        RelSort sort => WithoutExistenceProjections(sort.Child),
        RelTop top => WithoutExistenceProjections(top.Child),
        _ => op,
    };

    private static ConstraintProperty ExtractApplyConstraints(RelJoin apply, ColRefTable colTable, DatabaseCatalog? catalog)
    {
        var inner = apply.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi ? WithoutExistenceProjections(apply.Right) : apply.Right;
        return ConstraintProperty.DeriveApply(
            ExtractSubtreeConstraints(apply.Left, colTable, catalog),
            ExtractSubtreeConstraints(inner, colTable, catalog),
            apply.Kind,
            LogicalPropertyDeriver.Derive(apply.Left, colTable).OutputCols,
            LogicalPropertyDeriver.Derive(inner, colTable).OutputCols);
    }

    private static ConstraintProperty ExtractProjectConstraints(RelProject proj, ColRefTable colTable, DatabaseCatalog? catalog)
    {
        var child = ExtractSubtreeConstraints(proj.Child, colTable, catalog);
        if (child.IsContradiction)
        {
            return child;
        }

        var result = child.KeepOnly(ColRefSet.From(proj.OutputCols));
        foreach (var a in proj.Assignments)
        {
            if (a.Expression is ScaColRef src)
            {
                if (child.Domains.TryGetValue(src.ColRef, out var dom))
                {
                    result = result.Constrain(a.OutputCol, dom);
                }

                result = result.CopyComparisonsFrom(child, src.ColRef, a.OutputCol);
            }
        }

        return result;
    }

    private static ConstraintProperty ExtractUnionConstraints(RelUnionAll union, ColRefTable colTable, DatabaseCatalog? catalog)
    {
        var outputs = union.ColumnMappings.Select(m => m.OutputCol).ToList();
        var leftConstraints = ExtractSubtreeConstraints(union.Left, colTable, catalog)
            .Remap(union.ColumnMappings.Select(m => m.LeftCol).ToList(), outputs);
        var rightConstraints = ExtractSubtreeConstraints(union.Right, colTable, catalog)
            .Remap(union.ColumnMappings.Select(m => m.RightCol).ToList(), outputs);
        return leftConstraints.Union(rightConstraints);
    }

    private static RelOp FoldJoinOnEmpty(RelJoin join, LogicalProperties joinProps, ColRefTable colTable, DatabaseCatalog? catalog)
    {
        var left = FoldContradictions(join.Left, colTable, catalog);
        var right = FoldContradictions(join.Right, colTable, catalog);
        var leftProps = LogicalPropertyDeriver.Derive(left, colTable);
        var rightProps = LogicalPropertyDeriver.Derive(right, colTable);
        var leftEmpty = leftProps.MaxCardinality == 0L;
        var rightEmpty = rightProps.MaxCardinality == 0L;

        var joinOutputCols = EquatableList.From(joinProps.OutputCols.ToList());

        switch (join.Kind)
        {
            case JoinKind.Inner:
            case JoinKind.LeftSemi:
            case JoinKind.RightSemi:
                if (leftEmpty || rightEmpty || IsEmptyJoin(left, right, join, colTable, catalog))
                {
                    return EmptyConstTable(joinProps.OutputCols);
                }

                break;

            case JoinKind.LeftOuter:
                if (leftEmpty)
                {
                    return EmptyConstTable(joinProps.OutputCols);
                }

                if (rightEmpty)
                {
                    return ProjectEmptySideAsNulls(left, leftProps, rightProps, joinOutputCols, colTable);
                }

                break;

            case JoinKind.RightOuter:
                if (rightEmpty)
                {
                    return EmptyConstTable(joinProps.OutputCols);
                }

                if (leftEmpty)
                {
                    return ProjectEmptySideAsNulls(right, rightProps, leftProps, joinOutputCols, colTable);
                }

                break;

            case JoinKind.FullOuter:
                if (leftEmpty && rightEmpty)
                {
                    return EmptyConstTable(joinProps.OutputCols);
                }

                if (rightEmpty)
                {
                    return ProjectEmptySideAsNulls(left, leftProps, rightProps, joinOutputCols, colTable);
                }

                if (leftEmpty)
                {
                    return ProjectEmptySideAsNulls(right, rightProps, leftProps, joinOutputCols, colTable);
                }

                if (join.Predicates.Count == 0 && join.ResidualPredicate is { } condition && IsConstantFalseOrNull(condition))
                {
                    return new RelUnionAll(
                        ProjectEmptySideAsNulls(left, leftProps, rightProps, joinOutputCols, colTable),
                        ProjectEmptySideAsNulls(right, rightProps, leftProps, joinOutputCols, colTable),
                        EquatableList.From(joinOutputCols.Select(c => new UnionColumnMap(c, c, c))));
                }

                break;

            case JoinKind.LeftAntiSemi:
                if (leftEmpty)
                {
                    return EmptyConstTable(joinProps.OutputCols);
                }

                if (rightEmpty)
                {
                    return ProjectPassThrough(left, leftProps, joinOutputCols);
                }

                break;

            case JoinKind.RightAntiSemi:
                if (rightEmpty)
                {
                    return EmptyConstTable(joinProps.OutputCols);
                }

                if (leftEmpty)
                {
                    return ProjectPassThrough(right, rightProps, joinOutputCols);
                }

                break;
        }

        return join with { Left = left, Right = right };
    }

    private static RelOp ProjectEmptySideAsNulls(
        RelOp surviving,
        LogicalProperties survivingProps,
        LogicalProperties emptyProps,
        EquatableList<ColRefId> outputCols,
        ColRefTable colTable)
    {
        var assignments = new List<ProjectAssignment>();
        foreach (var col in outputCols.Where(col => emptyProps.OutputCols.Contains(col) && !survivingProps.OutputCols.Contains(col)))
        {
            assignments.Add(new ProjectAssignment(col, new ScaConst(null, colTable.Get(col).Type, IsNull: true)));
        }

        return assignments.Count == 0
            ? ProjectPassThrough(surviving, survivingProps, outputCols)
            : new RelProject(surviving, outputCols, EquatableList.From(assignments));
    }

    private static RelOp ProjectPassThrough(RelOp surviving, LogicalProperties survivingProps, EquatableList<ColRefId> outputCols)
    {
        var desired = ColRefSet.From(outputCols);
        return survivingProps.OutputCols.Equals(desired)
            ? surviving
            : new RelProject(surviving, outputCols, EquatableList<ProjectAssignment>.Empty);
    }

    private static RelOp ProjectUnionSide(RelOp surviving, EquatableList<UnionColumnMap> mappings, bool isLeft)
    {
        var outputCols = new List<ColRefId>(mappings.Count);
        var assignments = new List<ProjectAssignment>();
        foreach (var m in mappings)
        {
            var srcCol = isLeft ? m.LeftCol : m.RightCol;
            outputCols.Add(m.OutputCol);
            if (srcCol != m.OutputCol)
            {
                assignments.Add(new ProjectAssignment(m.OutputCol, new ScaColRef(srcCol)));
            }
        }

        return assignments.Count == 0
            ? surviving
            : new RelProject(surviving, EquatableList.From(outputCols), EquatableList.From(assignments));
    }

    private static RelOp PruneUnusedColumns(RelOp op, ColRefSet requiredAbove, ColRefTable colTable)
    {
        switch (op)
        {
            case RelGet get:
            {
                if (requiredAbove.IsEmpty)
                {
                    return get;
                }

                var pruned = get.OutputCols.Where(requiredAbove.Contains).ToList();
                if (pruned.Count == 0 && get.OutputCols.Count > 0)
                {
                    pruned.Add(get.OutputCols[0]);
                }

                return get with { OutputCols = EquatableList.From(pruned) };
            }

            case RelSelect sel:
                return sel with { Child = PruneUnusedColumns(sel.Child, requiredAbove.Union(sel.Predicate.UsedColRefs()), colTable) };

            case RelProject proj:
            {
                var keptOutputs = requiredAbove.IsEmpty
                    ? [.. proj.OutputCols]
                    : proj.OutputCols.Where(requiredAbove.Contains).ToList();
                if (keptOutputs.Count == 0 && proj.OutputCols.Count > 0)
                {
                    keptOutputs.Add(proj.OutputCols[0]);
                }

                var keptOutputSet = ColRefSet.From(keptOutputs);
                var keptAssignments = proj.Assignments.Where(a => keptOutputSet.Contains(a.OutputCol)).ToList();
                var req = keptOutputSet;
                foreach (var a in keptAssignments)
                {
                    req = req.Union(a.Expression.UsedColRefs());
                }

                return proj with
                {
                    Child = PruneUnusedColumns(proj.Child, req, colTable),
                    OutputCols = EquatableList.From(keptOutputs),
                    Assignments = EquatableList.From(keptAssignments),
                };
            }

            case RelJoin join:
            {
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
                    leftReq = leftReq.Union(ScalarOp.CollectRelOuterRefs(join.Right));
                }

                return join with
                {
                    Left = PruneUnusedColumns(join.Left, leftReq, colTable),
                    Right = PruneUnusedColumns(join.Right, rightReq, colTable),
                };
            }

            case RelGroupBy source:
            {
                var gb = CountNotNullColumnsAsRows(source, colTable);
                var keptOutputs = requiredAbove.IsEmpty
                    ? ColRefSet.From(gb.OutputCols)
                    : ColRefSet.From(gb.OutputCols).Intersect(requiredAbove);
                var req = ColRefSet.From(gb.GroupByCols).Union(keptOutputs);
                if (gb.AggInputCols is { Count: > 0 } aggInputs)
                {
                    req = req.Union(ColRefSet.From(aggInputs));
                }

                return gb with { Child = PruneUnusedColumns(gb.Child, req, colTable) };
            }

            case RelSort sort:
            {
                var req = requiredAbove;
                foreach (var k in sort.OrderBy)
                {
                    req = req.Add(k.ColRef);
                }

                return sort with { Child = PruneUnusedColumns(sort.Child, req, colTable) };
            }

            case RelSequenceProject seq:
            {
                var req = requiredAbove.Union(ColRefSet.From(seq.PartitionByCols));
                foreach (var k in seq.OrderBy)
                {
                    req = req.Add(k.ColRef);
                }

                if (seq.AggInputCols is { Count: > 0 } seqInputs)
                {
                    req = req.Union(ColRefSet.From(seqInputs));
                }

                return seq with { Child = PruneUnusedColumns(seq.Child, req, colTable) };
            }

            case RelTop top:
                return top with { Child = PruneUnusedColumns(top.Child, requiredAbove, colTable) };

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
                    Left = PruneUnusedColumns(union.Left, leftReq, colTable),
                    Right = PruneUnusedColumns(union.Right, rightReq, colTable),
                };
            }

            case RelSpool spool:
                return spool with { Child = PruneUnusedColumns(spool.Child, ColRefSet.From(spool.OutputCols), colTable) };

            default:
                return op;
        }
    }

    private static RelGroupBy CountNotNullColumnsAsRows(RelGroupBy gb, ColRefTable colTable)
    {
        if (gb.Aggregates is not { Count: > 0 } aggregates)
        {
            return gb;
        }

        var notNull = LogicalPropertyDeriver.Derive(gb.Child, colTable).NotNullCols;
        bool CountsRows(GroupByAggregate aggregate) => aggregate is { IsDistinct: false, Name: "COUNT" or "COUNT_BIG", Argument: ScaColRef column }
            && notNull.Contains(column.ColRef);

        if (!aggregates.Any(CountsRows))
        {
            return gb;
        }

        var dropped = ColRefSet.From(aggregates.Where(CountsRows).Select(a => ((ScaColRef)a.Argument!).ColRef));
        var rewritten = EquatableList.From(aggregates.Select(a => CountsRows(a) ? a with { Argument = null } : a).Distinct());
        foreach (var argument in rewritten.Select(a => a.Argument).OfType<ScalarOp>())
        {
            dropped = dropped.Except(argument.UsedColRefs());
        }

        return gb with
        {
            Aggregates = rewritten,
            AggInputCols = gb.AggInputCols is { } inputs ? EquatableList.From(inputs.Where(c => !dropped.Contains(c))) : null,
        };
    }

    private static RelOp SimplifyRedundantOps(RelOp op, ColRefTable colTable)
    {
        switch (op)
        {
            case RelSelect sel:
            {
                var child = SimplifyRedundantOps(sel.Child, colTable);
                var remaining = new List<ScalarOp>();
                foreach (var c in SplitConjuncts(sel.Predicate).Where(c => !IsAlwaysTrueScalar(c)))
                {
                    remaining.Add(c);
                }

                if (remaining.Count == 0)
                {
                    return child;
                }

                var combined = remaining.Count == 1
                    ? remaining[0]
                    : new ScaLogical(LogicalBoolOp.And, EquatableList.From(remaining));
                return sel with { Child = child, Predicate = combined };
            }

            case RelProject proj:
                return proj with { Child = SimplifyRedundantOps(proj.Child, colTable) };

            case RelTop top:
            {
                var child = SimplifyRedundantOps(top.Child, colTable);
                if (top.Offset is null or 0L && !top.IsNullTop && !top.IsNullOffset && !top.IsVariable
                    && top.Percent is >= 100.0 && !top.WithTies)
                {
                    return child;
                }

                return top with { Child = child };
            }

            case RelJoin join:
                return join with { Left = SimplifyRedundantOps(join.Left, colTable), Right = SimplifyRedundantOps(join.Right, colTable) };
            case RelGroupBy gb:
                return gb with { Child = SimplifyRedundantOps(gb.Child, colTable) };
            case RelSort sort:
                return sort with { Child = SimplifyRedundantOps(sort.Child, colTable) };
            case RelSequenceProject seq:
                return seq with { Child = SimplifyRedundantOps(seq.Child, colTable) };
            case RelUnionAll union:
                return union with { Left = SimplifyRedundantOps(union.Left, colTable), Right = SimplifyRedundantOps(union.Right, colTable) };
            case RelSpool spool:
                return spool with { Child = SimplifyRedundantOps(spool.Child, colTable) };
            default:
                return op;
        }
    }

    private static bool IsConstantFalseOrNull(ScalarOp op) => op switch
    {
        ScaConst constant => ConstraintProperty.IsFalseOrNullPredicate(constant),
        ScaComp { IsNullSafe: false, Left: ScaConst left, Right: ScaConst right } comparison =>
            left.IsNull || right.IsNull || ConstraintProperty.ExtractFromScalar(comparison, ColRefSet.Empty).IsContradiction,
        _ => false,
    };

    internal static bool IsAlwaysTrueScalar(ScalarOp op) => op switch
    {
        ScaConst { IsNull: false, Value: true } => true,
        ScaComp { IsNullSafe: true, Left: ScaConst l, Right: ScaConst r } =>
            l.IsNull == r.IsNull && (l.IsNull || Equals(l.Value, r.Value)),
        ScaComp { IsNullSafe: false, Left: ScaConst { IsNull: false } l, Right: ScaConst { IsNull: false } r } cmp =>
            ConstraintProperty.ExtractFromScalar(cmp, ColRefSet.Empty) is { IsContradiction: false } && cmp.Operator switch
            {
                ComparisonOperator.Equal => Equals(l.Value, r.Value),
                ComparisonOperator.NotEqual => !Equals(l.Value, r.Value),
                _ => false,
            },
        _ => false,
    };

    private static List<ScalarOp> SplitConjuncts(ScalarOp pred)
    {
        var result = new List<ScalarOp>();
        ScalarOp.CollectConjuncts(pred, result);
        return result;
    }

    private static RelOp PushDownJoinWithPredicates(RelJoin join, IReadOnlyList<ScalarOp> aboveConjuncts, ColRefTable colTable)
    {
        var leftProps = LogicalPropertyDeriver.Derive(join.Left, colTable);
        var rightProps = LogicalPropertyDeriver.Derive(join.Right, colTable);

        var leftPush = new List<ScalarOp>();
        var rightPush = new List<ScalarOp>();
        var keepAbove = new List<ScalarOp>();
        var keepResidual = new List<ScalarOp>();
        var promotedJoinPreds = new List<JoinColPredicate>(join.Predicates);
        var spanningAbove = new List<ScalarOp>();

        foreach (var c in aboveConjuncts)
        {
            var used = c.UsedColRefs();
            var inLeft = !used.IsEmpty && used.IsSubsetOf(leftProps.OutputCols);
            var inRight = !used.IsEmpty && used.IsSubsetOf(rightProps.OutputCols);

            if (join.Kind == JoinKind.Inner)
            {
                if (!RouteInnerJoinConjunct(c, new ConjunctSides(inLeft, inRight), leftProps.OutputCols, rightProps.OutputCols, leftPush, rightPush, promotedJoinPreds))
                {
                    var joins = !join.IsApply
                        && used.Overlaps(leftProps.OutputCols)
                        && used.Overlaps(rightProps.OutputCols)
                        && !EngineImplementationPromise.ContainsSubquery(c);
                    (joins ? spanningAbove : keepAbove).Add(c);
                }
            }
            else if (join.Kind is JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi && inLeft && !inRight)
            {
                leftPush.Add(c);
            }
            else if (join.Kind is JoinKind.RightOuter or JoinKind.RightSemi or JoinKind.RightAntiSemi && inRight && !inLeft)
            {
                rightPush.Add(c);
            }
            else
            {
                keepAbove.Add(c);
            }
        }

        if (join.ResidualPredicate is not null && !join.IsApply)
        {
            foreach (var r in SplitConjuncts(join.ResidualPredicate))
            {
                var used = r.UsedColRefs();
                var inLeft = !used.IsEmpty && used.IsSubsetOf(leftProps.OutputCols);
                var inRight = !used.IsEmpty && used.IsSubsetOf(rightProps.OutputCols);

                if (join.Kind == JoinKind.Inner)
                {
                    if (!RouteInnerJoinConjunct(r, new ConjunctSides(inLeft, inRight), leftProps.OutputCols, rightProps.OutputCols, leftPush, rightPush, promotedJoinPreds))
                    {
                        keepResidual.Add(r);
                    }
                }
                else if (join.Kind is JoinKind.LeftSemi && inLeft && !inRight && IsSafeProjectExpressionForPushdown(r))
                {
                    leftPush.Add(r);
                }
                else if (join.Kind is JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi && inRight && !inLeft && IsSafeProjectExpressionForPushdown(r))
                {
                    rightPush.Add(r);
                }
                else if (join.Kind == JoinKind.RightOuter && inLeft && !inRight && IsSafeProjectExpressionForPushdown(r))
                {
                    leftPush.Add(r);
                }
                else
                {
                    keepResidual.Add(r);
                }
            }
        }
        else if (join.ResidualPredicate is not null)
        {
            keepResidual.Add(join.ResidualPredicate);
        }

        keepResidual.AddRange(spanningAbove);
        var newLeft = leftPush.Count > 0 ? PushDownPredicates(new RelSelect(join.Left, CombineConjuncts(leftPush)), colTable) : join.Left;
        var newRight = rightPush.Count > 0 ? PushDownPredicates(new RelSelect(join.Right, CombineConjuncts(rightPush)), colTable) : join.Right;
        var newJoin = join with
        {
            Left = newLeft,
            Right = newRight,
            Predicates = EquatableList.From(promotedJoinPreds),
            ResidualPredicate = keepResidual.Count > 0 ? CombineConjuncts(keepResidual) : null,
        };

        return keepAbove.Count == 0
            ? newJoin
            : new RelSelect(newJoin, CombineConjuncts(keepAbove));
    }

    private readonly record struct ConjunctSides(bool InLeft, bool InRight);

    private static bool RouteInnerJoinConjunct(
        ScalarOp c,
        ConjunctSides sides,
        ColRefSet leftOutputs,
        ColRefSet rightOutputs,
        List<ScalarOp> leftPush,
        List<ScalarOp> rightPush,
        List<JoinColPredicate> promotedJoinPreds)
    {
        var (inLeft, inRight) = sides;

        if (inLeft && !inRight)
        {
            leftPush.Add(c);
            return true;
        }

        if (inRight && !inLeft)
        {
            rightPush.Add(c);
            return true;
        }

        if (c is ScaComp { Operator: ComparisonOperator.Equal, IsNullSafe: false, Left: ScaColRef lCol, Right: ScaColRef rCol })
        {
            if (leftOutputs.Contains(lCol.ColRef) && rightOutputs.Contains(rCol.ColRef))
            {
                promotedJoinPreds.Add(new JoinColPredicate(lCol.ColRef, rCol.ColRef, ComparisonOperator.Equal));
                return true;
            }

            if (leftOutputs.Contains(rCol.ColRef) && rightOutputs.Contains(lCol.ColRef))
            {
                promotedJoinPreds.Add(new JoinColPredicate(rCol.ColRef, lCol.ColRef, ComparisonOperator.Equal));
                return true;
            }
        }

        return false;
    }

    private static bool CanCrossGroupBy(ScalarOp conjunct, RelGroupBy groupBy, ColRefSet groupingColumns, ColRefTable colTable) =>
        !groupBy.HasAggregateExpressions
        || groupBy.Aggregates is { Count: 0 }
        || HasLikeRange(conjunct)
        || !CollateUnequalColumns.Derive(conjunct, colTable).Overlaps(groupingColumns);

    private static bool HasLikeRange(ScalarOp conjunct) =>
        conjunct is ScaLike { IsNot: false, Column: ScaColRef, Pattern: ScaConst { Value: string { Length: > 0 } pattern } }
        && pattern[0] is not ('%' or '_' or '[');

    private static bool CanPushConjunctThroughProject(ScalarOp conjunct, IReadOnlyDictionary<ColRefId, ScalarOp> assignMap)
    {
        if (!IsSafeProjectExpressionForPushdown(conjunct))
        {
            return false;
        }

        var used = conjunct.UsedColRefs();
        foreach (var (colRef, expr) in assignMap)
        {
            if (used.Contains(colRef) && !IsSafeProjectExpressionForPushdown(expr))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeProjectExpressionForPushdown(ScalarOp expr) => expr switch
    {
        ScaSubquery or ScaAggFunc or ScaUnsupported => false,
        ScaIntrinsic fn when fn.FunctionName.Equals("RAND", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("NEWID", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("NEWSEQUENTIALID", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("GETDATE", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("SYSDATETIME", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("GETUTCDATE", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("SYSUTCDATETIME", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("ROWCOUNT_BIG", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("SCOPE_IDENTITY", StringComparison.OrdinalIgnoreCase)
            || fn.FunctionName.Equals("IDENTITY", StringComparison.OrdinalIgnoreCase) => false,
        ScaIntrinsic fn => fn.Arguments.All(IsSafeProjectExpressionForPushdown),
        ScaConvert cv => IsSafeProjectExpressionForPushdown(cv.Child),
        ScaCollate col => IsSafeProjectExpressionForPushdown(col.Child),
        ScaIsNull isNull => IsSafeProjectExpressionForPushdown(isNull.Child),
        ScaArithmetic ar => IsSafeProjectExpressionForPushdown(ar.Left) && IsSafeProjectExpressionForPushdown(ar.Right),
        ScaComp cmp => IsSafeProjectExpressionForPushdown(cmp.Left) && IsSafeProjectExpressionForPushdown(cmp.Right),
        ScaLogical log => log.Children.All(IsSafeProjectExpressionForPushdown),
        ScaBetween btw => IsSafeProjectExpressionForPushdown(btw.Column)
            && IsSafeProjectExpressionForPushdown(btw.Low)
            && IsSafeProjectExpressionForPushdown(btw.High),
        ScaInList inl => IsSafeProjectExpressionForPushdown(inl.Column)
            && inl.Values.All(IsSafeProjectExpressionForPushdown),
        ScaLike lk => IsSafeProjectExpressionForPushdown(lk.Column) && IsSafeProjectExpressionForPushdown(lk.Pattern),
        ScaCase cs => cs.Branches.All(b => IsSafeProjectExpressionForPushdown(b.When) && IsSafeProjectExpressionForPushdown(b.Then))
            && (cs.Else is null || IsSafeProjectExpressionForPushdown(cs.Else)),
        _ => true,
    };

    private static ScalarOp RewriteColRefs(ScalarOp expr, IReadOnlyDictionary<ColRefId, ScalarOp> map) => expr switch
    {
        ScaColRef cr when map.TryGetValue(cr.ColRef, out var mapped) => mapped,
        ScaConvert cv => cv with { Child = RewriteColRefs(cv.Child, map) },
        ScaComp cmp => cmp with { Left = RewriteColRefs(cmp.Left, map), Right = RewriteColRefs(cmp.Right, map) },
        ScaIsNull isNull => isNull with { Child = RewriteColRefs(isNull.Child, map) },
        ScaLogical log => log with { Children = EquatableList.From(log.Children.Select(c => RewriteColRefs(c, map))) },
        ScaArithmetic ar => ar with { Left = RewriteColRefs(ar.Left, map), Right = RewriteColRefs(ar.Right, map) },
        ScaBetween btw => btw with
        {
            Column = RewriteColRefs(btw.Column, map),
            Low = RewriteColRefs(btw.Low, map),
            High = RewriteColRefs(btw.High, map),
        },
        ScaInList inl => inl with
        {
            Column = RewriteColRefs(inl.Column, map),
            Values = EquatableList.From(inl.Values.Select(v => RewriteColRefs(v, map))),
        },
        ScaLike lk => lk with { Column = RewriteColRefs(lk.Column, map), Pattern = RewriteColRefs(lk.Pattern, map) },
        ScaIntrinsic fn => fn with { Arguments = EquatableList.From(fn.Arguments.Select(a => RewriteColRefs(a, map))) },
        ScaCollate col => col with { Child = RewriteColRefs(col.Child, map) },
        ScaCase cs => new ScaCase(
            EquatableList.From(cs.Branches.Select(b => new ScaCaseBranch(RewriteColRefs(b.When, map), RewriteColRefs(b.Then, map)))),
            cs.Else is not null ? RewriteColRefs(cs.Else, map) : null),
        ScaSubquery sub => sub with
        {
            LeftExpr = sub.LeftExpr is not null ? RewriteColRefs(sub.LeftExpr, map) : null,
        },
        _ => expr,
    };

    private static ScalarOp CombineConjuncts(List<ScalarOp> conjuncts) =>
        conjuncts.Count == 1
            ? conjuncts[0]
            : new ScaLogical(LogicalBoolOp.And, EquatableList.From(conjuncts));

    private static ScalarOp RewriteScalarSubqueries(ScalarOp expr, ref RelOp currentChild, ColRefTable colTable)
    {
        switch (expr)
        {
            case ScaSubquery { Kind: SubqueryKind.Scalar } scalarSub:
            {
                var sub = LowerSubqueries(scalarSub.Subquery, colTable);
                var subProps = LogicalPropertyDeriver.Derive(sub, colTable);
                var outCols = subProps.OutputCols.ToList();
                if (outCols.Count == 1)
                {
                    var apply = new RelJoin(
                        currentChild,
                        sub,
                        JoinKind.LeftOuter,
                        EquatableList<JoinColPredicate>.Empty,
                        IsApply: true);
                    currentChild = PushBelowInnerJoins(currentChild, apply, colTable);
                    return new ScaColRef(outCols[0]);
                }

                return scalarSub with { Subquery = sub };
            }

            case ScaComp cmp:
            {
                var left = RewriteScalarSubqueries(cmp.Left, ref currentChild, colTable);
                var right = RewriteScalarSubqueries(cmp.Right, ref currentChild, colTable);
                return cmp with { Left = left, Right = right };
            }

            case ScaLogical log:
            {
                var list = new List<ScalarOp>(log.Children.Count);
                foreach (var c in log.Children)
                {
                    list.Add(RewriteScalarSubqueries(c, ref currentChild, colTable));
                }

                return log with { Children = EquatableList.From(list) };
            }

            case ScaArithmetic ar:
            {
                var left = RewriteScalarSubqueries(ar.Left, ref currentChild, colTable);
                var right = RewriteScalarSubqueries(ar.Right, ref currentChild, colTable);
                return ar with { Left = left, Right = right };
            }

            case ScaConvert cv:
                return cv with { Child = RewriteScalarSubqueries(cv.Child, ref currentChild, colTable) };

            case ScaIsNull isNull:
                return isNull with { Child = RewriteScalarSubqueries(isNull.Child, ref currentChild, colTable) };

            case ScaCase cs:
            {
                var branches = new List<ScaCaseBranch>(cs.Branches.Count);
                foreach (var b in cs.Branches)
                {
                    var w = RewriteScalarSubqueries(b.When, ref currentChild, colTable);
                    var t = RewriteScalarSubqueries(b.Then, ref currentChild, colTable);
                    branches.Add(new ScaCaseBranch(w, t));
                }

                var el = cs.Else is not null ? RewriteScalarSubqueries(cs.Else, ref currentChild, colTable) : null;
                return new ScaCase(EquatableList.From(branches), el);
            }

            case ScaIntrinsic fn:
            {
                var args = new List<ScalarOp>(fn.Arguments.Count);
                foreach (var a in fn.Arguments)
                {
                    args.Add(RewriteScalarSubqueries(a, ref currentChild, colTable));
                }

                return fn with { Arguments = EquatableList.From(args) };
            }

            case ScaCollate col:
                return col with { Child = RewriteScalarSubqueries(col.Child, ref currentChild, colTable) };

            case ScaLike lk:
            {
                var c = RewriteScalarSubqueries(lk.Column, ref currentChild, colTable);
                var p = RewriteScalarSubqueries(lk.Pattern, ref currentChild, colTable);
                return lk with { Column = c, Pattern = p };
            }

            case ScaBetween btw:
            {
                var c = RewriteScalarSubqueries(btw.Column, ref currentChild, colTable);
                var l = RewriteScalarSubqueries(btw.Low, ref currentChild, colTable);
                var h = RewriteScalarSubqueries(btw.High, ref currentChild, colTable);
                return btw with { Column = c, Low = l, High = h };
            }

            case ScaInList inl:
            {
                var col = RewriteScalarSubqueries(inl.Column, ref currentChild, colTable);
                var vals = new List<ScalarOp>(inl.Values.Count);
                foreach (var v in inl.Values)
                {
                    vals.Add(RewriteScalarSubqueries(v, ref currentChild, colTable));
                }

                return inl with { Column = col, Values = EquatableList.From(vals) };
            }

            default:
                return expr;
        }
    }
}
