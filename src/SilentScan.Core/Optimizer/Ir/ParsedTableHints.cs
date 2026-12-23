using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SilentScan.Core.Optimizer.Ir;

public enum HintTarget
{
    FromClause,
    UpdateOrDeleteTarget,
    OtherModificationTarget,
}

public readonly record struct HintParseContext(HintTarget Target, bool NativelyCompiled, bool InViewOrFunctionDefinition, uint Line);

public static class ParsedTableHints
{
    public const int UnrecognizedHint = 321;

    public const int SampleNotInSelectFrom = 475;

    public const int SampleInViewOrFunction = 478;

    public const int NoLockOnTarget = 1065;

    public const int IndexHintOnTarget = 1069;

    public const int IntegerOutOfRange = 1080;

    public const int ReadPastNotAllowed = 4102;

    public const int ForceSeekOnTarget = 10724;

    public const int ForceScanOnTarget = 10745;

    public const int UnsupportedInNativeModule = 10794;

    private const ulong ReadPastFlag = 0x800;

    private const ulong ForceSeekFlag = 0x4000000;

    private const ulong ForceScanFlag = 0x40000000;

    private const ulong PercentSampleFlags = 0x28000;

    private const ulong RowsSampleFlags = 0x30000;

    private const int SyntaxSeverity = 15;

    private const int ErrorSeverity = 16;

    private const int FatalSeverity = 25;

    public static TableHintState? Parse(
        IList<TableHint> hints,
        TableSampleClause? sample,
        HintParseContext context,
        IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(hints);
        ArgumentNullException.ThrowIfNull(errors);
        var sink = new Raised(errors, context.Line);
        if (sample is not null && context.NativelyCompiled)
        {
            sink.Report(new EngineError(UnsupportedInNativeModule, ErrorSeverity, 2));
        }

        TableHintState? parsed = null;
        foreach (var hint in hints)
        {
            if (Item(hint, context, sink) is { } item)
            {
                parsed = Accumulate(parsed, item, sink);
            }

            sink.ThrowIfAborting();
        }

        return sample is null ? parsed : AddSample(parsed, sample, context, sink);
    }

    private static TableHintState Accumulate(TableHintState? list, TableHintState item, Raised errors)
    {
        if (list is null)
        {
            if (item.EffectiveFlags == 0)
            {
                return item;
            }

            list = new TableHintState();
        }
        else if (item.EffectiveFlags == 0)
        {
            list.MergeWith(item, errors);
            return list;
        }

        list.TryAddHint(item, errors);
        return list;
    }

    private static TableHintState? Item(TableHint hint, HintParseContext context, Raised errors) => hint switch
    {
        IndexTableHint index => TargetIndexItem(index, context, errors),
        ForceSeekTableHint { IndexValue: { } value } seek => TargetSeekItem(value, seek.ColumnValues, context, errors),
        LiteralTableHint literal when literal.HintKind == TableHintKind.SpatialWindowMaxCells => SpatialItem(literal, context, errors),
        _ => Word(hint.HintKind, context, errors),
    };

    private static TableHintState TargetIndexItem(IndexTableHint hint, HintParseContext context, Raised errors)
    {
        if (context.Target != HintTarget.FromClause)
        {
            errors.Report(new EngineError(IndexHintOnTarget, SyntaxSeverity, 1));
        }

        return IndexItem(hint.IndexValues);
    }

    private static TableHintState TargetSeekItem(
        IdentifierOrValueExpression index, IList<ColumnReferenceExpression> columns, HintParseContext context, Raised errors)
    {
        if (context.Target != HintTarget.FromClause)
        {
            errors.Report(new EngineError(ForceSeekOnTarget, SyntaxSeverity, 1));
        }

        return SeekItem(index, columns, errors);
    }

    private static TableHintState IndexItem(IList<IdentifierOrValueExpression> values)
    {
        var item = new TableHintState();
        foreach (var value in values)
        {
            item.AddIndexHint(Index(value));
        }

        return item;
    }

    private static IndexHint Index(IdentifierOrValueExpression value) =>
        value.ValueExpression is IntegerLiteral literal && int.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? new IndexHint(null, id)
            : new IndexHint(value.Value, -1);

    private static TableHintState SeekItem(IdentifierOrValueExpression index, IList<ColumnReferenceExpression> columns, Raised errors)
    {
        var item = new TableHintState();
        item.AddIndexHint(Index(index));
        item.SetSeekColumns([.. columns.Select(column => column.MultiPartIdentifier.Identifiers[^1].Value)], errors);
        return item;
    }

    private static TableHintState? SpatialItem(LiteralTableHint hint, HintParseContext context, Raised errors)
    {
        if (!int.TryParse(hint.Value.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var cells))
        {
            errors.Report(new EngineError(IntegerOutOfRange, SyntaxSeverity, 1, hint.Value.Value));
            return null;
        }

        if (context.NativelyCompiled)
        {
            errors.Report(new EngineError(UnsupportedInNativeModule, ErrorSeverity, 2));
        }

        return new TableHintState
        {
            ParsedFlags = TableHintState.SpatialCellsFlag,
            EffectiveFlags = TableHintState.SpatialCellsFlag,
            SpatialMaxCells = cells,
        };
    }

