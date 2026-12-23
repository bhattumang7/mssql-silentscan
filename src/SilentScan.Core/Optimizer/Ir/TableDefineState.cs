namespace SilentScan.Core.Optimizer.Ir;

[Flags]
public enum TableDefinitionFacts
{
    None = 0,
    ClusteredKey = 0x1,
    NonclusteredKey = 0x2,
    LargeObject = 0x4,
    Timestamp = 0x10,
    Identity = 0x20,
    PrimaryKey = 0x100,
    Unique = 0x200,
    ForeignKey = 0x400,
    Check = 0x1000,
    Default = 0x2000,
    Edge = 0x4000,
}

[Flags]
public enum TableOperations
{
    None = 0,
    Alter = 0x1,
    UsesSecondaryDatabase = 0x4,
    ChecksColumnKeyVersions = 0x10,
    HasRowGuidColumn = 0x40,
}

public readonly record struct TableStatementBits(uint Options88, uint Options94);

public sealed class TableDefineState
{
    private const int MemoryOptimizedShift = 9;

    private const int GraphNodeBit = 19;

    private const int GraphEdgeBit = 20;

    private const int EligibleServerConfiguration = 2;

    private const int NotEligibleReason = 0xc;

    private const int NoColumnSet = -1;

    private readonly List<DefinedColumn> columns = [];

    public IReadOnlyList<DefinedColumn> Columns => columns;

    public int? PlanState { get; set; }

    public uint ObjectId { get; set; }

    public ushort DatabaseId { get; set; }

    public ushort SecondaryDatabaseId { get; set; }

    public string TableName { get; set; } = string.Empty;

    public int ColumnCount { get; set; }

    public TableOperations Operation { get; set; }

    public TableDefinitionFacts Facts { get; set; }

    public bool MemoryOptimized { get; set; }

    public bool Argument4 { get; set; }

    public bool SkipsNormalization { get; set; }

    public bool HasSystemTimePeriod { get; set; }

    public bool AllowsPeriodOverlapConstraint { get; set; }

    public bool ReservesBigintRowSpace { get; set; }

    public bool ClusteredColumnstore { get; set; }

    public bool GraphNode { get; set; }

    public bool GraphEdge { get; set; }

    public bool StatementBit25 { get; set; }

    public bool StatementBit26 { get; set; }

    public bool DataDeletionBlocked { get; set; }

    public bool EligibilityFlag { get; set; }

    public int EligibilityReason { get; set; }

    public int Durability { get; set; }

    public int DurabilityClass { get; set; }

    public int ColumnSetId { get; set; } = NoColumnSet;

    public bool LedgerConstraintSeen { get; set; }

    public bool IsAlter => (Operation & TableOperations.Alter) != 0;

    public bool GraphNodeOrEdge => GraphNode || GraphEdge;

    public static TableDefineState Create(
        TableOperations operation,
        bool skipsNormalization,
        bool argument4,
        TableStatementBits statement,
        int serverConfigurationValue,
        Action normalizeConstraints)
    {
        ArgumentNullException.ThrowIfNull(normalizeConstraints);
        var state = new TableDefineState
        {
            Operation = operation,
            SkipsNormalization = skipsNormalization,
            Argument4 = argument4,
            MemoryOptimized = ((statement.Options88 >> MemoryOptimizedShift) & 2) != 0,
            GraphNode = Bit(statement.Options94, GraphNodeBit),
            GraphEdge = Bit(statement.Options94, GraphEdgeBit),
            StatementBit25 = Bit(statement.Options94, 25),
            StatementBit26 = Bit(statement.Options94, 26),
        };
        if (operation != TableOperations.None)
        {
            state.EligibilityFlag = serverConfigurationValue == EligibleServerConfiguration;
            state.EligibilityReason = state.EligibilityFlag ? 0 : NotEligibleReason;
        }

        if (!skipsNormalization)
        {
            normalizeConstraints();
        }

        return state;
    }

    public void AddColumn(DefinedColumn column)
    {
        ArgumentNullException.ThrowIfNull(column);
        columns.Add(column);
    }

    public DefinedColumn? FindColumn(string name, StringComparer names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return columns.Find(column => names.Equals(column.Name, name));
    }

    private static bool Bit(uint value, int position) => ((value >> position) & 1) != 0;
}

public sealed class TableDefineErrors(DdlStatementBinder binder, Func<int, bool> delaysError, TableDefineState state)
{
    public void Raise(bool mayDelay, int number, int errorState, params object?[] arguments)
    {
        state.ObjectId = 0;
        if (state.IsAlter && mayDelay && delaysError(number))
        {
            return;
        }

        throw binder.Raise(number, errorState, arguments);
    }
}
