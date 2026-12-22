using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ComparisonFoldTests
{
    private const string Arena = "arena";

    private static readonly TypeInfo IntType = TypeInfoConstruction.Init(TdsTypeCode.SqlInt);

    private static readonly TypeInfo BigIntType = TypeInfoConstruction.Init(TdsTypeCode.BigInt);

    private static readonly ColRefId Column = new(1);

    private sealed class Listed() : ValueReference("g", 0)
    {
        public override byte Kind => 0x30;
    }

    private sealed class Environment
    {
        private readonly Dictionary<ValueReference, ColRefId> _columns = new(ReferenceEqualityComparer.Instance);

        public ComparisonFoldContext Context { get; init; } = new() { RecompileBit = true };

        public bool Needs { get; init; } = true;

        public bool Safe { get; init; }

        public bool Lossless { get; init; } = true;

        public bool Nullable { get; init; }

        public bool InList { get; init; } = true;

        public ColRefSet SeenNotNull { get; private set; }

        public BoundExpression? Scalar { get; private set; }

        public ComparisonFoldSteps Steps => new(
            ColumnOf,
            NeedsConversion,
            IsSafeConversion,
            ConvertsWithoutPrecisionLoss,
            ConvertConstant,
            IsNullable,
            IsListedColumn,
            FoldScalar);

        public void Map(ValueReference reference, ColRefId column) => _columns[reference] = column;

        public ColRefId ColumnOf(IdentifierOperator identifier) => _columns[identifier.Value];

        public bool NeedsConversion(TypeInfo source, TypeInfo target, bool ansiPadding) => Needs;

        public bool IsSafeConversion(TypeInfo source, TypeInfo target) => Safe;

        public bool ConvertsWithoutPrecisionLoss(BoundConstant constant, TypeInfo target) => Lossless;

        public BoundConstant ConvertConstant(BoundConstant constant, TypeInfo target) =>
            new(Arena, target, constant.Value, constant.Coercibility);

        public bool IsNullable(BoundExpression expression, ColRefSet notNullColumns)
        {
            SeenNotNull = notNullColumns;
            return Nullable;
        }

        public bool IsListedColumn(ValueReference reference) => InList;

        public BoundExpression FoldScalar(BoundExpression expression)
        {
            Scalar = expression;
            return expression;
        }
    }

    private static FoldInputs Inputs(bool notNull) =>
        new(null, new FoldInput(ColRefSet.Singleton(Column), notNull ? ColRefSet.Singleton(Column) : ColRefSet.Empty));

    private static BoundExpression Identifier(Environment environment, ValueReference? reference = null)
    {
        var value = reference ?? new VariableValueReference("c", 0);
        environment.Map(value, Column);
        return new BoundExpression(new IdentifierOperator(Arena, IntType, 0, value));
    }

    private static BoundExpression Constant(bool isNull = false, TypeInfo? type = null) =>
        new(new BoundConstant(Arena, type ?? IntType, new RuleConstant(false, isNull, isNull ? 0 : 5), 5));

    private static BoundExpression Compare(int kind, BoundExpression left, BoundExpression right) =>
        new(new BoundComparison(Arena, kind), left, right);

    private static void AssertTruth(bool expected, BoundExpression folded)
    {
        var constant = Assert.IsType<BoundConstant>(folded.Operator);
        Assert.Equal(expected ? 1 : 0, constant.Value.Value);
        Assert.False(constant.Value.IsNull);
        Assert.Equal(TdsTypeCode.Bit, constant.Type.Xvt);
        Assert.Empty(folded.Children);
    }

    private static BoundExpression SameColumn(Environment environment, int kind)
    {
        var value = new VariableValueReference("c", 0);
        return Compare(kind, Identifier(environment, value), Identifier(environment, value));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    [InlineData(0x25, false)]
    [InlineData(0x42, true)]
    [InlineData(0xc0, true)]
    public void FoldsANotNullColumnComparedWithItself(int kind, bool expected)
    {
        var environment = new Environment();

        AssertTruth(expected, ComparisonFold.Fold(SameColumn(environment, kind), Inputs(true), environment.Context, environment.Steps));
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(1, null)]
    [InlineData(0x42, true)]
    [InlineData(0x25, false)]
    public void ANullableColumnFoldsOnlyUnderANullSafeOperator(int kind, bool? expected)
    {
        var environment = new Environment();
        var expression = SameColumn(environment, kind);

        var folded = ComparisonFold.Fold(expression, Inputs(false), environment.Context, environment.Steps);

        if (expected is { } truth)
        {
            AssertTruth(truth, folded);
        }
        else
        {
            Assert.Same(expression, environment.Scalar);
        }
    }

    [Fact]
    public void AnUnknownOperatorKindIsLeftToTheScalarFold()
    {
        var environment = new Environment();
        var expression = SameColumn(environment, 8);

        ComparisonFold.Fold(expression, Inputs(true), environment.Context, environment.Steps);

        Assert.Same(expression, environment.Scalar);
    }

    [Fact]
    public void WithoutTheRecompileBitNothingIsDecidedFromNullability()
    {
        var environment = new Environment { Context = new() };
        var expression = SameColumn(environment, 2);

        ComparisonFold.Fold(expression, Inputs(true), environment.Context, environment.Steps);

        Assert.Same(expression, environment.Scalar);
    }

    [Theory]
    [InlineData(0x25, false, true)]
    [InlineData(0x42, false, false)]
    [InlineData(0xc0, false, false)]
    [InlineData(0x25, true, true)]
    [InlineData(0x42, true, false)]
    public void NullTestsOnANotNullColumnFold(int kind, bool nullFirst, bool expected)
    {
        var environment = new Environment();
        var column = Identifier(environment);
        var nothing = Constant(true);

        var folded = ComparisonFold.Fold(
            nullFirst ? Compare(kind, nothing, column) : Compare(kind, column, nothing), Inputs(true), environment.Context, environment.Steps);

        AssertTruth(expected, folded);
    }

    [Fact]
    public void NullTestsOnANullableColumnStay()
    {
        var environment = new Environment();
        var expression = Compare(0x42, Identifier(environment), Constant(true));

        ComparisonFold.Fold(expression, Inputs(false), environment.Context, environment.Steps);

        Assert.Same(expression, environment.Scalar);
    }

    [Fact]
    public void NullIsNullStays()
    {
        var environment = new Environment();
        var expression = Compare(0x42, Constant(true), Constant(true));

        ComparisonFold.Fold(expression, FoldInputs.None, environment.Context, environment.Steps);

        Assert.Same(expression, environment.Scalar);
    }

    [Fact]
    public void NullComparedWithAValueIsNeverTheSame()
    {
        var environment = new Environment();

        AssertTruth(true, ComparisonFold.Fold(Compare(0x25, Constant(true), Constant()), FoldInputs.None, environment.Context, environment.Steps));
    }

    [Theory]
    [InlineData(160, 0, true)]
    [InlineData(150, 8, true)]
    [InlineData(150, 0, false)]
    public void ConvertsTheConstantToTheColumnType(int level, byte byte64, bool converts)
    {
        var environment = new Environment { Context = new() { RecompileBit = true, CompatibilityLevel = level, Byte64 = byte64 } };
        var column = Identifier(environment);
        var constant = Constant(type: BigIntType);
        var expression = Compare(2, column, constant);

        var folded = ComparisonFold.Fold(expression, Inputs(true), environment.Context, environment.Steps);

        if (!converts)
        {
            Assert.Same(expression, environment.Scalar);
            return;
        }

        Assert.Null(environment.Scalar);
        Assert.Same(expression.Operator, folded.Operator);
        Assert.Same(column, folded.Children[0]);
        Assert.Equal(IntType, folded.Children[1]!.Operator.Type);
    }

    [Fact]
    public void KeepsTheConstantOnTheLeft()
    {
        var environment = new Environment { Context = new() { RecompileBit = true, CompatibilityLevel = 160 } };
        var column = Identifier(environment);

        var folded = ComparisonFold.Fold(Compare(1, Constant(type: BigIntType), column), Inputs(true), environment.Context, environment.Steps);

        Assert.Equal(IntType, folded.Children[0]!.Operator.Type);
        Assert.Same(column, folded.Children[1]);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void KeepsTheConstantWhenTheRewriteIsNotNeededOrNotSafe(bool needs, bool safe, bool lossless)
    {
        var environment = new Environment
        {
            Context = new() { RecompileBit = true, CompatibilityLevel = 160 },
            Needs = needs,
            Safe = safe,
            Lossless = lossless,
        };
        var expression = Compare(2, Identifier(environment), Constant(type: BigIntType));

        ComparisonFold.Fold(expression, Inputs(true), environment.Context, environment.Steps);

        Assert.Same(expression, environment.Scalar);
    }

    private static ComparisonFoldContext FirstGate(int level = 0x61, byte databaseByte = 1) =>
        new() { Byte60 = 0x40, DatabaseLevel = level, DatabaseByteC = databaseByte };

    private static ComparisonFoldContext SecondGate(int level = 0x9b, uint word = 0x4000000, byte databaseByte = 1, bool set = true) =>
        new() { Word400Set = set, DatabaseLevel = level, DatabaseWord10 = word, DatabaseByteC = databaseByte };

    public static TheoryData<ComparisonFoldContext, bool> Gates() => new()
    {
        { FirstGate(), true },
        { new() { Byte61 = 8, DatabaseLevel = 0x61, DatabaseByteC = 1 }, true },
        { FirstGate(level: 0x60), false },
        { FirstGate(databaseByte: 0), false },
        { SecondGate(), true },
        { SecondGate(level: 0x9a), false },
        { SecondGate(word: 0), false },
        { SecondGate(databaseByte: 0), false },
        { SecondGate(set: false), false },
    };

    [Theory]
    [MemberData(nameof(Gates))]
    public void FoldsNullIsColumnBehindTheDatabaseGate(ComparisonFoldContext context, bool folds)
    {
        var environment = new Environment { Context = context };
        var expression = Compare(0x42, Constant(true), Identifier(environment));

        var folded = ComparisonFold.Fold(expression, Inputs(true), environment.Context, environment.Steps);

        if (folds)
        {
            AssertTruth(false, folded);
            Assert.True(environment.SeenNotNull.Contains(Column));
        }
        else
        {
            Assert.Same(expression, environment.Scalar);
        }
    }

    [Fact]
    public void TheGatedNullTestStaysWhenTheOtherSideCanBeNull()
    {
        var environment = new Environment { Context = FirstGate(), Nullable = true };
        var expression = Compare(0x25, Identifier(environment), Constant(true));

        ComparisonFold.Fold(expression, Inputs(false), environment.Context, environment.Steps);

        Assert.Same(expression, environment.Scalar);
        Assert.False(environment.SeenNotNull.Contains(Column));
    }

    [Theory]
    [InlineData(0x24, true)]
    [InlineData(0x25, false)]
    public void TheGatedNullTestAcceptsTheIsNullCall(int intrinsic, bool folds)
    {
        var environment = new Environment { Context = FirstGate() };
        var call = new BoundExpression(new BoundIntrinsic(Arena, new BuiltinRuleEntry("call", intrinsic, 2, 2, 0, 0)));
        var expression = Compare(0x25, Constant(true), call);

        var folded = ComparisonFold.Fold(expression, FoldInputs.None, environment.Context, environment.Steps);

        if (folds)
        {
            AssertTruth(true, folded);
        }
        else
        {
            Assert.Same(expression, environment.Scalar);
        }
    }

    [Theory]
    [InlineData(0x25, true, true)]
    [InlineData(0x42, true, false)]
    [InlineData(0x42, false, null)]
    [InlineData(2, true, null)]
    public void FoldsAListedColumnAgainstNull(int kind, bool listed, bool? expected)
    {
        var environment = new Environment
        {
            Context = new() { ByteAd = 8, HasColumnList = true },
            InList = listed,
        };
        var expression = Compare(kind, Identifier(environment, new Listed()), Constant(true));

        var folded = ComparisonFold.Fold(expression, FoldInputs.None, environment.Context, environment.Steps);

        if (expected is { } truth)
        {
            AssertTruth(truth, folded);
        }
        else
        {
            Assert.Same(expression, environment.Scalar);
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(8, false)]
    public void TheListFoldNeedsTheContextBitAndTheList(byte byteAd, bool list)
    {
        var environment = new Environment { Context = new() { ByteAd = byteAd, HasColumnList = list } };
        var expression = Compare(0x42, Identifier(environment, new Listed()), Constant(true));

        ComparisonFold.Fold(expression, FoldInputs.None, environment.Context, environment.Steps);

        Assert.Same(expression, environment.Scalar);
    }

    [Fact]
    public void ReadsNotNullFromTheInputThatOutputsTheColumnElseTheLastOne()
    {
        var other = new ColRefId(2);
        var owner = new FoldInput(ColRefSet.Singleton(Column), ColRefSet.Singleton(Column));
        var last = new FoldInput(ColRefSet.Singleton(other), ColRefSet.Singleton(new ColRefId(3)));

        Assert.True(new FoldInputs([owner, last], null).IsNotNull(Column));
        Assert.True(new FoldInputs([owner, last], null).IsNotNull(new ColRefId(3)));
        Assert.False(new FoldInputs([last, owner], null).IsNotNull(new ColRefId(3)));
        Assert.False(new FoldInputs([], owner).IsNotNull(Column));
        Assert.True(new FoldInputs(null, owner).IsNotNull(Column));
        Assert.False(new FoldInputs(null, new FoldInput(ColRefSet.Empty, ColRefSet.Singleton(Column))).IsNotNull(Column));
        Assert.False(FoldInputs.None.IsNotNull(Column));
    }
}
