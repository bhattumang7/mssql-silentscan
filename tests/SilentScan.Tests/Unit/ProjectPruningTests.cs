using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ProjectPruningTests
{
    private sealed record Element(ColRefId? Column) : ScalarOp, IColumnOperator;

    private sealed record Projecting(bool HasSequencePayload, int Class) : ScalarOp, ISequencePayloadOperator
    {
        public override int ClassNo => Class;
    }

    private sealed record Named(string Name) : ScalarOp;

    private sealed class Reduction : ProjectReduction
    {
        protected override ScalarOp CreateProject() => new Named("project");

        protected override ScalarOp CreateSequenceProject() => new Named("sequence");
    }

    private sealed class Assembly : ProjectAssembly
    {
        public Dictionary<int, EngineExpr> Pulled { get; } = [];

        protected override EngineExpr PullInto(EngineExpr tree, ColumnExpressionMap map, bool first, bool second)
        {
            foreach (var (id, expression) in Pulled)
            {
                map.Enter(new ColRefId(id), expression);
            }

            return tree;
        }

        protected override ScalarOp CreateElement(ColRefId column) => new Element(column);

        protected override ScalarOp CreateList() => new Named("list");

        protected override ScalarOp CreateProject() => new Named("project");
    }

    private static EngineExpr Node(ScalarOp op, params EngineExpr[] children) => new(op, EquatableList.Of(children));

    private static EngineExpr El(int? id, string value = "v") =>
        Node(new Element(id is { } present ? new ColRefId(present) : null), Node(new Named(value)));

    private static ColRefSet Set(params int[] ids) => ColRefSet.From(ids.Select(id => new ColRefId(id)));

    [Fact]
    public void ElementsAreKeptOrEnteredAndTheFirstDefinitionWins()
    {
        var kept = new List<EngineExpr>();
        var special = El(3, "special");
        var first = El(1, "first");
        var map = new ColumnExpressionMap();
        map.AddProjectElements(Node(new Named("list"), special, first, El(1, "second")), e => ReferenceEquals(e, special), kept);
        Assert.Same(special, Assert.Single(kept));
        Assert.Same(first.Children[0], Assert.Single(map.Entries).Value);

        var target = new ColumnExpressionMap();
        var own = Node(new Named("own"));
        target.Enter(new ColRefId(1), own);
        map.Enter(new ColRefId(2), own);
        target.AppendFrom(map);
        Assert.Same(own, target.Entries[new ColRefId(1)]);
        Assert.Equal(2, target.Entries.Count);
    }

    [Fact]
    public void ElementWithoutColumnThrows() =>
        Assert.Throws<InvalidOperationException>(() =>
            new ColumnExpressionMap().AddProjectElements(Node(new Named("list"), El(null)), _ => false, []));

    [Fact]
    public void ReduceListKeepsRequiredColumns()
    {
        var empty = Node(new Named("list"));
        Assert.Same(empty, ProjectReduction.ReduceList(empty, Set(1)));
        var list = Node(new Named("list"), El(1), El(2), El(null));
        var reduced = ProjectReduction.ReduceList(list, Set(1));
        Assert.Same(list.Children[0], Assert.Single(reduced.Children));
        var full = Node(new Named("list"), El(1));
        Assert.Same(full, ProjectReduction.ReduceList(full, Set(1)));
    }

    [Theory]
    [InlineData(0x1d, "project")]
    [InlineData(0x1e, "sequence")]
    public void ReduceRebuildsWithTheMatchingOperator(int classNo, string expected)
    {
        var expr = Node(new Projecting(false, classNo), Node(new Named("input")), Node(new Named("list"), El(1), El(2)));
        var removed = false;
        var result = new Reduction().Reduce(expr, Set(1), ref removed);
        Assert.Equal(new Named(expected), result!.Operator);
        Assert.Same(expr.Children[0], result.Children[0]);
        Assert.False(removed);
    }

    [Fact]
    public void ReduceUnchangedRemovedOrPayload()
    {
        var removed = false;
        var unchanged = Node(new Projecting(false, 0x1d), Node(new Named("input")), Node(new Named("list"), El(1)));
        Assert.Null(new Reduction().Reduce(unchanged, Set(1), ref removed));
        Assert.Same(unchanged.Children[0], new Reduction().Reduce(unchanged, Set(), ref removed));
        Assert.True(removed);
        var payload = Node(new Projecting(true, 0x1d), Node(new Named("input")), Node(new Named("list"), El(1)));
        Assert.NotNull(new Reduction().Reduce(payload, Set(1), ref removed));
    }

    [Fact]
    public void AssemblyProjectsRequestedMappedColumns()
    {
        var tree = Node(new Named("tree"));
        var assembly = new Assembly();
        assembly.Pulled[2] = Node(new Named("two"));
        assembly.Pulled[1] = Node(new Named("one"));
        Assert.Same(tree, assembly.Pull(tree, null, false, false));
        Assert.Same(tree, assembly.Pull(tree, Set(), false, false));
        Assert.Same(tree, assembly.Pull(tree, Set(9), false, false));
        var result = assembly.Pull(tree, Set(1, 2, 9), false, false);
        Assert.Equal(new Named("project"), result.Operator);
        Assert.Same(tree, result.Children[0]);
        Assert.Equal(2, result.Children[1].ChildCount);
        Assert.Equal(new Element(new ColRefId(1)), result.Children[1].Children[0].Operator);
    }
}
