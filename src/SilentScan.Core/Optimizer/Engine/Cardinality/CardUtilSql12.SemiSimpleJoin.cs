using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal readonly record struct JoinComparisonCalculator(ISelectivityCalculator Calculator, bool SupportsCoarseEstimation);

internal sealed record SemiSimpleJoinRequest(
    ScalarOp Predicate,
    IReadOnlyList<DistinctPlanProperties> Sides,
    int JoinType,
    bool FixesEnabledOrCompatLevel130,
    bool UseDistinctCounts,
    ColRefEquivalenceClasses? ImpliedClasses,
    Func<ScalarOp, JoinComparisonCalculator?> PlanComparison,
    Func<int, IReadOnlyList<ScalarOp>, ISelectivityCalculator>? PlanOneSidedConjuncts,
    Func<ColRefSet, int> CountOneSidedColumns,
    Func<int, ScalarOp, ISelectivityCalculator?> PlanOneSidedPredicate,
    Func<int, DistinctPlan, bool, double> CardDistinct,
    long AvailableStackBytes,
    IEngineErrorSink Errors)
{
    public Func<int, ColRefSet, double?>? ChildCardForColumns { get; init; }

    public Func<ColRefId, ColRefId, double>? RedundantFilterAdjustment { get; init; }

    public Func<double>? SelfJoinFilterAdjustment { get; init; }
}

internal static partial class CardUtilSql12
{
    public static ISelectivityCalculator? PlanSemiSimpleJoinEstimate(SemiSimpleJoinRequest request)
    {
        var sides = request.Sides;
        var rootColumns = request.Predicate.UsedColRefs();
        if (!rootColumns.Overlaps(sides[0].OutputColumns) || !rootColumns.Overlaps(sides[1].OutputColumns))
        {
            return null;
        }

        var conjuncts = new List<ScalarOp>();
        var children = new List<ISelectivityCalculator>();
        if (request.Predicate is ScaLogical { Operator: LogicalBoolOp.And } conjunction)
        {
            PlanChildJoinCalculators(request, conjunction, conjuncts, children);
        }
        else
        {
            conjuncts.Add(request.Predicate);
        }

        ISelectivityCalculator? calculator = null;
        if (conjuncts.Count == 1 && request.PlanComparison(conjuncts[0]) is { SupportsCoarseEstimation: true } comparison)
        {
            calculator = comparison.Calculator;
        }

        AddImpliedJoin(
            request.JoinType,
            request.ImpliedClasses,
            () => request.ImpliedClasses,
            sides[0].OutputColumns,
            sides[1].OutputColumns,
            conjuncts,
            countOnly: false);

        var unhandled = false;
        if (calculator is null && conjuncts.Count != 0)
        {
            calculator = PlanSimpleJoinEstimateWithDistinctCounts(request, conjuncts, out unhandled);
        }

        if (request.FixesEnabledOrCompatLevel130 && calculator is null && conjuncts.Count != 0)
        {
            var first = request.CountOneSidedColumns(rootColumns.Intersect(sides[0].OutputColumns));
            var second = request.CountOneSidedColumns(rootColumns.Intersect(sides[1].OutputColumns));
            int? side = first == 1 ? 0 : second == 1 ? 1 : null;
            if (side is { } single && request.PlanOneSidedPredicate(single, request.Predicate) is { } oneSided)
            {
                calculator = oneSided;
                unhandled = true;
            }
        }

        if ((calculator is null && conjuncts.Count != 0) || unhandled)
        {
            var simple = PlanSimpleJoinEstimate(request, conjuncts);
            calculator = unhandled && request.FixesEnabledOrCompatLevel130 && !JoinUtility.AntiSemiJoin(request.JoinType)
                ? new SimpleJoinWithUpperBoundCalculator(simple, calculator!)
                : simple;
        }

        if (children.Count == 0)
        {
            return calculator;
        }

        if (calculator is not null)
        {
            children.Add(calculator);
        }

        if (JoinUtility.FilteringJoin(request.JoinType))
        {
            throw new UnmodeledEstimateException("A semi or anti join whose join predicate has a one-sided conjunct uses the multi-column semi join calculator, which is not modelled.");
        }

        return new IndependentJoinCalculator(children, request.JoinType, conjunctive: true);
    }

    private static void PlanChildJoinCalculators(
        SemiSimpleJoinRequest request,
        ScaLogical conjunction,
        List<ScalarOp> unhandled,
        List<ISelectivityCalculator> calculators)
    {
        var oneSided = new[] { new List<ScalarOp>(), new List<ScalarOp>() };
        foreach (var child in conjunction.Children)
        {
            var columns = child.UsedColRefs();
            if (!columns.Overlaps(request.Sides[1].OutputColumns))
            {
                oneSided[0].Add(child);
            }
            else if (!columns.Overlaps(request.Sides[0].OutputColumns))
            {
                oneSided[1].Add(child);
            }
            else
            {
                unhandled.Add(child);
            }
        }

        for (var side = 0; side < 2; side++)
        {
            if (oneSided[side].Count == 0)
            {
                continue;
            }

            if (request.PlanOneSidedConjuncts is not { } plan)
            {
                throw new UnmodeledEstimateException("A join predicate with a one-sided conjunct needs the wrapped one-sided filter calculator, which is not modelled.");
            }

            calculators.Add(plan(side, oneSided[side]));
        }
    }

