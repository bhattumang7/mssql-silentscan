namespace SilentScan.Core.Optimizer.Costing;

public static class LazyTableSpoolCostModel
{
    private const double PerRowCpu = 0.18 / 1_000_000.0;

    private const double StartupCpu = 100.0 / 1_000_000.0;

    private const double PageWriteIo = 1.0 / 100.0;

    private const double SequentialWriteIo = 1.0 / 148.0;

    private const double SequentialReadIo = 1.0 / 1350.0;

    private const double RandomReadIo = 1.0 / 320.0;

    private const double MaxPagesCached = 128.0;

    private const double SegmentPageBytes = 8192.0;

    private const ulong TempPageBytes = 8060;

    public static double TempPages(double rows, long recordBytes)
    {
        uint rowsPerPage = 1;
        if ((ulong)recordBytes - 1UL < TempPageBytes - 1UL)
        {
            rowsPerPage = (uint)(TempPageBytes / (ulong)recordBytes);
            if (rowsPerPage == 0)
            {
                rowsPerPage = 1;
            }
        }

        var pages = Math.Ceiling(BestPlanComparison.Clamp(rows / rowsPerPage));
        return pages >= uint.MaxValue ? (double)uint.MaxValue : pages > 0.0 ? (double)(uint)pages : 0.0;
    }

    public static double ExtraPages(double rows, long recordBytes, double segmentMemoryBytes)
    {
        var tempPages = TempPages(rows, recordBytes);
        var segmentPages = BestPlanComparison.Clamp(segmentMemoryBytes / SegmentPageBytes);
        var beyondSegment = BestPlanComparison.Clamp(tempPages - segmentPages);
        if (beyondSegment <= 1.0)
        {
            beyondSegment = 1.0;
        }

        var extra = BestPlanComparison.Clamp(beyondSegment - 1.0);
        return extra < 0.0 ? 0.0 : extra;
    }

    public static ScanCostVectors LocalVectors(double rows, int columns, bool unboundParams, double extraPages)
    {
        var firstRow = rows <= 1.0 ? rows : 1.0;
        var extra = extraPages > 0.0 ? extraPages : 0.0;

        var writeIo = (1.0 * PageWriteIo) + (extra * SequentialWriteIo);
        var columnCpu = rows == 0.0 ? 0.0 : (columns / 10.0) / 1_000_000.0;

        var initialFirst = new CpuIo(PerRowCpu * firstRow, 1.0 * PageWriteIo);
        var initialLast = new CpuIo((PerRowCpu * rows) + columnCpu, writeIo);

        var firstPage = MaxPagesCached > extra ? 0.0 : 1.0;
        var rewindExtra = extra - MaxPagesCached;
        if (!(rewindExtra > 0.0))
        {
            rewindExtra = 0.0;
        }

        var rewindFirst = new CpuIo(PerRowCpu * firstRow, firstPage * RandomReadIo);
        var rewindLast = new CpuIo(PerRowCpu * rows, (firstPage * RandomReadIo) + (rewindExtra * SequentialReadIo));

        var rebindFirst = unboundParams ? initialFirst : rewindFirst;
        var rebindLast = unboundParams ? initialLast : rewindLast;

        return new ScanCostVectors(
            Startup(initialFirst),
            Startup(initialLast),
            Startup(rewindFirst),
            Startup(rewindLast),
            Startup(rebindFirst),
            Startup(rebindLast));
    }

    public static OperatorCost? Cost(OptCostLines child, OperatorCost childCost, double rows, int columns, bool unbound, double extraPages)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(childCost);
        if (child.Vectors is not { } childVectors)
        {
            return null;
        }

        var local = LocalVectors(rows, columns, unbound, extraPages);
        var total = new ScanCostVectors(
            Add(local.InitialFirstRow, childVectors.InitialFirstRow),
            Add(local.InitialLastRow, childVectors.InitialLastRow),
            local.RewindFirstRow,
            local.RewindLastRow,
            unbound ? Add(local.RebindFirstRow, childVectors.RebindFirstRow) : local.RebindFirstRow,
            unbound ? Add(local.RebindLastRow, childVectors.RebindLastRow) : local.RebindLastRow);
        var lines = OptCostLines.FromVectors(total, rows);
        var last = local.InitialLastRow;
        return new OperatorCost(
            last.Io,
            last.Cpu,
            lines.InitialAtGoal(0.0),
            SubtreeIoCost: last.Io + childCost.EffectiveSubtreeIoCost,
            Lines: lines);
    }

    private static CpuIo Startup(CpuIo value) => new(value.Cpu + StartupCpu, value.Io);

    private static CpuIo Add(CpuIo a, CpuIo b) => new(a.Cpu + b.Cpu, a.Io + b.Io);
}
