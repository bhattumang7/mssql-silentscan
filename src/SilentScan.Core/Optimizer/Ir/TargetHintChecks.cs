namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct TargetSetupFacts(
    bool InsertStatement,
    bool BulkRowsetHints,
    bool SecondInsertPath,
    bool IgnoreConstraintsAllowed,
    bool SkipsReadCursorNoExpand);

public static partial class ModificationTargetChecks
{
    public const int FatalHintAbort = 200;

    public const int HintOnRemoteTarget = 4144;

    public const int InvalidHintOnObject = 8171;

    public const int IgnoreConstraintsOnFileTable = 33439;

    public const int IgnoreConstraintsOnBulkFileTable = 33440;

    private const ulong NoExpandTargetHint = 0x4000;

    private const ulong IgnoreConstraintsHint = 0x200000;

    private const ulong IgnoreTriggersHint = 0x400000;

    private const ulong KeepIdentityHint = 0x2000000;

    private const ulong KeepDefaultsHint = 0x1000000;

    private const ulong InsertOnlyHints = 0x3600000;

    private const byte FileTableByte70Bit = 1;

    private const byte SkipNoExpandByte21CBit = 0x10;

    private const int ReadCursor = 2;

    public static void CheckPartitionedViewOutput(TableBinding table, bool capturesOutput, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(errors);
        if (table.IsPartitionedViewTarget && capturesOutput)
        {
            var name = table.GetExposedName()?.ObjectName ?? table.DisplayName;
            errors.Report(new EngineError(RejectedOnCopiedTarget, Severity, 1, name) { Line = (uint)table.ErrorLine });
            errors.Report(new EngineError(RejectedOnCopiedTarget, FatalSeverity, 1, name) { Line = (uint)table.ErrorLine });
            throw new EngineErrorException(RejectedOnCopiedTarget);
        }
    }

    public static void CheckInsertNoExpand(TableBinding table, TargetSetupFacts facts, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(errors);
        if ((table.EffectiveHintFlags & NoExpandTargetHint) != 0 && facts.InsertStatement)
        {
            errors.Report(new EngineError(InvalidHintOnObject, Severity, 1, "noexpand", table.DisplayName) { Line = (uint)table.ErrorLine });
        }
    }

    public static void CheckTargetHints(TableBinding table, int queryClass, TargetSetupFacts facts, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(errors);
        var flags = table.EffectiveHintFlags;
        if ((flags & InsertOnlyHints) == 0)
        {
            return;
        }

        var bulk = queryClass == SpecialQueryClass || (facts.InsertStatement && facts.BulkRowsetHints);
        if (!bulk || table.Kind == RemoteKind)
        {
            var hint = TargetHintName(flags);
            if (table.Kind == RemoteKind)
            {
                errors.Report(new EngineError(HintOnRemoteTarget, Severity, 1, hint) { Line = (uint)table.ErrorLine });
            }
            else
            {
                errors.Report(new EngineError(InvalidHintOnObject, Severity, 1, hint, table.DisplayName) { Line = (uint)table.ErrorLine });
            }

            errors.Report(new EngineError(FatalHintAbort, FatalSeverity, 1));
            throw new EngineErrorException(table.Kind == RemoteKind ? HintOnRemoteTarget : InvalidHintOnObject);
        }

        if ((flags & IgnoreConstraintsHint) != 0
            && (table.AttributeByte70 & FileTableByte70Bit) != 0
            && queryClass != SpecialQueryClass
            && !facts.IgnoreConstraintsAllowed)
        {
            var (number, state) = facts.SecondInsertPath ? (IgnoreConstraintsOnBulkFileTable, 2) : (IgnoreConstraintsOnFileTable, 1);
            errors.Report(new EngineError(number, Severity, state, table.DisplayName) { Line = (uint)table.ErrorLine });
        }
    }

    public static void CheckReadCursorNoExpand(TableBinding read, TargetSetupFacts facts, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(errors);
        if ((read.AttributeByte21C & SkipNoExpandByte21CBit) == 0
            && read.UnionCursorState == ReadCursor
            && (read.EffectiveHintFlags & NoExpandTargetHint) != 0
            && !facts.SkipsReadCursorNoExpand)
        {
            errors.Report(new EngineError(InvalidHintOnObject, Severity, 1, "noexpand", read.DisplayName) { Line = (uint)read.ErrorLine });
        }
    }

    public static void CheckPulledColumns(int pulledColumns, bool secondPullFlag, bool viewAnchorSource, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (pulledColumns <= 0)
        {
            ReportNotUpdatable(viewAnchorSource, secondPullFlag ? 0x1a : 3, errors);
        }
    }

    public static void SetUpUnionWriteCursor(IEnumerable<TableBinding> members, BindSettings settings, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(errors);
        foreach (var member in members)
        {
            CheckSpecial(member, settings, errors);
            member.AttributeByte21A |= 8;
            member.MarkModificationTarget();
            member.AdjustHintsForDmlTable();
        }
    }

    private static string TargetHintName(ulong flags)
    {
        if ((flags & IgnoreTriggersHint) != 0)
        {
            return "ignore_triggers";
        }

        if ((flags & IgnoreConstraintsHint) != 0)
        {
            return "ignore_constraints";
        }

        if ((flags & KeepIdentityHint) != 0)
        {
            return "keepidentity";
        }

        return (flags & KeepDefaultsHint) != 0 ? "keepdefaults" : string.Empty;
    }
}
