namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct OptionTableHint(bool MatchesExposedName, bool SkippedForTarget, bool AlreadyApplied, ulong HintFlags)
{
    private const ulong ComparedFlagBits = 0xFFFFFFFF9BFFFFFF;

    public bool AcceptedBy(ulong tableHintFlags) => ((tableHintFlags ^ HintFlags) & ComparedFlagBits) == 0;
}

public sealed record TableReferenceFacts
{
    public IReadOnlyList<OptionTableHint> OptionHints { get; init; } = [];

    public bool HasHintsObject { get; init; }

    public ulong TableHintFlags { get; init; }

    public bool ResolvesToCte { get; init; }

    public bool HasArgument { get; init; }

    public int ArgumentCount { get; init; }

    public bool ArgumentIsKeywordHint { get; init; }

    public bool HasSecondChild { get; init; }

    public bool HasTemporalClause { get; init; }

    public bool HasDefaultTemporalClause { get; init; }

    public bool IsCatalogObjectWithRestriction { get; init; }

    public bool RestrictionExempt { get; init; }

    public bool IsTable { get; init; }

    public bool IsTableFunction { get; init; }

    public bool IsHekatonTable { get; init; }

    public bool HekatonHintsValid { get; init; } = true;

    public bool IsIndexedView { get; init; }

    public bool NoExpandHint { get; init; }

    public bool SnapshotHint { get; init; }

    public bool IsExternal { get; init; }

    public bool IsSystemTemporalTable { get; init; }

    public bool IsView { get; init; }

    public bool QueryHasErrors { get; init; }

    public bool ViewAllowsTemporal { get; init; }

    public bool ViewAnchorResolved { get; init; } = true;

    public bool QueryIsShowplanConstants { get; init; }

    public int NonEmptyArgumentTexts { get; init; }
}

public static class TableReferenceBinding
{
    public const int AlreadyHinted = 8721;

    public const int NoHintsObject = 8724;

    public const int HintsRejected = 8722;

    public const int NotATableFunction = 215;

    public const int BindFailure = 208;

    public const int ExtraArguments = 494;

    public const int TemporalOnUnsupported = 13544;

    public const int TemporalGivenTwice = 13590;

    public const int TemporalOnExternal = 13586;

    public const int CatalogObjectRestricted = 2779;

    public const int NoExpandOnNonIndexedView = 8171;

    public const int HekatonHintsRejected = 4100;

    public const int SnapshotOnNonHekaton = 367;

    public const int ArgumentOnTable = 207;

    public const int FunctionWithoutArguments = 216;

    public const int ViewAnchorUnresolved = 274;

    private const int ErrorSeverity = 16;

    private const int FatalSeverity = 25;

    public static void Check(TableReferenceFacts facts, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(errors);
        OptionHints(facts, errors);
        if (facts.ResolvesToCte)
        {
            CteErrors(facts, errors);
            return;
        }

        if (facts.HasTemporalClause && facts.HasDefaultTemporalClause)
        {
            errors.Report(new EngineError(TemporalGivenTwice, ErrorSeverity, 1));
        }

        if (facts.IsCatalogObjectWithRestriction && !facts.RestrictionExempt)
        {
            errors.Report(new EngineError(CatalogObjectRestricted, ErrorSeverity, 1));
            errors.Report(new EngineError(CatalogObjectRestricted, FatalSeverity, 1));
        }

        ArgumentErrors(facts, errors);
        HintErrors(facts, errors);
        if (!facts.ViewAnchorResolved)
        {
            errors.Report(new EngineError(ViewAnchorUnresolved, FatalSeverity, 1));
        }

        TemporalErrors(facts, errors);
    }

