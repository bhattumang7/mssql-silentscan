using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Costing;

public sealed record LoopJoinCachedInfo(
    double OutputRows,
    double OuterRows,
    double InnerRows,
    double OuterGoal,
    double InnerGoal,
    double Pairs,
    double InnerRowsUsed,
    double RewindsBeforeFirstRow,
    double RebindsBeforeFirstRow,
    double TotalRewinds,
    double TotalRebinds);

public sealed record LoopJoinCostResult(
    OperatorCost Cost,
    LoopJoinCachedInfo Info);

public static class LoopJoinCostModel
{
    private const double ResidualUnitCost = 0.1 / 1_000_000.0;

    public static double ResidualPredicateUnits(int comparisonConjuncts) =>
        comparisonConjuncts <= 0 ? 0.0 : (3.0 * comparisonConjuncts) + (comparisonConjuncts > 1 ? 1.0 : 0.0);

    public static bool IsSupported(JoinKind kind) =>
        kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi;

    public static LoopJoinCachedInfo? CalcCachedInfo(
        OptCostLines outer,
        OptCostLines inner,
        JoinKind kind,
        double outputRows,
        bool hasPredicate)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(inner);
        if (!IsSupported(kind))
        {
            return null;
        }

        var outerRows = outer.Card < 1.0 ? 1.0 : outer.Card;
        var innerRows = inner.Card;
        var semi = kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
        var outRows = outputRows;
        if (semi && outerRows <= outRows)
        {
            outRows = outerRows;
        }

        if (outRows == 0.0 || (semi && outRows <= 1.0))
        {
            return null;
        }

        var ratio = outRows / outerRows;
        double outerGoal;
        if (ratio < 1.0)
        {
            outerGoal = 1.0 / ratio;
        }
        else
        {
            outerGoal = 1.0 < outerRows ? 1.0 : outerRows;
        }

        double innerGoal;
        if (1.0 < outerGoal)
        {
            innerGoal = innerRows;
        }
        else
        {
            innerGoal = innerRows / ratio;
        }

        if (innerGoal < 1.0)
        {
            innerGoal = 1.0;
        }

        if (innerRows < innerGoal)
        {
            innerGoal = innerRows;
        }

        var pairs = innerRows * outerRows;
        var innerRowsUsed = innerRows;

        if (semi)
        {
            var matchFraction = kind == JoinKind.LeftSemi ? ratio : Math.Clamp(1.0 - ratio, 0.0, 1.0);
            var nonMatching = (1.0 - matchFraction) * outerRows;
            pairs = innerRows * nonMatching;
            var matchedHalf = kind == JoinKind.LeftSemi
                ? Math.Max(innerRows, 2.0) / 2.0
                : Math.Ceiling(innerRows / 2.0);
            pairs += (matchFraction * outerRows) * matchedHalf;

            if (!hasPredicate)
            {
                var used = 1.0;
                if (kind == JoinKind.LeftSemi)
                {
                    if (outRows < outerRows)
                    {
                        var n = innerRows * (1.0 - (outRows / outerRows));
                        if (1.0 < n)
                        {
                            used = n;
                        }
                    }
                }
                else if (outRows < outerRows)
                {
                    var n = innerRows * (outRows / outerRows);
                    if (1.0 < n)
                    {
                        used = n;
                    }
                    else
                    {
                        used = 1.0;
                    }
                }
                else
                {
                    used = 0.0;
                }

                innerGoal = innerRows <= 1.0 ? innerRows : 1.0;
                if (innerRows <= used)
                {
                    used = 0.0;
                }

                innerRowsUsed = used;
            }
        }
        else if (kind == JoinKind.LeftOuter)
        {
            outerGoal = 1.0 < outerRows ? 1.0 : outerRows;
        }

        var effectiveOuterGoal = Math.Min(Math.Min(outerGoal, outerRows), pairs);
        var effectiveInnerGoal = Math.Min(Math.Min(innerRowsUsed, Math.Min(innerGoal, innerRows)), pairs);

