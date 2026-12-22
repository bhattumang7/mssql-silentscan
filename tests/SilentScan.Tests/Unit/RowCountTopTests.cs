using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class RowCountTopTests
{
    private sealed class Environment(SetOptionState options) : IRowCountTopEnvironment
    {
        public SetOptionState Options { get; } = options;

        public bool Copied { get; private set; }

        public IReadOnlyList<object> CopySortColumns(IReadOnlyList<object> sortColumns, object arena)
        {
            Copied = true;
            return [.. sortColumns];
        }

        public BoundExpression BuildBigIntZero(object arena) => DmlFixtures.Node(0x62);
    }

    private static readonly SetOptionState Old = new(0, 0, 0, false, 0, 100);

    [Theory]
    [InlineData(0x80000u, 0x80000u, 0L, false, 0u, 160, true)]
    [InlineData(0x80000u, 0x80000u, -1L, false, 0u, 160, true)]
    [InlineData(0x80000u, 0x80000u, 1L, false, 0u, 160, false)]
    [InlineData(0x80000u, 0x80000u, 1L, false, 0u, 109, true)]
    [InlineData(0x80000u, 0x80000u, 1L, false, 0u, 110, false)]
    [InlineData(0x80000u, 0u, 0L, true, 0x80000u, 160, false)]
    [InlineData(0u, 0u, 0L, true, 0x80000u, 160, true)]
    [InlineData(0u, 0u, 0L, false, 0x80000u, 160, false)]
    [InlineData(0u, 0x80000u, 0L, true, 0u, 160, false)]
    [InlineData(0u, 0x80000u, 0L, false, 0u, 160, true)]
    public void OptionsDecide(uint mask, uint values, long limit, bool statement, uint database, int level, bool expected) =>
        Assert.Equal(expected, RowCountTop.EnabledByOptions(new SetOptionState(mask, values, limit, statement, database, level)));

    [Theory]
    [InlineData(0, 0, null, null, false, false, 1, true)]
    [InlineData(0x10, 0, null, null, false, false, 1, false)]
    [InlineData(0xef, 0, null, null, false, false, 1, true)]
    [InlineData(0, 1, null, null, false, false, 1, false)]
    [InlineData(0, 2, null, null, false, false, 1, true)]
    [InlineData(0, 0, 0x200u, null, false, false, 1, false)]
    [InlineData(0, 0, 0x100u, null, false, false, 1, true)]
    [InlineData(0, 0, null, 1, false, false, 1, false)]
    [InlineData(0, 0, null, 2, false, false, 1, false)]
    [InlineData(0, 0, null, 3, false, false, 1, true)]
    [InlineData(0, 0, null, null, true, false, 1, false)]
    [InlineData(0, 0, null, null, false, true, 1, false)]
    [InlineData(0, 0, null, null, false, false, 0xd1, false)]
    public void QueryStateDecides(byte option, byte context, uint? hint, int? request, bool linked, bool contextLinked, int inputClass, bool expected)
    {
        var query = new QueryOperatorState
        {
            Arena = new object(),
            DeterminismCode = 0,
            SecondaryCode = 0,
            ColumnOrdinal = 0,
            OptionByte = option,
            ContextByte = context,
            HintWord = hint,
            RequestClass = request,
            HasLinkedObject = linked,
            HasContextLinkedObject = contextLinked,
        };

        Assert.Equal(expected, RowCountTop.Needed(query, DmlFixtures.Node(inputClass), Old));
    }

    [Fact]
    public void NeededWrapsInputInTop()
    {
        var environment = new Environment(Old);
        var input = DmlFixtures.Node(1);
        var result = RowCountTop.AddIfNeeded(DmlFixtures.Query(), input, [new object()], environment);
        var top = Assert.IsType<RowCountTopOperator>(result.Added!.Operator);

        Assert.True(environment.Copied);
        Assert.Equal(0xd2, top.ClassNo);
        Assert.Equal(4, top.ArgumentFlags);
        Assert.Same(input, result.Added.Children[0]);
        Assert.Null(result.Added.Children[2]);
        Assert.Same(result.Added, result.Expression);
    }

    [Fact]
    public void MissingSortColumnsAreNotCopied()
    {
        var environment = new Environment(Old);
        var result = RowCountTop.AddIfNeeded(DmlFixtures.Query(), DmlFixtures.Node(1), null, environment);
        Assert.False(environment.Copied);
        Assert.Null(((RowCountTopOperator)result.Added!.Operator).SortColumns);
    }

    [Fact]
    public void NotNeededReturnsInput()
    {
        var input = DmlFixtures.Node(1);
        var result = RowCountTop.AddIfNeeded(DmlFixtures.Query(), input, null, new Environment(Old with { CompatibilityLevel = 160 }));
        Assert.Same(input, result.Expression);
        Assert.Null(result.Added);
    }
}
