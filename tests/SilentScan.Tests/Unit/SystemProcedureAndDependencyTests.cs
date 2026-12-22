using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class SystemProcedureAndDependencyTests
{
    private sealed class Filter(ushort databaseId) : SystemProcedureFilter
    {
        protected override ushort RepresentationDatabaseId() => databaseId;
    }

    private static readonly CompiledSourceCaches NoCaches = new(null, null, null, null);

    private static CachedPlanObject Cached(ushort id) => new(id);

    [Fact]
    public void CurrentCacheObjectIsTheFirstPresent()
    {
        Assert.Equal(1, new CompiledSourceCaches(Cached(1), new(Cached(2)), Cached(3), Cached(4)).Current()!.DatabaseId);
        Assert.Equal(2, new CompiledSourceCaches(null, new(Cached(2)), Cached(3), Cached(4)).Current()!.DatabaseId);
        Assert.Equal(3, new CompiledSourceCaches(null, new(null), Cached(3), Cached(4)).Current()!.DatabaseId);
        Assert.Equal(3, new CompiledSourceCaches(null, null, Cached(3), Cached(4)).Current()!.DatabaseId);
        Assert.Equal(4, new CompiledSourceCaches(null, null, null, Cached(4)).Current()!.DatabaseId);
        Assert.Null(NoCaches.Current());
    }

    [Fact]
    public void ResourceDatabaseIsEitherTheCachedOneOrTheCurrentOne()
    {
        Assert.True(new Filter(1).IsInResourceDatabase(new(Cached(0x7fff), null, null, null)));
        Assert.True(new Filter(0x7fff).IsInResourceDatabase(new(Cached(5), null, null, null)));
        Assert.True(new Filter(0x7fff).IsInResourceDatabase(NoCaches));
        Assert.False(new Filter(5).IsInResourceDatabase(NoCaches));
    }

    [Theory]
    [InlineData(10u, 1u, 0u, 0u, true)]
    [InlineData(10u, 0u, 0u, 0u, false)]
    [InlineData(10u, 1u, 10u, 0u, true)]
    [InlineData(10u, 1u, 11u, 0u, false)]
    [InlineData(0u, 1u, 0u, 0u, false)]
    [InlineData(10u, 0x11u, 0u, 0u, false)]
    [InlineData(10u, 1u, 0u, 1u, false)]
    public void SystemProcedureFrameRules(uint objectId, uint marks, uint wanted, uint skip, bool expected) =>
        Assert.Equal(expected, SystemProcedureFilter.InSystemProcedure([new(objectId, marks)], wanted, skip));

    [Fact]
    public void SkippedFramesDoNotUseTheSkipCount() =>
        Assert.True(SystemProcedureFilter.InSystemProcedure([new(0, 0), new(7, 0x10), new(8, 0), new(9, 1)], 9, 1));

    [Fact]
    public void SystemStoredProcedureExcludesOneObject()
    {
        var filter = new Filter(5);
        Assert.False(filter.IsSystemStoredProcedure(NoCaches, null));
        Assert.False(filter.IsSystemStoredProcedure(NoCaches, []));
        Assert.True(filter.IsSystemStoredProcedure(NoCaches, [new(9, 1)]));
        Assert.False(filter.IsSystemStoredProcedure(NoCaches, [new(0xe7a16742, 1)]));
        Assert.True(new Filter(0x7fff).IsSystemStoredProcedure(NoCaches, null));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 8)]
    public void DependenciesAreAppendedInOrder(bool marked, int marks)
    {
        var list = new QueryDependencyList();
        list.Register(1, 2, 3, 4, "n", 5, marked);
        list.Register(6, 7, 8, 9, null, 10, false);
        Assert.Equal(new QueryDependency(1, 3, 2, 0, 4, "n", 5, (byte)marks), list.Items[0]);
        Assert.Equal(6u, list.Items[1].Type);
    }
}
