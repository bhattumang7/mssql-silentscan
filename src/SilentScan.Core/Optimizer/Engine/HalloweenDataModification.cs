namespace SilentScan.Core.Optimizer.Engine;

public sealed record HalloweenTarget(uint DatabaseId, int ObjectId, bool MemoryOptimized);

public static class HalloweenDataModification
{
    public static HalloweenProtection RequiredOfInput(
        HalloweenStatementType statement,
        HalloweenTarget target,
        IReadOnlyList<(uint DatabaseId, int ObjectId)> reads,
        bool traceFlag8692,
        IReadOnlyList<(uint ColumnId, object NewValue)>? writes = null,
        HalloweenMergeInfo? mergeInfo = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(reads);
        var required = new HalloweenProtection();
        if (HalloweenPhaseSeparation.IsNotNeeded(target.MemoryOptimized))
        {
            return required;
        }

        Ask(required, statement, target, reads, writes ?? [], mergeInfo);
        if (traceFlag8692)
        {
            required.State |= HalloweenState.Option04;
        }

        return required.RequiredInSubtree(reads) ? required : new HalloweenProtection();
    }

    private static void Ask(
        HalloweenProtection required,
        HalloweenStatementType statement,
        HalloweenTarget target,
        IReadOnlyList<(uint DatabaseId, int ObjectId)> reads,
        IReadOnlyList<(uint ColumnId, object NewValue)> writes,
        HalloweenMergeInfo? mergeInfo)
    {
        var selfReferencing = reads.Count(read => read.DatabaseId == target.DatabaseId && read.ObjectId == target.ObjectId) >= 2;
        switch (statement)
        {
            case HalloweenStatementType.Insert:
                required.AskInsert(target.DatabaseId, target.ObjectId, exclusiveAccess: false);
                break;
            case HalloweenStatementType.Delete or HalloweenStatementType.Update or HalloweenStatementType.Merge when selfReferencing:
                required.AskArbitrary(target.DatabaseId, target.ObjectId);
                break;
            case HalloweenStatementType.Delete:
                required.AskDelete(target.DatabaseId, target.ObjectId, exclusiveAccess: false);
                break;
            case HalloweenStatementType.Update:
                required.AskUpdate(target.DatabaseId, target.ObjectId, writes, exclusiveAccess: false, mergeInfo);
                break;
            default:
                throw new NotSupportedException("Halloween protection of this statement is not ported.");
        }
    }
}
