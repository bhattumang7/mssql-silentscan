using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ScalarTreeTests
{
    private sealed class Udt : UdtBinaryTypeDerivation
    {
        public bool Allowed { get; init; } = true;

        public bool CastSucceeds { get; init; } = true;

        public List<(byte Udt, byte Other)> Checks { get; } = [];

        public List<int> Casts { get; } = [];

        protected override bool CheckUdtOperator(TypeInfo udtType, TypeInfo otherType)
        {
            Checks.Add((udtType.Xvt, otherType.Xvt));
            return Allowed;
        }

        protected override bool TryCastOperand(int index, AlgTypeInfo target, bool raise)
        {
            Casts.Add(index);
            return CastSucceeds;
        }
    }

    private static readonly TypeInfo User = new(TdsTypeCode.UserDefined, 0, 0, 0, 0, 0);

    private static readonly TypeInfo Text = new(TdsTypeCode.VarChar, 0, 1, 0, 0, 0);

    [Fact]
    public void TheOtherOperandIsCastToTheUdt()
    {
        var first = new Udt();
        Assert.Equal(new UdtBinaryDerivation(true, 0, true), first.Derive(User, Text, true));
        Assert.Equal([1], first.Casts);
        var second = new Udt();
        second.Derive(Text, User, true);
        Assert.Equal([0], second.Casts);
        Assert.Equal([(TdsTypeCode.UserDefined, TdsTypeCode.VarChar)], second.Checks);
        Assert.False(new Udt { CastSucceeds = false }.Derive(User, Text, true).Succeeded);
    }

    [Theory]
    [InlineData(true, true, 403)]
    [InlineData(false, false, 0)]
    public void ARefusedUdtOperator(bool raise, bool succeeded, int error)
    {
        var result = new Udt { Allowed = false }.Derive(User, Text, raise);
        Assert.Equal(new UdtBinaryDerivation(succeeded, error, succeeded), result);
    }

    private sealed class Node(string name, List<(string Name, bool Raise)> log, bool succeeds, params ScalarTreeNode?[] children) : ScalarTreeNode
    {
        public override IReadOnlyList<ScalarTreeNode?> Children => children;

        public override bool DeriveType(bool raise)
        {
            log.Add((name, raise));
            return succeeds;
        }
    }

    [Fact]
    public void ChildrenAreDerivedFirstAndRaiseWhileOnlyTheTopFollowsTheCaller()
    {
        var log = new List<(string, bool)>();
        var tree = new Node("top", log, true, new Node("a", log, true), null, new Node("b", log, true));
        Assert.True(ScalarTreeTypeDerivation.Derive(tree, false, false));
        Assert.Equal([("a", true), ("b", true), ("top", false)], log);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    public void DerivedNodesAreSkippedUnlessForced(bool force, bool raise, int calls)
    {
        var log = new List<(string, bool)>();
        var tree = new Node("top", log, true) { TypeDerived = true };
        Assert.True(ScalarTreeTypeDerivation.Derive(tree, force, raise));
        Assert.Equal(calls, log.Count);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void TheCallersRaiseFlagForcesDerivedChildren(bool raise, int childCalls)
    {
        var log = new List<(string, bool)>();
        var tree = new Node("top", log, true, new Node("a", log, true) { TypeDerived = true });
        ScalarTreeTypeDerivation.Derive(tree, false, raise);
        Assert.Equal(childCalls, log.Count(entry => entry.Item1 == "a"));
    }

    [Fact]
    public void AFailureStopsTheWalk()
    {
        var log = new List<(string, bool)>();
        var tree = new Node("top", log, true, new Node("a", log, false), new Node("b", log, true));
        Assert.False(ScalarTreeTypeDerivation.Derive(tree, false, true));
        Assert.Equal(["a"], log.Select(entry => entry.Item1));
        Assert.False(ScalarTreeTypeDerivation.Derive(new Node("x", log, false), false, true));
    }

    private sealed class Expression
    {
        public int ClassNo { get; init; }

        public int Intrinsic { get; init; }

        public byte TypeCode { get; init; } = TdsTypeCode.SqlInt;

        public object? Column { get; init; }

        public object? Scope { get; init; }

        public bool ScopeConflict { get; init; }

        public bool Xml { get; init; }

        public List<Expression?> Children { get; init; } = [];
    }

    private sealed class Binding : ScalarTreeBinding<Expression>
    {
        public static readonly Expression Null = new();

        public static readonly Expression Reference = new() { ClassNo = 0x63 };

        public static readonly Expression Graph = new() { ClassNo = 0x63 };

        public bool Errors { get; set; }

        public bool Deducing { get; init; }

        public bool Found { get; init; }

        public int SequenceKind { get; init; }

        public object? CompletedScope { get; init; }

        public List<string> Log { get; } = [];

        public ScalarBindScope? Current { get; private set; }

        public bool ConditionalDuringSelf { get; private set; }

        protected override Expression PrepareBind(Expression expression, ScalarBindScope scope)
        {
            Current = scope;
            return expression;
        }

        protected override int ClassOf(Expression expression) => expression.ClassNo;

        protected override int IntrinsicOf(Expression expression) => expression.Intrinsic;

        protected override byte TypeCodeOf(Expression expression) => expression.TypeCode;

        protected override IList<Expression?> ChildrenOf(Expression expression) => expression.Children;

        protected override Expression BindChild(Expression expression, int index, Expression child, ScalarBindScope scope)
        {
            scope.GroupingScope = child.Scope;
            scope.GroupingScopeConflict = child.ScopeConflict;
            return child;
        }

        protected override bool ChildNeedsXmlFinalize(Expression expression, int index, Expression child) => child.Xml;

        protected override Expression FinalizeXml(Expression child, ScalarBindScope scope)
        {
            Log.Add("xml");
            return child;
        }

        protected override object? SimpleColumnOf(Expression child) => child.Column;

        protected override int SequenceKindOf(object column) => SequenceKind;

        protected override Expression GraphInternalColumn(object column) => Graph;

        protected override void MarkSequenceColumn(object column, bool parameterSequence) => Log.Add($"mark {parameterSequence}");

        protected override void BindSelf(Expression expression, ScalarBindScope scope)
        {
            ConditionalDuringSelf = scope.InConditionalExpression;
            Log.Add("self");
        }

        protected override bool HasErrors() => Errors;

        protected override void DeriveType(Expression expression, ScalarBindScope scope, bool raise) => Log.Add($"derive {raise}");

        protected override Expression CompleteBind(Expression expression, ScalarBindScope scope)
        {
            Log.Add("complete");
            if (CompletedScope is not null)
            {
                scope.GroupingScope = CompletedScope;
            }

            return expression;
        }

        protected override Expression NullExpression() => Null;

        protected override Expression? LookupGroupingColumn(object groupingScope, Expression expression)
        {
            Log.Add("lookup");
            return Found ? Reference : null;
        }

        protected override bool InTypeDeduction() => Deducing;

        protected override Expression Fold(Expression expression)
        {
            Log.Add("fold");
            return expression;
        }

        protected override void PostBind(Expression expression, ScalarBindScope scope) => Log.Add("post");
    }

    [Theory]
    [InlineData(0x82, 0, true)]
    [InlineData(0x58, 0x24, true)]
    [InlineData(0x58, 0x25, false)]
    [InlineData(0x64, 0x24, false)]
    public void ConditionalExpressionsSetTheScopeBitWhileBinding(int operatorClass, int intrinsic, bool conditional)
    {
        var binding = new Binding();
        var scope = new ScalarBindScope();
        binding.Bind(new Expression { ClassNo = operatorClass, Intrinsic = intrinsic }, scope);
        Assert.Equal(conditional, binding.ConditionalDuringSelf);
        Assert.False(scope.InConditionalExpression);
    }

    [Theory]
    [InlineData(0x5a, true)]
    [InlineData(0x64, false)]
    public void AggregatesClearTheAggregateScope(int operatorClass, bool cleared)
    {
        var scope = new ScalarBindScope { AggregateScope = "a", AggregateScopeFlag = true };
        new Binding().Bind(new Expression { ClassNo = operatorClass }, scope);
        Assert.Equal(cleared, scope.AggregateScope is null);
        Assert.Equal(!cleared, scope.AggregateScopeFlag);
    }

    [Fact]
    public void AnErrorSkipsDerivationCompletionAndFolding()
    {
        var binding = new Binding { Errors = true };
        binding.Bind(new Expression { TypeCode = 0x1f }, new ScalarBindScope());
        Assert.Equal(["self", "post"], binding.Log);
    }

    [Fact]
    public void StepsRunInOrderAndFoldingIsSkippedDuringTypeDeduction()
    {
        var binding = new Binding();
        binding.Bind(new Expression(), new ScalarBindScope());
        Assert.Equal(["self", "derive True", "complete", "fold", "post"], binding.Log);
        var deducing = new Binding { Deducing = true };
        deducing.Bind(new Expression(), new ScalarBindScope());
        Assert.DoesNotContain("fold", deducing.Log);
    }

    [Theory]
    [InlineData(0x64, true)]
    [InlineData(0x62, false)]
    [InlineData(0x63, false)]
    public void AnUntypedOperatorBecomesNull(int operatorClass, bool replaced)
    {
        var binding = new Binding();
        var expression = new Expression { ClassNo = operatorClass, TypeCode = 0x1f };
        var result = binding.Bind(expression, new ScalarBindScope());
        Assert.Equal(replaced, ReferenceEquals(result, Binding.Null));
        Assert.Equal(replaced, !binding.Log.Contains("post"));
    }

    [Theory]
    [InlineData(TdsTypeCode.UserDefined, true)]
    [InlineData(TdsTypeCode.SqlInt, false)]
    public void UdtValuesMarkTheQuery(byte code, bool marked)
    {
        var binding = new Binding();
        binding.Bind(new Expression { TypeCode = code }, new ScalarBindScope());
        Assert.Equal(marked, binding.QueryHasUdtValue);
        var failed = new Binding { Errors = true, Found = true, CompletedScope = new object() };
        failed.Bind(new Expression { TypeCode = code }, new ScalarBindScope());
        Assert.False(failed.QueryHasUdtValue);
        Assert.DoesNotContain("lookup", failed.Log);
    }

    [Fact]
    public void ChildrenAreBoundMarkedAndReplaced()
    {
        var column = new object();
        var child = new Expression { Column = column, Xml = true };
        var parent = new Expression { ClassNo = 0x58, Intrinsic = 0x1ad, Children = [child, null] };
        var binding = new Binding();
        binding.Bind(parent, new ScalarBindScope());
        Assert.Equal("xml", binding.Log[0]);
        Assert.Equal("mark True", binding.Log[1]);
        Assert.Same(child, parent.Children[0]);
        var other = new Binding();
        other.Bind(new Expression { ClassNo = 0x58, Children = [new Expression { Column = column }] }, new ScalarBindScope());
        Assert.Equal("mark False", other.Log[0]);
    }

    [Theory]
    [InlineData(0x87, 2, true)]
    [InlineData(0x87, 1, false)]
    [InlineData(0x64, 2, false)]
    public void GraphColumnsAreSwappedForTheInternalColumn(int operatorClass, int kind, bool swapped)
    {
        var parent = new Expression { ClassNo = operatorClass, Children = [new Expression { Column = new object() }] };
        new Binding { SequenceKind = kind }.Bind(parent, new ScalarBindScope());
        Assert.Equal(swapped, ReferenceEquals(parent.Children[0], Binding.Graph));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void OneAgreedGroupingScopeIsLookedUp(bool different, bool conflicting, bool looked)
    {
        var scopeObject = new object();
        var first = new Expression { Scope = scopeObject };
        var second = new Expression { Scope = different ? new object() : scopeObject, ScopeConflict = conflicting };
        var binding = new Binding();
        var scope = new ScalarBindScope();
        binding.Bind(new Expression { Children = [first, second] }, scope);
        Assert.Equal(looked, binding.Log.Contains("lookup"));
        Assert.Equal(!looked, scope.GroupingScopeConflict);
    }

    [Fact]
    public void AFoundGroupingColumnReplacesTheExpressionAndClearsTheScope()
    {
        var scope = new ScalarBindScope();
        var binding = new Binding { Found = true, CompletedScope = new object() };
        var result = binding.Bind(new Expression(), scope);
        Assert.Same(Binding.Reference, result);
        Assert.Null(scope.GroupingScope);
    }

    [Fact]
    public void CompletionCanConflictWithTheChildScope()
    {
        var binding = new Binding { CompletedScope = new object() };
        var scope = new ScalarBindScope();
        binding.Bind(new Expression { Children = [new Expression { Scope = new object() }] }, scope);
        Assert.True(scope.GroupingScopeConflict);
        Assert.DoesNotContain("lookup", binding.Log);
    }
}
