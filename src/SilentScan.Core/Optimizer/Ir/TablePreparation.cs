using SilentScan.Core.Optimizer.Ir.Operators;

namespace SilentScan.Core.Optimizer.Ir;

public static class TablePreparation
{
    public const int ReadPastIsolation = 650;

    private const int ErrorSeverity = 16;

    private const ulong IgnoreConstraintsHint = 0x200000;

    private const ulong IgnoreHints = 0x600000;

    private const ulong ReadPastHint = 0x800;

    private const ulong OtherThanCommittedIsolationHints = 0x1c0;

    private const int BulkInsertClass = 0xfc;

    private const int InsertSelectClass = 0xfb;

    private const byte InsertSelectAllowedByte21ABit = 1;

    public static void Run(BoundExpression tree, int queryClass, IEqualityComparer<string> names, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(errors);
        var tables = Tables(tree).ToList();
        var recorded = new Recorder(errors);
        foreach (var table in tables)
        {
            CheckOptimizerHints(table, queryClass, recorded);
            IndexHintResolution.Resolve(table, names, recorded);
        }

        recorded.ThrowIfRaised();
        foreach (var table in tables)
        {
            CheckReadPastIsolation(table, recorded);
        }

        recorded.ThrowIfRaised();
    }

    public static void CheckOptimizerHints(TableBinding table, int queryClass, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(errors);
        var flags = table.EffectiveHintFlags;
        if ((flags & IgnoreHints) == 0
            || queryClass == BulkInsertClass
            || (queryClass == InsertSelectClass && (table.AttributeByte21A & InsertSelectAllowedByte21ABit) != 0))
        {
            return;
        }

        var hint = (flags & IgnoreConstraintsHint) != 0 ? "ignore_constraints" : "ignore_triggers";
        errors.Report(new EngineError(ModificationTargetChecks.InvalidHintOnObject, ErrorSeverity, 1, hint, table.DisplayName)
        {
            Line = (uint)table.ErrorLine,
        });
    }

    public static void CheckReadPastIsolation(TableBinding table, IEngineErrorSink errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(errors);
        var flags = table.EffectiveHintFlags;
        if ((flags & ReadPastHint) != 0 && (flags & OtherThanCommittedIsolationHints) != 0)
        {
            errors.Report(new EngineError(ReadPastIsolation, ErrorSeverity, 1) { Line = (uint)table.ErrorLine });
        }
    }

    private static IEnumerable<TableBinding> Tables(BoundExpression node)
    {
        foreach (var child in node.Children)
        {
            if (child is null)
            {
                continue;
            }

            foreach (var table in Tables(child))
            {
                yield return table;
            }
        }

        if (node.Operator is GetOperator { Table: { } own })
        {
            yield return own;
        }
    }

    private sealed class Recorder(IEngineErrorSink errors) : IEngineErrorSink
    {
        private int first;

        public void Report(EngineError raised)
        {
            if (first == 0)
            {
                first = raised.Number;
            }

            errors.Report(raised);
        }

        public void ThrowIfRaised()
        {
            if (first != 0)
            {
                throw new EngineErrorException(first);
            }
        }
    }
}
