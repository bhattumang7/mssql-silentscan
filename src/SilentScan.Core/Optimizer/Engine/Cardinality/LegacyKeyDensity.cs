using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class LegacyKeyDensity
{
    private const double ClosenessPercentage = 0.0008;

    public static bool IsRobust(double rows, int steps) =>
        rows >= steps || (rows > 0.0 && rows / steps >= 1.0 - ClosenessPercentage);

    public static double SemiSelectivity(double exposedRows, double otherRows, double exposedRowsPerValue, double otherRowsPerValue) =>
        CardinalityConstants.ClampSelectivity(
            exposedRowsPerValue * Math.Min(exposedRows / exposedRowsPerValue, otherRows / otherRowsPerValue) / exposedRows);

    public static double InnerSelectivity(double leftRows, double rightRows, double leftRowsPerValue, double rightRowsPerValue)
    {
        var smallerDistinct = Math.Min(leftRows / leftRowsPerValue, rightRows / rightRowsPerValue);
        return EngineHistogramJoinWalk.Clamp(leftRowsPerValue * smallerDistinct * rightRowsPerValue / (leftRows * rightRows));
    }
}
