namespace SilentScan.Core.Optimizer.Costing;

public static class IndexSeekCostModel
{
    private static double H(double value) => CorrelatedExecutionModel.Handle(value);

    public static ScanCostVectors Vectors(
        double rangeRows,
        double tableRows,
        double indexPages,
        double rowsInRange,
        double cachedPages,
        InnerExecutionGoal? correlation,
        double pagesTouchedRatio)
    {
        var rows = rangeRows < 1.0 ? 1.0 : rangeRows;
        var pages = indexPages;
        var touchedPages = pages;
        if (rowsInRange < tableRows && 0.0 < tableRows)
        {
            touchedPages = H(pages * H(rowsInRange / tableRows));
        }

        if (pagesTouchedRatio < 1.0)
        {
            var ratioPages = H(pagesTouchedRatio * pages);
            if (ratioPages < touchedPages)
            {
                touchedPages = ratioPages;
            }
        }

        if (pages < 1.0)
        {
            pages = 1.0;
        }

        if (touchedPages < 1.0)
        {
            touchedPages = 1.0;
        }

        var rangePages = 1.0;
        if (1.0 <= tableRows)
        {
            rangePages = H(Math.Ceiling(H(pages * H(rows / tableRows))));
        }

        if (touchedPages < rangePages)
        {
            rangePages = touchedPages;
        }

        var totalPages = H(0.0 + 1.0);
        if (totalPages <= rangePages)
        {
            totalPages = rangePages;
        }

        var randomReads = H(0.0 + 1.0);
        var sequentialPages = H(totalPages - randomReads);
        if (sequentialPages <= 0.0)
        {
            sequentialPages = 0.0;
        }

        var firstRows = 1.0 < rows ? 1.0 : rows;
        var cpuFirst = H(firstRows * CostConstants.RangeCpuPerRow);
        var cpuLast = H(rows * CostConstants.RangeCpuPerRow);
        var ioFirst = H(H(CostConstants.RandomReadIo * randomReads) + H(CostConstants.SequentialReadIo * 0.0));
        var ioLast = H(H(CostConstants.RandomReadIo * randomReads) + H(CostConstants.SequentialReadIo * sequentialPages));
        cpuFirst = H(cpuFirst + CostConstants.RangeCpuStartup);
        cpuLast = H(cpuLast + CostConstants.RangeCpuStartup);

        var rewindRandomReads = totalPages < cachedPages ? 0.0 : randomReads;
        var rewindSequentialPages = H(sequentialPages - cachedPages);
        if (rewindSequentialPages <= 0.0)
        {
            rewindSequentialPages = 0.0;
        }

        var rewindIoFirst = H(CostConstants.RandomReadIo * rewindRandomReads);
        var rewindIoLast = H(H(CostConstants.RandomReadIo * rewindRandomReads) + H(CostConstants.SequentialReadIo * rewindSequentialPages));

        var rebindIoFirst = ioFirst;
        var rebindIoLast = ioLast;
        if (correlation is { } goal && 0.0 < goal.Rebinds)
        {
            var rebinds = goal.Rebinds;
            var executions = H(rebinds + 1.0);
            var distinct = CorrelatedExecutionModel.DistinctExecutionsWithRowGoal(goal);
            var physical = CorrelatedExecutionModel.PhysicalIos(executions, distinct, touchedPages, cachedPages, goal.Ordered);
            physical = H(physical - 1.0);
            if (physical <= 0.0)
            {
                physical = 0.0;
            }

            if (rebinds < physical)
            {
                physical = rebinds;
            }

            if (physical != rebinds)
            {
                var perRebind = H(H(physical * ioLast) / rebinds);
                rebindIoLast = perRebind;
                rebindIoFirst = H(perRebind / rows);
            }
        }

        return new ScanCostVectors(
            new CpuIo(cpuFirst, ioFirst),
            new CpuIo(cpuLast, ioLast),
            new CpuIo(cpuFirst, rewindIoFirst),
            new CpuIo(cpuLast, rewindIoLast),
            new CpuIo(cpuFirst, rebindIoFirst),
            new CpuIo(cpuLast, rebindIoLast));
    }
}
