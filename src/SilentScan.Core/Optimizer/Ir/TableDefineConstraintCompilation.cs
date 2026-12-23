namespace SilentScan.Core.Optimizer.Ir;

[Flags]
public enum PendingConstraintOptions
{
    None = 0,
    Clustered = 0x10,
    Nonclustered = 0x20,
    DropsRowGuid = 0x100,
    AddsRowGuid = 0x200,
    Bit10 = 0x400,
    Bit11 = 0x800,
}

public sealed record ConstraintKeyColumn(string Name, uint Flags);

public sealed record ConstraintIndexShape(IReadOnlyList<ConstraintKeyColumn> Keys, bool Unique, bool Filtered)
{
    public bool IgnoreDuplicateKey { get; init; }

    public bool Columnstore { get; init; }

    public bool Hash { get; init; }
}

public sealed class PendingConstraint(int kind)
{
    public int Kind { get; } = kind;

    public PendingConstraintOptions Flags { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? PeriodName { get; init; }

    public string? TargetColumn { get; init; }

    public Microsoft.SqlServer.TransactSql.ScriptDom.ScalarExpression? DefaultExpression { get; init; }

    public ConstraintIndexShape? Index { get; init; }

    public int TableOptionValue { get; init; }

    public int DurabilityValue { get; init; }
}

public enum PendingConstraintAction
{
    Alter,
    Default,
    Check,
    ForeignKey,
    Edge,
}

public sealed class CompiledIndexConstraint
{
    private readonly List<object> joinedDataCompression = [];

    private readonly List<object> joinedXmlCompression = [];

    public bool Hash { get; init; }

    public bool Columnstore { get; init; }

    public object? DataCompression { get; init; }

    public object? XmlCompression { get; init; }

    public IReadOnlyList<object> JoinedDataCompression => joinedDataCompression;

    public IReadOnlyList<object> JoinedXmlCompression => joinedXmlCompression;

    public void JoinDataCompression(object options) => joinedDataCompression.Add(options);

    public void JoinXmlCompression(object options) => joinedXmlCompression.Add(options);
}

public interface ITableConstraintHost
{
    CompiledIndexConstraint CompileIndexConstraint(PendingConstraint constraint);

    void Append(PendingConstraintAction action, PendingConstraint constraint);

    void MarkStatementHasCheckConstraint();

    void Print(EngineError message);

    void ValidatePeriodWithoutOverlaps(PendingConstraint constraint);

    void CompileRebuildInfo(PendingConstraint constraint);

    object? BindDataCompression(PendingConstraint constraint);

    object? BindXmlCompression(PendingConstraint constraint);

    bool BindAlterIndex(PendingConstraint constraint);

    void CompileAlterIndex();

    void LookupColumnName(string name);

    void ValidateHekatonConstraint(PendingConstraint constraint, bool hasExistingRelation);

    void CreateUniqueGraphIndex();

    bool CompressionCompatible(object dataCompression);
}

public sealed class TableConstraintResult
{
    public object? PendingDataCompression { get; set; }

    public object? PendingXmlCompression { get; set; }

    public int? TableOptionValue { get; set; }