    private static TableHintState? Word(TableHintKind kind, HintParseContext context, Raised errors)
    {
        var flags = LockWordFlag(kind);
        if (flags == 0)
        {
            errors.Report(new EngineError(UnrecognizedHint, SyntaxSeverity, 1, kind.ToString()));
            return null;
        }

        if (context.NativelyCompiled && flags is not (ForceSeekFlag or ForceScanFlag))
        {
            errors.Report(new EngineError(UnsupportedInNativeModule, ErrorSeverity, 2));
        }

        var item = TableHintState.FromLockFlags(flags);
        CheckLockWord(item.EffectiveFlags, context.Target, errors);
        return item;
    }

    internal static ulong LockWordFlag(TableHintKind kind) => kind switch
    {
        TableHintKind.Rowlock => 0x1,
        TableHintKind.RepeatableRead => 0x2,
        TableHintKind.PagLock => 0x4,
        TableHintKind.TabLock => 0x8,
        TableHintKind.TabLockX => 0x10,
        TableHintKind.UpdLock => 0x20,
        TableHintKind.NoLock => TableHintState.NoLockFlag,
        TableHintKind.Snapshot => 0x80,
        TableHintKind.Serializable => TableHintState.SerializableFlag,
        TableHintKind.ReadCommitted => 0x200,
        TableHintKind.NoWait => 0x400,
        TableHintKind.ReadPast => ReadPastFlag,
        TableHintKind.XLock => 0x1000,
        TableHintKind.NoExpand => 0x4000,
        TableHintKind.ReadUncommitted => TableHintState.ReadUncommittedFlag,
        TableHintKind.IgnoreConstraints => 0x200000,
        TableHintKind.IgnoreTriggers => 0x400000,
        TableHintKind.ReadCommittedLock => 0x800000,
        TableHintKind.KeepDefaults => 0x1000000,
        TableHintKind.KeepIdentity => 0x2000000,
        TableHintKind.ForceSeek => ForceSeekFlag,
        TableHintKind.ForceScan => ForceScanFlag,
        TableHintKind.HoldLock => TableHintState.HoldLockFlag,
        _ => 0,
    };

    private static void CheckLockWord(ulong flags, HintTarget target, Raised errors)
    {
        if (target == HintTarget.FromClause)
        {
            return;
        }

        if (target == HintTarget.OtherModificationTarget && (flags & ReadPastFlag) != 0)
        {
            errors.Report(new EngineError(ReadPastNotAllowed, SyntaxSeverity, 1));
        }
        else if ((flags & TableHintState.NoLockFlag) != 0)
        {
            errors.Report(new EngineError(NoLockOnTarget, SyntaxSeverity, 1));
        }
        else if ((flags & ForceSeekFlag) != 0)
        {
            errors.Report(new EngineError(ForceSeekOnTarget, SyntaxSeverity, 1));
        }
        else if ((flags & ForceScanFlag) != 0)
        {
            errors.Report(new EngineError(ForceScanOnTarget, SyntaxSeverity, 1));
        }
    }

    private static TableHintState AddSample(TableHintState? hints, TableSampleClause sample, HintParseContext context, Raised errors)
    {
        CheckSampleConditions(context, errors);
        hints ??= new TableHintState();
        hints.EffectiveFlags |= sample.TableSampleClauseOption == TableSampleClauseOption.Rows ? RowsSampleFlags : PercentSampleFlags;
        return hints;
    }

    private static void CheckSampleConditions(HintParseContext context, Raised errors)
    {
        if (context.Target != HintTarget.FromClause)
        {
            errors.Report(new EngineError(SampleNotInSelectFrom, ErrorSeverity, 0));
            errors.Report(new EngineError(SampleNotInSelectFrom, FatalSeverity, 0));
            errors.ThrowIfAborting();
        }

        if (context.InViewOrFunctionDefinition)
        {
            errors.Report(new EngineError(SampleInViewOrFunction, ErrorSeverity, 0));
            errors.Report(new EngineError(SampleInViewOrFunction, FatalSeverity, 0));
            errors.ThrowIfAborting();
        }
    }

    private sealed class Raised(IEngineErrorSink errors, uint line) : IEngineErrorSink
    {
        private int aborting;

        public void Report(EngineError raised)
        {
            if (aborting == 0 && raised.Number != UnsupportedInNativeModule)
            {
                aborting = raised.Number;
            }

            errors.Report(raised with { Line = line });
        }

        public void ThrowIfAborting()
        {
            if (aborting != 0)
            {
                throw new EngineErrorException(aborting);
            }
        }
    }
}
