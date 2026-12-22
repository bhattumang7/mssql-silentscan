namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ExecutionFrame(uint ObjectId, uint Marks);

public sealed record CachedPlanObject(ushort DatabaseId);

public sealed record CachedPlanHolder(CachedPlanObject? Plan);

public sealed record CompiledSourceCaches(CachedPlanObject? Active, CachedPlanHolder? Holder, CachedPlanObject? Prepared, CachedPlanObject? Fallback)
{
    public CachedPlanObject? Current() => Active ?? Holder?.Plan ?? Prepared ?? Fallback;
}

public abstract class SystemProcedureFilter
{
    private const ushort ResourceDatabaseId = 0x7fff;

    private const uint SystemProcedureMark = 1;

    private const uint SkippedFrameMark = 0x10;

    private const uint ExcludedObjectId = 0xe7a16742;

    protected abstract ushort RepresentationDatabaseId();

    public static bool InSystemProcedure(IReadOnlyList<ExecutionFrame> innermostFirst, uint objectId, uint framesToSkip)
    {
        var skip = framesToSkip;
        foreach (var frame in innermostFirst)
        {
            if (frame.ObjectId == 0 || (frame.Marks & SkippedFrameMark) != 0)
            {
                continue;
            }

            if (skip == 0)
            {
                return (frame.Marks & SystemProcedureMark) != 0 && (objectId == 0 || objectId == frame.ObjectId);
            }

            skip--;
        }

        return false;
    }

    public bool IsInResourceDatabase(CompiledSourceCaches source) =>
        source.Current() is { DatabaseId: ResourceDatabaseId } || RepresentationDatabaseId() == ResourceDatabaseId;

    public bool IsSystemStoredProcedure(CompiledSourceCaches source, IReadOnlyList<ExecutionFrame>? innermostFirst)
    {
        if (IsInResourceDatabase(source))
        {
            return true;
        }

        return innermostFirst is not null
            && InSystemProcedure(innermostFirst, 0, 0)
            && !InSystemProcedure(innermostFirst, ExcludedObjectId, 0);
    }
}
