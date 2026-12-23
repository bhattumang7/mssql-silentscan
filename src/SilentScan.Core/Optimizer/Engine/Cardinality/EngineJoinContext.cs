using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal sealed record ContextEdge(
    ColRefId FirstColumn,
    ColRefId SecondColumn,
    IReadOnlySet<ColRefId> FirstReached,
    IReadOnlySet<ColRefId> SecondReached,
    bool IsEquality)
{
    public ColRefId Column(int side) => side == 0 ? FirstColumn : SecondColumn;

    public IReadOnlySet<ColRefId> Reached(int side) => side == 0 ? FirstReached : SecondReached;
}

internal sealed record ContextCalculators(
    Func<int, int, EngineDistinctContext, double?> Equality,
    Func<IReadOnlyList<int>, int, EngineDistinctContext, double?> Multiple,
    Func<int, int, bool, EngineDistinctContext, double?> NonEquality);

internal readonly record struct SemiSelectivityInput(
    double? HistogramSelectivity,
    bool IsEquality,
    double SideRows,
    double OtherRows,
    double OtherContextSelectivity,
    double? SideHistogramDistinct,
    bool FixesEnabled,
    bool HasPatchCollection,
    double JoinRows);

internal sealed class EngineJoinContext(
    IReadOnlyList<IReadOnlyList<IReadOnlySet<ColRefId>>> sideLeaves,
    IReadOnlyList<ContextEdge> edges,
    ContextCalculators calculators)
{
    private const int RecursionLimit = 4096;

    private static readonly bool[] MungedSides = [true, true];

    private int calls;

    public bool Touched { get; private set; }

    public static double ProbSemiSelectivity(in SemiSelectivityInput input)
    {
        var selectivity = input.HistogramSelectivity ?? -1.0;
        if (selectivity < 0.0)
        {
            selectivity = 1.0;
            if (input.IsEquality)
            {
                var reducedRows = EngineHistogramJoinWalk.Clamp(input.OtherRows * input.OtherContextSelectivity);
                if (input.SideRows > reducedRows)
                {
                    selectivity = EngineHistogramJoinWalk.Clamp(reducedRows / input.SideRows);
                    if (input.FixesEnabled && input.SideHistogramDistinct is { } distinct && distinct >= 1.0)
                    {
                        selectivity = Math.Max(selectivity, EngineHistogramJoinWalk.Clamp(Math.Min(reducedRows, 1.0) / distinct));
                    }
                }
            }
        }

        return input.FixesEnabled && input.HasPatchCollection && selectivity <= 0.0 && input.JoinRows > 0.0
            ? PatchSemiSelectivity(input.SideRows)
            : selectivity;
    }

    public static double PatchSemiSelectivity(double sideRows) => sideRows > 0.0 ? Math.Min(1.0 / sideRows, 1.0) : 1.0;

    public static double MultipleEdgesSelectivity(double sideDistinct, double otherDistinct, double otherDistinctInContext)
    {
        var larger = Math.Max(sideDistinct, otherDistinct);
        return larger > 0.0 ? EngineHistogramJoinWalk.Clamp(otherDistinctInContext / larger) : 0.0;
    }

    public static THistogram? HistogramForSideMunged<THistogram>(
        IReadOnlyList<FunctionJoinSide<THistogram>> sides,
        uint estimationFlags,
        int side,
        Func<THistogram, THistogram, THistogram?, THistogram?> join)
        where THistogram : class
    {
        if (!sides[side].SupportsJoinEstimation)
        {
            return null;
        }

        var histograms = new THistogram?[2];
        return CardUtilSql12.TryGetHistogramsForFunctionComparisonJoin(sides, MungedSides, estimationFlags, side, false, histograms, out var functionHistogram)
            && histograms[0] is { } first
            && histograms[1] is { } second
                ? join(first, second, functionHistogram)
                : null;
    }

    public bool TryAdjust(EngineDistinctContext output, EngineDistinctContext? incoming = null) =>
        TryAdjust(Enumerable.Range(0, edges.Count).ToList(), incoming ?? output.Copy(), 0, true, output);

    private bool TryAdjust(IReadOnlyList<int> edgeSet, EngineDistinctContext input, int side, bool isTop, EngineDistinctContext output)
    {
        if (++calls > RecursionLimit)
        {
            return false;
        }

        foreach (var leaf in sideLeaves[side])
        {
            var equalities = new List<int>();
            var others = new List<int>();
            var rest = new List<int>();
            foreach (var index in edgeSet)
            {
                var edge = edges[index];
                if (!leaf.Overlaps(edge.Reached(side)))
                {
                    rest.Add(index);
                }
                else if (edge.IsEquality)
                {
                    equalities.Add(index);
                }
                else
                {
                    others.Add(index);
                }
            }

            if (equalities.Count == 0 && others.Count == 0)
            {
                continue;
            }

            Touched |= isTop;
            var hasEquality = equalities.Count > 0;
            if (hasEquality)
            {
                rest.AddRange(others);
                others.Clear();
            }

            var context = input;
            if (rest.Count > 0 && (hasEquality || isTop))
            {
                context = input.Copy();
                if (!TryAdjust(rest, input, 1 - side, false, context))
                {
                    return false;
                }
            }

            if (LeafSelectivity(equalities.DistinctBy(i => edges[i].Column(1 - side)).ToList(), others, side, isTop, context) is not { } selectivity)
            {
                return false;
            }

            if (selectivity < 1.0)
            {
                output.AddSelectivity(leaf, selectivity);
            }
        }

        return true;
    }

    private double? LeafSelectivity(List<int> equalities, List<int> others, int side, bool isTop, EngineDistinctContext context)
    {
        if (equalities.Count == 1)
        {
            return calculators.Equality(equalities[0], side, context);
        }

        if (equalities.Count > 1)
        {
            return calculators.Multiple(equalities, side, context);
        }

        var product = 1.0;
        foreach (var index in others)
        {
            if (calculators.NonEquality(index, side, isTop, context) is not { } selectivity)
            {
                return null;
            }

            product = EngineHistogramJoinWalk.Clamp(product * selectivity);
        }

        return product;
    }
}
