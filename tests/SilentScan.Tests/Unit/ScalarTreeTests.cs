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

    private sealed class Node(string name, List<(string Name, bool Raise)> log, bool succeeds) : BoundOperator(new object(), EmptyType, 0, 0)
    {
        public override int ClassNo => 0;

        public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) => this;

        public override void AfterCopy(BoundExpression node)
        {
        }

        public override bool DeriveType(BoundExpression node, ScalarDerivation derivation, bool raise)
        {
            log.Add((name, raise));
            return succeeds;
        }
    }

    private static BoundExpression Tree(string name, List<(string Name, bool Raise)> log, bool succeeds, params BoundExpression?[] children) =>
        new(new Node(name, log, succeeds), children);

    private static bool Derive(BoundExpression tree, bool force, bool raise) =>
        ScalarTreeTypeDerivation.Derive(tree, new ScalarDerivation(new BindSession()), force, raise);

    [Fact]
    public void ChildrenAreDerivedFirstAndRaiseWhileOnlyTheTopFollowsTheCaller()
    {
        var log = new List<(string, bool)>();
        var tree = Tree("top", log, true, Tree("a", log, true), null, Tree("b", log, true));
        Assert.True(Derive(tree, false, false));
        Assert.Equal([("a", true), ("b", true), ("top", false)], log);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    public void DerivedNodesAreSkippedUnlessForced(bool force, bool raise, int calls)
    {
        var log = new List<(string, bool)>();
        var tree = Tree("top", log, true);
        tree.Operator.TypeDerived = true;
        Assert.True(Derive(tree, force, raise));
        Assert.Equal(calls, log.Count);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void TheCallersRaiseFlagForcesDerivedChildren(bool raise, int childCalls)
    {
        var log = new List<(string, bool)>();
        var tree = Tree("top", log, true, Tree("a", log, true));
        tree.Children[0]!.Operator.TypeDerived = true;
        Derive(tree, false, raise);
        Assert.Equal(childCalls, log.Count(entry => entry.Item1 == "a"));
    }

    [Fact]
    public void AFailureStopsTheWalk()
    {
        var log = new List<(string, bool)>();
        var tree = Tree("top", log, true, Tree("a", log, false), Tree("b", log, true));
        Assert.False(Derive(tree, false, true));
        Assert.Equal(["a"], log.Select(entry => entry.Item1));
        Assert.False(Derive(Tree("x", log, false), false, true));
    }

    private sealed class Expression(int classNo, int intrinsic, byte typeCode) : BoundOperator(new object(), new TypeInfo(typeCode, 0, 0, 0, 0, 0), 0, 0)
    {
        public override int ClassNo => classNo;

        public override int IntrinsicId => intrinsic;

        public object? Column { get; init; }

        public object? Scope { get; init; }

        public bool ScopeConflict { get; init; }

        public bool Xml { get; init; }

        public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) => this;

        public override void AfterCopy(BoundExpression node)
        {
        }
    }

    private static BoundExpression Make(
        int classNo = 0,
        int intrinsic = 0,
        byte typeCode = TdsTypeCode.SqlInt,
        object? column = null,
        object? scope = null,
        bool scopeConflict = false,
        bool xml = false,
        params BoundExpression?[] children) =>
        new(new Expression(classNo, intrinsic, typeCode) { Column = column, Scope = scope, ScopeConflict = scopeConflict, Xml = xml }, children);

    private static Expression Facts(BoundExpression expression) => (Expression)expression.Operator;

    private sealed class Binding : ScalarTreeBinding
    {
        public static readonly BoundExpression Null = Make();

        public static readonly BoundExpression Reference = Make(ScalarClassNo.Identifier);

        public static readonly BoundExpression Graph = Make(ScalarClassNo.Identifier);

        public bool Errors { get; set; }

        public bool Deducing { get; init; }

        public bool Found { get; init; }

        public int SequenceKind { get; init; }

        public object? CompletedScope { get; init; }

        public List<string> Log { get; } = [];

        public ScalarBindScope? Current { get; private set; }

        public bool ConditionalDuringSelf { get; private set; }

        protected override BoundExpression PrepareBind(BoundExpression expression, ScalarBindScope scope)
        {
            Current = scope;
            return expression;
        }

        protected override BoundExpression BindChild(BoundExpression expression, int index, BoundExpression child, ScalarBindScope scope)
        {
            scope.GroupingScope = Facts(child).Scope;
            scope.GroupingScopeConflict = Facts(child).ScopeConflict;
            return child;
        }

        protected override bool ChildNeedsXmlFinalize(BoundExpression expression, int index, BoundExpression child) => Facts(child).Xml;

        protected override BoundExpression FinalizeXml(BoundExpression child, ScalarBindScope scope)
        {
            Log.Add("xml");
            return child;
        }

        protected override object? SimpleColumnOf(BoundExpression child) => Facts(child).Column;

        protected override int SequenceKindOf(object column) => SequenceKind;

        protected override BoundExpression GraphInternalColumn(object column) => Graph;

        protected override void MarkSequenceColumn(object column, bool parameterSequence) => Log.Add($"mark {parameterSequence}");

        protected override void BindSelf(BoundExpression expression, ScalarBindScope scope)
        {
            ConditionalDuringSelf = scope.InConditionalExpression;
            Log.Add("self");
        }

        protected override bool HasErrors() => Errors;

        protected override void DeriveType(BoundExpression expression, ScalarBindScope scope, bool raise) => Log.Add($"derive {raise}");

        protected override BoundExpression CompleteBind(BoundExpression expression, ScalarBindScope scope)
        {
            Log.Add("complete");
            if (CompletedScope is not null)
            {
                scope.GroupingScope = CompletedScope;
            }

            return expression;
        }

        protected override BoundExpression NullExpression() => Null;

        protected override BoundExpression? LookupGroupingColumn(object groupingScope, BoundExpression expression)
        {
            Log.Add("lookup");
            return Found ? Reference : null;
        }

        protected override bool InTypeDeduction() => Deducing;

        protected override BoundExpression Fold(BoundExpression expression)
        {
            Log.Add("fold");
            return expression;
        }

        protected override void PostBind(BoundExpression expression, ScalarBindScope scope) => Log.Add("post");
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
        binding.Bind(Make(operatorClass, intrinsic), scope);
        Assert.Equal(conditional, binding.ConditionalDuringSelf);
        Assert.False(scope.InConditionalExpression);
    }

    [Theory]
    [InlineData(0x5a, true)]
    [InlineData(0x64, false)]
    public void AggregatesClearTheAggregateScope(int operatorClass, bool cleared)
    {
        var scope = new ScalarBindScope { AggregateScope = "a", AggregateScopeFlag = true };
        new Binding().Bind(Make(operatorClass), scope);
        Assert.Equal(cleared, scope.AggregateScope is null);
        Assert.Equal(!cleared, scope.AggregateScopeFlag);
    }

    [Fact]
    public void AnErrorSkipsDerivationCompletionAndFolding()
    {
        var binding = new Binding { Errors = true };
        binding.Bind(Make(typeCode: 0x1f), new ScalarBindScope());
        Assert.Equal(["self", "post"], binding.Log);
    }

    [Fact]
    public void StepsRunInOrderAndFoldingIsSkippedDuringTypeDeduction()
    {
        var binding = new Binding();
        binding.Bind(Make(), new ScalarBindScope());
        Assert.Equal(["self", "derive True", "complete", "fold", "post"], binding.Log);
        var deducing = new Binding { Deducing = true };
        deducing.Bind(Make(), new ScalarBindScope());
        Assert.DoesNotContain("fold", deducing.Log);
    }

    [Theory]
    [InlineData(0x64, true)]
    [InlineData(0x62, false)]
    [InlineData(0x63, false)]
    public void AnUntypedOperatorBecomesNull(int operatorClass, bool replaced)
    {
        var binding = new Binding();
        var expression = Make(operatorClass, typeCode: 0x1f);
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
        binding.Bind(Make(typeCode: code), new ScalarBindScope());
        Assert.Equal(marked, binding.QueryHasUdtValue);
        var failed = new Binding { Errors = true, Found = true, CompletedScope = new object() };
        failed.Bind(Make(typeCode: code), new ScalarBindScope());
        Assert.False(failed.QueryHasUdtValue);
        Assert.DoesNotContain("lookup", failed.Log);
    }

    [Fact]
    public void ChildrenAreBoundMarkedAndReplaced()
    {
        var column = new object();
        var child = Make(column: column, xml: true);
        var parent = Make(0x58, 0x1ad, children: [child, null]);
        var binding = new Binding();
        binding.Bind(parent, new ScalarBindScope());
        Assert.Equal("xml", binding.Log[0]);
        Assert.Equal("mark True", binding.Log[1]);
        Assert.Same(child, parent.Children[0]);
        var other = new Binding();
        other.Bind(Make(0x58, children: [Make(column: column)]), new ScalarBindScope());
        Assert.Equal("mark False", other.Log[0]);
    }

    [Theory]
    [InlineData(0x87, 2, true)]
    [InlineData(0x87, 1, false)]
    [InlineData(0x64, 2, false)]
    public void GraphColumnsAreSwappedForTheInternalColumn(int operatorClass, int kind, bool swapped)
    {
        var parent = Make(operatorClass, children: [Make(column: new object())]);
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
        var first = Make(scope: scopeObject);
        var second = Make(scope: different ? new object() : scopeObject, scopeConflict: conflicting);
        var binding = new Binding();
        var scope = new ScalarBindScope();
        binding.Bind(Make(children: [first, second]), scope);
        Assert.Equal(looked, binding.Log.Contains("lookup"));
        Assert.Equal(!looked, scope.GroupingScopeConflict);
    }

    [Fact]
    public void AFoundGroupingColumnReplacesTheExpressionAndClearsTheScope()
    {
        var scope = new ScalarBindScope();
        var binding = new Binding { Found = true, CompletedScope = new object() };
        var result = binding.Bind(Make(), scope);
        Assert.Same(Binding.Reference, result);
        Assert.Null(scope.GroupingScope);
    }

    [Fact]
    public void CompletionCanConflictWithTheChildScope()
    {
        var binding = new Binding { CompletedScope = new object() };
        var scope = new ScalarBindScope();
        binding.Bind(Make(children: [Make(scope: new object())]), scope);
        Assert.True(scope.GroupingScopeConflict);
        Assert.DoesNotContain("lookup", binding.Log);
    }
}
