using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record JoinCollection(
    EngineStatsState Left,
    EngineStatsState Right,
    EquatableList<JoinColPredicate> Predicates,
    double Rows)
{
    public JoinKind Kind { get; init; } = JoinKind.Inner;

    public double LeftUnmatched { get; init; }

    public double RightUnmatched { get; init; }

    public bool IsOuter => Kind is JoinKind.LeftOuter or JoinKind.RightOuter or JoinKind.FullOuter;

    public bool IsSemi => Kind is JoinKind.LeftSemi or JoinKind.RightSemi;

    public int ExposedSide => Kind == JoinKind.RightSemi ? 1 : 0;

    public double InnerRows => Math.Max(0.0, Rows - LeftUnmatched - RightUnmatched);

    public EngineStatsState Side(int side) => side == 0 ? Left : Right;

    public bool Preserves(int side) => Kind == JoinKind.FullOuter || Kind == (side == 0 ? JoinKind.LeftOuter : JoinKind.RightOuter);

    public double Unmatched(int side) => side == 0 ? LeftUnmatched : RightUnmatched;
}

internal static partial class JoinCollectionDistinct
{
    private const int RowsTolerance = 9;

    private const int TrivialOrUniqueRows = 1;

    private const int BothSides = 2;

    private const int TwoColumns = 2;

    private sealed record Input(bool UseContext, EngineDistinctContext Shares, Dictionary<ColRefId, double> Restrictions)
    {
        public bool ForDistinct { get; init; } = true;
    }

    private sealed record Node(ColRefSet Covered, Func<Input, double> Value);

    private sealed class Request
    {
        public ColRefSet[] Sides { get; } = [ColRefSet.Empty, ColRefSet.Empty];

        public ColRefSet[] EdgeColumns { get; } = [ColRefSet.Empty, ColRefSet.Empty];

        public SortedSet<int> Edges { get; } = [];

        public SortedSet<int>[] OneSided { get; } = [[], []];

        public ColRefSet Outside { get; set; } = ColRefSet.Empty;
    }

    private sealed class Plan
    {
        public Node?[] Sides { get; } = new Node?[2];

        public Node?[] JoinSides { get; } = new Node?[2];

        public List<int>[] OneSided { get; } = [[], []];

        public bool[] Dropped { get; } = new bool[2];

        public ColRefSet Covered { get; set; } = ColRefSet.Empty;
    }

    public static bool Interpolates(SqlType? type) => type is null || type.Category is
        SqlTypeCategory.Bit
        or SqlTypeCategory.TinyInt
        or SqlTypeCategory.SmallInt
        or SqlTypeCategory.Int
        or SqlTypeCategory.BigInt
        or SqlTypeCategory.SmallMoney
        or SqlTypeCategory.Money
        or SqlTypeCategory.Decimal
        or SqlTypeCategory.Real
        or SqlTypeCategory.Float
        or SqlTypeCategory.Time
        or SqlTypeCategory.Date
        or SqlTypeCategory.SmallDateTime
        or SqlTypeCategory.DateTime
        or SqlTypeCategory.DateTime2
        or SqlTypeCategory.DateTimeOffset;

    public static bool Interpolates(EngineStatsState state, ColRefId column) =>
        !state.ColumnStats.TryGetValue(column, out var info) || Interpolates(JoinCeCalculator.ColumnType(info));

    public static JoinCollection? Of(EngineStatsState state) =>
        state.JoinShape?.Collection is { } collection && Math.Round(collection.Rows - state.RowCount, RowsTolerance) == 0.0
            ? collection
            : null;

