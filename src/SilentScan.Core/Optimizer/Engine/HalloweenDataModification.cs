namespace SilentScan.Core.Optimizer.Engine;

public sealed record HalloweenTarget(uint DatabaseId, int ObjectId, bool MemoryOptimized);

public static class HalloweenDataModification
{
    public static HalloweenProtection RequiredOfInput(
        HalloweenStatementType statement,
        HalloweenTarget target,
        IReadOnlyList<(uint DatabaseId, int ObjectId)> reads,
        bool traceFlag8692)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(reads);
        var required = new HalloweenProtection();
        if (HalloweenPhaseSeparation.IsNotNeeded(target.MemoryOptimized))
        {
            return required;
        }

        Ask(required, statement, target, reads);
        if (traceFlag8692)
        {
            required.State |= HalloweenState.Option04;
        }

        return required.RequiredInSubtree(reads) ? required : new HalloweenProtection();
    }

    private static void Ask(HalloweenProtection required, HalloweenStatementType statement, HalloweenTarget target, IReadOnlyList<(uint DatabaseId, int ObjectId)> reads)
    {
        switch (statement)
        {
            case HalloweenStatementType.Insert:
                required.AskInsert(target.DatabaseId, target.ObjectId, exclusiveAccess: false);
                break;
            case HalloweenStatementType.Delete when reads.Count(read => read.DatabaseId == target.DatabaseId && read.ObjectId == target.ObjectId) >= 2:
                required.AskArbitrary(target.DatabaseId, target.ObjectId);
                break;
            case HalloweenStatementType.Delete:
                required.AskDelete(target.DatabaseId, target.ObjectId, exclusiveAccess: false);
                break;
            default:
                throw new NotSupportedException("Halloween protection of UPDATE and MERGE is not ported.");
        }
    }
}
