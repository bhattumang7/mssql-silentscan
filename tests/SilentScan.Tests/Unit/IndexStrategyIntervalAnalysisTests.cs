using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyIntervalAnalysisTests
{
    private static readonly SqlType Int = new(SqlTypeCategory.Int);

    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(static id => new ColRefId(id)));

    private static IndexStrategyColumnRef Column(int id) => new(new ColRefId(id), 0x23);

    private static IndexStrategyOperand Col(int id, SqlType? type = null) =>
        new(0x63) { Column = Column(id), Type = type ?? Int, UsedColumns = Columns(id), MemberKind = 1 };

    private static IndexStrategyOperand Const(SqlType? type = null, bool isNull = false, int number = 0) =>
        new(0x62) { Type = type ?? Int, IsNullConstant = isNull, ConstantNumber = number, MemberKind = 4 };

    private static IndexStrategyOperand Param(SqlType? type = null) =>
        new(0x63) { Type = type ?? Int, IsParameterOrVariable = true, MemberKind = 4 };

    private static IndexStrategyConjunct Compare(int type, IndexStrategyOperand left, IndexStrategyOperand right) =>
        new()
        {
            OperatorId = 0x64,
            ComparisonType = type,
            Values = [left, right],
            SecondOperandIsNullConstant = right.IsNullConstant,
        };

    private static IndexStrategyConjunct Both(params IndexStrategyConjunct[] operands) =>
        new() { OperatorId = 0x59, LogicalKind = 0, Operands = operands };

    private static IndexStrategyConjunct Either(params IndexStrategyConjunct[] operands) =>
        new() { OperatorId = 0x59, LogicalKind = 2, Operands = operands };

    private static IndexStrategyTableFacts Table(long pages = 10, double rows = 500, byte flags = 0) =>
        new() { Columns = Columns(1, 2), Pages = pages, CardinalityObjectRows = rows, FlagsD2 = flags };

    private static IndexStrategyPredicateInfo Analyse(
        IndexStrategyConjunct conjunct,
        IndexStrategyTableFacts? table = null,
        IndexStrategyContext? context = null,
        IndexStrategyColumnRef? column = null) =>
        IndexStrategyIntervalAnalysis.IntervalPredicate(
            context ?? new IndexStrategyContext(),
            table ?? Table(),
            conjunct,
            column ?? Column(1),
            new IndexStrategyPredicateInfo(1, 0));

    [Theory]
    [InlineData(1, 4)]
    [InlineData(3, 4)]
    [InlineData(4, 3)]
    [InlineData(6, 3)]
    [InlineData(2, 2)]
    [InlineData(5, 1)]
    public void AComparisonWithAConstantTakesTheKindOfItsOperator(int type, int kind) =>
        Assert.Equal(kind, Analyse(Compare(type, Col(1), Const())).Kind);

    [Fact]
    public void AColumnOnTheRightReversesTheComparison() =>
        Assert.Equal(3, Analyse(Compare(1, Const(), Col(1))).Kind);

    [Fact]
    public void AnEqualityMarksConstantsAndParameters()
    {
        var constant = Analyse(Compare(2, Col(1), Const()));
        var parameter = Analyse(Compare(2, Col(1), Param()));
        var expression = Analyse(Compare(2, Col(1), new IndexStrategyOperand(0) { Type = Int }));

        Assert.Equal(1, constant.Column);
        Assert.Equal(IndexStrategyPredicateInfo.AddsSecondEquality, constant.Marks);
        Assert.Equal(IndexStrategyPredicateInfo.EqualitySecondMark, constant.SecondMarks);
        Assert.Equal(0x42, parameter.Marks);
        Assert.Equal(0x40, expression.Marks);
    }

    [Fact]
    public void IsNullIsAnEqualityWithAnUnknownValueAndIsNotNullTakesKindNine()
    {
        var isNull = Analyse(Compare(0x42, Col(1), Const(isNull: true)));
        var isNotNull = Analyse(Compare(0x25, Col(1), Const(isNull: true)));
        var otherColumn = Analyse(Compare(0x25, Col(2), Const(isNull: true)));

        Assert.Equal(2, isNull.Kind);
        Assert.Equal(0x42, isNull.Marks);
        Assert.Equal(9, isNotNull.Kind);
        Assert.Equal(1, isNotNull.Column);
        Assert.Equal(1, otherColumn.Kind);
    }

    [Fact]
    public void ComparisonsThatCannotSeekStayUnusable()
    {
        Assert.Equal(1, Analyse(Compare(2, Col(2), Const())).Kind);
        Assert.Equal(1, Analyse(Compare(2, Col(9), Const())).Kind);
        Assert.Equal(1, Analyse(Compare(2, Col(1), Col(2))).Kind);
        Assert.Equal(1, Analyse(Compare(1, Col(1), Const()), column: Column(1) with { IsVirtualColumn = true }).Kind);
        Assert.Equal(2, Analyse(Compare(2, Col(1), Const()), column: Column(1) with { IsVirtualColumn = true }).Kind);
    }

    [Theory]
    [InlineData("Latin1_General_CI_AS", 0, 9)]
    [InlineData("Latin1_General_CI_AS", 2, 1)]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", 0, 1)]
    public void AConvertedColumnSeeksOnlyWhenTheCollationAllowsARange(string collation, int flags, int kind)
    {
        var varchar = new SqlType(SqlTypeCategory.VarChar, Length: 10, Collation: new Collation(collation));
        var wide = new SqlType(SqlTypeCategory.NVarChar, Length: 10, Collation: new Collation(collation));
        var converted = new IndexStrategyOperand(0x60) { Type = wide, Source = Col(1, varchar), UsedColumns = Columns(1) };

        var info = Analyse(Compare(2, converted, Param(wide)), Table(flags: (byte)flags));

        Assert.Equal(kind, info.Kind);
        Assert.Equal(kind == 9, info.HasIndexResidual);
    }

    [Fact]
    public void AStyledConvertIsRejectedUnderCorrectConversionSemantics()
    {
        var converted = new IndexStrategyOperand(0x60) { Type = Int, Source = Col(1), StyledConvert = true };
        var conjunct = Compare(2, converted, Const());

        Assert.Equal(2, Analyse(conjunct).Kind);
        Assert.Equal(1, Analyse(conjunct, context: new IndexStrategyContext { CorrectConversionSemantics = true }).Kind);
    }

    [Fact]
    public void ADisjunctionOfPointsTakesKindFive()
    {
        var info = Analyse(Either(Compare(2, Col(1), Const()), Compare(2, Const(), Col(1))));

        Assert.Equal(5, info.Kind);
        Assert.Equal(1, info.Column);
    }

    [Fact]
    public void ADisjunctionOfRangesTakesKindNine()
    {
        var info = Analyse(Either(Compare(1, Col(1), Const()), Compare(4, Col(1), Const())));

        Assert.Equal(9, info.Kind);
        Assert.Equal(0x80, info.Marks);
        Assert.Equal(1, Analyse(
            Either(Compare(1, Col(1), Const()), Compare(4, Col(1), Const())),
            column: Column(1) with { IsVirtualColumn = true }).Kind);
    }

    [Theory]
    [InlineData(10, 500, 9)]
    [InlineData(1, 500, 1)]
    [InlineData(10, 19, 1)]
    public void ADisjunctionWithUnknownValuesIsSizeGated(long pages, double rows, int kind)
    {
        var conjunct = Either(Compare(2, Col(1), Param()), Compare(4, Col(1), Param()));

        Assert.Equal(kind, Analyse(conjunct, Table(pages, rows)).Kind);
    }

    [Fact]
    public void TheSizeGatesAreSkippedByHintsSettingsAndMemoryOptimizedTables()
    {
        var conjunct = Either(Compare(2, Col(1), Param()), Compare(4, Col(1), Param()));
        var small = Table(1, 1);

        Assert.Equal(9, Analyse(conjunct, small with { HasForceSeekHint = true }).Kind);
        Assert.Equal(9, Analyse(conjunct, small with { HasSeekColumnsHint = true }).Kind);
        Assert.Equal(9, Analyse(conjunct, small with { FlagsD2 = 2 }).Kind);
        Assert.Equal(9, Analyse(conjunct, small, new IndexStrategyContext { KeepsLongDisjunctions = true }).Kind);
        Assert.Equal(1, Analyse(
            Either(Enumerable.Repeat(Compare(2, Col(1), Param()), 3).Append(Compare(4, Col(1), Param()))
                .Append(Compare(4, Col(1), Param())).ToArray()),
            Table(2, 500)).Kind);
    }

    [Fact]
    public void AConjunctionNeedsAtMostOneBoundPerSide()
    {
        var range = Analyse(Both(Compare(4, Col(1), Const()), Compare(1, Col(1), Const())));

        Assert.Equal(9, range.Kind);
        Assert.Equal(0, range.Marks);
        Assert.Equal(1, Analyse(Both(Compare(4, Col(1), Const()), Compare(6, Col(1), Const()))).Kind);
        Assert.Equal(1, Analyse(Both(Compare(1, Col(1), Const()), Compare(3, Col(1), Const()))).Kind);
        Assert.Equal(1, Analyse(Both(Compare(4, Col(1), Const()), Compare(2, Col(1), Const()))).Kind);
        Assert.Equal(1, Analyse(Both(Compare(0x25, Col(1), Const(isNull: true)))).Kind);
        Assert.Equal(1, Analyse(Both(Compare(4, Col(2), Const()))).Kind);
    }

    private static IndexStrategyConjunct Like(IndexStrategyOperand pattern, int flags = 0x3c, IndexStrategyOperand? first = null) =>
        new()
        {
            OperatorId = 0x58,
            IntrinsicId = 0x1ad,
            Values = [first ?? Col(1), pattern, Const(), Const(), Const(), Const(number: flags)],
        };

    [Theory]
    [InlineData(0x3c, 9)]
    [InlineData(0x04, 3)]
    [InlineData(0x08, 4)]
    [InlineData(0, 1)]
    public void AConstantPatternIsAnalysedThroughItsBounds(int flags, int kind)
    {
        var info = Analyse(Like(Const(), flags));

        Assert.Equal(kind, info.Kind);
        Assert.Equal(kind != 1, info.HasIndexResidual);
    }

    [Theory]
    [InlineData(0x04, 4)]
    [InlineData(0x14, 6)]
    [InlineData(0x08, 1)]
    [InlineData(0x28, 3)]
    public void TheLikeFlagsChooseTheBoundOperator(int flags, int type) =>
        Assert.Equal(type, IndexStrategyIntervalAnalysis.BoundsFromLike(Like(Const(), flags))!.ComparisonType);

    [Fact]
    public void ANonConstantPatternSeeksWithAResidual()
    {
        var info = Analyse(Like(Param()));
        var enclave = Param(new SqlType(SqlTypeCategory.NVarChar, IsMax: true)) with { EnclaveCompareRequired = true };

        Assert.Equal(9, info.Kind);
        Assert.Equal(0x50, info.Marks);
        Assert.True(info.HasIndexResidual);
        Assert.Equal(1, Analyse(Like(enclave)).Kind);
        Assert.Equal(1, Analyse(Like(Col(1))).Kind);
        Assert.Equal(1, Analyse(Like(Param(), first: Col(2))).Kind);
        Assert.Equal(1, Analyse(Like(Param(), first: Col(1, new SqlType(SqlTypeCategory.Text)))).Kind);
    }

    [Fact]
    public void OnlyTheTransparentIntrinsicIsLookedThroughInALikeColumn()
    {
        IndexStrategyOperand Wrapped(int id) => new(0x58) { IntrinsicId = id, Source = Col(1), Type = Int };

        Assert.Equal(9, Analyse(Like(Param(), first: Wrapped(0x8a))).Kind);
        Assert.Equal(1, Analyse(Like(Param(), first: Wrapped(0x8b))).Kind);
    }

    [Fact]
    public void ARegexpPatternNeedsItsFeatureSwitch()
    {
        var conjunct = Like(Const()) with { IntrinsicId = 0x28f, RegexpBounds = Compare(4, Col(1), Const()) };
        var enabled = new IndexStrategyContext { FeatureSwitch = static id => id == 421 };

        Assert.Equal(3, Analyse(conjunct, context: enabled).Kind);
        Assert.Equal(1, Analyse(conjunct with { RegexpBounds = null }, context: enabled).Kind);
        Assert.Equal(1, Analyse(conjunct).Kind);
    }
}
