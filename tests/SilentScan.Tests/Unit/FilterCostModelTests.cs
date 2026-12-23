using SilentScan.Core.Optimizer.Costing;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class FilterCostModelTests
{
    private const double PerRow = 4.8e-7;

    private static OptCostLines Child() =>
        OptCostLines.FromTotals(1.0, 2.0, 0.5, 1.5, 3.0, 5.0, 101.0, new CpuIo(0.25, 0.75));

    private static FilterCostInput Input(double inputCard = 100.0, double outputCard = 10.0) =>
        new(Child(), 3.0, inputCard, outputCard);

    [Fact]
    public void RowModeAddsPredicateCpuToTheChildLines()
    {
        var lines = FilterCostModel.BuildLines(Input());

        Assert.Equal(10.0, lines.Card);
        Assert.Equal(PerRow * 100.0, lines.InitialLastRow.Cpu, 15);
        Assert.Equal(0.0, lines.InitialLastRow.Io);
        Assert.Equal((PerRow * 10.0) + 1.09, lines.InitialAtGoal(1.0), 12);
        Assert.Equal((PerRow * 100.0) + 2.0, lines.InitialAtGoal(0.0), 12);
        Assert.Equal((PerRow * 10.0) + 0.59, lines.RewindAtGoal(1.0), 12);
        Assert.Equal((PerRow * 100.0) + 1.5, lines.RewindAtGoal(0.0), 12);
        Assert.Equal((PerRow * 10.0) + 0.59, lines.RebindAtGoal(1.0), 12);
        Assert.Equal((PerRow * 100.0) + 1.5, lines.RebindAtGoal(0.0), 12);
    }

    [Fact]
    public void UnboundChildUsesItsRebindLine()
    {
        var lines = FilterCostModel.BuildLines(Input() with { ChildHasUnboundParameters = true });

        Assert.Equal((PerRow * 10.0) + 0.59, lines.RewindAtGoal(1.0), 12);
        Assert.Equal((PerRow * 10.0) + 3.18, lines.RebindAtGoal(1.0), 12);
        Assert.Equal((PerRow * 100.0) + 5.0, lines.RebindAtGoal(0.0), 12);
    }

    [Theory]
    [InlineData(100.0, 10.0, 10.0)]
    [InlineData(100.0, 200.0, 1.0)]
    [InlineData(10.0, 3.0, 10.0 / 3.0)]
    [InlineData(0.0, 10.0, 0.0)]
    [InlineData(10.0, 0.0, 0.0)]
    [InlineData(0.5, 0.25, 0.0)]
    public void InputRowsPerOutputRow(double inputCard, double outputCard, double expected)
    {
        Assert.Equal(expected, FilterCostModel.InputRowsPerOutputRow(inputCard, outputCard), 12);
    }

    [Fact]
    public void ZeroRatioCostsTheWholeChildForTheFirstRow()
    {
        var lines = FilterCostModel.BuildLines(Input(inputCard: 0.0));

        Assert.Equal(0.0, lines.InitialLastRow.Cpu);
        Assert.Equal(2.0, lines.InitialAtGoal(1.0), 12);
        Assert.Equal(2.0, lines.InitialAtGoal(0.0), 12);
    }

    [Fact]
    public void SingleOutputRowGivesAFlatLineAtTheLastRowCost()
    {
        var lines = FilterCostModel.BuildLines(Input(outputCard: 1.0));

        Assert.Equal(0.0, lines.InitialSlope);
        Assert.Equal((PerRow * 100.0) + 2.0, lines.InitialAtGoal(1.0), 12);
    }

    [Fact]
    public void ExtendedIndexPredicateAddsTenThousandUnits()
    {
        var lines = FilterCostModel.BuildLines(Input() with { PredicateSupportedByExtendedIndex = true });

        Assert.Equal(((10003.0 * 1e-7) + 1.8e-7) * 100.0, lines.InitialLastRow.Cpu, 12);
    }

    [Fact]
    public void DopDividesTheLocalCpu()
    {
        var lines = FilterCostModel.BuildLines(Input() with { Dop = 4 });

        Assert.Equal(PerRow * 25.0, lines.InitialLastRow.Cpu, 15);
        Assert.Equal((PerRow * 2.5) + 1.09, lines.InitialAtGoal(1.0), 12);
    }

    [Fact]
    public void CpuWeightScalesTheTotalsButNotTheStoredLastRow()
    {
        var lines = FilterCostModel.BuildLines(Input() with { CpuWeight = 2.0 });

        Assert.Equal(PerRow * 100.0, lines.InitialLastRow.Cpu, 15);
        Assert.Equal((PerRow * 200.0) + 2.0, lines.InitialAtGoal(0.0), 12);
    }

    [Fact]
    public void SerialBatchModeHalvesLocalRowsButNotChildRows()
    {
        var lines = FilterCostModel.BuildLines(Input() with { BatchMode = true });

        Assert.Equal(PerRow * 50.0, lines.InitialLastRow.Cpu, 15);
        Assert.Equal((PerRow * 5.0) + 1.09, lines.InitialAtGoal(1.0), 12);
    }

    [Fact]
    public void BatchModeRowsAreFlooredAtOne()
    {
        var lines = FilterCostModel.BuildLines(Input(4.0, 4.0) with { BatchMode = true, SerialBatchSpeedupEnabled = false });

        Assert.Equal(PerRow, lines.InitialLastRow.Cpu, 15);
    }

    [Fact]
    public void BatchLocalCostCanBeSuppressed()
    {
        var batch = FilterCostModel.BuildLines(Input() with { BatchMode = true, BatchLocalCostSuppressed = true });
        var rowMode = FilterCostModel.BuildLines(Input() with { BatchLocalCostSuppressed = true });

        Assert.Equal(0.0, batch.InitialLastRow.Cpu);
        Assert.Equal(1.09, batch.InitialAtGoal(1.0), 12);
        Assert.Equal(PerRow * 100.0, rowMode.InitialLastRow.Cpu, 15);
    }

    [Theory]
    [InlineData(true, 150, 1000.0)]
    [InlineData(true, 140, 100.0)]
    [InlineData(false, 150, 100.0)]
    public void BitmapRaisesTheFilteredRowsOnlyOverOneRowstoreTable(bool singleTable, int compatibilityLevel, double rows)
    {
        var lines = FilterCostModel.BuildLines(Input() with
        {
            BitmapSelectivity = 0.1,
            SingleRowstoreTableBelow = singleTable,
            CompatibilityLevel = compatibilityLevel,
        });

        Assert.Equal(PerRow * rows, lines.InitialLastRow.Cpu, 12);
        Assert.Equal((PerRow * 10.0) + 1.09, lines.InitialAtGoal(1.0), 12);
    }

    [Theory]
    [InlineData(0x99, true, 150, true, 1, 1.0)]
    [InlineData(0x99, true, 140, true, 1, 2.0)]
    [InlineData(0x99, false, 150, true, 1, 2.0)]
    [InlineData(0x98, true, 150, true, 1, 2.0)]
    [InlineData(0x99, false, 150, true, 8, 10.0)]
    [InlineData(0x99, false, 150, false, 1, 10.0)]
    public void BatchCpuSpeedup(int operatorClass, bool singleTable, int compatibilityLevel, bool serialEnabled, int dop, double expected)
    {
        Assert.Equal(expected, FilterCostModel.BatchCpuSpeedup(operatorClass, singleTable, compatibilityLevel, serialEnabled, dop));
    }

    [Theory]
    [InlineData(true, 1, 8)]
    [InlineData(true, 2, 8)]
    [InlineData(true, 3, 1)]
    [InlineData(false, 1, 1)]
    [InlineData(false, 2, 8)]
    [InlineData(false, 3, 1)]
    public void OperatorDop(bool parallelRequired, int parallelMark, int expected)
    {
        Assert.Equal(expected, FilterCostModel.OperatorDop(parallelRequired, parallelMark, 8));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void ParallelMarked(int parallelMark, bool expected)
    {
        Assert.Equal(expected, FilterCostModel.IsParallelMarked(parallelMark));
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(1, true, false)]
    [InlineData(0, false, false)]
    [InlineData(2, false, false)]
    public void SingleRowstoreTable(int tableCount, bool columnstore, bool expected)
    {
        Assert.Equal(expected, FilterCostModel.IsSingleRowstoreTable(tableCount, columnstore));
    }

    [Theory]
    [InlineData(0.5, null, 200.0, -1, 0.5)]
    [InlineData(0.5, 40.0, 10.0, null, 0.5)]
    [InlineData(null, 0.5, 10.0, null, 1.0)]
    [InlineData(null, 40.0, 10.0, -1, 4.0)]
    [InlineData(null, null, 0.0, null, 1.0)]
    [InlineData(null, null, 50.0, null, 50.0)]
    [InlineData(null, null, 200.0, -1, 20.0)]
    [InlineData(null, null, 200.0, -3, 1.0)]
    public void EstimatedCard(double? storedCard, double? callerCard, double statisticsCard, int? exponent, double expected)
    {
        Assert.Equal(expected, FilterCostModel.EstimatedCard(storedCard, callerCard, statisticsCard, exponent), 12);
    }

    [Fact]
    public void BitmapSelectivitySaturates()
    {
        Assert.Equal(double.MaxValue, FilterCostModel.BitmapSelectivityFromLog10(400));
    }

    [Fact]
    public void ExchangeCostIsAddedToAllThreeLines()
    {
        var lines = FilterCostModel.AddExchangeCost(Child(), new ExchangeLocalCost(0.1, 0.2));

        Assert.Equal(101.0, lines.Card);
        Assert.Equal(new CpuIo(0.25, 0.75), lines.InitialLastRow);
        Assert.Equal(1.1, lines.InitialAtGoal(1.0), 12);
        Assert.Equal(2.2, lines.InitialAtGoal(0.0), 12);
        Assert.Equal(0.6, lines.RewindAtGoal(1.0), 12);
        Assert.Equal(1.7, lines.RewindAtGoal(0.0), 12);
        Assert.Equal(3.1, lines.RebindAtGoal(1.0), 12);
        Assert.Equal(5.2, lines.RebindAtGoal(0.0), 12);
    }

    [Fact]
    public void ParallelMarkedFilterCarriesTheExchangeCost()
    {
        var lines = FilterCostModel.BuildLines(Input() with { Exchange = new ExchangeLocalCost(0.1, 0.2) });

        Assert.Equal((PerRow * 10.0) + 1.19, lines.InitialAtGoal(1.0), 12);
        Assert.Equal((PerRow * 100.0) + 2.2, lines.InitialAtGoal(0.0), 12);
    }

    [Fact]
    public void CostFilterKeepsNoLinesWhenTheChildHasNone()
    {
        var child = new OperatorCost(0.0, 1.0, 1.0);

        var cost = OperatorCostModel.CostFilter(child, 1000.0, CostModelContext.Serial(), outputRows: 10.0);

        Assert.Equal(PerRow * 1000.0, cost.CpuCost, 15);
        Assert.Equal(1.0 + (PerRow * 1000.0), cost.SubtreeCost, 12);
        Assert.Null(cost.Lines);
    }

    [Fact]
    public void CostFilterBuildsLinesOverTheChildLines()
    {
        var child = new OperatorCost(0.0, 2.0, 2.0, Lines: Child());

        var cost = OperatorCostModel.CostFilter(child, 100.0, CostModelContext.Serial(), outputRows: 10.0);

        Assert.NotNull(cost.Lines);
        Assert.Equal(10.0, cost.Lines.Card);
        Assert.Equal((PerRow * 10.0) + 1.09, cost.Lines.InitialAtGoal(1.0), 12);
        Assert.Equal(2.0 + (PerRow * 100.0), cost.SubtreeCost, 12);
    }

    [Fact]
    public void CostFilterTreatsNegativePredicateUnitsAsZero()
    {
        var cost = OperatorCostModel.CostFilter(new OperatorCost(0.0, 1.0, 1.0), 1000.0, CostModelContext.Serial(), -5.0);

        Assert.Equal(1.8e-4, cost.CpuCost, 15);
    }
}