    public CompiledIndexConstraint? Clustered { get; set; }
}

public sealed class TableDefineConstraintCompilation(
    TableDefineState state,
    TableDefineErrors errors,
    DdlStatementBinder binder,
    ITableConstraintHost host)
{
    private const int PrimaryKeyKind = 1;

    private const int UniqueKind = 2;

    private const int ForeignKeyKind = 3;

    private const int CheckKind = 4;

    private const int DefaultKind = 5;

    private const int IndexKind = 9;

    private const int RowGuidKind = 15;

    private const int TableOptionKind = 19;

    private const int DataCompressionKind = 23;

    private const int RebuildKind = 24;

    private const int DurabilityKind = 27;

    private const int AlterIndexKind = 28;

    private const int DropIndexKind = 29;

    private const int LedgerKind = 14;

    private const int EdgeKind = 37;

    private const int XmlCompressionKind = 41;

    private const uint GraphNodeIdColumn = 0x800000;

    private const uint GraphEdgeIdColumn = 0x1000000;

    private const int PrimaryKeyExists = 1779;

    private const int RowGuidAlreadyExists = 4925;

    private const int NoRowGuidColumn = 4926;

    private const int ForeignKeyIgnored = 1756;

    private const int ForeignKeyIgnoredSeverity = 10;

    private const int HistoryTablePrimaryKey = 13558;

    private const int HistoryTableKey = 13583;

    private const int LedgerHistoryKey = 37375;

    private const int PeriodConstraintNotAllowed = 13795;

    private const int HashIndexOnDiskTable = 10791;

    private const int RequiresMemoryOptimized = 10785;

    private const int IncompatibleColumnstoreCompression = 35319;

    private const int ColumnstoreXmlCompression = 8747;

    private const int DurableWithoutPrimaryKey = 41321;

    private const int WithoutNonclusteredKey = 41327;

    private const int SchemaOnlyClusteredKey = 35320;

    private const int OperationMessage = 35420;

    private const int FeatureMessage = 35472;

    private const int SchemaOnly = 1;

    private readonly TableConstraintResult result = new();

    private TableDefinitionFacts entryFacts;

    private bool keepsEligibility;

    private bool durabilityGiven;

    private bool uniqueGraphIndexSeen;

    public TableConstraintResult Compile(
        IReadOnlyList<PendingConstraint> constraints,
        DefinedRelation? existing,
        bool hasRowLayout,
        Action<string> addKeyColumnName)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        ArgumentNullException.ThrowIfNull(addKeyColumnName);
        entryFacts = state.Facts;
        keepsEligibility = true;
        foreach (var constraint in constraints)
        {
            if ((constraint.Flags & PendingConstraintOptions.Bit10) != 0)
            {
                constraint.Flags |= PendingConstraintOptions.Bit11;
            }

            if (Dispatch(constraint, existing, hasRowLayout, addKeyColumnName))
            {
                Finish(constraint, existing);
            }
        }

        CompleteTable();
        return result;
    }

    private bool Dispatch(
        PendingConstraint constraint,
        DefinedRelation? existing,
        bool hasRowLayout,
        Action<string> addKeyColumnName)
    {
        switch (constraint.Kind)
        {
            case PrimaryKeyKind:
                return CompilePrimaryKey(constraint, existing, hasRowLayout, addKeyColumnName);
            case UniqueKind:
                CompileKey(constraint, existing, hasRowLayout, addKeyColumnName);
                return true;
            case ForeignKeyKind:
                CompileForeignKey(constraint);
                return true;
            case CheckKind:
                SetIneligible(3);
                state.Facts |= TableDefinitionFacts.Check;
                host.MarkStatementHasCheckConstraint();
                host.Append(PendingConstraintAction.Check, constraint);
                return true;
            case DefaultKind:
                CompileDefault(constraint);
                return true;
            case IndexKind:
                CompileIndex(constraint, hasRowLayout, addKeyColumnName);
                return true;
            case 10 or 12 or 13 or 14 or 17 or 20 or DropIndexKind or 32 or 33:
                CompileAlterAction(constraint);
                return true;
            case RowGuidKind:
                return CompileRowGuid(constraint);
            case 16 or 18 or 21 or 22 or 31 or 34 or 35 or 36 or 42 or 43:
                return true;
            case TableOptionKind:
                result.TableOptionValue = constraint.TableOptionValue;
                return true;
            case DataCompressionKind:
                CompileDataCompression(constraint);
                return true;
            case RebuildKind:
                host.CompileRebuildInfo(constraint);
                return true;
            case DurabilityKind:
                durabilityGiven = true;
                state.Durability = constraint.DurabilityValue;
                return true;
            case AlterIndexKind:
                CompileAlterIndex(constraint);
                return true;
            case EdgeKind:
                state.Facts |= TableDefinitionFacts.Edge;
                host.Append(PendingConstraintAction.Edge, constraint);
                return true;
            case XmlCompressionKind:
                CompileXmlCompression(constraint);
                return true;
            default:
                return false;
        }
    }

