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
    double TotalRebinds)
{
    public double OuterRowGoal { get; init; }

    public double InnerRowGoal { get; init; }

    public double RewindsAtGoal { get; init; }

    public double RebindsAtGoal { get; init; }
}

public sealed record LoopJoinCostResult(
    OperatorCost Cost,
    LoopJoinCachedInfo Info);

public static class LoopJoinCostModel
{
    public const double ConstantPredicateUnits = 1.0;

    private const double ResidualUnitCost = 0.1 / 1_000_000.0;

    public static double ResidualPredicateUnits(int comparisonConjuncts) =>
        comparisonConjuncts <= 0 ? 0.0 : (3.0 * comparisonConjuncts) + (comparisonConjuncts > 1 ? 1.0 : 0.0);

    public static bool IsSupported(JoinKind kind) =>
        kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi;

    public static LoopJoinCachedInfo? CalcCachedInfo(
        OptCostLines outer,
        OptCostLines inner,
        JoinKind kind,
        double outputRows,
        bool hasPredicate,
        CorrelatedRewindsAndRebinds? correlated = null,
        double rowGoal = 0.0)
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

        if (outRows == 0.0)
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
        var beforeFirstRebinds = 0.0;
        var totalRebinds = 0.0;
        if (correlated is { } executions)
        {
            (beforeFirstRewinds, beforeFirstRebinds) = CorrelatedExecutionModel.TotalRewindsAndRebinds(
                true, 0.0, 0.0, executions.RewindsPerOutputRow, executions.RebindsPerOutputRow);
            (totalRewinds, totalRebinds) = CorrelatedExecutionModel.TotalRewindsAndRebinds(
                true, 0.0, 0.0, executions.Rewinds, executions.Rebinds);
        }

        var goal = rowGoal == 0.0 || outRows < rowGoal ? outRows : rowGoal;
        double outerRowGoal;
        double innerRowGoal;
        if (kind == JoinKind.LeftOuter)
        {
            outerRowGoal = 1.0;
            innerRowGoal = 1.0;
        }
        else
        {
            var perOuter = CorrelatedExecutionModel.Handle(outRows / outerRows);
            if (perOuter < goal)
            {
                outerRowGoal = CorrelatedExecutionModel.Handle(goal / perOuter);
                innerRowGoal = innerRows;
            }
            else
            {
                outerRowGoal = 1.0;
                innerRowGoal = CorrelatedExecutionModel.Handle(CorrelatedExecutionModel.Handle(goal / perOuter) * innerRows);
                if (0.0 < innerRowGoal && innerRowGoal < 1.0)
                {
                    innerRowGoal = 1.0;
                }
            }

            if (kind == JoinKind.LeftSemi)
            {
                innerRowGoal = innerRowsUsed;
            }
        }

        var rowsPerRewind = Math.Min(outerGoal, pairs);
        var rewindsAtGoal = totalRewinds;
        var rebindsAtGoal = totalRebinds;
        if (kind != JoinKind.LeftOuter && outerRowGoal < outerRows)
        {
            rewindsAtGoal = ScaleToGoal(Math.Min(beforeFirstRewinds, totalRewinds), totalRewinds, outerRowGoal, rowsPerRewind, outerRows);
            rebindsAtGoal = ScaleToGoal(Math.Min(beforeFirstRebinds, totalRebinds), totalRebinds, outerRowGoal, rowsPerRewind, outerRows);
        }

        rewindsAtGoal = Math.Min(rewindsAtGoal, totalRewinds);
        rebindsAtGoal = Math.Min(rebindsAtGoal, totalRebinds);

        return new LoopJoinCachedInfo(
            outRows,
            outerRows,
            innerRows,
            effectiveOuterGoal,
            effectiveInnerGoal,
            pairs,
            innerRowsUsed,
            beforeFirstRewinds,
            beforeFirstRebinds,
            totalRewinds,
            totalRebinds)
        {
            OuterRowGoal = outerRows <= outerRowGoal || rowGoal == 0.0 ? 0.0 : outerRowGoal,
            InnerRowGoal = kind == JoinKind.LeftOuter || innerRows <= innerRowGoal ? 0.0 : innerRowGoal,
            RewindsAtGoal = rewindsAtGoal,
            RebindsAtGoal = rebindsAtGoal,
        };
    }

    private static double ScaleToGoal(double minimum, double total, double outerRowGoal, double rowsPerRewind, double outerRows)
    {
        var rounded = CorrelatedExecutionModel.Handle(Math.Ceiling(minimum));
        double ratio;
        double basis;
        if (1.0 < rounded || outerRowGoal <= 1.0)
        {
            ratio = CorrelatedExecutionModel.Handle(outerRowGoal / rowsPerRewind);
            basis = minimum;
        }
        else
        {
            ratio = CorrelatedExecutionModel.Handle(outerRowGoal / outerRows);
            basis = total;
        }

        return CorrelatedExecutionModel.Handle(CorrelatedExecutionModel.Handle(Math.Ceiling(basis)) * ratio);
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
        double innerSubtreeIo = 0.0,
        CorrelatedRewindsAndRebinds? correlated = null,
        double rowGoal = 0.0,
        double? residualUnits = null)
    {
        var info = CalcCachedInfo(outer, inner, kind, outputRows, comparisonConjuncts > 0 || residualUnits is not null, correlated, rowGoal);
        if (info is null)
        {
            return null;
        }

        var residual = (residualUnits ?? ResidualPredicateUnits(comparisonConjuncts)) * ResidualUnitCost;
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
            lines.InitialAtGoal(rowGoal),
            outerMemoryGrantKb + innerMemoryGrantKb,
            outerSpillIo + innerSpillIo,
            0.0,
            outerSubtreeIo + innerSubtreeIo,
            lines);
        return new LoopJoinCostResult(cost, info);
    }
}