    private static SimpleJoinCalculator PlanSimpleJoinEstimate(SemiSimpleJoinRequest request, IReadOnlyList<ScalarOp> conjuncts)
    {
        var columns = conjuncts.Aggregate(ColRefSet.Empty, (all, conjunct) => all.Union(conjunct.UsedColRefs()));
        var counts = new double[2];
        for (var i = 0; i < 2; i++)
        {
            counts[i] = columns.Overlaps(request.Sides[i].OutputColumns)
                ? request.ChildCardForColumns?.Invoke(i, columns.Intersect(request.Sides[i].OutputColumns)) ?? request.Sides[i].Cardinality
                : Math.Min(1.0, request.Sides[i].Cardinality);
        }

        return new SimpleJoinCalculator(request.JoinType, counts[0], counts[1])
        {
            RedundantFilterAdjustment = request.SelfJoinFilterAdjustment?.Invoke() ?? 1.0,
        };
    }

    private static SimpleJoinWithDistinctCountsCalculator? PlanSimpleJoinEstimateWithDistinctCounts(
        SemiSimpleJoinRequest request,
        IReadOnlyList<ScalarOp> conjuncts,
        out bool unhandled)
    {
        var sides = request.Sides;
        var columns = new[] { ColRefSet.Empty, ColRefSet.Empty };
        var requiredColumns = ColRefSet.Empty;
        unhandled = false;
        foreach (var conjunct in conjuncts)
        {
            ScalarOp? comparison = conjunct;
            if (request.FixesEnabledOrCompatLevel130 && conjunct is ScaLogical { Operator: LogicalBoolOp.Or } disjunction)
            {
                comparison = ComparisonOfNullCheckedDisjunction(disjunction, ref requiredColumns);
            }

            if (comparison is not ScaComp { Operator: ComparisonOperator.Equal } equality)
            {
                unhandled = true;
                break;
            }

            var found = new ColRefSet?[2];
            foreach (var operand in new[] { equality.Left, equality.Right })
            {
                var used = operand.UsedColRefs();
                if (used.IsEmpty)
                {
                    break;
                }

                for (var i = 0; i < 2; i++)
                {
                    if (used.IsSubsetOf(sides[i].OutputColumns))
                    {
                        found[i] = used;
                    }
                }
            }

            if (found[0] is not { } first || found[1] is not { } second || !requiredColumns.IsSubsetOf(first.Union(second)))
            {
                unhandled = true;
                break;
            }

            columns[0] = columns[0].Union(first);
            columns[1] = columns[1].Union(second);
        }

        if (columns[0].IsEmpty)
        {
            unhandled = false;
            return null;
        }

        var plans = new DistinctPlan[2];
        for (var i = 0; i < 2; i++)
        {
            plans[i] = PlanDistinctCount(sides[i], columns[i], 0, request.AvailableStackBytes, request.Errors)!;
        }

        var adjustment = columns[0].Count == 1 && columns[1].Count == 1
            ? request.RedundantFilterAdjustment?.Invoke(columns[0].ToList()[0], columns[1].ToList()[0]) ?? 1.0
            : 1.0;
        return new SimpleJoinWithDistinctCountsCalculator(
            request.JoinType,
            request.UseDistinctCounts,
            (side, useContext) => request.CardDistinct(side, plans[side], useContext))
        {
            RedundantFilterAdjustment = adjustment,
        };
    }

    private static ScaComp? ComparisonOfNullCheckedDisjunction(ScaLogical disjunction, ref ColRefSet requiredColumns)
    {
        ScaComp? comparison = null;
        foreach (var child in ScalarOp.FlattenDisjuncts(disjunction))
        {
            if (child is ScaIsNull { IsNotNull: false } isNull)
            {
                requiredColumns = requiredColumns.Union(isNull.Child.UsedColRefs());
                continue;
            }

            if (child is not ScaComp { Operator: ComparisonOperator.Equal } equality)
            {
                break;
            }

            if (equality.Left is ScaConst { IsNull: true })
            {
                requiredColumns = requiredColumns.Union(equality.Right.UsedColRefs());
            }
            else if (equality.Right is ScaConst { IsNull: true })
            {
                requiredColumns = requiredColumns.Union(equality.Left.UsedColRefs());
            }
            else if (comparison is not null)
            {
                return null;
            }
            else
            {
                comparison = equality;
            }
        }

        return comparison;
    }
}
