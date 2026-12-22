using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ComparisonEncryptionDeductionTests
{
    private sealed class Node
    {
        public List<Node?> Children { get; } = [];

        public EncryptionMetadata? Leaf { get; init; }
    }

    private sealed class Registry : EncryptionClassRegistry<Node, Node>
    {
        private readonly Dictionary<Node, Node> _parents = [];

        public List<int> Errors { get; } = [];

        public override bool SecureEnclaveRulesEnabled => true;

        public override bool RichQueriesEnabled => true;

        protected override long AvailableStackBytes => long.MaxValue;

        public EncryptionMetadata Of(Node node) => DescriptorOf(Representative(node));

        public bool Joined(Node first, Node second) => ReferenceEquals(Representative(first), Representative(second));

        protected override bool IsInClass(Node expression) => _parents.ContainsKey(expression);

        protected override void CreateClass(Node expression) => _parents[expression] = expression;

        protected override Node Representative(Node expression)
        {
            var current = expression;
            while (!ReferenceEquals(_parents[current], current))
            {
                current = _parents[current];
            }

            return current;
        }

        protected override Node Union(Node first, Node second)
        {
            _parents[second] = first;
            return first;
        }

        protected override IReadOnlyList<Node?> Children(Node expression) => expression.Children;

        protected override void DeduceOperator(Node expression) => Register(expression, expression.Leaf!.Value);

        protected override byte ReferenceKind(Node reference) => 0;

        protected override Node DefinitionOf(Node reference) => reference;

        protected override Node NewReferenceExpression(Node reference) => reference;

        protected override void Raise(int errorNumber) => Errors.Add(errorNumber);
    }

    private sealed class Marks
    {
        public int Required { get; private set; }

        public List<Node> Registered { get; } = [];

        public void RequireEnclaveQuery() => Required++;

        public void RegisterForEnclave(Node expression) => Registered.Add(expression);
    }

    private static readonly TypeInfo Plain = new(TdsTypeCode.SqlInt, 0, 4, 0, 0, 0);

    private static readonly TypeInfo Enclave = new(TdsTypeCode.SqlInt, 0x10, 4, 0, 0, 0) { EncryptionByte1A = 0xa0, EncryptionWord18 = 1 };

    private static (Registry Registry, Node Comparison, Node Left, Node Right, Marks Marks) Run(
        int kind,
        EncryptionMetadata left,
        EncryptionMetadata right,
        ComparisonDeductionSettings settings = default,
        TypeInfo? leftType = null,
        TypeInfo? rightType = null,
        bool rightIsNull = false)
    {
        var registry = new Registry();
        var marks = new Marks();
        var first = new Node { Leaf = left };
        var second = new Node { Leaf = right };
        var comparison = new Node();
        comparison.Children.Add(first);
        comparison.Children.Add(second);
        var facts = new ComparisonDeductionFacts(
            kind,
            new TypeInfo(TdsTypeCode.Bit, 0, 1, 1, 0, 0),
            new EnclaveOperand(leftType ?? Plain, false),
            new EnclaveOperand(rightType ?? Plain, rightIsNull),
            settings);
        var observed = new EnclaveQueryMarks<Node>(marks.RequireEnclaveQuery, marks.RegisterForEnclave);
        ComparisonEncryptionDeduction.Deduce(registry, comparison, first, second, facts, observed, _ => 1252);
        return (registry, comparison, first, second, marks);
    }

    [Theory]
    [InlineData(2, false, false, false, false, 2, 2)]
    [InlineData(2, true, false, false, false, 1, 1)]
    [InlineData(2, false, true, false, false, 1, 1)]
    [InlineData(2, false, false, true, false, 1, 1)]
    [InlineData(2, false, false, false, true, 2, 2)]
    [InlineData(1, false, false, false, false, 2, 2)]
    [InlineData(1, true, false, false, false, 0, 0)]
    public void UnifiesTheOperandsAndRegistersTheStrongestEncryption(
        int operatorKind,
        bool statement,
        bool constraints,
        bool computed,
        bool rightIsNull,
        byte kind,
        byte effective)
    {
        var settings = new ComparisonDeductionSettings(statement, constraints, computed);

        var run = Run(operatorKind, EncryptionMetadata.Variable, EncryptionMetadata.Variable, settings, rightIsNull: rightIsNull);

        Assert.True(run.Registry.Joined(run.Left, run.Right));
        Assert.Equal(EncryptionMetadata.Plaintext with { Kind = kind, EffectiveKind = effective }, run.Registry.Of(run.Left));
        Assert.Equal(EncryptionMetadata.Plaintext, run.Registry.Of(run.Comparison));
        Assert.False(run.Registry.Joined(run.Comparison, run.Left));
        Assert.Empty(run.Registry.Errors);
    }

    [Fact]
    public void RaisesWhenTheColumnCannotTakeTheOperator()
    {
        var column = new EncryptionMetadata(7, 1, 1, 1, 2, 1, 0, 1);

        var run = Run(1, column, EncryptionMetadata.Variable, new ComparisonDeductionSettings(true, false, false));

        Assert.Equal([33276, 33277], run.Registry.Errors);
    }

    [Fact]
    public void MarksBothOperandsWhenTheComparisonNeedsTheEnclave()
    {
        var run = Run(2, EncryptionMetadata.Variable, EncryptionMetadata.Variable, leftType: Enclave, rightType: Enclave);

        Assert.Equal([run.Left, run.Right], run.Marks.Registered);
        Assert.Equal(2, run.Marks.Required);
    }

    [Fact]
    public void MarksOnlyTheQueryWhenOneChildNeedsAnEnclaveCompare()
    {
        var run = Run(2, EncryptionMetadata.Variable, EncryptionMetadata.Variable, leftType: Enclave);

        Assert.Empty(run.Marks.Registered);
        Assert.Equal(1, run.Marks.Required);
    }

    [Fact]
    public void LeavesUnencryptedComparisonsUnmarked()
    {
        var run = Run(2, EncryptionMetadata.Variable, EncryptionMetadata.Variable);

        Assert.Empty(run.Marks.Registered);
        Assert.Equal(0, run.Marks.Required);
    }
}
