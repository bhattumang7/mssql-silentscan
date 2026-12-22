using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class BinderProjectionGroupingTests
{
    private sealed class Other(int classNo, uint line = 0) : BoundOperator("arena", EmptyType, 0, line)
    {
        public override int ClassNo => classNo;

        public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) => this;

        public override void AfterCopy(BoundExpression node)
        {
        }
    }

    private sealed class Element(object arena, uint line, ComputedValueReference value) : ProjectElementOperator(arena, line, value)
    {
        public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) => this;

        public override void AfterCopy(BoundExpression node)
        {
        }
    }

    private sealed class Projection : IProjectElementEnvironment
    {
        public LineNumberContext LineContext { get; init; }

        public bool Derived { get; init; }

        public ProjectElementOperator CreateProjectElement(object arena, ComputedValueReference value, uint lineNumber) =>
            new Element(arena, lineNumber, value);

        public bool DerivedMarkOf(ValueReference reference) => Derived;

        public uint NextColumnNumber() => 7;
    }

    private sealed class Derived(string name) : ValueReference(name, 0)
    {
        public override byte Kind => 3;
    }

    private static BoundExpression Identifier(ValueReference value, uint line = 0) =>
        new(new IdentifierOperator("arena", BoundOperator.EmptyType, line, value));

    private static FixedColumnValueReference Column(string name) => new(name, 0, ["s", "t"], 0x21);

    private static ComputedValueReference ValueOf(BoundExpression element) => ((ProjectElementOperator)element.Operator).Value;

    [Fact]
    public void SimpleColumnExcludesVariablesAndOtherOperators()
    {
        var column = Column("c");

        Assert.Same(column, ProjectElementBinding.SimpleColumn(Identifier(column)));
        Assert.Null(ProjectElementBinding.SimpleColumn(Identifier(new VariableValueReference("@v", 0))));
        Assert.Null(ProjectElementBinding.SimpleColumn(new BoundExpression(new Other(0x62))));
    }

    [Fact]
    public void UnnamedFixedColumnSuppliesNameQualifierAndFlags()
    {
        var expression = Identifier(Column("c"));

        var element = ProjectElementBinding.Generate("arena", "", expression, 5, new Projection());
        var value = ValueOf(element);

        Assert.Equal("c", value.Name);
        Assert.Equal(["s", "t"], value.Qualifier!);
        Assert.Equal(0x21, value.ColumnFlags);
        Assert.Equal(5, value.CollationWord);
        Assert.Equal(0, value.NameOrigin);
        Assert.Equal(1, value.Kind);
        Assert.Equal(0x8a, element.Operator.ClassNo);
        Assert.Same(element, value.Element);
        Assert.Same(expression, element.Children[0]);
    }

    [Fact]
    public void ExplicitNameKeepsItsNameAndDropsTheColumnFlags()
    {
        var value = ValueOf(ProjectElementBinding.Generate("arena", "alias", Identifier(Column("c")), 0, new Projection()));

        Assert.Equal("alias", value.Name);
        Assert.Equal(0, value.ColumnFlags);
        Assert.Equal(8, value.NameOrigin);
        Assert.Equal(["s", "t"], value.Qualifier!);
    }

    [Theory]
    [InlineData(4, 3)]
    [InlineData(5, null)]
    public void MultiPartColumnUsesLastPartAndPrefix(int count, int? prefix)
    {
        var parts = Enumerable.Range(1, count).Select(n => $"p{n}").ToArray();
        var reference = new MultiPartValueReference("whole", 0, parts);

        var value = ValueOf(ProjectElementBinding.Generate("arena", "", Identifier(reference), 0, new Projection()));

        Assert.Equal($"p{count}", value.Name);
        Assert.Equal(prefix, value.Qualifier?.Count);
    }

    [Fact]
    public void NoExpression()
    {
        var element = ProjectElementBinding.Generate("arena", "", null, 0, new Projection());

        Assert.Null(element.Children[0]);
        Assert.Equal("", ValueOf(element).Name);
    }

    [Theory]
    [InlineData(true, 1, 2, 2, 0x10, 9u)]
    [InlineData(false, 1, 2, 2, 0, 0u)]
    [InlineData(true, 0, 2, 2, 0, 0u)]
    [InlineData(true, 1, 0, 2, 0, 0u)]
    [InlineData(true, 1, 2, 1, 0, 0u)]
    public void ParsingContext(bool context, byte a1, byte statement, int mode, int flag, uint line)
    {
        var environment = new Projection { LineContext = new LineNumberContext(context, a1, statement, mode, 9) };

        var element = ProjectElementBinding.Generate("arena", "x", null, 0, environment);

        Assert.Equal(flag, ValueOf(element).NameFlags);
        Assert.Equal(line, element.Operator.LineNumber);
    }

    private static (ComputedValueReference Value, BoundExpression Child) Decorated(BoundExpression expression, string name, Projection environment)
    {
        var element = ProjectElementBinding.Generate("arena", name, expression, 0, environment);
        ProjectElementBinding.Decorate((ProjectElementOperator)element.Operator, element, environment);
        return (ValueOf(element), expression);
    }

    [Fact]
    public void DecorationMarksExpressionsAndClearsTheirName()
    {
        var computed = Decorated(new BoundExpression(new Other(1)), "", new Projection()).Value;
        var constant = Decorated(new BoundExpression(new Other(0x62)), "", new Projection()).Value;

        Assert.Equal(1, computed.ElementFlags);
        Assert.Equal(7u, computed.Number);
        Assert.Equal("", computed.Name);
        Assert.Equal(1, constant.ElementFlags);
        Assert.Equal("alias", Decorated(new BoundExpression(new Other(1)), "alias", new Projection()).Value.Name);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void DecorationFollowsTheDerivedMark(bool derived, int expected)
    {
        var value = Decorated(Identifier(new Derived("d")), "", new Projection { Derived = derived }).Value;

        Assert.Equal(expected, value.ElementFlags);
    }

    [Theory]
    [InlineData(0, "old")]
    [InlineData(0x40000, "old")]
    [InlineData(1, "c")]
    public void ColumnNameIsInheritedForOtherColumnFlags(int flags, string expected)
    {
        var value = ValueOf(ProjectElementBinding.Generate("arena", "old", Identifier(Column("c")), 0, new Projection()));
        value.ColumnFlags = flags;

        ProjectElementBinding.UpdateColumnName(value);

        Assert.Equal(expected, value.Name);
    }

    [Fact]
    public void NameWithoutOriginIsClearedOnlyForNonConstants()
    {
        var environment = new Projection();
        var constant = ValueOf(ProjectElementBinding.Generate("arena", "", new BoundExpression(new Other(0x62)), 0, environment));
        constant.Name = "kept";

        ProjectElementBinding.UpdateColumnName(constant);

        Assert.Equal("kept", constant.Name);
    }

    private sealed class Grouping : IGroupingEnvironment
    {
        public bool UdfInliningGroupByFixActive { get; init; }

        public bool SessionGroupByFixBit { get; init; }

        public GroupingBindScope? Scope { get; init; }

        public IReadOnlyList<ValueReference>? List { get; init; }

        public ValueReference? Projected { get; init; }

        public bool Matches { get; init; }

        public bool Below { get; init; }

        public List<EngineError> Errors { get; } = [];

        public GroupingBindScope? ScopeOf(ValueReference reference) => Scope;

        public IReadOnlyList<ValueReference>? GroupByListOf(BoundOperator groupBy) => List;

        public ValueReference? FindInProjectList(BoundExpression projectList, BoundExpression expression) => Projected;

        public bool AlgebraicallyMatches(BoundExpression expression, BoundExpression candidate) => Matches;

        public bool ChecksGroupingBelow(BoundOperator child) => Below;

        public string ObjectNameOf(ValueReference reference) => "t";

        public void Report(EngineError raised) => Errors.Add(raised);
    }

    private static GroupingBindScope Scope(int kind) => new()
    {
        ClauseKind = kind,
        GroupingExpression = new BoundExpression(new Other(1), new BoundExpression(new Other(1)), new BoundExpression(new Other(1))),
        Byte70 = 1,
    };

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(true, 0, true)]
    [InlineData(false, 1, true)]
    public void InvalidGrouping(bool qword, byte flag, bool expected) =>
        Assert.Equal(expected, GroupingChecks.IsInvalidGrouping(new GroupingBindScope { HasQword68 = qword, Byte70 = flag }));

    [Theory]
    [InlineData(2, 8120)]
    [InlineData(7, 8121)]
    [InlineData(8, 8127)]
    [InlineData(3, null)]
    [InlineData(9, null)]
    public void ErrorByClause(int kind, int? number)
    {
        var environment = new Grouping { Scope = Scope(kind) };

        GroupingChecks.Check(environment.Scope!, Identifier(Column("c"), 4), environment);

        Assert.Equal(number, environment.Errors.Count == 0 ? null : environment.Errors[0].Number);
        if (number is { } expected)
        {
            Assert.Equal(new EngineError(expected, 16, 1, "t", "c") { Line = 4 }, environment.Errors[0]);
        }
    }

    [Fact]
    public void NoErrorWhenValidOrUngroupedOrFound()
    {
        var expression = Identifier(Column("c"));
        var valid = new Grouping { Scope = Scope(2) };
        GroupingChecks.Check(new GroupingBindScope(), expression, valid);
        var ungrouped = new Grouping { Scope = new GroupingBindScope { ClauseKind = 2 } };
        GroupingChecks.ReportErrors(expression, ungrouped);
        var unscoped = new Grouping();
        GroupingChecks.ReportErrors(expression, unscoped);
        var projected = new Grouping { Scope = Scope(2), Projected = Column("c") };
        GroupingChecks.ReportErrors(expression, projected);

        Assert.Empty(valid.Errors);
        Assert.Empty(ungrouped.Errors);
        Assert.Empty(unscoped.Errors);
        Assert.Empty(projected.Errors);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void GroupByListIsSearchedByElementExpression(bool matches, int errors)
    {
        var item = ValueOf(ProjectElementBinding.Generate("arena", "g", new BoundExpression(new Other(1)), 0, new Projection()));
        var environment = new Grouping { Scope = Scope(2), List = [item], Matches = matches };

        GroupingChecks.ReportErrors(Identifier(Column("c")), environment);

        Assert.Equal(errors, environment.Errors.Count);
    }

    [Theory]
    [InlineData(0x5b, true, false, false, 0)]
    [InlineData(0x5c, true, false, false, 0)]
    [InlineData(1, true, false, false, 1)]
    [InlineData(1, false, false, false, 0)]
    [InlineData(1, false, true, true, 1)]
    [InlineData(1, false, true, false, 0)]
    [InlineData(1, false, false, true, 0)]
    public void Descent(int classNo, bool below, bool feature, bool session, int errors)
    {
        var environment = new Grouping { Scope = Scope(2), Below = below, UdfInliningGroupByFixActive = feature, SessionGroupByFixBit = session };

        GroupingChecks.ReportErrors(new BoundExpression(new Other(classNo), Identifier(Column("c")), null), environment);

        Assert.Equal(errors, environment.Errors.Count);
    }

    private sealed class Registration : IGroupingColumnEnvironment
    {
        public List<ValueReference> Marked { get; } = [];

        public ValueReference RegistrationKeyOf(ValueReference reference) => reference;

        public void MarkRepeated(ValueReference reference) => Marked.Add(reference);
    }

    [Fact]
    public void RegisteringAColumnTwiceMarksIt()
    {
        var registry = new GroupingColumnRegistry();
        var environment = new Registration();
        var column = Column("c");

        registry.Register(column, 1, environment);
        Assert.False(registry.UseOf(column)!.Repeated);
        Assert.Equal(2u, registry.UseOf(column)!.Positions);
        registry.Register(column, 33, environment);
        registry.Register(column, 2, environment);

        Assert.True(registry.UseOf(column)!.Repeated);
        Assert.Equal(6u, registry.UseOf(column)!.Positions);
        Assert.Equal(2, environment.Marked.Count);
        Assert.Null(registry.UseOf(Column("c")));
    }
}
