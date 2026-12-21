namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct TableBindError(int Number, int Severity, int State);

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

    public static IReadOnlyList<TableBindError> Check(TableReferenceFacts facts)
    {
        var errors = new List<TableBindError>();
        OptionHints(facts, errors);
        if (facts.ResolvesToCte)
        {
            CteErrors(facts, errors);
            return errors;
        }

        if (facts.HasTemporalClause && facts.HasDefaultTemporalClause)
        {
            errors.Add(new TableBindError(TemporalGivenTwice, ErrorSeverity, 1));
        }

        if (facts.IsCatalogObjectWithRestriction && !facts.RestrictionExempt)
        {
            errors.Add(new TableBindError(CatalogObjectRestricted, ErrorSeverity, 1));
            errors.Add(new TableBindError(CatalogObjectRestricted, FatalSeverity, 1));
        }

        ArgumentErrors(facts, errors);
        HintErrors(facts, errors);
        if (!facts.ViewAnchorResolved)
        {
            errors.Add(new TableBindError(ViewAnchorUnresolved, FatalSeverity, 1));
        }

        TemporalErrors(facts, errors);
        return errors;
    }

    private static void OptionHints(TableReferenceFacts facts, List<TableBindError> errors)
    {
        foreach (var hint in facts.OptionHints)
        {
            if (!hint.MatchesExposedName || hint.SkippedForTarget)
            {
                continue;
            }

            if (!facts.HasHintsObject)
            {
                errors.Add(new TableBindError(NoHintsObject, ErrorSeverity, 1));
                errors.Add(new TableBindError(NoHintsObject, FatalSeverity, 1));
            }
            else if (hint.AlreadyApplied)
            {
                errors.Add(new TableBindError(AlreadyHinted, ErrorSeverity, 1));
                errors.Add(new TableBindError(AlreadyHinted, FatalSeverity, 1));
            }
            else if (!hint.AcceptedBy(facts.TableHintFlags))
            {
                errors.Add(new TableBindError(HintsRejected, FatalSeverity, 1));
            }
        }
    }

    private static void CteErrors(TableReferenceFacts facts, List<TableBindError> errors)
    {
        if (facts.HasArgument)
        {
            errors.Add(new TableBindError(NotATableFunction, ErrorSeverity, 1));
            errors.Add(new TableBindError(BindFailure, FatalSeverity, 0xc0));
        }

        if (facts.HasSecondChild)
        {
            errors.Add(new TableBindError(ExtraArguments, ErrorSeverity, 1));
            errors.Add(new TableBindError(ExtraArguments, FatalSeverity, 1));
        }

        if (facts.HasTemporalClause)
        {
            errors.Add(new TableBindError(TemporalOnUnsupported, ErrorSeverity, 1));
        }
    }

    private static void ArgumentErrors(TableReferenceFacts facts, List<TableBindError> errors)
    {
        if (facts.IsTableFunction)
        {
            if (!facts.HasArgument)
            {
                errors.Add(new TableBindError(FunctionWithoutArguments, ErrorSeverity, 1));
                errors.Add(new TableBindError(BindFailure, FatalSeverity, 0xc1));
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
                errors.Add(new TableBindError(ArgumentOnTable, ErrorSeverity, 1));
            }

            if (facts.NonEmptyArgumentTexts > 0)
            {
                errors.Add(new TableBindError(ArgumentOnTable, FatalSeverity, 1));
            }
        }

        errors.Add(new TableBindError(NotATableFunction, ErrorSeverity, 1));
        errors.Add(new TableBindError(BindFailure, FatalSeverity, 0xc2));
    }

    private static void HintErrors(TableReferenceFacts facts, List<TableBindError> errors)
    {
        if (!facts.ArgumentIsKeywordHint)
        {
            return;
        }

        if (facts.NoExpandHint && !facts.IsIndexedView)
        {
            errors.Add(new TableBindError(NoExpandOnNonIndexedView, ErrorSeverity, 2));
            errors.Add(new TableBindError(NoExpandOnNonIndexedView, FatalSeverity, 1));
        }

        if (facts.IsHekatonTable)
        {
            if (!facts.HekatonHintsValid)
            {
                errors.Add(new TableBindError(HekatonHintsRejected, FatalSeverity, 1));
            }
        }
        else if (facts.SnapshotHint)
        {
            errors.Add(new TableBindError(SnapshotOnNonHekaton, ErrorSeverity, 2));
            errors.Add(new TableBindError(SnapshotOnNonHekaton, FatalSeverity, 1));
        }
    }

    private static void TemporalErrors(TableReferenceFacts facts, List<TableBindError> errors)
    {
        if (!facts.HasTemporalClause)
        {
            return;
        }

        if (facts.IsExternal && !facts.HasDefaultTemporalClause)
        {
            errors.Add(new TableBindError(TemporalOnExternal, ErrorSeverity, 1));
        }

        if (facts.IsSystemTemporalTable)
        {
            return;
        }

        if (facts.IsView && !facts.QueryHasErrors)
        {
            if (!facts.ViewAllowsTemporal)
            {
                errors.Add(new TableBindError(TemporalOnUnsupported, ErrorSeverity, 1));
            }
        }
        else if (!facts.HasDefaultTemporalClause)
        {
            errors.Add(new TableBindError(TemporalOnUnsupported, ErrorSeverity, 2));
        }
    }
}