    private bool CompilePrimaryKey(
        PendingConstraint constraint,
        DefinedRelation? existing,
        bool hasRowLayout,
        Action<string> addKeyColumnName)
    {
        if (existing is not null)
        {
            if ((entryFacts & TableDefinitionFacts.PrimaryKey) != 0)
            {
                errors.Raise(true, PrimaryKeyExists, 0, state.TableName);
                return false;
            }

            if (existing.IsTemporalHistory)
            {
                errors.Raise(false, HistoryTablePrimaryKey, 1, existing.FullName);
            }
            else if (existing.LedgerCurrentTableId != 0)
            {
                errors.Raise(false, LedgerHistoryKey, 1, existing.FullName);
            }
        }

        state.Facts |= TableDefinitionFacts.PrimaryKey;
        if ((state.Facts & TableDefinitionFacts.ClusteredKey) == 0
            && (!state.IsAlter || (entryFacts & TableDefinitionFacts.ClusteredKey) == 0)
            && (constraint.Flags & PendingConstraintOptions.Nonclustered) == 0)
        {
            constraint.Flags |= PendingConstraintOptions.Clustered;
        }

        CompileKey(constraint, existing, hasRowLayout, addKeyColumnName);
        return true;
    }

    private void CompileKey(
        PendingConstraint constraint,
        DefinedRelation? existing,
        bool hasRowLayout,
        Action<string> addKeyColumnName)
    {
        if (existing is not null)
        {
            if (existing.IsTemporalHistory)
            {
                errors.Raise(false, HistoryTableKey, 1, existing.FullName);
            }
            else if (existing.LedgerCurrentTableId != 0)
            {
                errors.Raise(false, LedgerHistoryKey, 2, existing.FullName);
            }
        }

        if (constraint.PeriodName is { } period)
        {
            if (!state.AllowsPeriodOverlapConstraint)
            {
                throw binder.Raise(PeriodConstraintNotAllowed, 1, period);
            }

            host.ValidatePeriodWithoutOverlaps(constraint);
        }

        CompileIndex(constraint, hasRowLayout, addKeyColumnName);
    }

    private void CompileIndex(PendingConstraint constraint, bool hasRowLayout, Action<string> addKeyColumnName)
    {
        if (constraint.Kind == UniqueKind)
        {
            state.Facts |= TableDefinitionFacts.Unique;
        }

        var clustered = (constraint.Flags & PendingConstraintOptions.Clustered) != 0;
        state.Facts |= clustered ? TableDefinitionFacts.ClusteredKey : TableDefinitionFacts.NonclusteredKey;
        var compiled = host.CompileIndexConstraint(constraint);
        if (state.GraphNodeOrEdge && IsUniqueGraphIdIndex(constraint.Index))
        {
            uniqueGraphIndexSeen = true;
        }

        if (!state.MemoryOptimized)
        {
            if (compiled.Hash)
            {
                errors.Raise(false, HashIndexOnDiskTable, 1);
            }

            if (constraint.Kind == IndexKind && state.IsAlter)
            {
                RaiseRequiresMemoryOptimized(1, "ALTER TABLE ADD INDEX");
            }
        }
        else if (hasRowLayout)
        {
            foreach (var key in constraint.Index?.Keys ?? [])
            {
                host.LookupColumnName(key.Name);
                addKeyColumnName(key.Name);
            }
        }

        if (!clustered)
        {
            return;
        }

        result.Clustered = compiled;
        if (result.PendingDataCompression is { } data)
        {
            compiled.JoinDataCompression(data);
            result.PendingDataCompression = null;
        }

        if (result.PendingXmlCompression is { } xml)
        {
            compiled.JoinXmlCompression(xml);
            result.PendingXmlCompression = null;
        }
    }

    private static bool IsUniqueGraphIdIndex(ConstraintIndexShape? index) =>
        index is { Keys.Count: 1, Unique: true, Filtered: false }
        && index.Keys[0].Flags is GraphNodeIdColumn or GraphEdgeIdColumn;

    private void CompileForeignKey(PendingConstraint constraint)
    {
        SetIneligible(2);
        if (state.TableName.Length != 0 && state.TableName[0] == '#')
        {
            var name = constraint.Name.Length != 0 ? constraint.Name : state.TableName;
            host.Print(new EngineError(ForeignKeyIgnored, ForeignKeyIgnoredSeverity, 0, name));
            return;
        }

        state.Facts |= TableDefinitionFacts.ForeignKey;
        host.Append(PendingConstraintAction.ForeignKey, constraint);
    }

    private void CompileDefault(PendingConstraint constraint)
    {
        keepsEligibility = false;
        state.Facts |= TableDefinitionFacts.Default;
        if (state.SkipsNormalization)
        {
            constraint.Name = string.Empty;
        }

        host.Append(PendingConstraintAction.Default, constraint);
    }

