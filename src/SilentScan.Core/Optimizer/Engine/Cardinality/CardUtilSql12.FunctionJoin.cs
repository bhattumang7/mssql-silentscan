namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal interface IFunctionJoinSide<THistogram>
    where THistogram : class
{
    int StatisticsType { get; }

    bool SupportsJoinEstimation { get; }

    bool CanBuildHistogram { get; }

    THistogram? FunctionColumnHistogram();

    THistogram? CollectionHistogram(bool extended);

    THistogram? BuildHistogram(bool extended, uint estimationFlags);
}

internal static partial class CardUtilSql12
{
    private const int NoColumnStatisticsType = 2;

    private const uint ExtendedForBothSides = 0x80;

    public static bool TryGetHistogramsForFunctionComparisonJoin<THistogram>(
        IReadOnlyList<IFunctionJoinSide<THistogram>> sides,
        IReadOnlyList<bool> extendedRequested,
        uint estimationFlags,
        int functionSide,
        bool continueOnFailure,
        THistogram?[] histograms,
        out THistogram? functionHistogram)
        where THistogram : class
    {
        functionHistogram = null;
        var side = sides[functionSide];
        if (side.StatisticsType != NoColumnStatisticsType && side.SupportsJoinEstimation)
        {
            functionHistogram = side.FunctionColumnHistogram();
        }

        var succeeded = true;
        for (var i = 0; i < 2; i++)
        {
            var extended = extendedRequested[i] || (estimationFlags & ExtendedForBothSides) != 0;
            if (i == functionSide && functionHistogram is not null)
            {
                histograms[i] = sides[i].CollectionHistogram(extended);
            }
            else
            {
                histograms[i] = sides[i].CanBuildHistogram ? sides[i].BuildHistogram(extended, estimationFlags) : null;
            }

            if (histograms[i] is null)
            {
                succeeded = false;
                if (i == functionSide || !continueOnFailure)
                {
                    break;
                }
            }
        }

        return succeeded;
    }
}
