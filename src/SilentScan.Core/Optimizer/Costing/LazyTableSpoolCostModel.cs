namespace SilentScan.Core.Optimizer.Costing;

public static class LazyTableSpoolCostModel
{
    private const double PerRowCpu = 0.18 / 1_000_000.0;

    private const double EagerPerRowCpu = 1.89 / 1_000_000.0;

    private const int EagerPerRowCpuCompatibilityLevel = 170;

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

    public static OperatorCost EagerCost(OptCostLines child, OperatorCost childCost, double rows, int columns, double extraPages, int compatibilityLevel, int dop)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(childCost);
        var childVectors = child.Vectors ?? VectorsOfLines(child);
        var degree = Math.Max(1, dop);
        var perRow = compatibilityLevel >= EagerPerRowCpuCompatibilityLevel ? EagerPerRowCpu : PerRowCpu;
        var firstRow = rows <= 1.0 ? rows : 1.0;
        var extra = extraPages > 0.0 ? extraPages : 0.0;
        var writeIo = (1.0 * PageWriteIo) + (extra * SequentialWriteIo);
        var columnCpu = rows == 0.0 ? 0.0 : (columns / 10.0) / 1_000_000.0;
        var initialFirst = new CpuIo((perRow * (rows + firstRow)) + columnCpu, RandomReadIo + writeIo);
        var initialLast = new CpuIo((2.0 * perRow * rows) + columnCpu, writeIo + RandomReadIo + (extra * SequentialReadIo));

        var firstPage = MaxPagesCached > extra ? 0.0 : 1.0;
        var rewindExtra = extra - MaxPagesCached;
        if (!(rewindExtra > 0.0))
        {
            rewindExtra = 0.0;
        }

        var rewindFirst = PerStream(Startup(new CpuIo(perRow * firstRow, firstPage * RandomReadIo)), degree);
        var rewindLast = PerStream(Startup(new CpuIo(perRow * rows, (firstPage * RandomReadIo) + (rewindExtra * SequentialReadIo))), degree);
        var last = PerStream(Startup(initialLast), degree);
        var total = new ScanCostVectors(
            Add(PerStream(Startup(initialFirst), degree), childVectors.InitialFirstRow),
            Add(last, childVectors.InitialLastRow),
            rewindFirst,
            rewindLast,
            rewindFirst,
            rewindLast);
        var lines = OptCostLines.FromVectors(total, rows);
        return new OperatorCost(
            last.Io,
            last.Cpu,
            lines.InitialAtGoal(0.0),
            SubtreeIoCost: last.Io + childCost.EffectiveSubtreeIoCost,
            Lines: lines);
    }

    private static ScanCostVectors VectorsOfLines(OptCostLines lines) => new(
        new CpuIo(lines.InitialAtGoal(1.0), 0.0),
        new CpuIo(lines.InitialAtGoal(0.0), 0.0),
        new CpuIo(lines.RewindAtGoal(1.0), 0.0),
        new CpuIo(lines.RewindAtGoal(0.0), 0.0),
        new CpuIo(lines.RebindAtGoal(1.0), 0.0),
        new CpuIo(lines.RebindAtGoal(0.0), 0.0));

    private static CpuIo PerStream(CpuIo value, int dop) => new(value.Cpu / dop, value.Io / dop);

    private static CpuIo Startup(CpuIo value) => new(value.Cpu + StartupCpu, value.Io);

    private static CpuIo Add(CpuIo a, CpuIo b) => new(a.Cpu + b.Cpu, a.Io + b.Io);
}