    private void CompileAlterAction(PendingConstraint constraint)
    {
        host.Append(PendingConstraintAction.Alter, constraint);
        if (!state.MemoryOptimized && constraint.Kind == DropIndexKind)
        {
            RaiseRequiresMemoryOptimized(2, "ALTER TABLE DROP INDEX");
        }
    }

    private bool CompileRowGuid(PendingConstraint constraint)
    {
        var present = (state.Operation & TableOperations.HasRowGuidColumn) != 0;
        if ((constraint.Flags & PendingConstraintOptions.AddsRowGuid) != 0 && present)
        {
            errors.Raise(true, RowGuidAlreadyExists, 0, state.TableName);
            return false;
        }

        if ((constraint.Flags & PendingConstraintOptions.DropsRowGuid) != 0 && !present)
        {
            errors.Raise(true, NoRowGuidColumn, 0, state.TableName);
            return false;
        }

        CompileAlterAction(constraint);
        return true;
    }

    private void CompileDataCompression(PendingConstraint constraint)
    {
        if (host.BindDataCompression(constraint) is not { } compiled)
        {
            state.ObjectId = 0;
        }
        else if (result.Clustered is { } clustered)
        {
            clustered.JoinDataCompression(compiled);
        }
        else
        {
            result.PendingDataCompression = compiled;
        }
    }

    private void CompileXmlCompression(PendingConstraint constraint)
    {
        if (host.BindXmlCompression(constraint) is not { } compiled)
        {
            state.ObjectId = 0;
        }
        else if (result.Clustered is { } clustered)
        {
            clustered.JoinXmlCompression(compiled);
        }
        else
        {
            result.PendingXmlCompression = compiled;
        }
    }

    private void CompileAlterIndex(PendingConstraint constraint)
    {
        if (host.BindAlterIndex(constraint))
        {
            host.CompileAlterIndex();
        }
        else
        {
            state.ObjectId = 0;
        }

        if (!state.MemoryOptimized)
        {
            RaiseRequiresMemoryOptimized(3, "ALTER TABLE ALTER INDEX");
        }
    }

    private void RaiseRequiresMemoryOptimized(int errorState, string operation) =>
        errors.Raise(false, RequiresMemoryOptimized, errorState, OperationMessage, operation, FeatureMessage);

    private void SetIneligible(int reason)
    {
        state.EligibilityReason = reason;
        state.EligibilityFlag = false;
    }

    private void Finish(PendingConstraint constraint, DefinedRelation? existing)
    {
        if (state.MemoryOptimized)
        {
            host.ValidateHekatonConstraint(constraint, existing is not null);
        }
        else if (existing is { IsLedger: true } && constraint.Kind == LedgerKind)
        {
            state.LedgerConstraintSeen = true;
        }
    }

    private void CompleteTable()
    {
        if (state.GraphNodeOrEdge && !uniqueGraphIndexSeen)
        {
            host.CreateUniqueGraphIndex();
        }

        if (result.Clustered is { Columnstore: true } columnstore)
        {
            if (columnstore.DataCompression is { } compression && !host.CompressionCompatible(compression))
            {
                throw binder.Raise(IncompatibleColumnstoreCompression, 1);
            }

            if (columnstore.XmlCompression is not null)
            {
                throw binder.Raise(ColumnstoreXmlCompression, 1);
            }
        }

        if (state.MemoryOptimized)
        {
            CompleteMemoryOptimized();
        }

        if (keepsEligibility && state.EligibilityFlag)
        {
            SetIneligible(1);
        }
    }

    private void CompleteMemoryOptimized()
    {
        if (!durabilityGiven && !state.IsAlter)
        {
            state.Durability = state.DurabilityClass == 1 ? SchemaOnly : 0;
        }

        if (state.DurabilityClass != 1
            && state.Durability == 0
            && (state.Facts & TableDefinitionFacts.PrimaryKey) == 0)
        {
            throw binder.Raise(DurableWithoutPrimaryKey, 7, state.TableName);
        }

        if ((state.Facts & TableDefinitionFacts.NonclusteredKey) == 0)
        {
            throw binder.Raise(WithoutNonclusteredKey, 7, state.TableName);
        }

        if (state.Durability == SchemaOnly && (state.Facts & TableDefinitionFacts.ClusteredKey) != 0)
        {
            throw binder.Raise(SchemaOnlyClusteredKey, 1);
        }
    }
}
