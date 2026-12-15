namespace SilentScan.Core.Optimizer.Costing;

public enum HeapScanShape
{
    Range,
    TableScan,
}

public static class HeapScanCostModel
{
    private const double HalfStartup = CostConstants.RangeCpuStartup / 2.0;

    public static ScanCostVectors TableScanVectors(double tableRows, double pages, double cachedPages)
    {
        var rows = tableRows < 1.0 ? 1.0 : tableRows;
        var pageCount = pages < 1.0 ? 1.0 : pages;
        const double randomPages = 1.0;
        var seqPages = Math.Max(0.0, pageCount - randomPages);

        var firstCpu = HalfStartup + (CostConstants.RangeCpuPerRow * 1.0);
        var lastCpu = HalfStartup + (CostConstants.RangeCpuPerRow * rows);
        var firstIo = HalfStartup + (randomPages * CostConstants.RandomReadIo);
        var lastIo = HalfStartup + ((randomPages * CostConstants.RandomReadIo) + (seqPages * CostConstants.SequentialReadIo));

        var rewindRandomPages = pageCount < cachedPages ? 0.0 : randomPages;
        var rewindSeqPages = Math.Max(0.0, seqPages - cachedPages);
        var rewindFirstIo = rewindRandomPages * CostConstants.RandomReadIo;
        var rewindLastIo = (rewindRandomPages * CostConstants.RandomReadIo) + (rewindSeqPages * CostConstants.SequentialReadIo);

        return new ScanCostVectors(
            new CpuIo(firstCpu, firstIo),
            new CpuIo(lastCpu, lastIo),
            new CpuIo(firstCpu, rewindFirstIo),
            new CpuIo(lastCpu, rewindLastIo),
            new CpuIo(firstCpu, firstIo),
            new CpuIo(lastCpu, lastIo));
    }

    public static ScanCostVectors RangeVectors(double rangeRows, double pages, double cachedPages)
    {
        var rows = rangeRows < 1.0 ? 1.0 : rangeRows;
        var pageCount = Math.Max(1.0, pages);
        var seqPages = Math.Max(0.0, pageCount - 1.0);

        var firstCpu = (CostConstants.RangeCpuPerRow * 1.0) + CostConstants.RangeCpuStartup;
        var lastCpu = (rows * CostConstants.RangeCpuPerRow) + CostConstants.RangeCpuStartup;
        var firstIo = CostConstants.RandomReadIo;
        var lastIo = CostConstants.RandomReadIo + (seqPages * CostConstants.SequentialReadIo);

        var rewindRandom = pageCount < cachedPages ? 0.0 : CostConstants.RandomReadIo;
        var rewindSeq = Math.Max(0.0, seqPages - cachedPages);
        var rewindLastIo = rewindRandom + (rewindSeq * CostConstants.SequentialReadIo);

        return new ScanCostVectors(
            new CpuIo(firstCpu, firstIo),
            new CpuIo(lastCpu, lastIo),
            new CpuIo(firstCpu, rewindRandom),
            new CpuIo(lastCpu, rewindLastIo),
            new CpuIo(firstCpu, firstIo),
            new CpuIo(lastCpu, lastIo));
    }

    public static OperatorCost ToOperatorCost(ScanCostVectors vectors, double rowsRead, double pages, double outputRows, double rowGoal)
    {
        var lines = OptCostLines.FromVectors(vectors, outputRows) with { RowsRead = rowsRead, Pages = pages };
        var last = vectors.InitialLastRow;
        return new OperatorCost(
            last.Io,
            last.Cpu,
            lines.InitialAtGoal(rowGoal),
            SubtreeIoCost: last.Io,
            Lines: lines);
    }

    public static OperatorCost Cost(
        HeapScanShape shape,
        double tableRows,
        double pages,
        double cachedPages,
        double outputRows,
        double rowGoal)
    {
        var vectors = shape == HeapScanShape.TableScan
            ? TableScanVectors(tableRows, pages, cachedPages)
            : RangeVectors(tableRows, pages, cachedPages);
        return ToOperatorCost(vectors, tableRows < 1.0 ? 1.0 : tableRows, pages < 1.0 ? 1.0 : pages, outputRows, rowGoal);
    }

    public static bool IsStrictlyCheaper(
        OperatorCost candidate,
        OperatorCost incumbent,
        double rowGoal,
        double rewinds,
        double rebinds)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(incumbent);
        if (candidate.Lines is not { } candidateLines || incumbent.Lines is not { } incumbentLines)
        {
            return false;
        }

        var incumbentTotal = incumbentLines.TotalToGoal(rowGoal, rewinds, rebinds);
        var candidateTotal = candidateLines.TotalToGoal(rowGoal, rewinds, rebinds);
        return candidateTotal < incumbentTotal && !(incumbentTotal - candidateTotal <= IeeeEpsilon);
    }

    private const double IeeeEpsilon = 2.220446049250313e-16;
}
