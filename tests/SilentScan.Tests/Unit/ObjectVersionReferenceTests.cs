using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ObjectVersionReferenceTests
{
    private sealed class Child(long stamp) : IMetadataObject
    {
        public long VersionStamp => stamp;

        public IMetadataObject? FindChild(int id) => null;
    }

    private sealed class Parent(long stamp, int childId, IMetadataObject? child) : IMetadataObject
    {
        public long VersionStamp => stamp;

        public IMetadataObject? FindChild(int id) => id == childId ? child : null;
    }

    private sealed class Access(int parentId, IMetadataObject? parent) : IMetadataAccess
    {
        public IMetadataObject? Find(int id) => id == parentId ? parent : null;
    }

    private static readonly ObjectVersionReference Reference = new(ChildStamp: 20, ParentId: 1, ChildId: 2, ParentStamp: 10);

    [Fact]
    public void Refresh_ReturnsTheChildWhenBothStampsStillMatch()
    {
        var child = new Child(20);
        Assert.Same(child, Reference.Refresh(new Access(1, new Parent(10, 2, child))));
    }

    [Fact]
    public void Refresh_ReturnsNothingWhenTheParentIsMissing() => Assert.Null(Reference.Refresh(new Access(9, null)));

    [Fact]
    public void Refresh_ReturnsNothingWhenTheParentStampChanged() =>
        Assert.Null(Reference.Refresh(new Access(1, new Parent(11, 2, new Child(20)))));

    [Fact]
    public void Refresh_ReturnsNothingWhenTheChildIsMissing() =>
        Assert.Null(Reference.Refresh(new Access(1, new Parent(10, 3, new Child(20)))));

    [Fact]
    public void Refresh_ReturnsNothingWhenTheChildStampChanged() =>
        Assert.Null(Reference.Refresh(new Access(1, new Parent(10, 2, new Child(21)))));
}
