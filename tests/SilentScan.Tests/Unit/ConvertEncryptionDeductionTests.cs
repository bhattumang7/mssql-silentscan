using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ConvertEncryptionDeductionTests
{
    private sealed class Node
    {
        public List<Node?> Children { get; } = [];
    }

    private sealed class Registry : EncryptionClassRegistry<Node, Node>
    {
        private readonly Dictionary<Node, Node> _parents = [];

        public List<Node> Deduced { get; } = [];

        public override bool SecureEnclaveRulesEnabled => true;

        public override bool RichQueriesEnabled => true;

        protected override long AvailableStackBytes => long.MaxValue;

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

        protected override void DeduceOperator(Node expression)
        {
            Deduced.Add(expression);
            Register(expression, EncryptionMetadata.Randomized);
        }

        protected override byte ReferenceKind(Node reference) => 0;

        protected override Node DefinitionOf(Node reference) => reference;

        protected override Node NewReferenceExpression(Node reference) => reference;

        protected override void Raise(int errorNumber) => throw new InvalidOperationException();
    }

    private static TypeInfo Encrypted() =>
        new(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, 0)
        {
            UnencryptedXvt = TdsTypeCode.SqlInt,
            EncryptionByte1A = 0x93,
            EncryptionWord18 = 5,
        };

    private static bool Run(TypeInfo childType, TypeInfo targetType, ConvertDeductionSettings settings)
    {
        var registry = new Registry();
        var child = new Node();
        var expression = new Node();
        expression.Children.Add(child);
        ConvertEncryptionDeduction.Deduce(registry, expression, child, childType, targetType, settings, word => word);
        Assert.Equal([child], registry.Deduced);
        Assert.Equal(EncryptionMetadata.Randomized.Kind, registry.DescriptorOf(expression).Kind);
        return registry.Joined(expression, child);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void AnEncryptionChangingConvertJoinsItsChildOnlyWhenNoSettingSeparatesThem(bool statement, bool session, bool joined)
    {
        var from = Encrypted();
        Assert.Equal(joined, Run(from, EncryptedTypeShapes.Unencrypted(from), new ConvertDeductionSettings(statement, session)));
    }

    [Fact]
    public void AConvertThatChangesNoEncryptionAlwaysJoinsItsChild()
    {
        var plain = new TypeInfo(TdsTypeCode.SqlInt, 0, 4, 10, 0, 0);
        Assert.True(Run(plain, plain, new ConvertDeductionSettings(true, true)));
    }
}
