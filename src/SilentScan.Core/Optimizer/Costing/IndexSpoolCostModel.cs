namespace SilentScan.Core.Optimizer.Costing;

public static class IndexSpoolCostModel
{
    private const double BuildCpuPerRow = 1.0 / 1_000_000.0;

    private const double FirstPageIo = 1.0 / 100.0;

    private const double ExtraPageIo = 1.0 / 148.0;

    private const double StartupCpu = 100.0 / 1_000_000.0;

    private const long TempRowOverheadBytes = 8;

    public static OperatorCost? Cost(
        OptCostLines child,
        OperatorCost childCost,
        double buildRows,
        double rowsPerExecution,
        long recordBytes,
        double cachedPages,
        InnerExecutionGoal? correlation,
        double pagesTouchedRatio)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(childCost);
        if (child.Vectors is not { } childVectors)
        {
            return null;
        }

        var pages = LazyTableSpoolCostModel.TempPages(buildRows, recordBytes + TempRowOverheadBytes);
        var range = IndexSeekCostModel.Vectors(rowsPerExecution, buildRows, pages, double.MaxValue, cachedPages, correlation, pagesTouchedRatio);

        var first = pages <= 1.0 ? pages : 1.0;
        var extra = pages - 1.0;
        if (!(extra > 0.0))
        {
            extra = 0.0;
        }

        var buildCpu = buildRows * BuildCpuPerRow;
        var buildIo = (extra * ExtraPageIo) + (first * FirstPageIo);

        var initialFirst = new CpuIo(range.InitialFirstRow.Cpu + buildCpu + StartupCpu, range.InitialFirstRow.Io + buildIo);
        var initialLast = new CpuIo(range.InitialLastRow.Cpu + buildCpu + StartupCpu, range.InitialLastRow.Io + buildIo);
        var local = new ScanCostVectors(
            initialFirst,
            initialLast,
            Startup(range.RewindFirstRow),
            Startup(range.RewindLastRow),
            Startup(range.RebindFirstRow),
            Startup(range.RebindLastRow));
        var total = new ScanCostVectors(
            Add(local.InitialFirstRow, childVectors.InitialFirstRow),
            Add(local.InitialLastRow, childVectors.InitialLastRow),
            local.RewindFirstRow,
            local.RewindLastRow,
            local.RebindFirstRow,
            local.RebindLastRow);
        var lines = OptCostLines.FromVectors(total, rowsPerExecution);
        return new OperatorCost(
            initialLast.Io,
            initialLast.Cpu,
            lines.InitialAtGoal(0.0),
            SubtreeIoCost: initialLast.Io + childCost.EffectiveSubtreeIoCost,
            Lines: lines);
    }

    private static CpuIo Startup(CpuIo value) => new(value.Cpu + StartupCpu, value.Io);

    private static CpuIo Add(CpuIo a, CpuIo b) => new(a.Cpu + b.Cpu, a.Io + b.Io);
}
