using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

internal static class DmlFixtures
{
    public const int Unset = 0x29c;

    public static QueryOperatorState Query(object? arena = null) => new()
    {
        Arena = arena ?? new object(),
        DeterminismCode = Unset,
        SecondaryCode = Unset,
        ColumnOrdinal = -1,
    };

    public static BoundExpression Node(int classNo, params BoundExpression?[] children) =>
        new(new StubOperator(BoundOperator.EmptyType, classNo), children);
}

internal sealed class DmlTable : TableMetadata
{
    public override void RebindTableVariable(string name)
    {
    }

    public override void AttachSessionObject()
    {
    }

    public override void SetExpression(BoundExpression expression)
    {
    }
}

internal sealed class DmlTableOperator : BoundOperator, ITableOperator
{
    private readonly int _classNo;

    public DmlTableOperator(int classNo, TableMetadata table)
        : base(new object(), EmptyType, 0, 0)
    {
        _classNo = classNo;
        Table = table;
    }

    public override int ClassNo => _classNo;

    public TableMetadata? Table { get; }

    public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) => this;

    public override void AfterCopy(BoundExpression node)
    {
    }
}

public sealed class DmlQueryStateTests
{
    [Theory]
    [InlineData(null, false, false)]
    [InlineData(0, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, false, true)]
    [InlineData(3, false, false)]
    public void RequestClassSelectsPersistAndRepartition(int? requestClass, bool persist, bool repartition)
    {
        var query = new QueryOperatorState
        {
            Arena = new object(),
            DeterminismCode = 0,
            SecondaryCode = 0,
            ColumnOrdinal = 0,
            RequestClass = requestClass,
        };

        Assert.Equal(persist, query.PersistColumn);
        Assert.Equal(repartition, query.Repartitioning);
    }

    [Fact]
    public void NonDeterministicReasonIsFirstWins()
    {
        var query = DmlFixtures.Query();
        query.SetNonDeterministic(7);
        query.SetNonDeterministic(9);
        Assert.Equal(7, query.NonDeterministicReason);
        Assert.Equal(0x10u, query.PropertyFlags);
    }

    [Fact]
    public void ImpreciseReasonIsFirstWins()
    {
        var query = DmlFixtures.Query();
        query.SetImprecise(7);
        query.SetImprecise(9);
        Assert.Equal(7, query.ImpreciseReason);
        Assert.Equal(0x40u, query.PropertyFlags);
    }

    [Theory]
    [InlineData(0xcc, true, false)]
    [InlineData(0xef, true, true)]
    [InlineData(0xce, false, false)]
    [InlineData(0x23, false, false)]
    public void TargetObjectFollowsOperatorClass(int classNo, bool hasTable, bool hasSecond)
    {
        var table = new DmlTable();
        var second = DmlFixtures.Node(1);
        var query = DmlFixtures.Query();
        query.SecondTarget = second;
        query.TargetTable = new DmlTable();
        query.SetTargetObject(new BoundExpression(new DmlTableOperator(classNo, table), DmlFixtures.Node(1), second));

        Assert.Equal(hasTable ? table : null, query.TargetTable);
        Assert.Equal(hasSecond ? second : null, query.SecondTarget);
    }

    [Fact]
    public void ViewAnchorWithOneChildHasNoSecondTarget()
    {
        var query = DmlFixtures.Query();
        query.SetTargetObject(new BoundExpression(new DmlTableOperator(0xef, new DmlTable()), DmlFixtures.Node(1)));
        Assert.Null(query.SecondTarget);
    }
}
