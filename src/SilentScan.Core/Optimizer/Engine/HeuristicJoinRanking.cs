using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

internal sealed record NAryJoinSide(
    RelOp Op,
    ColRefSet Columns,
    EngineStatsState Stats,
    double Rows,
    int TableCount,
    double SelectChildRows,
    bool IsSelect);

internal static class HeuristicJoinRanking
{
    private const double CardOne = 1.0;
    private const double SelectFactor = 10.0;
    private const double CrossJoinPenalty = 120.0;
    private const double MultiTablePenalty = 20.0;
    private const double DefaultPenalty = 80.0;

    public static int[] Order(
        IReadOnlyList<NAryJoinSide> inputs,
        NAryJoinPredicatePool pool,
        ColRefTable colRefs,
        CardinalityModelOptions ceOptions)
    {
        var arrangement = Enumerable.Range(0, inputs.Count).ToArray();
        var (bestFirst, bestSecond) = PickFirstPair(inputs, pool, colRefs, ceOptions);
        if (bestFirst != 0)
        {
            (arrangement[0], arrangement[bestFirst]) = (arrangement[bestFirst], arrangement[0]);
        }

        if (bestSecond != 1)
        {
            (arrangement[1], arrangement[bestSecond]) = (arrangement[bestSecond], arrangement[1]);
        }

        var state = pool.NewPlacementState();
        var current = Join(inputs[arrangement[0]], inputs[arrangement[1]], pool, state, colRefs, ceOptions, false);
        for (var step = 2; step < inputs.Count; step++)
        {
            var best = -1;
            var bestRank = 0.0;
            NAryJoinSide? bestSide = null;
            NAryPlacementState? bestState = null;
            for (var candidate = step; candidate < inputs.Count; candidate++)
            {
                var trialState = state.Clone();
                var (side, rank) = JoinAndRank(current, inputs[arrangement[candidate]], pool, trialState, colRefs, ceOptions, false);
                if (best >= 0 && !(bestRank > rank))
                {
                    continue;
                }

                best = candidate;
                bestRank = rank;
                bestSide = side;
                bestState = trialState;
            }

            if (best != step)
            {
                (arrangement[step], arrangement[best]) = (arrangement[best], arrangement[step]);
            }

            current = bestSide!;
            state = bestState!;
        }

        return arrangement;
    }

    private static (int First, int Second) PickFirstPair(
        IReadOnlyList<NAryJoinSide> inputs,
        NAryJoinPredicatePool pool,
        ColRefTable colRefs,
        CardinalityModelOptions ceOptions)
    {
        var bestFirst = -1;
        var bestSecond = -1;
        var bestRank = 0.0;
        for (var first = 0; first < inputs.Count - 1; first++)
        {
            for (var second = first + 1; second < inputs.Count; second++)
            {
                var (_, rank) = JoinAndRank(inputs[first], inputs[second], pool, pool.NewPlacementState(), colRefs, ceOptions, true);
                if (bestFirst >= 0 && !(bestRank > rank))
                {
                    continue;
                }

                bestFirst = first;
                bestSecond = second;
                bestRank = rank;
            }
        }

        return (bestFirst, bestSecond);
    }

    private static NAryJoinSide Join(
        NAryJoinSide left,
        NAryJoinSide right,
        NAryJoinPredicatePool pool,
        NAryPlacementState state,
        ColRefTable colRefs,
        CardinalityModelOptions ceOptions,
        bool full) =>
        JoinAndRank(left, right, pool, state, colRefs, ceOptions, full).Side;

    private static (NAryJoinSide Side, double Rank) JoinAndRank(
        NAryJoinSide left,
        NAryJoinSide right,
        NAryJoinPredicatePool pool,
        NAryPlacementState state,
        ColRefTable colRefs,
        CardinalityModelOptions ceOptions,
        bool full)
    {
        var (predicates, residual) = pool.Place(left.Columns, right.Columns, state);
        var join = new RelJoin(left.Op, right.Op, JoinKind.Inner, predicates, residual);
        var (rows, stats) = JoinCeCalculator.EstimateJoin(left.Stats, right.Stats, join, colRefs, ceOptions);
        var side = new NAryJoinSide(
            join,
            left.Columns.Union(right.Columns),
            stats,
            rows,
            left.TableCount + right.TableCount,
            0.0,
            false);
        var crossJoin = predicates.Count == 0 && residual is null;
        return (side, Rank(left, right, rows, crossJoin, full));
    }

    private static double Rank(NAryJoinSide left, NAryJoinSide right, double joinRows, bool crossJoin, bool full)
    {
        var filterFactor = SelectFactor;
        if (left.Rows >= CardOne && left.IsSelect)
        {
            var scaled = Clamp(Clamp(left.Rows * SelectFactor) / left.SelectChildRows);
            filterFactor = SelectFactor <= scaled ? SelectFactor : scaled;
        }

        if (right.Rows >= CardOne && right.IsSelect)
        {
            var scaled = Clamp(Clamp(right.Rows * SelectFactor) / right.SelectChildRows);
            if (filterFactor > scaled)
            {
                filterFactor = scaled;
            }
        }

        var penalty = Penalty(left, right, crossJoin, full);
        var product = Clamp(right.Rows * left.Rows);
        var ratio = joinRows > product ? product : joinRows;
        if (product > 0.0)
        {
            if (penalty != CrossJoinPenalty)
            {
                ratio = Clamp(ratio / product);
            }
        }
        else
        {
            ratio = 0.0;
        }

        return Clamp(ratio + Clamp(filterFactor + penalty));
    }

    private static double Penalty(NAryJoinSide left, NAryJoinSide right, bool crossJoin, bool full)
    {
        if (crossJoin)
        {
            return CrossJoinPenalty;
        }

        return full && (left.TableCount > 1 || right.TableCount > 1) ? MultiTablePenalty : DefaultPenalty;
    }

    private static double Clamp(double value)
    {
        if (double.IsNaN(value))
        {
            return 0.0;
        }

        if (value > double.MaxValue)
        {
            return double.MaxValue;
        }

        return value < -double.MaxValue ? -double.MaxValue : value;
    }
}
