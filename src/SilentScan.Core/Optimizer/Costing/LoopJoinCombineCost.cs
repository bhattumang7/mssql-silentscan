namespace SilentScan.Core.Optimizer.Costing;

public sealed record LoopJoinCombineInput(
    OptCostLines Outer,
    OptCostLines Inner,
    LoopJoinCachedInfo Info)
{
    public double? PredicateUnits { get; init; }

    public bool PredicateSupportedByExtendedIndex { get; init; }

    public bool OuterHasUnboundParameters { get; init; }

    public bool InnerHasUnboundParameters { get; init; }

    public double CpuWeight { get; init; } = 1.0;

    public int Dop { get; init; } = 1;

    public bool LoopJoinPenalized { get; init; }

    public OptCostLines? LocalLines { get; init; }

    public ExchangeLocalCost? Exchange { get; init; }
}

public static class LoopJoinCombineCost
{
    private const double ExtendedIndexPredicateUnits = 10000.0;

    private const double PenaltyCost = 1_000_000.0;

    private readonly record struct LocalTotals(
        double InitialFirst,
        double InitialLast,
        double RewindFirst,
        double RewindLast,
        double RebindFirst,
        double RebindLast,
        CpuIo InitialLastRow);

    public static OptCostLines BuildLocalLines(LoopJoinCachedInfo info, int dop, double cpuWeight)
    {
        ArgumentNullException.ThrowIfNull(info);
        var local = Fresh(info, dop, cpuWeight);
        return OptCostLines.FromTotals(
            local.InitialFirst,
            local.InitialLast,
            local.RewindFirst,
            local.RewindLast,
            local.RebindFirst,
            local.RebindLast,
            info.OutputRows,
            local.InitialLastRow);
    }

    public static OptCostLines Combine(LoopJoinCombineInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var info = input.Info;
        var outer = input.Outer;
        var inner = input.Inner;
        var local = input.LocalLines is { } precomputed
            ? FromPrecomputed(precomputed)
            : Fresh(info, input.Dop, input.CpuWeight);
        var (residualFirst, residualLast) = Residual(input);

        var initialFirst = Add(local.InitialFirst, residualFirst);
        var initialLast = local.InitialLast;
        if (input.LoopJoinPenalized)
        {
            initialFirst = Add(initialFirst, PenaltyCost);
            initialLast = Add(initialLast, PenaltyCost);
        }

        var used = info.InnerRowsUsed;
        var innerRewind = inner.RewindAtGoal(used);
        var innerRebind = inner.RebindAtGoal(used);
        var rewindsPerRow = Mul(innerRewind, info.RewindsPerOutputRow);
        var rebindsPerRow = Mul(innerRebind, info.RebindsPerOutputRow);
        var rewinds = Mul(info.Rewinds, innerRewind);
        var rebinds = Mul(info.Rebinds, innerRebind);

        initialFirst = Add(initialFirst, outer.TotalToGoal(info.OuterGoal, 0.0, 0.0));
        initialFirst = Add(initialFirst, inner.TotalToGoal(info.InnerGoal, 0.0, 0.0));
        initialFirst = Add(Add(initialFirst, rewindsPerRow), rebindsPerRow);

        initialLast = Add(initialLast, residualLast);
        initialLast = Add(initialLast, outer.InitialAtGoal(0.0));
        initialLast = Add(initialLast, inner.InitialAtGoal(used));
        initialLast = Add(Add(initialLast, rewinds), rebinds);

        var rewindFirst = Add(local.RewindFirst, residualFirst);
        rewindFirst = Add(rewindFirst, outer.RewindAtGoal(info.OuterGoal));
        rewindFirst = Add(rewindFirst, info.Rebinds > 0.0 ? inner.RebindAtGoal(info.InnerGoal) : inner.RewindAtGoal(info.InnerGoal));
        rewindFirst = Add(Add(rewindFirst, rewindsPerRow), rebindsPerRow);

        var rewindLast = Add(local.RewindLast, residualLast);
        rewindLast = Add(rewindLast, outer.RewindAtGoal(0.0));
        rewindLast = Add(rewindLast, info.Rebinds > 0.0 ? innerRebind : innerRewind);
        rewindLast = Add(Add(rewindLast, rewinds), rebinds);

        var rebindFirst = Add(local.RebindFirst, residualFirst);
        rebindFirst = Add(rebindFirst, input.OuterHasUnboundParameters ? outer.RebindAtGoal(info.OuterGoal) : outer.RewindAtGoal(info.OuterGoal));
        rebindFirst = Add(rebindFirst, input.InnerHasUnboundParameters ? inner.RebindAtGoal(info.InnerGoal) : inner.RewindAtGoal(info.InnerGoal));
        rebindFirst = Add(Add(rebindFirst, rewindsPerRow), rebindsPerRow);

        var rebindLast = Add(residualLast, local.RebindLast);
        rebindLast = Add(rebindLast, input.OuterHasUnboundParameters ? outer.RebindAtGoal(0.0) : outer.RewindAtGoal(0.0));
        rebindLast = Add(rebindLast, input.InnerHasUnboundParameters ? innerRebind : innerRewind);
        rebindLast = Add(Add(rebindLast, rewinds), rebinds);

        var lines = OptCostLines.FromTotals(
            initialFirst,
            initialLast,
            rewindFirst,
            rewindLast,
            rebindFirst,
            rebindLast,
            info.OutputRows,
            local.InitialLastRow);
        return input.Exchange is { } exchange ? FilterCostModel.AddExchangeCost(lines, exchange) : lines;
    }

