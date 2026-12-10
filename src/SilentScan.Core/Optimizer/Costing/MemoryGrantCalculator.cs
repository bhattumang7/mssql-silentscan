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
        if (isTopNSort && topN is > 0 and <= 100)
        {
            var rowsPerPage = safeBytes < 8095 ? Math.Max(1.0, Math.Floor(8096.0 / (safeBytes + 2.0))) : 1.0;
            var topReqPages = Math.Floor((topN.Value + 204.0) / 204.0) + Math.Floor((topN.Value + rowsPerPage) / rowsPerPage);
            var topAddPages = Math.Max(1.0, Math.Floor(topReqPages / 20.0));
            var topSerialReqKb = Math.Max(1.0, topReqPages) * 8.0;
            var topSerialDesKb = Math.Max(1.0, topReqPages + topAddPages) * 8.0;
            return new MemoryGrantEstimate(
                RequiredKb: topSerialReqKb * safeDop,
                DesiredKb: topSerialDesKb + (safeDop - 1) * topSerialReqKb);
        }

        var safeRows = Math.Max(1.0, estimatedRows);
        if (isBatchMode)
        {
            const double batchRequiredKb = 3224.0;
            const double batchMinFloorKb = 65536.0;
            var dataKb = Math.Ceiling((safeRows * safeBytes) / 1024.0);
            var batchSerialDesKb = batchRequiredKb + Math.Max(batchMinFloorKb, dataKb * 1.5);
            return new MemoryGrantEstimate(
                RequiredKb: batchRequiredKb * safeDop,
                DesiredKb: batchSerialDesKb + (safeDop - 1) * batchRequiredKb);
        }

        const double requiredPages = 64.0;
        var basePages = Math.Ceiling(safeRows / 204.0)
            + Math.Ceiling((safeRows * safeBytes) / CostConstants.PageSizeBytes);
        var multiplier = basePages >= 384.0 ? 1.25 : 2.0;
        var additionalPages = basePages * multiplier;
        var serialReqKb = requiredPages * 8.0;
        var serialDesKb = (requiredPages + additionalPages) * 8.0;

        return new MemoryGrantEstimate(
            RequiredKb: serialReqKb * safeDop,
            DesiredKb: serialDesKb + (safeDop - 1) * serialReqKb);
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
        var requiredPages = isBatchMode ? (isHashJoin ? 512.0 : 384.0) : 128.0;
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

    public static double EstimateSortSpillIo(double actualRows, int avgRowBytes, double grantedMemoryKb)
    {
        var safeRows = Math.Max(1.0, actualRows);
        var safeBytes = Math.Max(8, avgRowBytes);
        var actualPages = Math.Max(
            1.0,
            Math.Ceiling((safeRows * (safeBytes + CostConstants.SortOverheadBytesPerRow)) / CostConstants.PageSizeBytes));
        var grantedPages = Math.Max(2.0, grantedMemoryKb / 8.0);

        if (actualPages <= grantedPages)
        {
            return 0.0;
        }

        var passes = Math.Max(1.0, Math.Ceiling(Math.Log(actualPages) / Math.Log(grantedPages)) - 1.0);
        return CostConstants.SortIoPerPage * actualPages * passes;
    }

    public static double EstimateHashSpillIo(
        double actualBuildRows,
        int buildRowBytes,
        double actualProbeRows,
        int probeRowBytes,
        double grantedMemoryKb)
    {
        var grantedBytes = Math.Max(CostConstants.PageSizeBytes * 16.0, grantedMemoryKb * 1024.0);
        var actualBuildBytes = Math.Max(1.0, actualBuildRows) * (Math.Max(8, buildRowBytes) + HashEntryOverheadBytes);
        if (actualBuildBytes <= grantedBytes)
        {
            return 0.0;
        }

        var availExtents = (grantedBytes / CostConstants.PageSizeBytes) / 8.0;
        var fanOut = Math.Clamp(Math.Floor(availExtents * 0.6), 2.0, 100.0);
        var spillLevel = Math.Max(1.0, Math.Ceiling(Math.Log(actualBuildBytes / grantedBytes) / Math.Log(fanOut)));

        var buildPages = actualBuildBytes / CostConstants.PageSizeBytes;
        var probePages = (Math.Max(0.0, actualProbeRows) * Math.Max(8, probeRowBytes)) / CostConstants.PageSizeBytes;
        return CostConstants.HashSpillIoPerPage * spillLevel * (buildPages + probePages);
    }
}
