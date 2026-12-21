using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ExpressionQueryTargetTests
{
    private static int Word(string name)
    {
        Assert.True(CollationWords.TryGet(name, out var word));
        return word;
    }

    private static TypeInfo Of(byte xvt, ushort length, byte flags = 0) => new(xvt, flags, length, 0, 0, Word("Latin1_General_CI_AS"));

    [Fact]
    public void FitToChild_DoublesTheLengthOfANarrowStringChild()
    {
        var fitted = ExpressionQueryTarget.FitToChild(Of(TdsTypeCode.NVarChar, 10), Of(TdsTypeCode.VarChar, 30));
        Assert.Equal(60, fitted.Length);
        Assert.Equal(TdsTypeCode.NVarChar, fitted.Xvt);
    }

    [Fact]
    public void FitToChild_KeepsTheLengthOfAWideStringChild() =>
        Assert.Equal(60, ExpressionQueryTarget.FitToChild(Of(TdsTypeCode.NVarChar, 10), Of(TdsTypeCode.NVarChar, 60)).Length);

    [Fact]
    public void FitToChild_UsesFourTimesPlusFourForABinaryChild() =>
        Assert.Equal((16 * 4) + 4, ExpressionQueryTarget.FitToChild(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarBinary, 16)).Length);

    [Fact]
    public void FitToChild_UsesEightThousandForAnUnlimitedChild()
    {
        Assert.Equal(16000, ExpressionQueryTarget.FitToChild(Of(TdsTypeCode.NVarChar, 10), Of(TdsTypeCode.VarChar, ushort.MaxValue)).Length);
        Assert.Equal((8000 * 4) + 4, ExpressionQueryTarget.FitToChild(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarBinary, ushort.MaxValue)).Length);
    }

    [Fact]
    public void FitToChild_LeavesTheTargetAloneForOtherChildTypes()
    {
        var target = Of(TdsTypeCode.NVarChar, 10);
        Assert.Equal(target, ExpressionQueryTarget.FitToChild(target, new TypeInfo(TdsTypeCode.SqlInt, 0, 4, 10, 0, 0)));
    }

    [Fact]
    public void FitToChild_KeepsTheCollationOfACharacterTarget() =>
        Assert.Equal(Word("Latin1_General_CI_AS"), ExpressionQueryTarget.FitToChild(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarChar, 30)).CollationWord);

    [Fact]
    public void FitToChild_SetsTheNoTrimFlagForAWideTargetAndClearsItForANarrowOne()
    {
        Assert.NotEqual(0, ExpressionQueryTarget.FitToChild(Of(TdsTypeCode.NVarChar, 10), Of(TdsTypeCode.VarChar, 30)).Flags & 2);
        Assert.Equal(0, ExpressionQueryTarget.FitToChild(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarChar, 30)).Flags & 2);
        Assert.NotEqual(0, ExpressionQueryTarget.FitToChild(Of(TdsTypeCode.VarChar, 10, 2), Of(TdsTypeCode.VarChar, 30)).Flags & 2);
    }

    [Fact]
    public void FitToChild_GivesAVariantTargetItsFixedLength() =>
        Assert.Equal(0x1f50, ExpressionQueryTarget.FitToChild(new TypeInfo(TdsTypeCode.SqlVariant, 0, 8, 0, 0, 0), Of(TdsTypeCode.VarChar, 30)).Length);

    [Fact]
    public void Plan_FitsOnlyWhenAsked()
    {
        var target = Of(TdsTypeCode.NVarChar, 10);
        var child = Of(TdsTypeCode.VarChar, 30);
        Assert.Equal(10, ExpressionQueryTarget.Plan(target, child, ExpressionQueryOptions.ConvertToTarget).Target.Length);
        Assert.Equal(60, ExpressionQueryTarget.Plan(target, child, ExpressionQueryOptions.ConvertToTarget | ExpressionQueryOptions.FitLengthToChild).Target.Length);
    }

    [Fact]
    public void Plan_MarksCharacterTargetsAndBinaryTrimmingAndFloatingTargets()
    {
        var plan = ExpressionQueryTarget.Plan(Of(TdsTypeCode.VarChar, 10), Of(TdsTypeCode.VarBinary, 8), ExpressionQueryOptions.TrimBinary);
        Assert.Equal(2, plan.CharacterMarker);
        Assert.True(plan.TrimBinary);
        Assert.False(plan.IsImprecise);
        Assert.True(ExpressionQueryTarget.Plan(new TypeInfo(TdsTypeCode.Real, 0, 4, 24, 0, 0), Of(TdsTypeCode.SqlInt, 4), ExpressionQueryOptions.None).IsImprecise);
    }

    [Fact]
    public void ColumnTypeMatches_NeedsAStringTypeAColumnAndEqualTypes()
    {
        var converted = Of(TdsTypeCode.VarChar, 20);
        Assert.True(ExpressionQueryTarget.ColumnTypeMatches(converted, converted, true));
        Assert.False(ExpressionQueryTarget.ColumnTypeMatches(converted, converted, false));
        Assert.False(ExpressionQueryTarget.ColumnTypeMatches(converted, Of(TdsTypeCode.VarChar, 21), true));
        Assert.False(ExpressionQueryTarget.ColumnTypeMatches(new TypeInfo(TdsTypeCode.SqlInt, 0, 4, 10, 0, 0), new TypeInfo(TdsTypeCode.SqlInt, 0, 4, 10, 0, 0), true));
    }

    [Fact]
    public void AnsiTrimAndForcedTrim_FollowTheFlagsOfCharacterAndBinaryTypes()
    {
        Assert.False(ExpressionQueryTarget.AnsiTrim(Of(TdsTypeCode.VarChar, 10)));
        Assert.True(ExpressionQueryTarget.AnsiTrim(Of(TdsTypeCode.VarChar, 10, 2)));
        Assert.True(ExpressionQueryTarget.AnsiTrim(Of(TdsTypeCode.NVarChar, 10)));
        Assert.True(ExpressionQueryTarget.ForcesTrim(Of(TdsTypeCode.VarChar, 10, 4)));
        Assert.False(ExpressionQueryTarget.ForcesTrim(Of(TdsTypeCode.NVarChar, 10, 4)));
    }
}
