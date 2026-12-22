using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class BinderLevelAndMatchTests
{
    private sealed class Module : LevelObject
    {
        public uint TypeCode { get; init; }

        public override uint ObjectTypeCode() => TypeCode;
    }

    private static ExecutionLevel Level(Module module, byte flags35 = 0, LevelParser? parser = null) =>
        new() { Owner = module, Flags35 = flags35, Parser = parser };

    private static LevelContext Context(int kind, uint flags = 0) => new(new LevelStatement(kind, flags));

    [Fact]
    public void FirstStatementPrefersTheParser()
    {
        var module = new Module { Context = Context(1) };

        Assert.Equal(1, Level(module).FirstStatement()?.Kind);
        Assert.Equal(2, Level(module, parser: new LevelParser(new LevelStatement(2, 0), null, 0)).FirstStatement()?.Kind);
        Assert.Equal(3, Level(module, parser: new LevelParser(null, new LevelStatement(3, 0), 2)).FirstStatement()?.Kind);
        Assert.Null(Level(module, parser: new LevelParser(null, new LevelStatement(3, 0), 1)).FirstStatement());
        Assert.Null(Level(new Module()).FirstStatement());
        Assert.Throws<InvalidOperationException>(() => new ExecutionLevel().FirstStatement());
    }

    [Theory]
    [InlineData(2u, 0x5254u, 0, false, true)]
    [InlineData(0u, 0x5254u, 0xdd, true, false)]
    [InlineData(2u, 0u, 0xdd, false, true)]
    [InlineData(2u, 0u, 0xde, false, false)]
    [InlineData(2u, 0u, 0, true, true)]
    public void Trigger(uint flags, uint type, int kind, bool qword, bool expected)
    {
        var module = new Module { Flags20 = flags, TypeCode = type, HasQword1F8 = qword, Context = Context(kind) };

        Assert.Equal(expected, Level(module).IsTrigger());
    }

    [Fact]
    public void TriggerIgnoresTheParserWithoutAContext()
    {
        var module = new Module { Flags20 = 2 };

        Assert.False(Level(module, parser: new LevelParser(new LevelStatement(0xdd, 0), null, 0)).IsTrigger());
    }

    [Theory]
    [InlineData(10u, 0x4e46, 0, true)]
    [InlineData(10u, 0x4654, 0, true)]
    [InlineData(10u, 0x4649, 0, true)]
    [InlineData(2u, 0x4e46, 0, false)]
    [InlineData(8u, 0x4e46, 0xb2, false)]
    [InlineData(2u, 0, 0xb2, true)]
    [InlineData(10u, 0, 0xb2, true)]
    [InlineData(2u, 0, 0xb3, false)]
    public void Function(uint flags, int word, int kind, bool expected)
    {
        var module = new Module { Flags20 = flags, Word8C = (ushort)word, Context = Context(kind) };

        Assert.Equal(expected, Level(module).IsFunction());
    }

    [Fact]
    public void NativelyCompilable()
    {
        Assert.True(Level(new Module { Flags20 = 2, TypeCode = 0x2050 }).IsNativelyCompilable());
        Assert.False(Level(new Module { TypeCode = 0x2050 }).IsNativelyCompilable());
        Assert.True(Level(new Module { Flags20 = 2, Context = Context(0xde) }).IsNativelyCompilable());
        Assert.True(Level(new Module { Flags20 = 2, Context = Context(0xdd) }).IsNativelyCompilable());
        Assert.True(Level(new Module { Flags20 = 2, Context = Context(0xb2) }).IsNativelyCompilable());
        Assert.False(Level(new Module { Flags20 = 2, Context = Context(0xc6) }).IsNativelyCompilable());
    }

    [Theory]
    [InlineData(2u, 0x2050u, 0, 0x400u, true)]
    [InlineData(2u, 0x2050u, 0, 0u, false)]
    [InlineData(0u, 0x2050u, 8, 0x400u, false)]
    [InlineData(2u, 0u, 8, 0x400u, false)]
    public void CompiledThroughTheStatementFlag(uint flags, uint type, byte flags35, uint statement, bool expected)
    {
        var module = new Module { Flags20 = flags, TypeCode = type, Context = Context(0, statement) };
        var level = Level(module, flags35);

        Assert.Equal(expected, level.IsNativelyCompiledModule());
        Assert.Equal(expected ? 1 : 2, level.CachedAnswer);
    }

    [Fact]
    public void CompiledThroughOptionsAndNesting()
    {
        var nestedModule = new Module { Flags20 = 10, TypeCode = 0x2050, Flags90 = 1 };
        Module Outer(uint flags90, LevelObject? nested) => new() { Flags20 = 10, TypeCode = 0x2050, Flags90 = flags90, Nested = nested };

        Assert.True(Level(Outer(1, null)).IsNativelyCompiledModule());
        Assert.False(Level(Outer(0, nestedModule)).IsNativelyCompiledModule());
        Assert.True(Level(Outer(0x10, nestedModule)).IsNativelyCompiledModule());
        Assert.Same(nestedModule, nestedModule.Embedded.Owner);
        Assert.True(Level(Outer(0, nestedModule), 8).IsNativelyCompiledModule());
        Assert.False(Level(Outer(0x10, null)).IsNativelyCompiledModule());
        Assert.False(Level(Outer(0x10, new Module { Flags90 = 1 })).IsNativelyCompiledModule());
    }

    [Fact]
    public void CachedAnswerWins()
    {
        Assert.True(new ExecutionLevel { CachedAnswer = 1 }.IsNativelyCompiledModule());
        Assert.False(new ExecutionLevel { CachedAnswer = 2 }.IsNativelyCompiledModule());
    }

    private sealed class Node(int classNo) : BoundOperator("arena", EmptyType, 0, 0)
    {
        public override int ClassNo => classNo;

        public bool AnyTree { get; init; }

        public bool AnyOperator { get; init; }

        public bool RemainingChildren { get; init; }

        public byte Compared { get; init; }

        public object? Key { get; init; }

        public override BoundOperator Copy(object arena, ValueReferenceMap? map, ICopyEnvironment environment) => this;

        public override void AfterCopy(BoundExpression node)
        {
        }
    }

    private sealed class Matching : IExpressionMatchEnvironment
    {
        public ulong AvailableStackBytes { get; init; } = 0x18000;

        public bool Operators { get; init; } = true;

        public bool Exactly { get; init; }

        public List<int> Errors { get; } = [];

        public void Report(EngineError raised) => Errors.Add(raised.Number);

        public bool MatchesAnyTree(BoundOperator pattern) => ((Node)pattern).AnyTree;

        public bool MatchesAnyOperator(BoundOperator pattern) => ((Node)pattern).AnyOperator;

        public bool MatchesRemainingChildren(BoundOperator patternChild) => ((Node)patternChild).RemainingChildren;

        public bool MatchesOperator(BoundOperator pattern, BoundOperator candidate) => Operators;

        public byte ComparedByte(BoundOperator subject) => ((Node)subject).Compared;

        public object? SharedKeyOf(BoundExpression node) => ((Node)node.Operator).Key;

        public bool EqualsExactly(BoundOperator first, BoundOperator second) => Exactly;
    }

    private static BoundExpression Tree(Node node, params BoundExpression[] children) => new(node, children);

    private static BoundExpression Leaf(byte compared = 0) => Tree(new Node(1) { Compared = compared });

    [Fact]
    public void PatternMatchingFollowsChildCounts()
    {
        var environment = new Matching();

        Assert.True(ExpressionPatternMatch.Matches(Tree(new Node(1), Leaf()), Tree(new Node(1), Leaf()), false, environment));
        Assert.False(ExpressionPatternMatch.Matches(Tree(new Node(1), Leaf()), Tree(new Node(1)), false, environment));
        Assert.False(ExpressionPatternMatch.Matches(Tree(new Node(1)), Tree(new Node(1), Leaf()), false, environment));
        Assert.False(ExpressionPatternMatch.Matches(Leaf(1), Leaf(), false, environment));
        Assert.False(ExpressionPatternMatch.Matches(Tree(new Node(1), Leaf(1)), Tree(new Node(1), Leaf()), false, environment));
        Assert.False(ExpressionPatternMatch.Matches(Leaf(), Leaf(), false, new Matching { Operators = false }));
        Assert.Empty(environment.Errors);
    }

    [Fact]
    public void PatternWildcards()
    {
        var environment = new Matching { Operators = false };

        Assert.True(ExpressionPatternMatch.Matches(Tree(new Node(1) { AnyTree = true }), Leaf(), false, environment));
        Assert.True(ExpressionPatternMatch.Matches(Tree(new Node(1) { AnyOperator = true }), Leaf(), false, environment));
        var rest = Tree(new Node(1), Tree(new Node(1) { RemainingChildren = true }));
        Assert.True(ExpressionPatternMatch.Matches(rest, Tree(new Node(1)), false, new Matching()));
        Assert.False(ExpressionPatternMatch.Matches(rest, Tree(new Node(1)), true, new Matching { Exactly = true }));
    }

    [Fact]
    public void ExactMatching()
    {
        var shared = new object();
        var keyed = Tree(new Node(1) { Key = shared, Compared = 1 });
        var same = Leaf();

        Assert.True(ExpressionPatternMatch.Matches(same, same, true, new Matching()));
        Assert.True(ExpressionPatternMatch.Matches(keyed, Tree(new Node(1) { Key = shared, Compared = 2 }), true, new Matching()));
        Assert.False(ExpressionPatternMatch.Matches(keyed, Tree(new Node(1) { Key = new object(), Compared = 1 }), true, new Matching { Exactly = true }));
        Assert.True(ExpressionPatternMatch.Matches(keyed, Tree(new Node(1) { Compared = 1 }), true, new Matching { Exactly = true }));
        Assert.False(ExpressionPatternMatch.Matches(Leaf(), Leaf(), true, new Matching()));
    }

    [Fact]
    public void LowStackIsReported()
    {
        var environment = new Matching { AvailableStackBytes = 0x17fff };

        ExpressionPatternMatch.Matches(Leaf(), Leaf(), false, environment);

        Assert.Equal([8621], environment.Errors);
    }

    [Fact]
    public void CharacterTestOverEveryTypeCode()
    {
        for (var code = 0; code < 256; code++)
        {
            var character = code is 0x23 or 0x63 or 0xa7 or 0xaf or 0xe7 or 0xef;
            var plain = new TypeInfo((byte)code, 0, 0, 0, 0, 0);
            var encrypted = new TypeInfo(0xa5, 0x10, 0, 0, 0, 0) { UnencryptedXvt = (byte)code };

            Assert.Equal(character, TypeInfoConstruction.IsCharacterOrEncryptedCharacter(plain));
            Assert.Equal(character, TypeInfoConstruction.IsCharacterOrEncryptedCharacter(encrypted));
        }
    }
}