    public static double? TryEstimate(EngineStatsState state, IReadOnlyList<ColRefId> columns, bool useContext, CardinalityModelOptions options)
    {
        if (options.Estimator == CardinalityEstimator.New && AntiFilterDistinct(state, columns, useContext, options) is { } filtered)
        {
            return filtered;
        }

        if (options.Estimator == CardinalityEstimator.New && FilteredJoinDistinct(state, columns, useContext, options) is { } overFilter)
        {
            return overFilter;
        }

        if (options.Estimator != CardinalityEstimator.New || Of(state) is not { } collection)
        {
            return null;
        }

        var requested = ColRefSet.From(columns.Where(c => !state.Constraints.IsConstant(c)));
        if (requested.IsEmpty)
        {
            return null;
        }

        try
        {
            if (PlanJoin(collection, requested, 0, options) is not { } node)
            {
                return null;
            }

            return NodeDistinct(collection, node, new Input(useContext, new EngineDistinctContext(), []), options);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static double NodeDistinct(JoinCollection join, Node node, Input input, CardinalityModelOptions options)
    {
        var value = node.Value(input);
        return value > 0.0 ? value : Repair(join, value, node.Covered, input, options);
    }

    private static double? FilteredJoinDistinct(EngineStatsState state, IReadOnlyList<ColRefId> columns, bool useContext, CardinalityModelOptions options)
    {
        if (state.JoinShape?.Filtered is not { } filtered
            || Math.Round(filtered.Rows - state.RowCount, RowsTolerance) != 0.0
            || Of(filtered.Join) is not { } collection)
        {
            return null;
        }

        var requested = ColRefSet.From(columns.Where(c => !state.Constraints.IsConstant(c)));
        if (requested.IsEmpty || requested.ToList().Exists(filtered.Local.Contains))
        {
            return null;
        }

        try
        {
            if (PlanJoin(collection, requested, 0, options) is not { } node)
            {
                return null;
            }

            var input = new Input(useContext, new EngineDistinctContext(), []);
            if (useContext)
            {
                input.Shares.AddSelectivity(
                    collection.Left.ColumnStats.Keys.Concat(collection.Right.ColumnStats.Keys).ToHashSet(),
                    collection.Rows > 0.0 ? EngineHistogramJoinWalk.Clamp(filtered.Rows / collection.Rows) : 0.0);
            }

            var child = NodeDistinct(collection, node, input, options);
            var card = CardForColumns(collection, requested, input, options);
            var ambient = useContext
                ? Math.Min(card, filtered.Rows)
                : CardinalityConstants.ApplyRowFloor(card, options.DisableOneRowFloor);
            return GroupByAndTopCardinalityEstimator.CombineDistinctCounts(ambient, [child], options);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static double? AntiFilterDistinct(EngineStatsState state, IReadOnlyList<ColRefId> columns, bool useContext, CardinalityModelOptions options)
    {
        if (state.JoinShape?.AntiFilter is not { } anti
            || Math.Round(anti.Rows - state.RowCount, RowsTolerance) != 0.0)
        {
            return null;
        }

        var requested = ColRefSet.From(columns.Where(c => !state.Constraints.IsConstant(c)));
        if (requested.IsEmpty || !requested.ToList().TrueForAll(anti.Exposed.ColumnStats.ContainsKey))
        {
            return null;
        }

        ColRefId? joinColumn = null;
        AntiColumnEstimate? estimate = null;
        if (anti.Edge is { } edge && requested.ToList().Contains(edge.LeftCol) && SupportsAntiColumn(anti.Exposed, edge.LeftCol))
        {
            estimate = AntiColumnDistinct(anti, edge, useContext, options);
            if (estimate is null)
            {
                return null;
            }

            joinColumn = edge.LeftCol;
        }

        var joinColumnAlone = joinColumn is not null && requested.ToList().Count == 1;
        if (!joinColumnAlone
            && (!anti.Exposed.IsFilteredLeaf || anti.Exposed.JoinShape is not null || JoinCeCalculator.HasDistinctFilter(anti.Exposed)))
        {
            return null;
        }

        if (requested.ToList().Exists(c => anti.Exposed.ColumnStats[c].IsUnique))
        {
            return anti.Rows;
        }

        var side = new FilteredDistinctSide(
            JoinCeCalculator.LeafSide(anti.Exposed) with { Cardinality = anti.Exposed.RowCount },
            anti.Rows,
            joinColumn is { } local ? ColRefSet.From([local]) : ColRefSet.Empty,
            _ => estimate?.Selectivity,
            (_, _) => estimate?.Distinct);
        var plan = joinColumnAlone
            ? new FilteredDistinctPlan(requested, null, null, requested)
            : CardUtilSql12.PlanFilteredDistinct(side, requested, 0);
        return plan is null
            ? null
            : CardUtilSql12.CardDistinct(
                DistinctPlanKind.Collection,
                useContext,
                side.Cardinality,
                () => CardUtilSql12.FilterCardForColumns(side, requested, useContext),
                () => CardUtilSql12.FilteredDistinct(side, plan, requested, useContext, options));
    }

    private sealed record AntiColumnEstimate(double Selectivity, double Distinct);

    private static bool SupportsAntiColumn(EngineStatsState exposed, ColRefId column) =>
        exposed.ColumnStats.TryGetValue(column, out var info)
        && info.SourceTable is not null
        && Interpolates(JoinCeCalculator.ColumnType(info));

    private static AntiColumnEstimate? AntiColumnDistinct(AntiSemiFilter anti, JoinColPredicate edge, bool useContext, CardinalityModelOptions options)
    {
        if (anti.Other is not { } other
            || edge is not { Operator: ComparisonOperator.Equal, IsNullSafeEqual: false }
            || EngineHistogramJoinWalk.CmpCode(edge.Operator) is not { } cmp
            || !anti.Exposed.ColumnStats.TryGetValue(edge.LeftCol, out var info)
            || !other.ColumnStats.TryGetValue(edge.RightCol, out var otherInfo)
            || JoinCeCalculator.ColumnType(info)?.Category != JoinCeCalculator.ColumnType(otherInfo)?.Category)
        {
            return null;
        }

        try
        {
            var level = options.IntervalTranslationLevel;
            var saved = JoinCeCalculator.JoinInputHistogram(otherInfo, other, edge.RightCol, true, level);
            var child = JoinCeCalculator.JoinInputHistogram(info, anti.Exposed, edge.LeftCol, false, level);
            if (saved is null || child is null)
            {
                return null;
            }

            WalkHistogram opposite = saved;

            WalkHistogram? Truncate(WalkHistogram histogram) => EngineHistogramJoinWalk.JoinOutput(
                histogram, opposite, cmp, options.AssumeJoinPredicateDependsOnFilters, options.HistogramWalker, HistogramJoinKind.Anti);

            if (Truncate(child) is not { } own)
            {
                return null;
            }

            var overall = anti.Exposed.RowCount > 0.0 ? EngineHistogramJoinWalk.Clamp(anti.Rows / anti.Exposed.RowCount) : 0.0;
            var selectivity = child.TotalRows > 0.0 ? EngineHistogramJoinWalk.Clamp(own.TotalRows / child.TotalRows) : 0.0;
            if (!useContext)
            {
                return new AntiColumnEstimate(selectivity, own.TotalDistinct);
            }

            var share = selectivity > 0.0 ? Math.Min(EngineHistogramJoinWalk.Clamp(overall / selectivity), 1.0) : overall;
            var sampled = JoinCeCalculator.JoinInputHistogram(info, anti.Exposed, edge.LeftCol, true, level);
            if (sampled is not null && share < 1.0)
            {
                sampled = sampled.Munged(share);
            }

            return sampled is null || Truncate(sampled) is not { } truncated
                ? null
                : new AntiColumnEstimate(selectivity, truncated.TotalDistinct);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static Node? PlanState(EngineStatsState state, ColRefSet requested, int flags, CardinalityModelOptions options)
    {
        var included = ColRefSet.From(requested.ToList().Where(c => state.RowCount > TrivialOrUniqueRows
            && state.ColumnStats.ContainsKey(c)
            && !state.Constraints.IsConstant(c)));
        if ((flags & CardUtilSql12.DistinctRequireStatistics) != 0 && included.Count < TwoColumns)
        {
            return null;
        }

        if (included.IsEmpty)
        {
            return new Node(requested, input => CardUtilSql12.CardDistinct(
                DistinctPlanKind.Trivial,
                input.UseContext,
                state.RowCount,
                () => state.RowCount,
                () => 1.0));
        }

        if (Of(state) is { } collection)
        {
            return PlanJoin(collection, included, flags, options) is { } joined
                ? joined with { Covered = joined.Covered.Union(requested.Except(included)) }
                : null;
        }

        return state.IsFilteredLeaf ? PlanLeaf(state, requested, included, flags, options) : null;
    }

    private static Node? PlanLeaf(EngineStatsState state, ColRefSet requested, ColRefSet included, int flags, CardinalityModelOptions options)
    {
        if (included.ToList().Exists(c => state.ColumnStats[c].IsUnique))
        {
            return new Node(requested, input => StateCardForColumns(state, included, input, options));
        }

        var child = JoinCeCalculator.LeafSide(state);
        if (!JoinCeCalculator.HasDistinctFilter(state))
        {
            return CardUtilSql12.PlanCollectionDistinct(child, included, flags) is { } plan
                ? new Node(plan.Covered.Union(requested.Except(included)), input =>
                {
                    var selectivity = input.UseContext ? input.Shares.Selectivity(included.ToList()[0]) : 1.0;
                    return CardUtilSql12.CardDistinct(
                        DistinctPlanKind.Collection,
                        input.UseContext,
                        child.Cardinality,
                        () => child.Cardinality,
                        () => CardUtilSql12.CollectionDistinct(child, plan, selectivity, input.Restrictions, options));
                })
                : null;
        }

        var side = JoinCeCalculator.FilteredSide(state, child, options);
        return CardUtilSql12.PlanFilteredDistinct(side, included, flags) is { } filtered
            ? new Node(filtered.Covered.Union(requested.Except(included)), input => CardUtilSql12.CardDistinct(
                DistinctPlanKind.Collection,
                input.UseContext,
                side.Cardinality,
                () => CardUtilSql12.FilterCardForColumns(side, included, input.UseContext),
                () => CardUtilSql12.FilteredDistinct(side, filtered, included, input.UseContext, options)))
            : null;
    }

    private static (int Edge, int Side)? FindEdge(JoinCollection join, ColRefId column)
    {
        for (var edge = 0; edge < join.Predicates.Count; edge++)
        {
            for (var side = 0; side < 2; side++)
            {
                var end = End(join, edge, side);
                if (Interpolates(join.Side(side), end)
                    && (end == column || JoinShape.EquivalentColumns(join.Side(side), end).Contains(column)))
                {
                    return (edge, side);
                }
            }
        }

        return null;
    }

    private static ColRefId End(JoinCollection join, int edge, int side)
    {
        var predicate = join.Predicates[edge];
        var leftIsOnLeft = join.Left.ColumnStats.ContainsKey(predicate.LeftCol);
        return (side == 0) == leftIsOnLeft ? predicate.LeftCol : predicate.RightCol;
    }

    private static Request Diagnose(JoinCollection join, ColRefSet requested)
    {
        var request = new Request();
        foreach (var column in requested.ToList())
        {
            var found = FindEdge(join, column);
            if (found is { } equality && IsEquivalence(join, equality.Edge))
            {
                request.Edges.Add(equality.Edge);
                for (var side = 0; side < 2; side++)
                {
                    request.EdgeColumns[side] = request.EdgeColumns[side].Add(End(join, equality.Edge, side));
                }
            }
            else if (found is { } other && HasHistogram(join, other.Edge, other.Side))
            {
                request.OneSided[other.Side].Add(other.Edge);
                request.Sides[other.Side] = request.Sides[other.Side].Add(End(join, other.Edge, other.Side));
            }
            else if (join.Left.ColumnStats.ContainsKey(column))
            {
                request.Sides[0] = request.Sides[0].Add(column);
            }
            else if (join.Right.ColumnStats.ContainsKey(column))
            {
                request.Sides[1] = request.Sides[1].Add(column);
            }
            else
            {
                request.Outside = request.Outside.Add(column);
            }
        }

        return request;
    }

    private static bool IsEquivalence(JoinCollection join, int edge) =>
        !join.IsOuter && join.Predicates[edge] is { Operator: ComparisonOperator.Equal, IsNullSafeEqual: false };

    private static bool HasHistogram(JoinCollection join, int edge, int side)
    {
        var end = End(join, edge, side);
        return Interpolates(join.Side(side), end)
            && join.Side(side).ColumnStats.TryGetValue(end, out var info)
            && info.LeadingStats is { HistogramSteps.Count: > 0 }
            && join.Side(1 - side).ColumnStats.ContainsKey(End(join, edge, 1 - side));
    }

    private static Node? PlanSide(
        JoinCollection join,
        Request request,
        int side,
        int flags,
        Plan plan,
        CardinalityModelOptions options)
    {
        var oneSided = request.OneSided[side];
        var first = oneSided.Count > 0
            ? CardUtilSql12.DistinctRequireStatistics | CardUtilSql12.DistinctRequireSingleCover
            : flags;
        if (PlanState(join.Side(side), request.Sides[side], first, options) is { } node)
        {
            return node;
        }

        if (oneSided.Count == 0)
        {
            return null;
        }

        var columns = request.Sides[side].Except(ColRefSet.From(oneSided.Select(edge => End(join, edge, side))));
        var retried = PlanState(join.Side(side), columns, flags, options);
        plan.Dropped[side] = retried is not null;
        return retried;
    }

    private static void AttachOneSided(
        JoinCollection join,
        Request request,
        int flags,
        Plan plan,
        ref ColRefSet covered)
    {
        for (var side = 0; side < 2; side++)
        {
            var whole = plan.Sides[side] is not null && !plan.Dropped[side];
            if (flags != 0 && !whole)
            {
                continue;
            }

            if (flags == 0 && !whole)
            {
                covered = covered.Union(ColRefSet.From(request.OneSided[side].Select(edge => End(join, edge, side))));
            }

            plan.OneSided[side].AddRange(request.OneSided[side]);
        }

        if (flags != 0)
        {
            Array.Clear(plan.Dropped);
        }
    }

    private static Node? PlanJoin(JoinCollection join, ColRefSet requested, int flags, CardinalityModelOptions options)
    {
        var request = Diagnose(join, requested);
        if (requested.IsSubsetOf(request.Outside))
        {
            return new Node(requested, input => input.UseContext ? Math.Min(1.0, join.Rows) : 1.0);
        }

        var sided = Enumerable.Range(0, 2).Where(s => !request.Sides[s].IsEmpty).ToList();
        if (join.IsOuter && sided.Count == 1 && join.Preserves(sided[0]))
        {
            return PlanState(join.Side(sided[0]), requested, flags, options) is { } preserved
                ? Redundant(join, sided[0], preserved, preserved.Covered, options)
                : null;
        }

        if ((flags & CardUtilSql12.DistinctRequireSingleCover) != 0 && sided.Count > 1)
        {
            return null;
        }

        var plan = new Plan();
        var covered = ColRefSet.Empty;
        if (sided.Count == 1)
        {
            PlanOneSided(join, request, sided[0], flags, plan, ref covered, options);
        }
        else
        {
            var planned = new List<int>();
            foreach (var side in sided)
            {
                if (PlanSide(join, request, side, flags, plan, options) is { } node)
                {
                    plan.Sides[side] = node;
                    covered = covered.Union(node.Covered);
                    planned.Add(side);
                }
            }

            if (sided.Count == 2 && planned.Count == 1 && request.Edges.Count > 0)
            {
                plan.Sides[planned[0]] = null;
                Array.Clear(plan.Dropped);
                covered = ColRefSet.Empty;
                PlanOneSided(join, request, planned[0], flags, plan, ref covered, options);
            }
            else if (planned.Count != 1 && request.Edges.Count > 0)
            {
                PlanJoinColumns(join, request, flags, plan, ref covered, options);
            }
        }

        AttachOneSided(join, request, flags, plan, ref covered);
        return covered.IsEmpty ? null : Complete(join, request, requested, flags, plan, covered, options);
    }

    private static void PlanOneSided(
        JoinCollection join,
        Request request,
        int side,
        int flags,
        Plan plan,
        ref ColRefSet covered,
        CardinalityModelOptions options)
    {
        var joinColumnsPlanned = false;
        if (request.Edges.Count > 0)
        {
            var whole = PlanState(
                join.Side(side),
                request.Sides[side].Union(request.EdgeColumns[side]),
                CardUtilSql12.DistinctRequireStatistics | CardUtilSql12.DistinctRequireSingleCover,
                options);
            if (whole is not null || (flags & CardUtilSql12.DistinctRequireSingleCover) != 0)
            {
                if (whole is not null)
                {
                    plan.Sides[side] = whole;
                    covered = covered.Union(whole.Covered);
                }

                return;
            }

            PlanJoinColumns(join, request, flags, plan, ref covered, options);
            joinColumnsPlanned = true;
        }

        if (PlanSide(join, request, side, flags, plan, options) is not { } node)
        {
            return;
        }

        plan.Sides[side] = node;
        covered = covered.Union(node.Covered);
        if (joinColumnsPlanned || plan.Dropped[side])
        {
            var other = join.Side(1 - side);
            plan.Sides[1 - side] = new Node(ColRefSet.Empty, input => input.UseContext ? Math.Min(1.0, other.RowCount) : 1.0);
        }
    }

    private static void PlanJoinColumns(
        JoinCollection join,
        Request request,
        int flags,
        Plan plan,
        ref ColRefSet covered,
        CardinalityModelOptions options)
    {
        if (request.Edges.Count == 1)
        {
            if ((flags & CardUtilSql12.DistinctRequireStatistics) == 0)
            {
                covered = covered.Add(End(join, request.Edges.Min, 0)).Add(End(join, request.Edges.Min, 1));
            }

            return;
        }

        var nodes = new Node?[2];
        for (var side = 0; side < 2; side++)
        {
            nodes[side] = PlanState(join.Side(side), request.EdgeColumns[side], flags, options);
        }

        var planned = Enumerable.Range(0, 2).Where(s => nodes[s] is not null).ToList();
        if (planned.Count == 0)
        {
            return;
        }

        var full = planned.Where(s => request.EdgeColumns[s].IsSubsetOf(nodes[s]!.Covered)).ToList();
        int? replanned = null;
        if (full.Count == 1)
        {
            replanned = 1 - full[0];
        }
        else if (planned.Count == 1)
        {
            replanned = 1 - planned[0];
        }
        else if (full.Count == 0)
        {
            var first = nodes[0]!.Covered.Count;
            var second = nodes[1]!.Covered.Count;
            if (first != second)
            {
                replanned = first > second ? 1 : 0;
            }
            else if (request.Edges.Any(e => nodes[0]!.Covered.Contains(End(join, e, 0)) != nodes[1]!.Covered.Contains(End(join, e, 1))))
            {
                return;
            }
        }

        if (replanned is { } target)
        {
            var good = nodes[1 - target]!;
            var columns = request.EdgeColumns[target];
            if (full.Count == 0)
            {
                columns = ColRefSet.Empty;
                foreach (var column in good.Covered.ToList())
                {
                    if (FindEdge(join, column) is { } found)
                    {
                        columns = columns.Add(End(join, found.Edge, target));
                    }
                }
            }

            nodes[target] = PlanState(join.Side(target), columns, 0, options);
        }

        if (nodes[0] is null || nodes[1] is null)
        {
            return;
        }

        for (var side = 0; side < 2; side++)
        {
            plan.JoinSides[side] = nodes[side];
            covered = covered.Union(nodes[side]!.Covered);
        }
    }

    private static Node? Complete(
        JoinCollection join,
        Request request,
        ColRefSet requested,
        int flags,
        Plan plan,
        ColRefSet covered,
        CardinalityModelOptions options)
    {
        var answered = ColRefSet.Empty;
        foreach (var column in requested.ToList())
        {
            if (covered.Contains(column))
            {
                answered = answered.Add(column);
            }
            else if (FindEdge(join, column) is { } found)
            {
                if (covered.Contains(End(join, found.Edge, found.Side))
                    || request.Edges.Contains(found.Edge) && covered.Contains(End(join, found.Edge, 1 - found.Side)))
                {
                    answered = answered.Add(column);
                }
                else
                {
                    request.Edges.Remove(found.Edge);
                }
            }
        }

        answered = answered.Union(request.Outside);
        if ((flags & CardUtilSql12.DistinctAllowPartialCover) == 0 && !requested.IsSubsetOf(answered))
        {
            return null;
        }

        var edges = request.Edges.ToList();
        var sides = Enumerable.Range(0, 2).Where(s => plan.Sides[s] is not null).ToList();
        if (join.IsOuter && sides.Count == 1 && join.Preserves(sides[0]))
        {
            var side = plan.Sides[sides[0]]!;
            return Redundant(join, sides[0], side, side.Covered.Union(request.Outside), options);
        }

        return join.IsOuter
            ? new Node(answered, input => EvaluateOuter(join, plan, answered, input, options))
            : new Node(answered, input => Evaluate(join, plan, edges, answered, input, options));
    }

    private static Node Redundant(JoinCollection join, int side, Node plan, ColRefSet covered, CardinalityModelOptions options) =>
        new(covered, input =>
        {
            var value = plan.Value(input);
            if (join.Preserves(side))
            {
                value += Math.Min(1.0, join.Unmatched(1 - side));
            }

            return Repair(join, value, covered, input, options);
        });

    private static double EvaluateOuter(JoinCollection join, Plan plan, ColRefSet covered, Input input, CardinalityModelOptions options)
    {
        var sides = Enumerable.Range(0, 2).Where(s => plan.Sides[s] is not null).ToList();
        var value = sides.Count switch
        {
            1 => Evaluate(join, plan, [], covered, input, options) + 1.0,
            2 => OuterTwoSided(join, plan, covered, input, options),
            _ => 1.0,
        };
        return Repair(join, value, covered, input, options);
    }

    private static double OuterTwoSided(JoinCollection join, Plan plan, ColRefSet covered, Input input, CardinalityModelOptions options)
    {
        var ambient = join.InnerRows;
        var values = new List<double>();
        var unmatched = 0.0;
        for (var side = 0; side < 2; side++)
        {
            var state = join.Side(side);
            var columns = ColRefSet.From(covered.ToList().Where(state.ColumnStats.ContainsKey)).Union(JoinColumns(join, side));
            var filtered = StateCardForColumns(state, columns, input, options);
            if (state.RowCount <= 0.0 || filtered <= 0.0)
            {
                ambient = 0.0;
                continue;
            }

            ambient = EngineHistogramJoinWalk.Clamp(ambient * EngineHistogramJoinWalk.Clamp(filtered / state.RowCount));
            if (join.Preserves(side))
            {
                unmatched += PreservedSideDistinct(join, plan, side, filtered, input, values, options);
            }
            else
            {
                NonPreservedSideDistinct(join, plan, side, input, values, options);
            }
        }

        for (var side = 0; side < 2; side++)
        {
            if (join.Preserves(side) && side < values.Count && values[side] > ambient)
            {
                ambient = values[side];
            }
        }

        return unmatched + GroupByAndTopCardinalityEstimator.CombineDistinctCounts(ambient, values, options);
    }

    private static ColRefSet JoinColumns(JoinCollection join, int side) =>
        ColRefSet.From(Enumerable.Range(0, join.Predicates.Count).Select(edge => End(join, edge, side)));

    private static double PreservedSideDistinct(
        JoinCollection join,
        Plan plan,
        int side,
        double filtered,
        Input input,
        List<double> values,
        CardinalityModelOptions options)
    {
        var state = join.Side(side);
        var fraction = EngineHistogramJoinWalk.Clamp(join.Unmatched(side) / state.RowCount);
        var unmatched = EngineHistogramJoinWalk.Clamp(filtered * fraction);
        var matched = EngineHistogramJoinWalk.Clamp(filtered - unmatched);
        var floor = Math.Min(1.0, unmatched);
        var edges = new List<(double Column, double Joined)>();
        var guessed = ColRefSet.Empty;
        foreach (var edge in plan.OneSided[side])
        {
            var column = End(join, edge, side);
            if (ColumnDistinct(state, column, input, options) is { } all
                && JoinHistogramDistinct(join, edge, side, input, [side], options) is { } joined)
            {
                edges.Add((all, Math.Max(Math.Min(1.0, matched), joined)));
            }
            else
            {
                guessed = guessed.Add(column);
            }
        }

        var own = new List<double>();
        if (plan.Sides[side] is { } node)
        {
            own.Add(node.Value(input));
        }

        if (!guessed.IsEmpty)
        {
            own.Add(GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(
                StateCardForColumns(state, guessed, input, options), guessed.Count));
        }

        var combined = GroupByAndTopCardinalityEstimator.CombineDistinctCounts(filtered, own, options);
        if (!plan.Dropped[side] && edges.Count > 0)
        {
            var reduced = 0.0;
            if (matched > 0.0)
            {
                reduced = edges.Aggregate(combined, static (value, edge) =>
                    EngineHistogramJoinWalk.Clamp(value * EngineHistogramJoinWalk.Clamp(edge.Joined / edge.Column)));
                values.Add(reduced);
            }

            return Math.Max(floor, combined - reduced);
        }

        var density = EngineHistogramJoinWalk.Clamp(filtered / combined);
        if (matched > 0.0)
        {
            values.Add(CardUtilSql12.CardDistinctMunged(filtered, combined, density, matched));
        }

        var rest = new List<double> { CardUtilSql12.CardDistinctMunged(filtered, combined, density, unmatched) };
        foreach (var (column, joined) in edges)
        {
            rest.Add(Math.Max(floor, column - joined));
            if (matched > 0.0)
            {
                values.Add(joined);
            }
        }

        return GroupByAndTopCardinalityEstimator.CombineDistinctCounts(unmatched, rest, options);
    }

    private static void NonPreservedSideDistinct(
        JoinCollection join,
        Plan plan,
        int side,
        Input input,
        List<double> values,
        CardinalityModelOptions options)
    {
        var dropped = plan.Dropped[side];
        List<int> used = dropped ? [] : plan.OneSided[side];
        var context = input.UseContext
            ? WithShare(join, side, input, used, options)
            : new Input(false, new EngineDistinctContext(), []);
        if (dropped)
        {
            values.AddRange(DroppedEdgeDistincts(join, plan, [side], input, options));
        }
        else
        {
            context = WithEdgeDistincts(join, Numbered(used, side), input, context, false, options);
        }

        if (plan.Sides[side] is { } node)
        {
            values.Add(node.Value(context));
        }
    }

    private static List<(int Edge, int Number)> Numbered(List<int> edges, int number) =>
        [.. edges.Select(edge => (edge, number))];

    private static double Evaluate(
        JoinCollection join,
        Plan plan,
        List<int> edges,
        ColRefSet covered,
        Input input,
        CardinalityModelOptions options)
    {
        var sides = Enumerable.Range(0, 2).Where(s => plan.Sides[s] is not null).ToList();
        if (sides.Count == 1)
        {
            var side = sides[0];
            List<(int Edge, int Number)> own = [.. Numbered(plan.OneSided[side], side), .. Numbered(edges, BothSides)];
            var restricted = WithEdgeDistincts(join, own, input, input, false, options);
            var value = plan.Sides[side]!.Value(WithShare(join, side, restricted, [.. plan.OneSided[side], .. edges], options));
            return input.UseContext ? Math.Min(value, join.Rows) : value;
        }

        if (sides.Count == 0)
        {
            List<(int Edge, int Number)> all =
                [.. Numbered(plan.OneSided[0], 0), .. Numbered(plan.OneSided[1], 1), .. Numbered(edges, BothSides)];
            return all.Count == 1
                ? SingleJoinColumn(join, all[0], covered, input, options)
                : MultipleJoinColumns(join, plan, edges, covered, input, options);
        }

        var values = DroppedEdgeDistincts(join, plan, sides, input, options);
        foreach (var side in sides)
        {
            List<int> used = plan.Dropped[side] ? [] : plan.OneSided[side];
            var shared = WithShare(join, side, input, used, options);
            var recorded = WithEdgeDistincts(join, Numbered(used, side), input, shared, false, options);
            values.Add(plan.Sides[side]!.Value(recorded));
        }

        if (edges.Count > 0)
        {
            values.Add(edges.Count == 1
                ? SingleJoinColumn(join, (edges[0], BothSides), covered, input, options)
                : MultipleJoinColumns(join, plan, edges, covered, input, options));
        }

        var rows = CardForColumns(join, covered, input, options);
        return GroupByAndTopCardinalityEstimator.CombineDistinctCounts(rows, values, options);
    }

    private static List<double> DroppedEdgeDistincts(
        JoinCollection join,
        Plan plan,
        List<int> sides,
        Input input,
        CardinalityModelOptions options)
    {
        var values = new List<double>();
        var guessed = ColRefSet.Empty;
        foreach (var side in sides)
        {
            if (!plan.Dropped[side])
            {
                continue;
            }

            foreach (var edge in plan.OneSided[side])
            {
                if (EdgeDistinct(join, edge, side, input, options) is { } distinct)
                {
                    values.Add(distinct);
                }
                else
                {
                    guessed = guessed.Add(End(join, edge, side));
                }
            }
        }

        if (!guessed.IsEmpty)
        {
            values.Add(GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(
                CardForColumns(join, guessed, input, options), guessed.Count));
        }

        return values;
    }

    private static Input WithShare(
        JoinCollection join,
        int side,
        Input input,
        List<int> excluded,
        CardinalityModelOptions options,
        EngineDistinctContext? incoming = null)
    {
        if (!input.UseContext)
        {
            return input;
        }

        var remaining = join.Predicates.Where((_, edge) => !excluded.Contains(edge)).ToList();
        if (remaining.Count == 0)
        {
            return input;
        }

        var shares = input.Shares.Copy();
        JoinCeCalculator.CollectSideShares(join.Left, join.Right, EquatableList.From(remaining), side == 0, join.InnerRows, shares, options, incoming);
        return input with { Shares = shares };
    }

    private static Input WithEdgeDistincts(
        JoinCollection join,
        List<(int Edge, int Number)> edges,
        Input read,
        Input written,
        bool readsWritten,
        CardinalityModelOptions options)
    {
        var restrictions = new Dictionary<ColRefId, double>(written.Restrictions);
        foreach (var (edge, number) in edges)
        {
            var source = readsWritten ? read with { Restrictions = restrictions } : read;
            if (KnownDistinct(join, edge, number, source) is not null
                || EdgeDistinct(join, edge, number, source, options) is not { } distinct)
            {
                continue;
            }

            for (var side = 0; side < 2; side++)
            {
                if (number != BothSides && number != side)
                {
                    continue;
                }

                foreach (var column in JoinShape.EquivalentColumns(join.Side(side), End(join, edge, side)))
                {
                    restrictions.TryAdd(column, distinct);
                }
            }
        }

        return written with { Restrictions = restrictions };
    }

    private static double? KnownDistinct(JoinCollection join, int edge, int number, Input input)
    {
        for (var side = 0; side < 2; side++)
        {
            if ((number == BothSides || number == side)
                && input.Restrictions.TryGetValue(End(join, edge, side), out var known))
            {
                return known;
            }
        }

        return null;
    }

    private static double? EdgeDistinct(JoinCollection join, int edge, int number, Input input, CardinalityModelOptions options)
    {
        var side = number == BothSides ? join.ExposedSide : number;
        return KnownDistinct(join, edge, number, input)
            ?? CollectionHistogramDistinct(join, edge, side, input, options)
            ?? ColumnDistinct(join.Side(side), End(join, edge, side), input, options);
    }

    private static double? CollectionHistogramDistinct(JoinCollection join, int edge, int side, Input input, CardinalityModelOptions options)
    {
        List<int> shared = [.. Enumerable.Range(0, BothSides).Where(s => join.Kind == JoinKind.FullOuter || !join.Preserves(s))];
        return JoinHistogramDistinct(join, edge, side, input, shared, options) is { } distinct
            ? CardUtilSql12.CardDistinctFromHistogram(join.Rows, distinct)
            : null;
    }

    private static double? JoinHistogramDistinct(
        JoinCollection join,
        int edge,
        int side,
        Input input,
        List<int> shared,
        CardinalityModelOptions options)
    {
        var predicate = join.Predicates[edge];
        var column = End(join, edge, side);
        var other = End(join, edge, 1 - side);
        if (predicate.Operator == ComparisonOperator.NotEqual
            || !join.Side(side).ColumnStats.TryGetValue(column, out var info)
            || !join.Side(1 - side).ColumnStats.TryGetValue(other, out var otherInfo)
            || JoinCeCalculator.ColumnType(info)?.Category != JoinCeCalculator.ColumnType(otherInfo)?.Category
            || !string.Equals(
                JoinCeCalculator.ColumnType(info)?.Collation?.Name,
                JoinCeCalculator.ColumnType(otherInfo)?.Collation?.Name,
                StringComparison.OrdinalIgnoreCase)
            || EngineHistogramJoinWalk.CmpCode(predicate.Operator) is not { } code)
        {
            return null;
        }

        using var order = HistogramEvaluator.UseStringOrder(JoinCeCalculator.ColumnType(info));
        var dependent = options.AssumeJoinPredicateDependsOnFilters;
        var shares = shared.Aggregate(input, (current, s) => WithShare(join, s, current, [edge], options, input.Shares)).Shares;
        bool Munge(int number) => input.UseContext
            || dependent
            || (join.IsSemi && number != join.ExposedSide)
            || join.Preserves(number);
        var own = JoinCeCalculator.JoinInputHistogram(info, join.Side(side), column, Munge(side), options.IntervalTranslationLevel);
        var opposite = JoinCeCalculator.JoinInputHistogram(otherInfo, join.Side(1 - side), other, Munge(1 - side), options.IntervalTranslationLevel);
        if (input.UseContext)
        {
            own = own?.Munged(shares.Selectivity(column));
            opposite = opposite?.Munged(shares.Selectivity(other));
        }

        var cmp = column == predicate.LeftCol ? code : EngineHistogramJoinWalk.Commute(code);
        if (own is null
            || opposite is null
            || EngineHistogramJoinWalk.JoinOutput(
                own,
                opposite,
                cmp,
                dependent,
                options.HistogramWalker,
                join.IsSemi ? HistogramJoinKind.Semi : HistogramJoinKind.Inner,
                false,
                false) is not { } joined)
        {
            return null;
        }

        return input.UseContext ? joined.TotalDistinct : joined.TotalDistinctUpper;
    }

    private static double? ColumnDistinct(EngineStatsState state, ColRefId column, Input input, CardinalityModelOptions options)
    {
        if (Of(state) is { IsOuter: false } collection)
        {
            return ColumnDistinct(collection.Side(collection.Left.ColumnStats.ContainsKey(column) ? 0 : 1), column, input, options);
        }

        if (!state.ColumnStats.ContainsKey(column))
        {
            return null;
        }

        var selectivity = input.UseContext ? input.Shares.Selectivity(column) : 1.0;
        return JoinCeCalculator.LeafSide(state).SingleColumn(column, selectivity);
    }

    private static double SingleJoinColumn(
        JoinCollection join,
        (int Edge, int Number) single,
        ColRefSet covered,
        Input input,
        CardinalityModelOptions options)
    {
        var value = EdgeDistinct(join, single.Edge, single.Number, input, options)
            ?? GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(
                CardForColumns(
                    join,
                    ColRefSet.From([End(join, single.Edge, single.Number == BothSides ? join.ExposedSide : single.Number)]),
                    input,
                    options),
                1);
        return Repair(join, value, covered, input, options);
    }

    private static double MultipleJoinColumns(
        JoinCollection join,
        Plan plan,
        List<int> edges,
        ColRefSet covered,
        Input input,
        CardinalityModelOptions options)
    {
        if (plan.JoinSides[0] is not { } left || plan.JoinSides[1] is not { } right)
        {
            throw new UnmodeledEstimateException("A distinct count over several join columns without a plan for each side is not modelled.");
        }

        Node[] nodes = [left, right];
        var empty = new Input(false, new EngineDistinctContext(), []);
        var restricted = WithEdgeDistincts(join, Numbered(edges, BothSides), empty, empty, true, options);
        var distincts = nodes.Select(n => n.Value(restricted)).ToList();
        var value = distincts.Min();
        if (input.UseContext && value > 0.0)
        {
            var adjusted = WithShare(join, 1, WithShare(join, 0, input, edges, options), edges, options, input.Shares);
            var contextual = WithEdgeDistincts(join, Numbered(edges, BothSides), input, adjusted, false, options);
            for (var side = 0; side < 2; side++)
            {
                value = EngineHistogramJoinWalk.Clamp(value * EngineHistogramJoinWalk.Clamp(nodes[side].Value(contextual) / distincts[side]));
            }
        }

        return Repair(join, value, covered, input, options);
    }

    private static double Repair(JoinCollection join, double value, ColRefSet covered, Input input, CardinalityModelOptions options)
    {
        if (value <= 0.0)
        {
            value = Math.Min(CardForColumns(join, covered, input, options), 1.0);
        }

        return input.UseContext ? Math.Min(value, join.Rows) : value;
    }

    private static double OuterCardForColumns(JoinCollection join, ColRefSet columns, Input input, CardinalityModelOptions options)
    {
        var perSide = new[] { ColRefSet.Empty, ColRefSet.Empty };
        var edgeAsked = false;
        foreach (var column in columns.ToList())
        {
            if (FindEdge(join, column) is { } found)
            {
                perSide[found.Side] = perSide[found.Side].Add(column);
                edgeAsked = true;
            }
            else if (join.Left.ColumnStats.ContainsKey(column))
            {
                perSide[0] = perSide[0].Add(column);
            }
            else if (join.Right.ColumnStats.ContainsKey(column))
            {
                perSide[1] = perSide[1].Add(column);
            }
        }

        var sided = Enumerable.Range(0, BothSides).Where(s => !perSide[s].IsEmpty).ToList();
        var value = 1.0;
        var twoSided = sided.Count == BothSides || (edgeAsked && !input.ForDistinct);
        if (!twoSided && sided.Count == 1)
        {
            var side = sided[0];
            var context = join.Preserves(side) ? input : WithShare(join, side, input, [], options);
            value = StateCardForColumns(join.Side(side), perSide[side], context, options);
            if (input.ForDistinct && value <= 0.0 && join.Preserves(1 - side))
            {
                value = Math.Min(1.0, join.Rows);
            }
        }
        else if (twoSided)
        {
            var matched = join.InnerRows;
            var unmatched = 0.0;
            for (var side = 0; side < 2; side++)
            {
                var rows = join.Side(side).RowCount;
                var filtered = StateCardForColumns(join.Side(side), perSide[side].Union(JoinColumns(join, side)), input, options);
                if (rows > 0.0)
                {
                    matched = EngineHistogramJoinWalk.Clamp(matched * EngineHistogramJoinWalk.Clamp(filtered / rows));
                    unmatched = EngineHistogramJoinWalk.Clamp(unmatched + EngineHistogramJoinWalk.Clamp(filtered * join.Unmatched(side) / rows));
                }
            }

            value = EngineHistogramJoinWalk.Clamp(matched + unmatched);
        }

        if (input.UseContext)
        {
            value = Math.Min(value, join.Rows);
        }

        return CardinalityConstants.ApplyRowFloor(value, options.DisableOneRowFloor);
    }

    private static double CardForColumns(JoinCollection join, ColRefSet columns, Input input, CardinalityModelOptions options)
    {
        if (join.IsOuter)
        {
            return OuterCardForColumns(join, columns, input, options);
        }

        var perSide = new[] { ColRefSet.Empty, ColRefSet.Empty };
        var used = new bool[2];
        var equivalence = false;
        foreach (var column in columns.ToList())
        {
            if (FindEdge(join, column) is { } found && IsEquivalence(join, found.Edge))
            {
                equivalence = true;
                for (var side = 0; side < 2; side++)
                {
                    perSide[side] = perSide[side].Add(End(join, found.Edge, side));
                }

                continue;
            }

            for (var side = 0; side < 2; side++)
            {
                if (join.Side(side).ColumnStats.ContainsKey(column))
                {
                    perSide[side] = perSide[side].Add(column);
                    used[side] = true;
                }
            }
        }

        double value;
        if ((used[0] && used[1]) || (equivalence && !input.ForDistinct))
        {
            value = join.Rows;
            if (value == 0.0)
            {
                return 0.0;
            }

            for (var edge = 0; edge < join.Predicates.Count; edge++)
            {
                for (var side = 0; side < 2; side++)
                {
                    perSide[side] = perSide[side].Add(End(join, edge, side));
                }
            }

            for (var side = 0; side < 2; side++)
            {
                var rows = join.Side(side).RowCount;
                if (rows == 0.0)
                {
                    return 0.0;
                }

                var ratio = EngineHistogramJoinWalk.Clamp(StateCardForColumns(join.Side(side), perSide[side], input, options) / rows);
                value = EngineHistogramJoinWalk.Clamp(value * ratio);
            }
        }
        else if (used[0] || used[1])
        {
            var side = used[1] ? 1 : 0;
            value = StateCardForColumns(join.Side(side), perSide[side], WithShare(join, side, input, [], options), options);
        }
        else if (equivalence)
        {
            var both = WithShare(join, 1, WithShare(join, 0, input, [], options), [], options, input.Shares);
            value = Math.Min(
                StateCardForColumns(join.Left, perSide[0], both, options),
                StateCardForColumns(join.Right, perSide[1], both, options));
        }
        else
        {
            value = 1.0;
        }

        if (input.UseContext)
        {
            value = Math.Min(value, join.Rows);
        }

        return CardinalityConstants.ApplyRowFloor(value, options.DisableOneRowFloor);
    }

    internal static double? SimpleJoinCardForColumns(EngineStatsState state, ColRefSet columns, CardinalityModelOptions options, bool useContext = false)
    {
        if (Of(state) is not { } collection)
        {
            return null;
        }

        try
        {
            return CardForColumns(collection, columns, new Input(useContext, new EngineDistinctContext(), []) { ForDistinct = false }, options);
        }
        catch (UnmodeledEstimateException)
        {
            return null;
        }
    }

    private static double StateCardForColumns(EngineStatsState state, ColRefSet columns, Input input, CardinalityModelOptions options)
    {
        if (Of(state) is { } collection)
        {
            return CardForColumns(collection, columns, input, options);
        }

        if (!input.UseContext)
        {
            return JoinCeCalculator.LeafCardForColumns(state, columns, false, options);
        }

        var card = state.RowCount;
        if (!columns.ToList().Exists(state.ColumnStats.ContainsKey))
        {
            return Math.Min(card, 1.0);
        }

        var value = EngineHistogramJoinWalk.Clamp(card * input.Shares.IntersectingSelectivity(state.ColumnStats.Keys));
        if (card > 0.0)
        {
            value = CardinalityConstants.ApplyRowFloor(value, options.DisableOneRowFloor);
        }

        return Math.Min(value, card);
    }
}
