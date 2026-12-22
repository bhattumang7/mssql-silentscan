using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal enum ScalarSourceKind
{
    OneSource = 0,
    SeveralSources = 1,
    NoSource = 2,
}

internal readonly record struct ScalarStatsInfo(ScalarSourceKind Kind, int SourceId)
{
    public static ScalarStatsInfo None => new(ScalarSourceKind.NoSource, -1);
}

internal static partial class CardUtilSql12
{
    public const int StackExhaustedError = 8621;

    private const long MinimumStackBytes = 0x18000;

    private const int EqualKind = 2;

    private const int NullSafeEqualKind = 0x42;

    private const int BinaryEqualKind = 0xc0;

    public static bool FEquals(int comparisonKind) => comparisonKind is EqualKind or NullSafeEqualKind or BinaryEqualKind;

    public static ScalarStatsInfo GetChildStatsInfo(
        IReadOnlyList<Func<ScalarStatsInfo>> children,
        long availableStackBytes,
        IEngineErrorSink errors,
        List<ScalarStatsInfo> childStats)
    {
        if (availableStackBytes < MinimumStackBytes)
        {
            errors.Report(new EngineError(StackExhaustedError, 17, 2));
        }

        var derived = children.Select(child => child()).ToList();
        childStats.AddRange(derived);
        return CombineChildStatsInfo(derived);
    }

    public static ScalarStatsInfo CombineChildStatsInfo(IEnumerable<ScalarStatsInfo> children)
    {
        var result = ScalarStatsInfo.None;
        foreach (var child in children)
        {
            if (child.Kind == ScalarSourceKind.OneSource)
            {
                if (result.Kind == ScalarSourceKind.NoSource)
                {
                    result = child;
                }
                else if (child.SourceId != result.SourceId)
                {
                    result = new ScalarStatsInfo(ScalarSourceKind.SeveralSources, -1);
                }
            }
            else if (child.Kind == ScalarSourceKind.SeveralSources)
            {
                result = new ScalarStatsInfo(ScalarSourceKind.SeveralSources, -1);
            }
        }

        return result;
    }
}
