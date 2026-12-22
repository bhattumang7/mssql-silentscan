namespace SilentScan.Core.Optimizer.Ir;

public enum MultiPartTargetOutcome
{
    Unchanged = 0,
    QualifiedColumn = 1,
    PropertyUpdate = 2,
    BothReadingsBind = 3,
    CannotBeBound = 4,
    CannotBeBoundAfterErrors = 5,
}

public readonly record struct MultiPartReading(bool Binds, int Depth);

public static class MultiPartSetTarget
{
    public const int AmbiguousDepth = -1;

    public const int MaxQualifiedParts = 4;

    public const int BothReadingsBindError = 326;

    public const int CannotBeBoundError = 4104;

    public const int CannotBeBoundAfterErrorsError = 200;

    public static MultiPartTargetOutcome Decide(int parts, MultiPartReading property, MultiPartReading qualified, bool queryHasErrorsAfterOwnBind)
    {
        if (property.Depth == AmbiguousDepth)
        {
            return MultiPartTargetOutcome.Unchanged;
        }

        var tryQualified = parts <= MaxQualifiedParts;
        if (tryQualified && qualified.Depth == AmbiguousDepth)
        {
            return MultiPartTargetOutcome.Unchanged;
        }

        var qualifiedBinds = tryQualified && qualified.Binds;
        var bound = (property.Binds ? 1 : 0) + (qualifiedBinds ? 1 : 0);
        if (bound == 1)
        {
            return qualifiedBinds ? MultiPartTargetOutcome.QualifiedColumn : MultiPartTargetOutcome.PropertyUpdate;
        }

        if (bound == 2)
        {
            return MultiPartTargetOutcome.BothReadingsBind;
        }

        var qualifiedDepth = tryQualified ? qualified.Depth : 0;
        if (property.Depth == qualifiedDepth)
        {
            return MultiPartTargetOutcome.CannotBeBound;
        }

        if (property.Depth > qualifiedDepth)
        {
            return MultiPartTargetOutcome.PropertyUpdate;
        }

        return queryHasErrorsAfterOwnBind ? MultiPartTargetOutcome.CannotBeBoundAfterErrors : MultiPartTargetOutcome.CannotBeBound;
    }

    public static int? ErrorOf(MultiPartTargetOutcome outcome) => outcome switch
    {
        MultiPartTargetOutcome.BothReadingsBind => BothReadingsBindError,
        MultiPartTargetOutcome.CannotBeBound => CannotBeBoundError,
        MultiPartTargetOutcome.CannotBeBoundAfterErrors => CannotBeBoundAfterErrorsError,
        _ => null,
    };
}
