namespace SilentScan.Core.Optimizer.Costing;

public sealed record MemoryGrantEstimate(double RequiredKb, double DesiredKb);

public static class MemoryGrantCalculator
{
    public static MemoryGrantEstimate EstimateSortGrant(
        double estimatedRows,
        int avgRowBytes,
        bool isTopNSort = false,
        long? topN = null,
        bool isBatchMode = false,
        int dop = 1)
    {
        var safeBytes = Math.Max(8, avgRowBytes);
        var safeDop = Math.Max(1, dop);
        var safeRows = Math.Max(1.0, estimatedRows);

        if (isBatchMode)
        {
            const double batchRequiredPages = 19.0;
            const double batchMinFloorKb = 65536.0;
            var adjRows = Math.Clamp(safeRows, 100_000.0, 35_184_372_088_832.0);
            if (isTopNSort && topN is > 0)
            {
                adjRows = Math.Min(adjRows, topN.Value);
            }

            var dataKb = Math.Ceiling((adjRows * safeBytes) / 1024.0);
            var batchSerialReqKb = batchRequiredPages * 8.0;
            var batchSerialDesKb = batchSerialReqKb + Math.Max(batchMinFloorKb, dataKb * 1.5);
            return new MemoryGrantEstimate(
                RequiredKb: batchSerialReqKb * safeDop,
                DesiredKb: batchSerialDesKb + (safeDop - 1) * batchSerialReqKb);
        }

        if (isTopNSort && topN is > 0 and <= 100)
        {
            var rowsPerPage = safeBytes < 8095 ? Math.Max(1.0, Math.Floor(8096.0 / (safeBytes + 2.0))) : 1.0;
            var topReqPages = Math.Floor((topN.Value + 204.0) / 204.0) + Math.Floor((topN.Value + rowsPerPage) / rowsPerPage);
            var topAddPages = Math.Max(1.0, Math.Floor(topReqPages / 20.0));
            var topSerialReqKb = Math.Max(1.0, topReqPages) * 8.0;
            var topSerialDesKb = Math.Max(1.0, topReqPages + topAddPages) * 8.0;
            var totalTopReqKb = safeDop == 1 ? topSerialReqKb : topSerialReqKb * (safeDop + 1);
            return new MemoryGrantEstimate(
                RequiredKb: totalTopReqKb,
                DesiredKb: safeDop == 1 ? topSerialDesKb : totalTopReqKb + topAddPages * 8.0 * (safeDop + 1));
        }

        const double reqSerialPages = 64.0;
        const double reqPerDopPages = 16.0;
        var basePages = Math.Ceiling(safeRows / 204.0)
            + Math.Ceiling((safeRows * safeBytes) / CostConstants.PageSizeBytes);
        var multiplier = basePages >= 384.0 ? 1.25 : 2.0;
        var additionalPages = basePages * multiplier;
        var totalReqPages = safeDop == 1 ? reqSerialPages : reqSerialPages + safeDop * reqPerDopPages;
        var requiredKb = totalReqPages * 8.0;
        var desiredKb = (totalReqPages + additionalPages) * 8.0;

        return new MemoryGrantEstimate(
            RequiredKb: requiredKb,
            DesiredKb: desiredKb);
    }

    private const double HashEntryOverheadBytes = 120.0;

    public static MemoryGrantEstimate EstimateHashGrant(
        double estimatedBuildRows,
        int buildRowBytes,
        double estimatedProbeRows = 0.0,
        int probeRowBytes = 0,
        bool isBatchMode = false,
        bool isHashJoin = false,
        int dop = 1)
    {
        var safeDop = Math.Max(1, dop);
        var requiredPages = isBatchMode ? (isHashJoin ? 128.0 : 384.0) : 128.0;
        var safeRows = Math.Max(1.0, estimatedBuildRows);
        var safeBytes = Math.Max(8, buildRowBytes);
        var rowsPerPage = Math.Max(1.0, Math.Floor(8096.0 / (safeBytes + 2.0)));
        var buildPages = Math.Ceiling(safeRows / rowsPerPage);
        var hashOverheadPages = Math.Ceiling((safeRows * HashEntryOverheadBytes) / CostConstants.PageSizeBytes);
        var probeContribPages = 0.0;
        if (estimatedProbeRows > 0.0 && probeRowBytes > 0)
        {
            var probeRowsPerPage = Math.Max(1.0, Math.Floor(8096.0 / (Math.Max(8, probeRowBytes) + 2.0)));
            var probePages = Math.Ceiling(estimatedProbeRows / probeRowsPerPage);
            probeContribPages = Math.Min(buildPages, probePages);
        }

        var totalBasePages = buildPages + probeContribPages + hashOverheadPages;
        var multiplier = totalBasePages < 384.0 ? 2.0 : 1.25;
        var preferredPages = Math.Max(requiredPages, totalBasePages * multiplier);
        var serialReqKb = requiredPages * 8.0;
        var serialDesKb = preferredPages * 8.0;

        return new MemoryGrantEstimate(
            RequiredKb: serialReqKb * safeDop,
            DesiredKb: serialDesKb + (safeDop - 1) * serialReqKb);
    }

    public static double EstimateSortSpillIo(double actualRows, int avgRowBytes, double grantedMemoryKb, int dop = 1)
    {
        var safeDop = Math.Max(1, dop);
        var perThreadRows = Math.Max(1.0, actualRows / safeDop);
        var safeBytes = Math.Max(8, avgRowBytes);
        var actualPagesPerThread = Math.Max(
            1.0,
            Math.Ceiling((perThreadRows * (safeBytes + CostConstants.SortOverheadBytesPerRow)) / CostConstants.PageSizeBytes));
        var grantedPagesPerThread = Math.Max(2.0, (grantedMemoryKb / safeDop) / 8.0);

        if (actualPagesPerThread <= grantedPagesPerThread)
        {
            return 0.0;
        }

        var passes = Math.Max(1.0, Math.Ceiling(Math.Log(actualPagesPerThread) / Math.Log(grantedPagesPerThread)) - 1.0);
        return CostConstants.SortIoPerPage * actualPagesPerThread * passes * safeDop;
    }

    public static double EstimateHashSpillIo(
        double actualBuildRows,
        int buildRowBytes,
        double actualProbeRows,
        int probeRowBytes,
        double grantedMemoryKb,
        int dop = 1)
    {
        var safeDop = Math.Max(1, dop);
        var grantedBytesPerThread = Math.Max(CostConstants.PageSizeBytes * 16.0, (grantedMemoryKb / safeDop) * 1024.0);
        var actualBuildBytesPerThread = Math.Max(1.0, actualBuildRows / safeDop) * (Math.Max(8, buildRowBytes) + HashEntryOverheadBytes);
        if (actualBuildBytesPerThread <= grantedBytesPerThread)
        {
            return 0.0;
        }

        var availExtents = (grantedBytesPerThread / CostConstants.PageSizeBytes) / 8.0;
        var fanOut = Math.Clamp(Math.Floor(availExtents * 0.6), 2.0, 100.0);
        var spillLevel = Math.Max(1.0, Math.Ceiling(Math.Log(actualBuildBytesPerThread / grantedBytesPerThread) / Math.Log(fanOut)));

        var buildPages = actualBuildBytesPerThread / CostConstants.PageSizeBytes;
        var probePages = (Math.Max(0.0, actualProbeRows / safeDop) * Math.Max(8, probeRowBytes)) / CostConstants.PageSizeBytes;
        return CostConstants.HashSpillIoPerPage * spillLevel * (buildPages + probePages) * safeDop;
    }
}
