using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ConvertNodeFoldTests
{
    private static readonly TypeInfo Number = new(TdsTypeCode.SqlInt, 0, 4, 0, 0, 0);

    private static BoundExpression Constant(byte type = TdsTypeCode.SqlInt) => new(new FakeConstant(new TypeInfo { Xvt = type }));

    private static (ConvertOperator Convert, BoundExpression Node) Node(TypeInfo target, BoundExpression child)
    {
        var convert = new FakeConvert(target);
        return (convert, new BoundExpression(convert, child));
    }

    private static BoundExpression Fold(FakeConvertEnvironment environment, TypeInfo target, BoundExpression? child = null, QueryBindState? query = null)
    {
        var (convert, node) = Node(target, child ?? Constant());
        return ConvertNodeFold.Fold(convert, node, query, environment);
    }

    [Fact]
    public void AFailedStatementDoesNotFoldUserTypes()
    {
        var environment = new FakeConvertEnvironment();
        environment.CurrentStatementErrors.Failed = true;
        Assert.IsType<FakeConvert>(Fold(environment, new TypeInfo { Xvt = TdsTypeCode.UserDefined }).Operator);
        Assert.Empty(environment.Calls);
        Fold(environment, Number);
        Assert.Contains("evaluate", environment.Calls);
    }

    [Theory]
    [InlineData(true, TdsTypeCode.SqlInt, TdsTypeCode.SqlVariant, false)]
    [InlineData(false, TdsTypeCode.SqlInt, TdsTypeCode.SqlVariant, true)]
    [InlineData(true, TdsTypeCode.SqlVariant, TdsTypeCode.SqlVariant, true)]
    [InlineData(true, TdsTypeCode.SqlInt, TdsTypeCode.SqlInt, true)]
    public void AVariantConstantIsKeptWhenTheContextAsks(bool context, byte target, byte constantType, bool folds)
    {
        var environment = new FakeConvertEnvironment { ContextKeepsVariantConstants = context };
        var result = Fold(environment, new TypeInfo { Xvt = target, Length = 4 }, Constant(constantType));
        Assert.Equal(folds, environment.Calls.Contains("compile"));
        Assert.Equal(folds, result.Operator is FakeConstant);
    }

    [Theory]
    [InlineData(true, TdsTypeCode.VarChar, 0x80, true)]
    [InlineData(false, TdsTypeCode.VarChar, 0x80, false)]
    [InlineData(true, TdsTypeCode.NVarChar, 0x80, false)]
    [InlineData(true, TdsTypeCode.VarChar, 0, false)]
    public void Utf8TargetsInNativeProceduresRaise(bool native, byte target, int collation, bool raises)
    {
        var environment = new FakeConvertEnvironment { NativeProcedure = native };
        Fold(environment, new TypeInfo(target, 0, 4, 0, 0, collation), query: new QueryBindState());
        Assert.Equal(raises, environment.Raised.Contains(12356));
        Assert.Contains("compile", environment.Calls);
    }

    [Fact]
    public void TheNotNullBitFollowsTheConvertMark()
    {
        var (convert, node) = Node(Number, Constant());
        convert.MarksFoldedConstantNotNull = true;
        var folded = ConvertNodeFold.Fold(convert, node, null, new FakeConvertEnvironment());
        Assert.Equal(1, folded.Operator.Type.Flags & 1);

        var (_, unmarked) = Node(Number, Constant());
        var plain = ConvertNodeFold.Fold((ConvertOperator)unmarked.Operator, unmarked, null, new FakeConvertEnvironment());
        Assert.Equal(0, plain.Operator.Type.Flags & 1);
        Assert.True(((ConstantOperator)plain.Operator).ProducedByFold);
    }

    [Fact]
    public void OnlyConstantArgumentsAllowedByTheOperatorFold()
    {
        var environment = new FakeConvertEnvironment();
        Fold(environment, Number, new BoundExpression(new FakeOperator(ScalarClassNo.Identifier)));
        Fold(new FakeConvertEnvironment { ExternalEvaluation = false }, Number);
        Assert.Empty(environment.Calls);
    }

    [Theory]
    [InlineData(TdsTypeCode.VarChar, 0xffff)]
    [InlineData(TdsTypeCode.Text, 16)]
    [InlineData(TdsTypeCode.NText, 16)]
    [InlineData(TdsTypeCode.Image, 16)]
    public void UnlimitedAndLargeObjectTargetsDoNotFold(byte target, int length)
    {
        var environment = new FakeConvertEnvironment();
        Assert.IsType<FakeConvert>(Fold(environment, new TypeInfo { Xvt = target, Length = (ushort)length }).Operator);
        Assert.Empty(environment.Calls);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void ANotEvaluableFoldRunsOnlyWhenBothAsk(bool anyway, bool allows, bool evaluates)
    {
        var environment = new FakeConvertEnvironment { Compiled = new CompiledFold(null, false), EvaluatesAnyway = allows };
        ConstantFold.Fold(new FakeConvert(Number), new BoundExpression(new FakeConvert(Number), Constant()), null, environment, evaluateAnyway: anyway);
        Assert.Equal(evaluates, environment.Calls.Contains("evaluate"));
        Assert.Equal("complete", environment.Calls[^1]);
    }

    [Fact]
    public void KnownErrorsAndPendingIssuesLeaveTheExpression()
    {
        foreach (var environment in new[]
        {
            new FakeConvertEnvironment { Compiled = new CompiledFold(new FoldError(2, 45), true) },
            new FakeConvertEnvironment { Evaluated = new EvaluatedFold(new FoldError(2, 45), 0, null) },
            new FakeConvertEnvironment { Evaluated = new EvaluatedFold(null, 1, null) },
        })
        {
            var result = Fold(environment, Number);
            Assert.IsType<FakeConvert>(result.Operator);
            Assert.Equal("complete", environment.Calls[^1]);
            Assert.Empty(environment.Raised);
        }
    }

    [Fact]
    public void UnknownErrorsPropagate()
    {
        var environment = new FakeConvertEnvironment { Evaluated = new EvaluatedFold(new FoldError(8, 1), 0, null) };
        Assert.Equal(new FoldError(8, 1), Assert.Throws<UnhandledFoldErrorException>(() => Fold(environment, Number)).Error);
        Assert.Equal("complete", environment.Calls[^1]);
    }

    [Theory]
    [InlineData(true, 2, 0xc6, 0xff, 0, 0x20, 2)]
    [InlineData(false, 2, 0xd8, 0xfd, 0x20, 0, 1)]
    [InlineData(false, 0, 0xc6, 0xff, 0, 0x20, 0)]
    [InlineData(false, 2, 0xc7, 0xff, 0, 0x20, 0)]
    [InlineData(false, 2, 0xc6, 0xff, 0x20, 0, 0)]
    [InlineData(false, 2, 0xc6, 0xfd, 0, 0x20, 0)]
    [InlineData(false, 2, 0xc6, 0x63, 0x20, 0x20, 0)]
    public void AbandonedFoldsRaiseInNativeModules(bool native, byte level, int statement, int targetClass, byte flags318, byte flags328, int count)
    {
        var environment = new FakeConvertEnvironment
        {
            Compiled = new CompiledFold(new FoldError(2, 45), true),
            ExecutionLevelIsNativelyCompiled = native,
            ExecutionLevelStatement = new ExecutionLevelStatement(level, statement),
            Target = new NativeTargetFacts(targetClass, flags318, flags328),
        };
        Fold(environment, Number, query: new QueryBindState());
        Assert.Equal(count, environment.Raised.Count(r => r == 5337));
    }

    [Fact]
    public void NativeTableErrorNeedsAQuery()
    {
        var environment = new FakeConvertEnvironment
        {
            Compiled = new CompiledFold(new FoldError(2, 45), true),
            ExecutionLevelStatement = new ExecutionLevelStatement(2, 0xc6),
            Target = new NativeTargetFacts(0xff, 0, 0x20),
        };
        Fold(environment, Number);
        Assert.Empty(environment.Raised);
    }

    [Theory]
    [InlineData(2, 0, true)]
    [InlineData(5, 6, true)]
    [InlineData(5, 17, true)]
    [InlineData(5, 18, true)]
    [InlineData(5, 35, true)]
    [InlineData(5, 36, true)]
    [InlineData(5, 37, true)]
    [InlineData(5, 42, true)]
    [InlineData(5, 7, false)]
    [InlineData(22, 1, true)]
    [InlineData(23, 1, true)]
    [InlineData(26, 28, true)]
    [InlineData(26, 27, false)]
    [InlineData(36, 2, true)]
    [InlineData(36, 23, true)]
    [InlineData(36, 3, false)]
    [InlineData(62, 92, false)]
    [InlineData(62, 91, true)]
    [InlineData(65, 32, false)]
    [InlineData(65, 33, false)]
    [InlineData(65, 36, false)]
    [InlineData(65, 37, false)]
    [InlineData(65, 34, true)]
    [InlineData(66, 1, true)]
    [InlineData(69, 1, true)]
    [InlineData(81, 1, true)]
    [InlineData(94, 1, true)]
    [InlineData(98, 1, true)]
    [InlineData(103, 1, true)]
    [InlineData(1, 1, false)]
    [InlineData(104, 1, false)]
    public void KnownFoldErrorList(int major, int minor, bool known) =>
        Assert.Equal(known, ConstantFold.IsKnownFoldError(new FoldError(major, minor)));

    [Fact]
    public void GenerateAndFoldFoldsThePlainlyTransformedNode()
    {
        var environment = new FakeConvertEnvironment { ExternalEvaluation = false };
        var request = new ConvertRequest(Fake.Arena, Number, Constant(), 0, 0, 0, null);
        var result = ConvertNodeAndFold.Generate(request, new QueryBindState(), environment);
        Assert.Equal(["plain"], environment.Calls);
        Assert.IsType<FakeConvert>(result.Operator);
    }

    [Fact]
    public void ANonConvertResultIsFoldedByItsOwnOperator()
    {
        var environment = new FakeConvertEnvironment();
        var request = new ConvertRequest(Fake.Arena, new TypeInfo { Xvt = TdsTypeCode.Xml }, Constant(), 0, 0, 0, null);
        ConvertNodeAndFold.Generate(request, new QueryBindState(), environment);
        Assert.Equal("foldOther", environment.Calls[^1]);
    }
}
