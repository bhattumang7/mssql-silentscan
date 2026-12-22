namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct NotificationSettings(
    uint SweepValue,
    byte SweepControlByte,
    uint RewriteOptions,
    byte StatementOptions,
    bool HasEnvironmentEntries,
    int StatementKind);

public readonly record struct NotificationColumn(bool IsBaseTableColumn, byte TypeCode, uint Flags);

public readonly record struct NotificationResult(EngineExpr Expression, int? Reason);

public abstract class NotificationRewrite
{
    private const byte SweepDisabledBit = 2;

    private const uint RewriteRequestedBit = 0x100000;

    private const byte StatementAllowedBit = 1;

    private const uint RowsetLimit = 0xc8;

    private const int FirstRefusedStatementKind = 1;

    private const int SecondRefusedStatementKind = 5;

    private const int SweepTargetClassNo = 0xb;

    private const byte FirstExcludedTypeCode = 0x25;

    private const byte SecondExcludedTypeCode = 0x26;

    private const uint SparseColumnSetBit = 0x20000;

    private const byte SweepLevel = 3;

    private const byte RewriteLevel = 1;

    public const int EnvironmentReason = 0x20601;

    public const int StatementOptionReason = 0x20603;

    public const int StatementKindReason = 0x20604;

    public const int LimitReason = 0x2060f;

    public static bool IsSparseColumnSet(NotificationColumn column) =>
        column.IsBaseTableColumn
        && column.TypeCode is not (FirstExcludedTypeCode or SecondExcludedTypeCode)
        && (column.Flags & SparseColumnSetBit) != 0;

    public EngineExpr? SweeperPlan(EngineExpr input, uint sweepValue)
    {
        ArgumentNullException.ThrowIfNull(input);

        var target = input;
        while (target.Operator.ClassNo != SweepTargetClassNo)
        {
            target = target.Children[0];
        }

        return FireIntrinsic(input, target, sweepValue);
    }

    public NotificationResult Rewrite(EngineExpr input, NotificationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (settings.SweepValue != 0 && (settings.SweepControlByte & SweepDisabledBit) == 0)
        {
            var plan = SweeperPlan(input, settings.SweepValue);
            if (plan is null)
            {
                return new NotificationResult(input, null);
            }

            Derive(plan, SweepLevel);
            return new NotificationResult(plan, null);
        }

        if ((settings.RewriteOptions & RewriteRequestedBit) == 0)
        {
            return new NotificationResult(input, null);
        }

        RegisterDetails();
        if (SkipsRewrite())
        {
            return new NotificationResult(input, null);
        }

        if (settings.HasEnvironmentEntries)
        {
            return new NotificationResult(input, EnvironmentReason);
        }

        if ((settings.StatementOptions & StatementAllowedBit) == 0)
        {
            return new NotificationResult(input, StatementOptionReason);
        }

        if (settings.StatementKind is FirstRefusedStatementKind or SecondRefusedStatementKind)
        {
            return new NotificationResult(input, StatementKindReason);
        }

        if (Measure(input) >= RowsetLimit)
        {
            return new NotificationResult(input, LimitReason);
        }

        var rewritten = RewriteForSubscription(input);
        if (rewritten is null)
        {
            return new NotificationResult(input, EnvironmentReason);
        }

        Derive(rewritten, RewriteLevel);
        foreach (var column in OutputColumns(rewritten).ToList())
        {
            if (IsSparseColumnSet(Describe(column)))
            {
                return new NotificationResult(input, EnvironmentReason);
            }
        }

        Derive(rewritten, SweepLevel);
        return new NotificationResult(rewritten, 0);
    }

    protected abstract EngineExpr? FireIntrinsic(EngineExpr input, EngineExpr target, uint sweepValue);

    protected abstract void RegisterDetails();

    protected abstract bool SkipsRewrite();

    protected abstract uint Measure(EngineExpr input);

    protected abstract EngineExpr? RewriteForSubscription(EngineExpr input);

    protected abstract void Derive(EngineExpr expr, byte level);

    protected abstract ColRefSet OutputColumns(EngineExpr expr);

    protected abstract NotificationColumn Describe(ColRefId column);
}
