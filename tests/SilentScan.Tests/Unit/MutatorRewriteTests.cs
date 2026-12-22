using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class MutatorRewriteTests
{
    private readonly object _arena = new();

    private static TypeInfo Int(byte flags = 0) => TypeInfoConstruction.Init(TdsTypeCode.SqlInt) with { Flags = flags };

    private static TypeInfo SmallInt(byte flags = 0) => TypeInfoConstruction.Init(TdsTypeCode.SmallInt) with { Flags = flags };

    private static TypeInfo Udt(ushort length) => new(TdsTypeCode.UserDefined, 0, length, 0, 0, 0);

    private static FixedColumnValueReference Column() => new("c", 1, ["t"], 2);

    private BoundExpression Identifier(ValueReference value, TypeInfo type) => new(new IdentifierOperator(_arena, type, 0, value));

    private BoundExpression Mutator(TypeInfo type, BoundExpression column) => new(new UdtMultiUpdateOperator(_arena, type, 0, false), column);

    [Fact]
    public void RewriteKeepsALargeMutatorAndClearsItsFirstStateBit()
    {
        var expression = Mutator(Udt(0xffff), Identifier(Column(), Udt(10)));
        var result = MutatorRewrite.Rewrite(expression, new RewriteEnvironment());
        Assert.Same(expression, result);
        Assert.Equal(0, result.Operator.State);
    }

    [Fact]
    public void RewriteKeepsAMutatorOfALargeObjectType() =>
        Assert.Equal(0x6b, MutatorRewrite.Rewrite(Mutator(new TypeInfo(TdsTypeCode.Xml, 0, 4, 0, 0, 0), Identifier(Column(), Int())), new RewriteEnvironment()).Operator.ClassNo);

    [Fact]
    public void RewriteThrowsForATypeOutsideTheTable() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MutatorRewrite.Rewrite(Mutator(new TypeInfo(0x02, 0, 4, 0, 0, 0), Identifier(Column(), Int())), new RewriteEnvironment()));

    [Fact]
    public void RewriteBuildsAnAssignmentToACopyOfTheColumn()
    {
        var value = Column();
        var column = Identifier(value, Udt(10));
        var expression = Mutator(Udt(10), column);
        var environment = new RewriteEnvironment { Needs = false };
        var result = MutatorRewrite.Rewrite(expression, environment);

        var assign = Assert.IsType<AssignOperator>(result.Operator);
        Assert.Equal(0x61, assign.ClassNo);
        Assert.NotSame(column, result.Children[0]);
        Assert.Equal(Udt(10), assign.Type);
        Assert.Equal(1 | 4, assign.State);
        Assert.Null(value.ObjectName);
        Assert.Equal(1, value.ObjectNameDropped);
        var copied = (FixedColumnValueReference)((IdentifierOperator)result.Children[0]!.Operator).Value;
        Assert.Equal(["t"], copied.ObjectName);
        Assert.Equal(0, copied.ObjectNameDropped);
    }

    [Fact]
    public void RewriteLeavesAVariableNameAloneAndMarksItAssigned()
    {
        var variable = new VariableValueReference("@v", 1);
        var result = MutatorRewrite.Rewrite(Mutator(Udt(10), Identifier(variable, Udt(10))), new RewriteEnvironment { Needs = false });
        Assert.Equal(1, variable.VariableBits);
        Assert.Same(variable, ((IdentifierOperator)result.Children[0]!.Operator).Value);
    }

    [Theory]
    [InlineData(0xf8, false)]
    [InlineData(0xfb, false)]
    [InlineData(0x10, true)]
    public void ResolveTypeUsesExactEqualityOnlyForInsertAndUpdate(int queryClass, bool unchanged)
    {
        var source = new BoundExpression(new StubOperator(Int()));
        var assign = new AssignOperator(_arena, BoundOperator.EmptyType, 1, 0);
        var target = Identifier(Column(), SmallInt());
        var node = new BoundExpression(assign, target, source);
        var environment = new RewriteEnvironment { QueryClassNo = queryClass, Needs = false };
        Assert.True(assign.ResolveType(node, environment, true));
        Assert.Equal(unchanged, ReferenceEquals(source, node.Children[1]));
    }

    [Fact]
    public void ResolveTypeCarriesTheNotNullBitFromTheSourceToTheTarget()
    {
        var environment = new RewriteEnvironment { QueryClassNo = 0x10 };
        foreach (var (sourceFlags, targetFlags, expected) in new (byte, byte, byte)[] { (1, 0, 1), (0, 1, 0) })
        {
            var assign = new AssignOperator(_arena, BoundOperator.EmptyType, 1, 0);
            var node = new BoundExpression(assign, Identifier(Column(), Int(targetFlags)), new BoundExpression(new StubOperator(SmallInt(sourceFlags))));
            assign.ResolveType(node, environment, true);
            Assert.Equal(expected, environment.LastPlan!.Value.Target.Flags & 1);
        }
    }

    [Fact]
    public void ResolveTypeTakesCoercibilityFromTheColumnAndGivesItToAnUnconvertedSource()
    {
        var assign = new AssignOperator(_arena, BoundOperator.EmptyType, 1, 0);
        var target = Identifier(Column(), Int());
        target.Operator.Coercibility = 2;
        var source = new BoundExpression(new StubOperator(Int()));
        assign.ResolveType(new BoundExpression(assign, target, source), new RewriteEnvironment { Needs = false }, true);
        Assert.Equal(2, assign.Coercibility);
        Assert.Equal(2, source.Operator.Coercibility);
    }

    [Fact]
    public void ResolveTypeGivesAnUnknownTypeWhenAChildHasNone()
    {
        var assign = new AssignOperator(_arena, BoundOperator.EmptyType, 1, 0);
        var source = new BoundExpression(new StubOperator(BoundOperator.EmptyType));
        var node = new BoundExpression(assign, Identifier(Column(), Int()), source);
        Assert.True(assign.ResolveType(node, new RewriteEnvironment(), true));
        Assert.Equal(TypeInfoConstruction.Init(0), assign.Type);
        Assert.Equal(1, assign.State);
        Assert.Same(source, node.Children[1]);
    }

    [Fact]
    public void ResolveTypeReportsTheCastErrorAndKeepsTheSource()
    {
        var assign = new AssignOperator(_arena, BoundOperator.EmptyType, 1, 0);
        var source = new BoundExpression(new StubOperator(TypeInfoConstruction.Init(TdsTypeCode.UniqueIdentifier)));
        var node = new BoundExpression(assign, Identifier(Column(), Int()), source);
        var environment = new RewriteEnvironment();
        Assert.True(assign.ResolveType(node, environment, true));
        Assert.Equal([206], environment.Errors);
        Assert.Same(source, node.Children[1]);
        Assert.Equal(5, source.Operator.Coercibility);
        Assert.False(assign.ResolveType(node, environment, false));
        Assert.Single(environment.Errors);
    }

    [Theory]
    [InlineData(0, 7u)]
    [InlineData(-1, 7u)]
    [InlineData(3, 3u)]
    public void BuildOverridesTheLineOnlyWithAPositiveOne(int line, uint expected)
    {
        var environment = new RewriteEnvironment { LineContext = new LineNumberContext(true, 1, 2, 2, 7) };
        var result = MutatorRewrite.Build(_arena, Identifier(Column(), Int()), new BoundExpression(new StubOperator(Int())), false, line, 0xf, environment)!;
        Assert.Equal(expected, result.Operator.LineNumber);
        Assert.Equal(0, ((AssignOperator)result.Operator).Marker);
        Assert.Equal(1, result.Operator.State);
        Assert.Equal(5, result.Operator.Coercibility);
    }

    [Fact]
    public void BuildSetsTheMarkerWhenAsked()
    {
        var result = MutatorRewrite.Build(_arena, Identifier(Column(), Int()), new BoundExpression(new StubOperator(Int())), true, 0, 0xf, new RewriteEnvironment())!;
        Assert.Equal(1, ((AssignOperator)result.Operator).Marker);
    }

    [Fact]
    public void BuildCombinesACopyOfTheTargetForACompoundOperator()
    {
        var environment = new RewriteEnvironment();
        var target = Identifier(Column(), Int());
        var source = new BoundExpression(new StubOperator(Int()));
        var result = MutatorRewrite.Build(_arena, target, source, false, 4, 0, environment)!;
        var value = result.Children[1]!;
        Assert.Same(target, result.Children[0]);
        Assert.NotSame(target, value.Children[0]);
        Assert.Same(source, value.Children[1]);
        Assert.Equal(1, value.Operator.CompoundAssignmentMark);
        Assert.Equal(["arithmetic 0 4"], environment.Log);
    }

    [Theory]
    [InlineData(0, "+=")]
    [InlineData(1, "-=")]
    [InlineData(2, "*=")]
    [InlineData(3, "/=")]
    [InlineData(4, "%=")]
    [InlineData(5, "")]
    [InlineData(6, "")]
    [InlineData(7, "&=")]
    [InlineData(8, "|=")]
    [InlineData(9, "^=")]
    [InlineData(10, "")]
    [InlineData(-1, "")]
    public void BuildRejectsACompoundAssignmentOfADefault(int arithmetic, string text)
    {
        var environment = new RewriteEnvironment();
        var source = new BoundExpression(new StubOperator(Int(), 0x83));
        Assert.Null(MutatorRewrite.Build(_arena, Identifier(Column(), Int()), source, false, 2, arithmetic, environment));
        Assert.Equal([$"compound 10708 {text} 2"], environment.Log);
    }

    [Theory]
    [InlineData(false, 1, 2, 2, 7u, 0u)]
    [InlineData(true, 0, 2, 2, 7u, 0u)]
    [InlineData(true, 1, 1, 2, 7u, 0u)]
    [InlineData(true, 1, 2, 1, 7u, 0u)]
    [InlineData(true, 1, 2, 2, 7u, 7u)]
    [InlineData(true, 1, 2, 2, 0x7fffffffu, 0x7fffffffu)]
    [InlineData(true, 1, 2, 2, 0x80000000u, 0xffffffffu)]
    public void LineNumberNeedsEveryContextCondition(bool present, byte a1, byte flags, int mode, uint line, uint expected) =>
        Assert.Equal(expected, new LineNumberContext(present, a1, flags, mode, line).Read());
}