        var beforeFirstRewinds = Math.Max(0.0, effectiveOuterGoal - 1.0);
        var totalRewinds = Math.Max(0.0, outerRows - 1.0);

        return new LoopJoinCachedInfo(
            outRows,
            outerRows,
            innerRows,
            effectiveOuterGoal,
            effectiveInnerGoal,
            pairs,
            innerRowsUsed,
            beforeFirstRewinds,
            0.0,
            totalRewinds,
            0.0);
    }

    public static LoopJoinCostResult? Combine(
        OptCostLines outer,
        OptCostLines inner,
        JoinKind kind,
        double outputRows,
        int comparisonConjuncts,
        double outerMemoryGrantKb = 0.0,
        double innerMemoryGrantKb = 0.0,
        double outerSpillIo = 0.0,
        double innerSpillIo = 0.0,
        double outerSubtreeIo = 0.0,
        double innerSubtreeIo = 0.0)
    {
        var info = CalcCachedInfo(outer, inner, kind, outputRows, comparisonConjuncts > 0);
        if (info is null)
        {
            return null;
        }

        var residual = ResidualPredicateUnits(comparisonConjuncts) * ResidualUnitCost;
        var outerGoalRows = OptCostLines.RowsAtGoal(outer.Card, info.OuterGoal);
        var innerGoalRows = OptCostLines.RowsAtGoal(inner.Card, info.InnerGoal);
        var innerUsedRows = OptCostLines.RowsAtGoal(inner.Card, info.InnerRowsUsed);
        var outerAll = outer.Card < 1.0 ? 1.0 : outer.Card;

        var localFirst = CostConstants.NestedLoopsCpuPerOuterRow * info.OuterGoal;
        var localLast = CostConstants.NestedLoopsCpuPerOuterRow * info.Pairs;

        double residualFirst;
        if (info.Pairs == info.OuterRows * info.InnerRows)
        {
            residualFirst = residual * info.InnerGoal * info.OuterGoal;
        }
        else
        {
            residualFirst = residual * info.Pairs / (info.OuterRows * info.InnerRows);
        }

        var residualLast = residual * info.Pairs;

        var innerRewindBefore = inner.Rewind(innerUsedRows) * info.RewindsBeforeFirstRow;
        var innerRebindBefore = inner.Rebind(innerUsedRows) * info.RebindsBeforeFirstRow;
        var innerRewindTotal = inner.Rewind(innerUsedRows) * info.TotalRewinds;
        var innerRebindTotal = inner.Rebind(innerUsedRows) * info.TotalRebinds;

        var initialFirst = localFirst + residualFirst + outer.Initial(outerGoalRows) + inner.Initial(innerGoalRows) + innerRewindBefore + innerRebindBefore;
        var initialLast = localLast + residualLast + outer.Initial(outerAll) + inner.Initial(innerUsedRows) + innerRewindTotal + innerRebindTotal;

        var rewindFirst = localFirst + residualFirst + outer.Rewind(outerGoalRows) + inner.Rewind(innerGoalRows) + innerRewindBefore + innerRebindBefore;
        var rewindLast = localLast + residualLast + outer.Rewind(outerAll) + inner.Rewind(innerUsedRows) + innerRewindTotal + innerRebindTotal;

        var rebindFirst = rewindFirst;
        var rebindLast = rewindLast;

        var lines = OptCostLines.FromTotals(
            initialFirst,
            initialLast,
            rewindFirst,
            rewindLast,
            rebindFirst,
            rebindLast,
            info.OutputRows,
            CpuIo.Zero);

        var cost = new OperatorCost(
            0.0,
            localLast,
            lines.InitialAtGoal(0.0),
            outerMemoryGrantKb + innerMemoryGrantKb,
            outerSpillIo + innerSpillIo,
            0.0,
            outerSubtreeIo + innerSubtreeIo,
            lines);
        return new LoopJoinCostResult(cost, info);
    }
}