    private static void OptionHints(TableReferenceFacts facts, IEngineErrorSink errors)
    {
        foreach (var hint in facts.OptionHints)
        {
            if (!hint.MatchesExposedName || hint.SkippedForTarget)
            {
                continue;
            }

            if (!facts.HasHintsObject)
            {
                errors.Report(new EngineError(NoHintsObject, ErrorSeverity, 1));
                errors.Report(new EngineError(NoHintsObject, FatalSeverity, 1));
            }
            else if (hint.AlreadyApplied)
            {
                errors.Report(new EngineError(AlreadyHinted, ErrorSeverity, 1));
                errors.Report(new EngineError(AlreadyHinted, FatalSeverity, 1));
            }
            else if (!hint.AcceptedBy(facts.TableHintFlags))
            {
                errors.Report(new EngineError(HintsRejected, FatalSeverity, 1));
            }
        }
    }

    private static void CteErrors(TableReferenceFacts facts, IEngineErrorSink errors)
    {
        if (facts.HasArgument)
        {
            errors.Report(new EngineError(NotATableFunction, ErrorSeverity, 1));
            errors.Report(new EngineError(BindFailure, FatalSeverity, 0xc0));
        }

        if (facts.HasSecondChild)
        {
            errors.Report(new EngineError(ExtraArguments, ErrorSeverity, 1));
            errors.Report(new EngineError(ExtraArguments, FatalSeverity, 1));
        }

        if (facts.HasTemporalClause)
        {
            errors.Report(new EngineError(TemporalOnUnsupported, ErrorSeverity, 1));
        }
    }

    private static void ArgumentErrors(TableReferenceFacts facts, IEngineErrorSink errors)
    {
        if (facts.IsTableFunction)
        {
            if (!facts.HasArgument)
            {
                errors.Report(new EngineError(FunctionWithoutArguments, ErrorSeverity, 1));
                errors.Report(new EngineError(BindFailure, FatalSeverity, 0xc1));
            }

            return;
        }

        if (!facts.HasArgument || facts.ArgumentIsKeywordHint)
        {
            return;
        }

        if (facts.IsTable && facts.QueryIsShowplanConstants && facts.ArgumentCount > 0)
        {
            for (var i = 0; i < facts.NonEmptyArgumentTexts; i++)
            {
                errors.Report(new EngineError(ArgumentOnTable, ErrorSeverity, 1));
            }

            if (facts.NonEmptyArgumentTexts > 0)
            {
                errors.Report(new EngineError(ArgumentOnTable, FatalSeverity, 1));
            }
        }

        errors.Report(new EngineError(NotATableFunction, ErrorSeverity, 1));
        errors.Report(new EngineError(BindFailure, FatalSeverity, 0xc2));
    }

    private static void HintErrors(TableReferenceFacts facts, IEngineErrorSink errors)
    {
        if (!facts.ArgumentIsKeywordHint)
        {
            return;
        }

        if (facts.NoExpandHint && !facts.IsIndexedView)
        {
            errors.Report(new EngineError(NoExpandOnNonIndexedView, ErrorSeverity, 2));
            errors.Report(new EngineError(NoExpandOnNonIndexedView, FatalSeverity, 1));
        }

        if (facts.IsHekatonTable)
        {
            if (!facts.HekatonHintsValid)
            {
                errors.Report(new EngineError(HekatonHintsRejected, FatalSeverity, 1));
            }
        }
        else if (facts.SnapshotHint)
        {
            errors.Report(new EngineError(SnapshotOnNonHekaton, ErrorSeverity, 2));
            errors.Report(new EngineError(SnapshotOnNonHekaton, FatalSeverity, 1));
        }
    }

    private static void TemporalErrors(TableReferenceFacts facts, IEngineErrorSink errors)
    {
        if (!facts.HasTemporalClause)
        {
            return;
        }

        if (facts.IsExternal && !facts.HasDefaultTemporalClause)
        {
            errors.Report(new EngineError(TemporalOnExternal, ErrorSeverity, 1));
        }

        if (facts.IsSystemTemporalTable)
        {
            return;
        }

        if (facts.IsView && !facts.QueryHasErrors)
        {
            if (!facts.ViewAllowsTemporal)
            {
                errors.Report(new EngineError(TemporalOnUnsupported, ErrorSeverity, 1));
            }
        }
        else if (!facts.HasDefaultTemporalClause)
        {
            errors.Report(new EngineError(TemporalOnUnsupported, ErrorSeverity, 2));
        }
    }
}
