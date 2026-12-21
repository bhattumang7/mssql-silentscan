namespace SilentScan.Core.Optimizer.Ir;

public interface IMetadataAccess
{
    IMetadataObject? Find(int id);
}

public interface IMetadataObject
{
    long VersionStamp { get; }

    IMetadataObject? FindChild(int id);
}

public readonly record struct ObjectVersionReference(long ChildStamp, int ParentId, int ChildId, long ParentStamp)
{
    public IMetadataObject? Refresh(IMetadataAccess access)
    {
        var parent = access.Find(ParentId);
        if (parent is null || parent.VersionStamp != ParentStamp)
        {
            return null;
        }

        var child = parent.FindChild(ChildId);
        return child is not null && child.VersionStamp == ChildStamp ? child : null;
    }
}
