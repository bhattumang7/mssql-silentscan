using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class ExchangeCostModelTests
{
    private const double Startup = 28500.0 / 1_000_000.0;

    private const double Base = 0.6315 / 1_000_000.0;

    private const double Width = 0.069 / 1_000_000.0;

    private const double Column = 0.483 / 1_000_000.0;

    private const double KeyByte = 0.0495 / 1_000_000.0;

    private const double KeyColumn = 0.0525 / 1_000_000.0;

    private const double Ordered = 10.0 / 1_000_000.0;

    private const double PerRow = Base + (15 * Width) + (2 * Column);

    private static ExchangeLocalInput Input() => new()
    {
        Card = 1000,
        RowBytes = 15,
        OutputColumns = 2,
        HashKeyColumns = 0,
        HashKeyBytes = 0,
        OrderPreserving = false,
        Dop = 4,
        CompatibilityLevel = 160,
    };

    private static void Close(double expected, double actual) => Assert.Equal(expected, actual, 1e-12);

    [Fact]
    public void Gather_ChargesOneRowFirstAndTheThreadShareLast()
    {
        var local = ExchangeCostModel.LocalCost(Input());

        Close(Startup + PerRow, local.FirstRow);
        Close(Startup + (250 * PerRow), local.LastRow);
    }

    [Fact]
    public void HashPartitioning_AddsKeyBytesAndKeyColumns()
    {
        var local = ExchangeCostModel.LocalCost(Input() with { HashKeyColumns = 1, HashKeyBytes = 9 });

        Close(Startup + (250 * (PerRow + (9 * KeyByte) + KeyColumn)), local.LastRow);
    }

    [Fact]
    public void HashKeyLength_IsHalfTheSumOfTheFixedAndMaximumRecordBytes()
    {
        var keys = HashRecordWidth.MeasureKeys([RecordColumn.From(new SqlType(SqlTypeCategory.Int))!.Value]);
        var local = ExchangeCostModel.LocalCost(Input() with { Card = 30000, HashKeyColumns = 1, HashKeyBytes = keys.AverageBytes });

        Assert.Equal(9.5, keys.AverageBytes);
        Assert.Equal(0.052164376, local.LastRow, 8);
    }

    [Theory]
    [InlineData(false, 1.0)]
    [InlineData(true, 3.0)]
    public void OrderPreserving_AddsTheMergeCostPerRow(bool traceFlag, double factor)
    {
        var local = ExchangeCostModel.LocalCost(Input() with { OrderPreserving = true, TraceFlag2301 = traceFlag });

        Close(Startup + (250 * (PerRow + (2 * Ordered * factor))), local.LastRow);
    }

    [Fact]
    public void SerialOrderPreserving_AddsNothingForTheMerge()
    {
        Close(0.0, ExchangeCostModel.OrderedCostPerRow(1, false));
    }

    [Fact]
    public void FrequentRows_GoRoundRobinAndTheFullestThreadCounts()
    {
        var local = ExchangeCostModel.LocalCost(Input() with { Dop = 2, FrequentRows = [600, 0, 100] });

        Close(Startup + (750 * PerRow), local.LastRow);
    }

    [Theory]
    [InlineData(160, 500)]
    [InlineData(140, 100)]
    public void PushedBitmap_LowersTheRowsByCompatibilityLevel(int level, double rows)
    {
        var local = ExchangeCostModel.LocalCost(Input() with
        {
            Dop = 1,
            BitmapExponent = -1,
            PushableBitmapSelectivity = 0.5,
            CompatibilityLevel = level,
        });

        Close(Startup + (rows * PerRow), local.LastRow);
    }

    [Theory]
    [InlineData(160, 0, 1)]
    [InlineData(140, 1, 100)]
    public void ContextCard_ReplacesTheGroupCard(int level, double firstRows, double lastRows)
    {
        var local = ExchangeCostModel.LocalCost(Input() with { ContextCard = 400, CompatibilityLevel = level });

        Close(Startup + (firstRows * PerRow), local.FirstRow);
        Close(Startup + (lastRows * PerRow), local.LastRow);
    }

    [Fact]
    public void CostAtRows_InterpolatesBetweenFirstAndLastRow()
    {
        var input = Input();
        var local = ExchangeCostModel.LocalCost(input);

        Close(local.FirstRow + ((local.LastRow - local.FirstRow) / 999 * 99), ExchangeCostModel.CostAtRows(input, 100));
        Close(0.0, ExchangeCostModel.CostAtRows(input, 1000));
        Close(0.0, ExchangeCostModel.CostAtRows(input, 0));
        Close(0.5, ExchangeCostModel.CostAtRows(input with { Card = 1 }, 0.5));
    }

    [Fact]
    public void Exchange_AddsItsCostToTheChildLines()
    {
        var lines = OptCostLines.FromTotals(1.0, 2.0, 1.0, 2.0, 1.0, 2.0, 1000, CpuIo.Zero);
        var cost = OperatorCostModel.CostExchange(new OperatorCost(0.0, 0.0, 2.0, Lines: lines), 1000, 15, 2, 4);

        Close(Startup + (250 * PerRow), cost.CpuCost);
        Close(2.0 + cost.CpuCost, cost.SubtreeCost);
        Close(1.0 + Startup + PerRow, cost.Lines!.InitialAtGoal(1));
        Close(2.0 + cost.CpuCost, cost.Lines.InitialAtGoal(0));
        Close(cost.CpuCost, cost.Lines.InitialLastRow.Cpu);
    }
}
