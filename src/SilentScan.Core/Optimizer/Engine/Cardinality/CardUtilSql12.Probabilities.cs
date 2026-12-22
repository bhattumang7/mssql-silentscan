using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static partial class CardUtilSql12
{
    private const int NotEqualKind = 5;

    private const int LessThanKind = 1;

    private const int LessThanOrEqualKind = 3;

    private const int GreaterThanKind = 4;

    private const int GreaterThanOrEqualKind = 6;

    private const int NotEqualAlternateKind = 0x25;

    public static double ProbOr(double first, double second)
    {
        var secondComplement = EngineHistogramJoinWalk.Clamp(MaximumProbability - second);
        var firstComplement = EngineHistogramJoinWalk.Clamp(MaximumProbability - first);
        var neither = EngineHistogramJoinWalk.Clamp(firstComplement * secondComplement);
        var either = EngineHistogramJoinWalk.Clamp(MaximumProbability - neither);
        var larger = second > first ? second : first;
        return larger > either ? larger : either;
    }

    public static double ProbGuessFromCmp(int comparisonKind) => comparisonKind switch
    {
        BinaryEqualKind or EqualKind or NullSafeEqualKind => CardinalityConstants.SelectivityEqual,
        LessThanKind or GreaterThanKind => CardinalityConstants.SelectivityGreaterThan,
        LessThanOrEqualKind or GreaterThanOrEqualKind => CardinalityConstants.SelectivityGreaterOrEqual,
        NotEqualKind or NotEqualAlternateKind => CardinalityConstants.SelectivityNotEqual,
        _ => CardinalityConstants.SelectivityUnknown,
    };

    public static double CardDistinctFromHistogram(double cardinality, double histogramDistinct)
    {
        var floor = cardinality > 1.0 ? 1.0 : cardinality;
        return floor > histogramDistinct ? floor : histogramDistinct;
    }
}
