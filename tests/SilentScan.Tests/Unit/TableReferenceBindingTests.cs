using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TableReferenceBindingTests
{
    private static int[] Numbers(TableReferenceFacts facts) => TableReferenceBinding.Check(facts).Select(e => e.Number).ToArray();

    [Fact]
    public void APlainTableReferenceRaisesNothing() => Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { IsTable = true }));

    [Fact]
    public void ACteWithAnArgumentRaises215And208()
    {
        var errors = TableReferenceBinding.Check(new TableReferenceFacts { ResolvesToCte = true, HasArgument = true });
        Assert.Equal([215, 208], errors.Select(e => e.Number));
        Assert.Equal(0xc0, errors[1].State);
    }

    [Fact]
    public void ACteWithASecondChildOrATemporalClauseRaisesTheirErrors()
    {
        Assert.Equal([494, 494], Numbers(new TableReferenceFacts { ResolvesToCte = true, HasSecondChild = true }));
        Assert.Equal([13544], Numbers(new TableReferenceFacts { ResolvesToCte = true, HasTemporalClause = true }));
    }

    [Fact]
    public void AFunctionWithoutArgumentsRaises216()
    {
        var errors = TableReferenceBinding.Check(new TableReferenceFacts { IsTableFunction = true });
        Assert.Equal([216, 208], errors.Select(e => e.Number));
        Assert.Equal(0xc1, errors[1].State);
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { IsTableFunction = true, HasArgument = true }));
    }

    [Fact]
    public void ATableGivenArgumentsRaises215And208WithState0xc2()
    {
        var errors = TableReferenceBinding.Check(new TableReferenceFacts { IsTable = true, HasArgument = true });
        Assert.Equal([215, 208], errors.Select(e => e.Number));
        Assert.Equal(0xc2, errors[1].State);
    }

    [Fact]
    public void ATableGivenNamedArgumentsReportsEachOne()
    {
        var facts = new TableReferenceFacts { IsTable = true, HasArgument = true, ArgumentCount = 2, NonEmptyArgumentTexts = 2, QueryIsShowplanConstants = true };
        Assert.Equal([207, 207, 207, 215, 208], Numbers(facts));
    }

    [Fact]
    public void AKeywordHintArgumentIsNotAnError() =>
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { IsTable = true, HasArgument = true, ArgumentIsKeywordHint = true }));

    [Fact]
    public void NoExpandNeedsAnIndexedView()
    {
        Assert.Equal([8171, 8171], Numbers(new TableReferenceFacts { ArgumentIsKeywordHint = true, HasArgument = true, NoExpandHint = true }));
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { ArgumentIsKeywordHint = true, HasArgument = true, NoExpandHint = true, IsIndexedView = true }));
    }

    [Fact]
    public void SnapshotAndHekatonHintsAreChecked()
    {
        Assert.Equal([367, 367], Numbers(new TableReferenceFacts { ArgumentIsKeywordHint = true, HasArgument = true, SnapshotHint = true }));
        Assert.Equal([4100], Numbers(new TableReferenceFacts { ArgumentIsKeywordHint = true, HasArgument = true, IsHekatonTable = true, HekatonHintsValid = false }));
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { ArgumentIsKeywordHint = true, HasArgument = true, IsHekatonTable = true, SnapshotHint = true }));
    }

    [Fact]
    public void OptionHintsReportMissingDuplicateAndRejectedHints()
    {
        var match = new OptionTableHint(true, false, false, 0x40);
        Assert.Equal([8724, 8724], Numbers(new TableReferenceFacts { OptionHints = [match] }));
        Assert.Equal([8721, 8721], Numbers(new TableReferenceFacts { HasHintsObject = true, OptionHints = [match with { AlreadyApplied = true }] }));
        Assert.Equal([8722], Numbers(new TableReferenceFacts { HasHintsObject = true, OptionHints = [match] }));
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { HasHintsObject = true, TableHintFlags = 0x40, OptionHints = [match] }));
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { HasHintsObject = true, TableHintFlags = 0x40, OptionHints = [match with { HintFlags = 0x40 | 0x4000000 }] }));
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { HasHintsObject = true, TableHintFlags = 0x40, OptionHints = [match, match with { MatchesExposedName = false }, match with { SkippedForTarget = true }] }));
    }

    [Fact]
    public void TemporalClausesAreCheckedPerObjectKind()
    {
        Assert.Equal([13590], Numbers(new TableReferenceFacts { HasTemporalClause = true, HasDefaultTemporalClause = true, IsSystemTemporalTable = true }));
        Assert.Equal([13544], Numbers(new TableReferenceFacts { HasTemporalClause = true }));
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { HasTemporalClause = true, IsSystemTemporalTable = true }));
        Assert.Equal([13544], Numbers(new TableReferenceFacts { HasTemporalClause = true, IsView = true }));
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { HasTemporalClause = true, IsView = true, ViewAllowsTemporal = true }));
        Assert.Equal([13586], Numbers(new TableReferenceFacts { HasTemporalClause = true, IsExternal = true, IsSystemTemporalTable = true }));
    }

    [Fact]
    public void ACatalogObjectAndAnUnresolvedViewAnchorRaiseTheirErrors()
    {
        Assert.Equal([2779, 2779], Numbers(new TableReferenceFacts { IsCatalogObjectWithRestriction = true }));
        Assert.Empty(TableReferenceBinding.Check(new TableReferenceFacts { IsCatalogObjectWithRestriction = true, RestrictionExempt = true }));
        Assert.Equal([274], Numbers(new TableReferenceFacts { ViewAnchorResolved = false }));
    }
}