    private static LocalTotals Fresh(LoopJoinCachedInfo info, int dop, double cpuWeight)
    {
        var first = PerDop(Mul(CostConstants.NestedLoopsCpuPerOuterRow, info.OuterGoal), dop);
        var last = PerDop(Mul(CostConstants.NestedLoopsCpuPerOuterRow, info.Pairs), dop);
        var weightedFirst = Weigh(first, cpuWeight);
        var weightedLast = Weigh(last, cpuWeight);
        return new LocalTotals(
            weightedFirst,
            weightedLast,
            weightedFirst,
            weightedLast,
            weightedFirst,
            weightedLast,
            new CpuIo(last, 0.0));
    }

    private static LocalTotals FromPrecomputed(OptCostLines lines) => new(
        lines.Initial(1.0),
        lines.InitialAtGoal(0.0),
        lines.Rewind(1.0),
        lines.RewindAtGoal(0.0),
        lines.Rebind(1.0),
        lines.RebindAtGoal(0.0),
        lines.InitialLastRow);

    private static (double First, double Last) Residual(LoopJoinCombineInput input)
    {
        var info = input.Info;
        var perPair = 0.0;
        if (input.PredicateUnits is { } units)
        {
            var predicate = input.PredicateSupportedByExtendedIndex ? Add(units, ExtendedIndexPredicateUnits) : units;
            perPair = Mul(predicate, CostConstants.PredicateExprCpuPerUnit);
        }

        var cross = Mul(info.OuterRows, info.InnerRows);
        var first = info.Pairs == cross
            ? Mul(Mul(perPair, info.InnerGoal), info.OuterGoal)
            : CorrelatedExecutionModel.Handle(Mul(perPair, info.Pairs) / cross);
        return (first, Mul(perPair, info.Pairs));
    }

    private static double PerDop(double value, int dop) => dop == 1 ? value : CorrelatedExecutionModel.Handle(value / dop);

    private static double Weigh(double value, double weight) => weight == 1.0 ? value : Mul(value, weight);

    private static double Add(double left, double right) => CorrelatedExecutionModel.Handle(left + right);

    private static double Mul(double left, double right) => CorrelatedExecutionModel.Handle(left * right);
}
