using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EncryptionClassRegistryTests
{
    private sealed class Node
    {
        public List<Node?> Children { get; } = [];
    }

    private sealed class Reference
    {
        public byte Kind { get; init; }

        public Node Definition { get; init; } = new();
    }

    private sealed class Registry : EncryptionClassRegistry<Node, Reference>
    {
        private readonly Dictionary<Node, Node> _parents = [];

        public List<int> Errors { get; } = [];

        public List<Node> Deduced { get; } = [];

        public Node Created { get; } = new();

        public bool Enclave { get; init; } = true;

        public bool Rich { get; init; } = true;

        public long Stack { get; init; } = 0x34e20;

        public override bool SecureEnclaveRulesEnabled => Enclave;

        public override bool RichQueriesEnabled => Rich;

        protected override long AvailableStackBytes => Stack;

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

        protected override void DeduceOperator(Node expression) => Deduced.Add(expression);

        protected override byte ReferenceKind(Reference reference) => reference.Kind;

        protected override Node DefinitionOf(Reference reference) => reference.Definition;

        protected override Node NewReferenceExpression(Reference reference) => Created;

        protected override void Raise(int errorNumber) => Errors.Add(errorNumber);
    }

    private static EncryptionMetadata Column(byte kind, long key = 7) =>
        new(key, 1, 1, kind, 2, 1, 0, kind);

    [Fact]
    public void RegisteringANewExpressionKeepsTheDescriptor()
    {
        var registry = new Registry();
        var node = new Node();
        Assert.Same(node, registry.Register(node, Column(1)));
        Assert.Equal(Column(1), registry.DescriptorOf(node));
        Assert.Empty(registry.Errors);
    }

    [Fact]
    public void RegisteringAgainMeetsTheDescriptors()
    {
        var registry = new Registry();
        var node = new Node();
        registry.Register(node, Column(1));
        registry.Register(node, EncryptionMetadata.Variable);
        Assert.Equal(Column(1), registry.DescriptorOf(node));
        Assert.Empty(registry.Errors);
    }

    [Theory]
    [InlineData(true, true, 33277)]
    [InlineData(false, true, 33299)]
    [InlineData(true, false, 33299)]
    public void AWeakOrderFailureDependsOnTheSwitches(bool enclave, bool rich, int number)
    {
        var registry = new Registry { Enclave = enclave, Rich = rich };
        var node = new Node();
        registry.Register(node, Column(2));
        registry.Register(node, EncryptionMetadata.Deterministic);
        Assert.Equal([33276, number], registry.Errors);
        Assert.Equal(new EncryptionMetadata(-1, 0, 0, 0, 0, 0, 0, 0), registry.DescriptorOf(node));
    }

    [Fact]
    public void AMismatchIsAlwaysTheAssignmentError()
    {
        var registry = new Registry { Rich = false };
        var node = new Node();
        registry.Register(node, Column(1, 7));
        registry.Register(node, Column(1, 8));
        Assert.Equal([33276, 33277], registry.Errors);
    }

    [Fact]
    public void UnifyingJoinsTheClassesAndMeets()
    {
        var registry = new Registry();
        var first = new Node();
        var second = new Node();
        registry.Register(first, Column(1));
        registry.Register(second, EncryptionMetadata.Variable);
        Assert.Same(first, registry.Unify(first, second));
        Assert.Same(first, registry.Unify(first, second));
        Assert.Equal(Column(1), registry.DescriptorOf(first));
        Assert.Empty(registry.Errors);
    }

    [Fact]
    public void UnifyingIncompatibleClassesRaises()
    {
        var registry = new Registry();
        var first = new Node();
        var second = new Node();
        registry.Register(first, Column(1, 7));
        registry.Register(second, Column(1, 8));
        registry.Unify(first, second);
        Assert.Equal([33276, 33278], registry.Errors);
    }

    [Theory]
    [InlineData(0x34e20, 0)]
    [InlineData(0x34e1f, 1)]
    public void DeducingChildrenSkipsMissingOnesAndChecksTheStack(long stack, int errors)
    {
        var registry = new Registry { Stack = stack };
        var child = new Node();
        var node = new Node();
        node.Children.Add(null);
        node.Children.Add(child);
        registry.DeduceChildren(node);
        Assert.Equal([child], registry.Deduced);
        Assert.Equal(errors, registry.Errors.Count);
    }

    [Theory]
    [InlineData(TdsTypeCode.SqlInt, true)]
    [InlineData(TdsTypeCode.Xml, false)]
    public void AnIdentifierGetsItsTypeDescriptorOnlyWhenSupported(byte xvt, bool supported)
    {
        var registry = new Registry();
        var node = new Node();
        var type = new TypeInfo(xvt, 0x40, 4, 0, 0, 0) { Dword4 = xvt, EncryptionByte1A = 0x20 };
        registry.DeduceIdentifier(node, type, new Reference { Kind = 0x0c });
        Assert.Equal(supported ? EncryptionMetadata.FromType(type) : EncryptionMetadata.Plaintext, registry.DescriptorOf(node));
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0x22)]
    public void AComputedReferenceUnifiesWithItsDefinition(byte kind)
    {
        var registry = new Registry();
        var node = new Node();
        var definition = new Node();
        var inner = new Node();
        definition.Children.Add(inner);
        var expected = kind == 0x01 ? inner : definition;
        registry.DeduceIdentifier(node, new TypeInfo(TdsTypeCode.Xml, 0, 0, 0, 0, 0), new Reference { Kind = kind, Definition = definition });
        Assert.Equal([expected], registry.Deduced);
        Assert.Empty(registry.Errors);
        Assert.Equal(EncryptionMetadata.PlaintextKind, registry.DescriptorOf(node).Kind);
    }

    [Fact]
    public void AnAlreadyRegisteredDefinitionIsNotDeducedAgain()
    {
        var registry = new Registry();
        var definition = new Node();
        registry.Register(definition, EncryptionMetadata.Randomized);
        registry.RegisterReference(new Reference { Kind = 0x22, Definition = definition }, EncryptionMetadata.Randomized);
        Assert.Empty(registry.Deduced);
    }

    [Fact]
    public void AnyOtherReferenceRegistersANewExpression()
    {
        var registry = new Registry();
        Assert.Same(registry.Created, registry.RegisterReference(new Reference { Kind = 0x0c }, EncryptionMetadata.Randomized));
    }
}
