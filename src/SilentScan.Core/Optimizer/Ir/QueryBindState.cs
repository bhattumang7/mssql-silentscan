namespace SilentScan.Core.Optimizer.Ir;

public sealed partial class QueryBindState
{
    public int ClassNo { get; set; }

    public int ObjectKind { get; init; }

    public bool InnerSide { get; set; }

    public bool NullExtendingJoin { get; set; }

    public bool UsesAggregates { get; set; }

    public IList<TableBinding> RegisteredTables { get; } = [];

    public uint NextTableOrdinal { get; set; }

    public uint RoutineFlags { get; set; }

    public int ViewBlockReason { get; set; } = -1;

    public int SchemaBlockReason { get; set; } = -1;

    public int ReasonNameBytes { get; set; }

    public string? ReasonName { get; set; }

    public byte ReferenceFlags { get; set; }

    public byte SecurityFlags { get; set; }

    public byte SelectFlags { get; set; }

    public byte SwitchFlags { get; set; }

    public bool IgnoresStatementErrors { get; set; }

    public StatementErrorState StatementErrors { get; init; } = new();

    public byte UsageFlags { get; set; }

    public bool HasErrors => !IgnoresStatementErrors && StatementErrors.HadError;
}
