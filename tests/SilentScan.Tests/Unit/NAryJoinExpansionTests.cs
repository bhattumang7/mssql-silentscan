using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class NAryJoinExpansionTests
{
    [Theory]
    [InlineData(1000, 10, 100, 2)]
    [InlineData(10, 100, 1000, 1)]
    public void TheOrderGrownFromTheSmallestInputIsAddedBesideTheSortedTree(int first, int second, int third, int expressions)
    {
        var options = CardinalityModelOptions.New(170);
        var colRefs = new ColRefTable();
        var memo = new EngineMemo(colRefs) { ExpandNAryJoins = false };
        var type = new SqlType(SqlTypeCategory.Int);
        var columns = new[] { colRefs.AllocateComputed("a", type, false), colRefs.AllocateComputed("b", type, false), colRefs.AllocateComputed("c", type, false) };
        var rows = new[] { first, second, third };
        var inputs = rows.Select((count, index) =>
        {
            RelOp op = new RelConstTableGet(count, EquatableList.Of(columns[index]));
            return (Op: op, GroupId: memo.InsertRelOp(op, options));
        }).ToList();
        var lower = new RelJoin(inputs[0].Op, inputs[1].Op, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(columns[0], columns[1])));
        var upper = new RelJoin(lower, inputs[2].Op, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(columns[1], columns[2])));
        var lowerId = memo.CreateOrGetJoinGroup(inputs[0].GroupId, inputs[1].GroupId, lower, options);
        var rootId = memo.CreateOrGetJoinGroup(lowerId, inputs[2].GroupId, upper, options);

        Assert.True(NAryJoinExpansion.AddAlternatives(memo, inputs, [lower, upper], rootId, options));

        Assert.Equal(expressions, memo.GetGroup(rootId).Expressions.Count);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void AClusterOfThreeInnerJoinedInputsIsAnNAryJoin(int inputs, bool expected)
    {
        var colRefs = new ColRefTable();
        var type = new SqlType(SqlTypeCategory.Int);
        RelOp Input(int index) => new RelConstTableGet(1, EquatableList.Of(colRefs.AllocateComputed("c" + index, type, false)));
        var root = Enumerable.Range(1, inputs - 1)
            .Aggregate(Input(0), (tree, index) => new RelJoin(tree, Input(index), JoinKind.Inner, EquatableList<JoinColPredicate>.Empty));

        Assert.Equal(expected, NAryJoinStarExpansion.HasNAryCluster(root));
    }
}
