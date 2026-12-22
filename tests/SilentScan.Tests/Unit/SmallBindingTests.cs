using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ColumnNameLookupTests
{
    [Fact]
    public void AFoundColumnGivesNameLengthAndType()
    {
        var environment = new FakeConvertEnvironment { ColumnName = "ab", ColumnType = new TypeInfo { Xvt = TdsTypeCode.SqlInt } };
        var found = ColumnNameLookup.Find(1, 2, 3, environment.OpenReadOnlyMetadata(), () => throw new InvalidOperationException(), true);
        Assert.Equal((true, "ab", 4, TdsTypeCode.SqlInt), (found.Found, found.Name, found.NameByteLength, found.Type.Xvt));
        Assert.Equal(0, ColumnNameLookup.Find(1, 2, 3, null, () => environment.OpenReadOnlyMetadata(), false).Type.Xvt);
    }

    [Fact]
    public void AMissingColumnGivesAnEmptyName()
    {
        var found = ColumnNameLookup.Find(1, 2, 3, new FakeConvertEnvironment { ColumnExists = false }.OpenReadOnlyMetadata(), () => throw new InvalidOperationException(), true);
        Assert.Equal((false, string.Empty, 0), (found.Found, found.Name, found.NameByteLength));
    }

    [Fact]
    public void ANameLongerThanTheBufferIsRefused()
    {
        Assert.True(ColumnNameLookup.Find(1, 2, 3, new FakeConvertEnvironment { ColumnName = new string('a', 128) }.OpenReadOnlyMetadata(), () => null!, false).Found);
        Assert.Throws<ArgumentOutOfRangeException>(() => ColumnNameLookup.Find(1, 2, 3, new FakeConvertEnvironment { ColumnName = new string('a', 129) }.OpenReadOnlyMetadata(), () => null!, false));
    }
}

public sealed class ParsedObjectNameTests
{
    [Fact]
    public void OnlyASynonymBindingReplacesTheName()
    {
        Assert.Equal("own", ParsedObjectName.Of(null, "own"));
        Assert.Equal("own", ParsedObjectName.Of(new SynonymBinding<string>(1, "target"), "own"));
        Assert.Equal("target", ParsedObjectName.Of(new SynonymBinding<string>(0x4e53, "target"), "own"));
    }
}

public sealed class TableHintClauseCheckTests
{
    private static IReadOnlyList<EngineError> Check(ulong tableClauseFlags, ulong optionClauseFlags)
    {
        var errors = new BindErrors();
        TableHintClauseCheck.Check(tableClauseFlags, optionClauseFlags, "t", errors);
        return errors.Raised;
    }

    [Fact]
    public void AHintInOnlyOneClauseIsReportedForThatDirection()
    {
        var table = Assert.Single(Check(0x40, 0));
        Assert.Equal((8722, 16, 1, "nolock", "WITH", "TABLE HINT"), (table.Number, table.Severity, table.State, table.Arguments[0], table.Arguments[1], table.Arguments[3]));
        var option = Assert.Single(Check(0, 0x20));
        Assert.Equal(("updlock", "TABLE HINT", "WITH"), (option.Arguments[0], option.Arguments[1], option.Arguments[3]));
        Assert.Empty(Check(0x40, 0x40));
    }

    [Theory]
    [InlineData(0x4000000UL)]
    [InlineData(0x20000000UL)]
    [InlineData(0x40000000UL)]
    public void SomeBitsAreNotCompared(ulong bit) => Assert.Empty(Check(bit, 0));

    [Fact]
    public void ReportsFollowTheTableOrder() =>
        Assert.Equal(["nolock", "updlock", "broadcast"], Check(0x1000000060, 0).Select(e => e.Arguments[0]));
}

public sealed class ScalarTreeEntryTests
{
    private sealed class Environment : IScalarTreeEntryEnvironment, IScopeStampTarget
    {
        public ulong AvailableStackBytes { get; init; } = 0x34e20;

        public object? CurrentScope => "scope";

        public List<int> Raised { get; } = [];

        public bool Stamps { get; init; }

        public bool HasInput { get; init; } = true;

        public object? Stamped { get; private set; }

        public void Report(EngineError raised) => Raised.Add(raised.Number);

        public BoundExpression BindOperator(BoundExpression expr, int mode) => new(expr.Operator);

        public bool StampsFirstInput(BoundOperator op) => Stamps;

        public IScopeStampTarget? FirstInput(BoundOperator op) => HasInput ? this : null;

        public void Stamp(object? scope) => Stamped = scope;
    }

    private static BoundExpression Node() => new(new FakeOperator(1));

    [Theory]
    [InlineData(0x34e20, 0)]
    [InlineData(0x34e1f, 1)]
    public void ALowStackRaisesAndStillBinds(ulong bytes, int errors)
    {
        var environment = new Environment { AvailableStackBytes = bytes };
        var node = Node();
        Assert.NotSame(node, ScalarTreeEntry.Bind(node, 0, environment));
        Assert.Equal(errors, environment.Raised.Count(r => r == 440));
    }

    [Theory]
    [InlineData(true, true, "scope")]
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    public void TheFirstInputIsStampedWhenTheOperatorAsks(bool stamps, bool input, string? expected)
    {
        var environment = new Environment { Stamps = stamps, HasInput = input };
        ScalarTreeEntry.Bind(Node(), 0, environment);
        Assert.Equal(expected, environment.Stamped);
    }
}
