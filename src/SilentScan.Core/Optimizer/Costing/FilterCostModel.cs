namespace SilentScan.Core.Optimizer.Costing;

public readonly record struct ExchangeLocalCost(double FirstRow, double LastRow);

public sealed record FilterCostInput(
    OptCostLines Child,
    double PredicateUnits,
    double InputCard,
    double OutputCard)
{
    public bool PredicateSupportedByExtendedIndex { get; init; }

    public bool ChildHasUnboundParameters { get; init; }

    public double CpuWeight { get; init; } = 1.0;

    public int Dop { get; init; } = 1;

    public bool BatchMode { get; init; }

    public bool SingleRowstoreTableBelow { get; init; }

    public int CompatibilityLevel { get; init; } = 160;

    public bool SerialBatchSpeedupEnabled { get; init; } = true;

    public bool BatchLocalCostSuppressed { get; init; }

    public double BitmapSelectivity { get; init; } = 1.0;

    public ExchangeLocalCost? Exchange { get; init; }
}

public static class FilterCostModel
{
    public const int FilterOperatorClass = 0x99;

    private const double NoCard = -1.0;

    private const double ExtendedIndexPredicateUnits = 10000.0;

    private const int BatchExceptionCompatibilityLevel = 150;

    public static OperatorCost Cost(
        OperatorCost childCost,
        double inputRows,
        double outputRows,
        int dop,
        double predicateUnits,
        bool childHasUnboundParameters)
    {
        ArgumentNullException.ThrowIfNull(childCost);

        var input = AtLeastOne(inputRows);
        var subtree = childCost.SubtreeCost;
        var child = childCost.Lines
            ?? OptCostLines.FromTotals(subtree, subtree, subtree, subtree, subtree, subtree, input, CpuIo.Zero);
        var lines = BuildLines(new FilterCostInput(child, Math.Max(0.0, predicateUnits), input, AtLeastOne(outputRows))
        {
            Dop = dop,
            ChildHasUnboundParameters = childHasUnboundParameters,
        });
        var cpu = lines.InitialLastRow.Cpu;
        return new OperatorCost(
            0.0,
            cpu,
            childCost.SubtreeCost + cpu,
            childCost.MemoryGrantKb,
            childCost.SpillIoCost,
            0.0,
            childCost.EffectiveSubtreeIoCost,
            childCost.Lines is null ? null : lines);
    }

    public static OptCostLines BuildLines(FilterCostInput filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var rowsPerOutputRow = InputRowsPerOutputRow(filter.InputCard, filter.OutputCard);
        var units = filter.PredicateSupportedByExtendedIndex
            ? Handle(filter.PredicateUnits + ExtendedIndexPredicateUnits)
            : filter.PredicateUnits;
        var predicateCpu = Handle(units * CostConstants.PredicateExprCpuPerUnit);

        var localRowsPerOutputRow = rowsPerOutputRow;
        var localInputRows = filter.InputCard;
        if (filter.BitmapSelectivity < 1.0
            && filter.SingleRowstoreTableBelow
            && filter.CompatibilityLevel >= BatchExceptionCompatibilityLevel)
        {
            localInputRows = Handle(localInputRows / filter.BitmapSelectivity);
        }

        if (filter.BatchMode)
        {
            var speedup = BatchCpuSpeedup(
                FilterOperatorClass,
                filter.SingleRowstoreTableBelow,
                filter.CompatibilityLevel,
                filter.SerialBatchSpeedupEnabled,
                filter.Dop);
            localRowsPerOutputRow = AtLeastOne(Handle(localRowsPerOutputRow / speedup));
            localInputRows = AtLeastOne(Handle(localInputRows / speedup));
        }

        var suppressed = filter.BatchMode && filter.BatchLocalCostSuppressed;
        var firstCpu = suppressed ? 0.0 : LocalCpu(predicateCpu, localRowsPerOutputRow);
        var lastCpu = suppressed ? 0.0 : LocalCpu(predicateCpu, localInputRows);
        if (filter.Dop != 1)
        {
            firstCpu = Handle(firstCpu / filter.Dop);
            lastCpu = Handle(lastCpu / filter.Dop);
        }

        var first = Weigh(filter.CpuWeight, firstCpu);
        var last = Weigh(filter.CpuWeight, lastCpu);
        var child = filter.Child;
        var rebindFirstChild = filter.ChildHasUnboundParameters
            ? child.RebindAtGoal(rowsPerOutputRow)
            : child.RewindAtGoal(rowsPerOutputRow);
        var rebindLastChild = filter.ChildHasUnboundParameters ? child.RebindAtGoal(0.0) : child.RewindAtGoal(0.0);
        var lines = OptCostLines.FromTotals(
            Handle(first + child.InitialAtGoal(rowsPerOutputRow)),
            Handle(last + child.InitialAtGoal(0.0)),
            Handle(first + child.RewindAtGoal(rowsPerOutputRow)),
            Handle(last + child.RewindAtGoal(0.0)),
            Handle(first + rebindFirstChild),
            Handle(last + rebindLastChild),
            filter.OutputCard,
            new CpuIo(lastCpu, 0.0));
        return filter.Exchange is { } exchange ? AddExchangeCost(lines, exchange) : lines;
    }

