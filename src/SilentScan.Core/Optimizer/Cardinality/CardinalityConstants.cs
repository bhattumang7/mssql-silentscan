namespace SilentScan.Core.Optimizer.Cardinality;

public static class CardinalityConstants
{
    public const double SelectivityGreaterThan = (double)0.3f;

    public const double SelectivityGreaterOrEqual = (double)0.3f;

    public const double SelectivityEqual = (double)0.1f;

    public const double SelectivityNotEqual = (double)0.9f;

    public const double SelectivityUnknown = (double)0.3f;

    public const double SelectivityLike = (double)0.09f;

    public const double BitEqual = 0.5;

    public const double NullableBitEqual = 0.33;

    public const double DefaultTopVariableRows = 100.0;

    public const double LegacyMstvfRows = 1.0;

    public const double NewMstvfRows = 100.0;

    public const double MinRowEstimate = 1.0;

    public static double ClampSelectivity(double selectivity)
    {
        if (double.IsNaN(selectivity))
        {
            return 0.0;
        }

        return Math.Clamp(selectivity, 0.0, 1.0);
    }

    public static double ApplyRowFloor(double rows, bool disableOneRowFloor)
    {
        if (double.IsNaN(rows) || rows <= 0.0)
        {
            return disableOneRowFloor ? 0.0 : MinRowEstimate;
        }

        return disableOneRowFloor ? rows : Math.Max(MinRowEstimate, rows);
    }
}
