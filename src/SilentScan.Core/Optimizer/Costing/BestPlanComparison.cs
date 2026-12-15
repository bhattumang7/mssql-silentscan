namespace SilentScan.Core.Optimizer.Costing;

public static class BestPlanComparison
{
    public const double Epsilon = 2.220446049250313e-16;

    public static double Clamp(double value)
    {
        if (double.IsNaN(value))
        {
            return 0.0;
        }

        if (value > double.MaxValue)
        {
            return double.MaxValue;
        }

        return value < -double.MaxValue ? -double.MaxValue : value;
    }

    public static bool ReplacesIncumbent(double incumbent, double candidate)
    {
        if (incumbent < candidate && candidate != 0.0)
        {
            var difference = Clamp(candidate - incumbent);
            if (Epsilon < difference)
            {
                return false;
            }
        }

        return true;
    }
}
