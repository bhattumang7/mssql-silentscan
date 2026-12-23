namespace SilentScan.Core.Optimizer.Costing;

public sealed record ExchangeLocalInput
{
    public required double Card { get; init; }

    public required double RowBytes { get; init; }

    public required int OutputColumns { get; init; }

    public required int HashKeyColumns { get; init; }

    public required double HashKeyBytes { get; init; }

    public required bool OrderPreserving { get; init; }

    public required int Dop { get; init; }

    public required int CompatibilityLevel { get; init; }

    public bool TraceFlag2301 { get; init; }

    public int? BitmapExponent { get; init; }

    public double? PushableBitmapSelectivity { get; init; }

    public double? ContextCard { get; init; }

    public IReadOnlyList<double>? FrequentRows { get; init; }
}

public static class ExchangeCostModel
{
    private const int RawCardCompatibilityLevel = 150;

    private const double Card1 = 1.0;

    private const double BitmapExponentBase = 10.0;

    private const double ProbabilityMax = 1.0;

    private const double TraceFlagOrderedFactor = 3.0;

    public static ExchangeLocalCost LocalCost(ExchangeLocalInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (rows, _) = InputCards(input);
        var threadRows = RowsPerThread(input, rows);
        var firstRows = rows >= Card1 ? Card1 : rows;
        return new ExchangeLocalCost(CostOfRows(input, firstRows), CostOfRows(input, threadRows));
    }

    public static double CostAtRows(ExchangeLocalInput input, double goal)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (_, card) = InputCards(input);
        if (goal >= card)
        {
            return 0.0;
        }

        if (goal == 0.0 || !(card > Card1))
        {
            return goal;
        }

        var local = LocalCost(input);
        var slope = Handle(Handle(local.LastRow - local.FirstRow) / Handle(card - Card1));
        return Handle(Handle(Handle(goal - Card1) * slope) + local.FirstRow);
    }

    public static double OrderedCostPerRow(int dop, bool traceFlag2301)
    {
        var perRow = Handle(Handle(Math.Log(dop) / Math.Log(2.0)) * CostConstants.ExchangeOrderPreservingCpuPerRow);
        return traceFlag2301 ? Handle(perRow * TraceFlagOrderedFactor) : perRow;
    }

    private static (double Rows, double Card) InputCards(ExchangeLocalInput input)
    {
        double rows;
        double card;
        if (input.ContextCard is { } contextCard)
        {
            rows = 0.0;
            card = contextCard;
        }
        else
        {
            rows = input.Card;
            card = input.Card;
            if (input.BitmapExponent is { } exponent)
            {
                var selectivity = CorrelatedExecutionModel.PowHandled(BitmapExponentBase, exponent);
                card = Handle(rows * selectivity);
                if (ProbabilityMax > selectivity && input.PushableBitmapSelectivity is { } pushable)
                {
                    rows = Handle(rows * pushable);
                }
            }

            card = Card1 > card ? Card1 : card;
            rows = rows > Card1 ? rows : Card1;
        }

        return (input.CompatibilityLevel >= RawCardCompatibilityLevel ? rows : card, card);
    }

    private static double RowsPerThread(ExchangeLocalInput input, double rows)
    {
        var frequentTotal = 0.0;
        var largest = 0.0;
        if (input.FrequentRows is { Count: > 0 } frequent)
        {
            var threads = new double[input.Dop];
            var next = 0;
            foreach (var value in frequent)
            {
                if (!(value > 0.0))
                {
                    continue;
                }

                threads[next] = Handle(value + threads[next]);
                next = next + 1 == input.Dop ? 0 : next + 1;
                frequentTotal = Handle(frequentTotal + value);
            }

            largest = threads.Max();
        }

        var rest = Handle(rows - frequentTotal);
        if (0.0 > rest)
        {
            rest = 0.0;
        }

        var perThread = Handle(largest + Handle(rest / input.Dop));
        return Card1 > perThread ? Card1 : perThread;
    }

    private static double CostOfRows(ExchangeLocalInput input, double rows)
    {
        var ordered = input.OrderPreserving ? OrderedCostPerRow(input.Dop, input.TraceFlag2301) : 0.0;
        var keyBytes = Handle(Handle(rows * input.HashKeyBytes) * CostConstants.ExchangeCpuPerHashKeyByte);
        var keyColumns = Handle(Handle(rows * input.HashKeyColumns) * CostConstants.ExchangeCpuPerHashKeyCol);
        var columns = Handle(Handle(rows * input.OutputColumns) * CostConstants.ExchangeCpuPerOutputCol);
        var width = Handle(Handle(rows * input.RowBytes) * CostConstants.ExchangeCpuPerRowByte);
        var perRow = Handle(rows * Handle(ordered + CostConstants.ExchangeBaseCpuPerRow));
        var total = Handle(width + Handle(perRow + CostConstants.ExchangeStartupCpu));
        total = Handle(columns + total);
        total = Handle(keyColumns + total);
        return Handle(keyBytes + total);
    }

    private static double Handle(double value) => CorrelatedExecutionModel.Handle(value);
}