    public static OptCostLines AddExchangeCost(OptCostLines lines, ExchangeLocalCost exchange)
    {
        ArgumentNullException.ThrowIfNull(lines);

        return OptCostLines.FromTotals(
            Handle(lines.InitialAtGoal(1.0) + exchange.FirstRow),
            Handle(lines.InitialAtGoal(0.0) + exchange.LastRow),
            Handle(lines.RewindAtGoal(1.0) + exchange.FirstRow),
            Handle(lines.RewindAtGoal(0.0) + exchange.LastRow),
            Handle(lines.RebindAtGoal(1.0) + exchange.FirstRow),
            Handle(lines.RebindAtGoal(0.0) + exchange.LastRow),
            lines.Card,
            lines.InitialLastRow);
    }

    public static double EstimatedCard(double? storedCard, double? callerCard, double statisticsCard, int? bitmapLog10Selectivity) =>
        storedCard ?? JoinSelectivityModel.CardForCosting(NoCard, callerCard ?? statisticsCard, bitmapLog10Selectivity);

    public static double BitmapSelectivityFromLog10(int exponent) => CorrelatedExecutionModel.PowHandled(10.0, exponent);

    public static double InputRowsPerOutputRow(double inputCard, double outputCard)
    {
        var capped = outputCard > inputCard ? inputCard : outputCard;
        if (inputCard == 0.0 || capped == 0.0)
        {
            return 0.0;
        }

        var ratio = AtLeastOne(Handle(inputCard / capped));
        return ratio > inputCard ? 0.0 : ratio;
    }

    public static bool IsSingleRowstoreTable(int tableCount, bool firstTableIsColumnstore) =>
        tableCount == 1 && !firstTableIsColumnstore;

    public static bool IsParallelMarked(int parallelMark) => parallelMark is not (1 or 5);

    public static int OperatorDop(bool parallelRequired, int parallelMark, int estimatedDop) =>
        (parallelRequired && parallelMark != 3) || parallelMark == 2 ? estimatedDop : 1;

    public static double BatchCpuSpeedup(
        int operatorClass,
        bool singleRowstoreTableBelow,
        int compatibilityLevel,
        bool serialSpeedupEnabled,
        int dop)
    {
        if (operatorClass == FilterOperatorClass
            && singleRowstoreTableBelow
            && compatibilityLevel >= BatchExceptionCompatibilityLevel)
        {
            return 1.0;
        }

        return serialSpeedupEnabled && dop == 1
            ? CostConstants.BatchModeSerialCpuSpeedup
            : CostConstants.BatchModeCpuSpeedup;
    }

    private static double LocalCpu(double predicateCpu, double rows) =>
        Handle(Handle(predicateCpu * rows) + Handle(CostConstants.FilterBaseCpuPerRow * rows));

    private static double Weigh(double weight, double value) => weight == 1.0 ? value : Handle(weight * value);

    private static double AtLeastOne(double value) => value < 1.0 ? 1.0 : value;

    private static double Handle(double value) => CorrelatedExecutionModel.Handle(value);
}
