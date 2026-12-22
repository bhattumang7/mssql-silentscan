using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ProjectionRequestTests
{
    private sealed class Environment : IProjectionEnvironment
    {
        public List<string> Log { get; } = [];

        public ValueReference? CreateReferenceColumn(QueryOperatorState query, ValueReference? column)
        {
            Log.Add($"reference {column!.Name}");
            return column;
        }

        public BoundExpression BuildProjectElement(QueryOperatorState query, ValueReference? column)
        {
            Log.Add($"element {column!.Name}");
            return DmlFixtures.Node(1);
        }

        public ValueReference? ElementColumn(BoundExpression element) => new VariableValueReference("out", 0);

        public BoundOperator CreateProjectList(object arena) => new StubOperator(BoundOperator.EmptyType, 2);

        public BoundExpression BuildProject(object arena, BoundExpression input, BoundExpression projectList, bool flag)
        {
            Log.Add($"project {projectList.Children.Length} {flag}");
            return DmlFixtures.Node(0xce, input, projectList);
        }
    }

    [Fact]
    public void ProjectInputIsReturnedUnchanged()
    {
        var environment = new Environment();
        var input = DmlFixtures.Node(0xce);
        var columns = new List<ValueReference?> { new VariableValueReference("a", 0) };
        Assert.Same(input, ProjectionRequest.Request(input, columns, DmlFixtures.Query(), true, environment));
        Assert.Empty(environment.Log);
    }

    [Fact]
    public void OtherInputGetsProjectAndReplacedColumns()
    {
        var environment = new Environment();
        var columns = new List<ValueReference?> { new VariableValueReference("a", 0), new VariableValueReference("b", 0) };
        var result = ProjectionRequest.Request(DmlFixtures.Node(1), columns, DmlFixtures.Query(), true, environment);

        Assert.Equal(0xce, result.Operator.ClassNo);
        Assert.Equal(["reference a", "element a", "reference b", "element b", "project 2 True"], environment.Log);
        Assert.All(columns, column => Assert.Equal("out", column!.Name));
    }
}
