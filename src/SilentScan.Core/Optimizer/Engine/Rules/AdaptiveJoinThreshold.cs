namespace SilentScan.Core.Optimizer.Engine.Rules;

public static class AdaptiveJoinThreshold
{
    public static bool CostLinesVerified { get; }

    public const double CardOne = 1.0;

    public const double FloorCardinality = 100.0;

    public const double LowStartCardinality = 10000.0;

    public const double DegenerateDeterminant = 1.0e-6;

    private const double Limit = double.MaxValue;

    public static readonly double CardMax = BitConverter.Int64BitsToDouble(0x5fefffffffcd1186L);

    public static double Solve(double inputCard, Func<double, double> costA, Func<double, double> costB)
    {
        ArgumentNullException.ThrowIfNull(costA);
        ArgumentNullException.ThrowIfNull(costB);

        var x0 = inputCard >= FloorCardinality ? CardOne : LowStartCardinality;
        var a0 = costA(x0);
        var b0 = costB(x0);
        var ac = costA(inputCard);
        var bc = costB(inputCard);

        var dx = Clamp(inputCard - x0);
        var db = Clamp(bc - b0);
        var da = Clamp(ac - a0);
        var determinant = Clamp(Clamp(dx * db) - Clamp(dx * da));
        if (Clamp(Math.Abs(determinant)) <= DegenerateDeterminant)
        {
            return CardOne;
        }

        var aTerm = Clamp(Clamp(a0 * inputCard) - Clamp(ac * x0));
        var bTerm = Clamp(Clamp(b0 * inputCard) - Clamp(bc * x0));
        var numerator = Clamp(Clamp(dx * aTerm) - Clamp(dx * bTerm));
        return Clamp(numerator / determinant);
    }

    public static bool IsValid(double threshold, double buildUpperCard, double buildLowerCard, double rowGoal) =>
        threshold < buildUpperCard
        && threshold > buildLowerCard
        && threshold > CardOne
        && threshold < CardMax
        && !(rowGoal > 0.0 && rowGoal < threshold);

    public static double ScaledOutput(double joinCard, double outerCard, double newOuter)
    {
        var j = Math.Max(joinCard, CardOne);
        var o = Math.Max(outerCard, CardOne);
        var scaled = Clamp(Clamp(newOuter * j) / o);
        return scaled > CardOne ? scaled : CardOne;
    }

    private static double Clamp(double value)
    {
        if (double.IsNaN(value))
        {
            return 0.0;
        }

        if (value > Limit)
        {
            return Limit;
        }

        return value < -Limit ? -Limit : value;
    }
}
