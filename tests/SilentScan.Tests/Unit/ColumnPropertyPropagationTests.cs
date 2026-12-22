using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ColumnPropertyPropagationTests
{
    private sealed class Reference(byte kind, uint flags) : PropagatingReference
    {
        public override byte Kind => kind;

        public override uint PropertyFlags => flags;

        public int Secondary { get; init; } = DmlFixtures.Unset;

        public override int SecondaryCode => Secondary;

        public override int DeterminismCode => 11;

        public override int ImpreciseReason => 22;

        public override int NonDeterministicReason => 33;
    }

    [Theory]
    [InlineData(0u, 0, 0, DmlFixtures.Unset)]
    [InlineData(0x10u, 33, 0, 11)]
    [InlineData(0x40u, 0, 22, 11)]
    [InlineData(0x50u, 33, 22, 11)]
    public void FlagsDriveReasons(uint flags, int nonDeterministic, int imprecise, int code)
    {
        var query = DmlFixtures.Query();
        ColumnPropertyPropagation.Propagate(new Reference(0, flags), query, 1);
        Assert.Equal(flags, query.PropertyFlags);
        Assert.Equal(nonDeterministic, query.NonDeterministicReason);
        Assert.Equal(imprecise, query.ImpreciseReason);
        Assert.Equal(code, query.DeterminismCode);
    }

    [Fact]
    public void RecordedCodesAreKept()
    {
        var query = DmlFixtures.Query();
        query.DeterminismCode = 1;
        query.SecondaryCode = 2;
        ColumnPropertyPropagation.Propagate(new Reference(0, 0x50) { Secondary = 5 }, query, 1);
        Assert.Equal(1, query.DeterminismCode);
        Assert.Equal(2, query.SecondaryCode);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(DmlFixtures.Unset, DmlFixtures.Unset)]
    public void SecondaryCodeIsTakenWhenSet(int secondary, int expected)
    {
        var query = DmlFixtures.Query();
        ColumnPropertyPropagation.Propagate(new Reference(0, 0) { Secondary = secondary }, query, 1);
        Assert.Equal(expected, query.SecondaryCode);
    }

    [Fact]
    public void CalculatedWithoutPropertiesWritesEmptyValues()
    {
        var query = DmlFixtures.Query();
        ColumnPropertyPropagation.Propagate(new Reference(1, 0), query, 1);
        Assert.Equal(-1, query.ColumnOrdinal);
        Assert.Equal(0, query.ReferenceByte);
    }

    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(0, 1, false)]
    [InlineData(3, 1, false)]
    [InlineData(1, 2, false)]
    [InlineData(1, null, false)]
    public void CalculatedOwnerCopy(byte flags, int? environment, bool copied)
    {
        var reference = new Reference(1, 0);
        var properties = reference.RequireProperties();
        properties.Flags = flags;
        properties.Ordinal = 4;
        properties.FirstOwnerWord = 5;
        properties.SecondOwnerWord = 6;
        properties.ThirdOwnerWord = 7;
        properties.ThirdOwnerHandle = 8;
        var query = DmlFixtures.Query();
        ColumnPropertyPropagation.Propagate(reference, query, environment);

        Assert.Equal(4, query.ColumnOrdinal);
        Assert.Equal(5, query.FirstOwnerWord);
        Assert.Equal(6, query.SecondOwnerWord);
        Assert.Equal(copied ? 7 : 0, query.ThirdOwnerWord);
        Assert.Equal(copied ? 2 : 0, query.ReferenceByte);
    }

    [Fact]
    public void RecordedOwnersAreKept()
    {
        var reference = new Reference(1, 0);
        var properties = reference.RequireProperties();
        properties.Flags = 1;
        properties.ThirdOwnerWord = 7;
        var query = DmlFixtures.Query();
        query.ColumnOrdinal = 1;
        query.FirstOwnerWord = 2;
        query.SecondOwnerWord = 3;
        query.ThirdOwnerWord = 4;
        ColumnPropertyPropagation.Propagate(reference, query, 1);

        Assert.Equal(1, query.ColumnOrdinal);
        Assert.Equal(2, query.FirstOwnerWord);
        Assert.Equal(3, query.SecondOwnerWord);
        Assert.Equal(4, query.ThirdOwnerWord);
    }

    [Fact]
    public void DefaultPropertiesAreCachedWithUnsetValues()
    {
        var reference = new Reference(1, 0);
        var properties = reference.RequireProperties();
        Assert.Same(properties, reference.RequireProperties());
        Assert.Equal(DmlFixtures.Unset, properties.Code04);
        Assert.Equal(-1, properties.Ordinal);
    }
}
