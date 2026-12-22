using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public class CteNameLookupTests
{
    private static QualifiedName Name(params string[] parts) => new(new EquatableList<string>(parts));

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void NamesCompareByPart()
    {
        Assert.False(CteNameLookup.NamesEqual(Name("a"), null, Same));
        Assert.False(CteNameLookup.NamesEqual(Name("a"), Name("a", "b"), Same));
        Assert.True(CteNameLookup.NamesEqual(Name("", "a"), Name("", "A"), Same));
        Assert.False(CteNameLookup.NamesEqual(Name(""), Name("x"), Same));
        Assert.False(CteNameLookup.NamesEqual(Name("x"), Name(""), Same));
        Assert.False(CteNameLookup.NamesEqual(Name("x"), Name("y"), Same));
    }

    [Fact]
    public void OnlyOnePartNamesMatch()
    {
        var entries = new[] { new CteEntry(Name("b")), new CteEntry(Name("a")) };
        Assert.Same(entries[1], CteNameLookup.FindInList(entries, Name("a"), Same));
        Assert.Null(CteNameLookup.FindInList(entries, Name("dbo", "a"), Same));
        Assert.Null(CteNameLookup.FindInList(entries, null, Same));
        Assert.Null(CteNameLookup.FindInList(entries, Name("c"), Same));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void ThreeScopeLevelsAreSearched(int depth, bool found)
    {
        var scope = new CteScope([new CteEntry(Name("a"))], null);
        for (var i = 1; i < depth; i++)
        {
            scope = new CteScope([], scope);
        }

        Assert.Equal(found, CteNameLookup.Resolve(scope, [], Name("a"), Same) is not null);
        Assert.NotNull(CteNameLookup.Resolve(scope, [new CteEntry(Name("a"))], Name("a"), Same));
    }
}

public class RecursiveColumnBindingTests
{
    private sealed class Column(byte typeCode, bool accepts) : ValueReference("c", 0)
    {
        private byte _type = typeCode;

        public override byte Kind => ColumnValueReference.ColumnKind;

        public override ColumnTypeDescriptor TypeDescriptor => new(_type, 0xff);

        public override bool AcceptsAssignedType => accepts;

        public override bool Nullability => true;

        public override int CollationValue => 8;

        public byte ColumnFlags { get; init; } = 0xff;

        public override byte TypeColumnFlags => ColumnFlags;

        public override void AssignType(byte typeCode, bool nullable) => _type = typeCode;

        public override ColumnTypeDescriptor BuildType(bool nullable) => TypeDescriptor;
    }

    [Theory]
    [InlineData(0, false, 1)]
    [InlineData(0, true, 0)]
    [InlineData(0x38, false, 0)]
    public void UntypedAnchorColumnRaisesUnlessQueryAlreadyFailed(byte type, bool failed, int errors)
    {
        var counter = 0;
        var raised = new BindErrors();
        RecursiveColumnBinding.Bind([new Column(type, false)], () => failed, () => 1, raised, ref counter);
        Assert.Equal(errors, raised.Raised.Count);
        if (errors == 1)
        {
            Assert.Equal(new EngineError(11502, 16, 11), raised.Raised[0]);
        }
    }

    [Theory]
    [InlineData(0x1f, true, 0x38)]
    [InlineData(0x1f, false, 0x1f)]
    [InlineData(0x30, true, 0x30)]
    public void NullTypedColumnBecomesInt(byte type, bool accepts, byte expected)
    {
        var counter = 10;
        var set = RecursiveColumnBinding.Bind([new Column(type, accepts)], () => false, () => 1, new BindErrors(), ref counter);
        Assert.Equal(expected, set.Recursive[0].Type.TypeCode);
        Assert.Equal((byte)0xfe, set.Recursive[0].Type.FlagByte);
        Assert.Equal((11, 12, 12), (set.Recursive[0].Id, set.Working[0].Id, counter));
        Assert.Equal((byte)4, set.Recursive[0].ColumnFlags);
    }

    [Fact]
    public void ColumnFlagIsCopiedOnlyWhenSet()
    {
        var counter = 0;
        var set = RecursiveColumnBinding.Bind([new Column(0x38, false) { ColumnFlags = 0xfb }], () => false, () => 1, new BindErrors(), ref counter);
        Assert.Equal((byte)0, set.Working[0].ColumnFlags);
    }
}
