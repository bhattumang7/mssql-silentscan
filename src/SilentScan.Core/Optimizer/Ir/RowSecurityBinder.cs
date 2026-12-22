namespace SilentScan.Core.Optimizer.Ir;

public interface ISecurityNode
{
    int ClassNo { get; }

    TableBinding Table { get; }

    IReadOnlyList<ISecurityNode> Children { get; }
}

public interface ISecurityPolicy
{
    byte Flags { get; }

    uint PredicateClass { get; }

    uint OwnerObjectId { get; }

    object? FindPredicate(uint objectId);
}

public readonly record struct ExternalPolicyInfo(bool FirstProperty, bool SecondProperty);

public readonly record struct LoginContextLink(int Value, byte Flags);

public readonly record struct PredicateBindContext(uint PredicateClass, uint DatabaseId, bool BlockPredicate, uint SetOptionBits);

public sealed record SecuritySession
{
    public byte CompileFlags50 { get; init; }

    public uint CompileFlags { get; init; }

    public bool HasViewDependencies { get; init; }

    public bool InUpgrade { get; init; }

    public bool InCreateTemporalOrAlterTable { get; init; }

    public byte StatementByte { get; init; }

    public ushort StatementWord { get; init; }

    public uint ExecutionFlags { get; init; }

    public byte QueryFlags { get; init; }

    public bool SwitchingPartition { get; init; }

    public bool InsideDbcc { get; init; }

    public bool IsWarehouseBackendInstance { get; init; }

    public byte SessionByte107 { get; init; }

    public uint LoginBits { get; init; }

    public IReadOnlyList<LoginContextLink> LoginChain { get; init; } = [];

    public bool SessionTraceFlag9642 { get; init; }

    public bool PolybaseRlsSwitch { get; init; }

    public bool PolybaseEnabled { get; init; }

    public bool WarehouseFeaturesHidden { get; init; }

    public bool SessionTraceFlag10004 { get; init; }

    public bool WarehouseCounter { get; init; }

    public bool ServerTagSwitch { get; init; }

    public bool SessionTraceFlag110 { get; init; }

    public byte SetOptionsByte41 { get; init; }

    public byte SetOptionsByte48 { get; init; }
}

public sealed record SecurityApplication(ISecurityNode Result, IReadOnlyList<TableBindError> Errors);

public abstract class RowSecurityBinder
{
    public const int FilterPredicateFailed = 33512;

    public const int PredicateShapeInvalid = 33513;

    public const int PredicateDefinitionFailed = 33272;

    private const int ViewAnchorClass = 0xef;

    private const int SelectQueryClass = 0xf7;

    private const uint PredicateSetOptions = 0x4000000 | 0x800000;

    private const int CrossApplyJoinKind = 8;

    private const byte PolicyEnabled = 1;

    private const byte PolicyExemptsReplication = 2;

    protected abstract ExternalPolicyInfo FindExternalPolicyInfo(uint databaseId, uint objectId);

    protected abstract int PolicyCount(TableBinding table);

    protected abstract ISecurityPolicy Policy(TableBinding table, int ordinal);

    protected abstract ISecurityNode? BindPredicateDefinition(object predicate, TableBinding table, uint setOptionBits);

    protected abstract ISecurityNode? CopyTree(ISecurityNode? tree);

    protected abstract ISecurityNode GenerateApply(ISecurityNode input, ISecurityNode predicate, int joinKind, int applyMode);

    protected abstract ISecurityNode? BindTree(ISecurityNode apply, PredicateBindContext context);

    protected abstract ISecurityNode? RelationalBind(ISecurityNode apply, PredicateBindContext context);

    protected abstract bool QueryHasErrors();

    protected abstract void TagIgnoredForEstimates(ISecurityNode node);

    public static bool IsReplicationLogin(SecuritySession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if ((session.LoginBits & 0x7000) == 0x3000)
        {
            return true;
        }

        foreach (var link in session.LoginChain)
        {
            if (link.Value != 0 && (link.Flags & 2) != 0)
            {
                return true;
            }
        }

        return session.SessionTraceFlag9642;
    }

    public static bool PoliciesApply(QueryBindState query, SecuritySession session)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(session);
        if ((session.CompileFlags50 & 2) != 0
            || (session.CompileFlags50 & 4) != 0
            || session.HasViewDependencies
            || (session.CompileFlags & 0x2000) != 0
            || session.InUpgrade
            || session.InCreateTemporalOrAlterTable
            || (session.CompileFlags & 0x40) != 0
            || (session.StatementByte & 0x40) != 0
            || (session.CompileFlags & 0x80) != 0
            || (session.StatementWord & 0x8000) != 0
            || (session.ExecutionFlags & 0x800) != 0
            || (session.QueryFlags & 8) != 0
            || session.SwitchingPartition
            || session.InsideDbcc)
        {
            return false;
        }

        if (query.ClassNo == SelectQueryClass && (query.SwitchFlags & 4) != 0)
        {
            return false;
        }

        return !session.IsWarehouseBackendInstance && (session.SessionByte107 & 0x20) == 0;
    }

    public static bool WarehouseFeaturesExposed(SecuritySession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return !session.WarehouseFeaturesHidden && !session.SessionTraceFlag10004 && session.WarehouseCounter;
    }

    public static bool ShouldTag(SecuritySession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.ServerTagSwitch || session.SessionTraceFlag110)
        {
            return true;
        }

        var bit = (session.SetOptionsByte48 & 8) != 0 ? session.SetOptionsByte41 >> 3 : session.SetOptionsByte41 >> 2;
        return (bit & 1) != 0;
    }

    public ISecurityNode? FindPredicateExpression(
        TableBinding table,
        QueryBindState query,
        SecuritySession session,
        ref bool blockPredicate,
        ref uint predicateClass,
        ICollection<TableBindError> errors)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(errors);
        ISecurityNode? result = null;
        for (var ordinal = 1; (uint)ordinal <= (uint)PolicyCount(table); ordinal++)
        {
            var policy = Policy(table, ordinal);
            var flags = policy.Flags;
            if ((flags & PolicyEnabled) == 0)
            {
                continue;
            }

            if (IsReplicationLogin(session) && (flags & PolicyExemptsReplication) != 0)
            {
                continue;
            }

            if (!PoliciesApply(query, session))
            {
                continue;
            }

            var objectId = table.Found!.ObjectId;
            var predicate = policy.FindPredicate(objectId);
            if (predicate is null)
            {
                continue;
            }

            blockPredicate = ((flags >> 2) & 1) != 0;
            predicateClass = policy.PredicateClass;
            result = LoadPredicate(predicate, table, errors);
            table.PredicateObjectId = policy.OwnerObjectId;
        }

        return result;
    }

    public ISecurityNode? LoadPredicate(object predicate, TableBinding table, ICollection<TableBindError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var bound = BindPredicateDefinition(predicate, table, PredicateSetOptions);
        if (bound is null)
        {
            errors.Add(new TableBindError(PredicateDefinitionFailed, 16, 0));
            errors.Add(new TableBindError(PredicateDefinitionFailed, 25, 0));
        }

        return CopyTree(bound);
    }

    public ISecurityNode? BindPredicate(
        ISecurityNode apply,
        QueryBindState query,
        PredicateBindContext context,
        bool useRelationalBind,
        ICollection<TableBindError> errors)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(errors);
        var bound = useRelationalBind ? RelationalBind(apply, context) : BindTree(apply, context);
        if (!context.BlockPredicate && (bound is null || QueryHasErrors()))
        {
            errors.Add(new TableBindError(FilterPredicateFailed, 16, 2));
        }

        query.SecurityFlags |= 4;
        return bound;
    }

    public SecurityApplication Apply(
        ISecurityNode input,
        TableBinding table,
        QueryBindState query,
        SecuritySession session,
        bool useRelationalBind)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(session);
        var errors = new List<TableBindError>();
        var blockPredicate = true;
        uint predicateClass = 0;
        var externalFlag = false;
        if (table.TypeCode == TableObjectKinds.ExternalTable)
        {
            var found = table.Found!;
            var info = FindExternalPolicyInfo(found.DatabaseId, found.ObjectId);
            externalFlag = info.FirstProperty || info.SecondProperty;
        }

        if (table.TypeCode is not (TableObjectKinds.UserTable or TableObjectKinds.View))
        {
            if (table.TypeCode != TableObjectKinds.ExternalTable
                || !((session.PolybaseRlsSwitch && session.PolybaseEnabled && externalFlag) || WarehouseFeaturesExposed(session)))
            {
                return new SecurityApplication(input, errors);
            }
        }

        var predicate = FindPredicateExpression(table, query, session, ref blockPredicate, ref predicateClass, errors);
        if (predicate is null)
        {
            return new SecurityApplication(input, errors);
        }

        var databaseId = table.Found!.DatabaseId;
        var apply = GenerateApply(input, predicate, CrossApplyJoinKind, blockPredicate ? 2 : 1);
        var context = new PredicateBindContext(predicateClass, databaseId, blockPredicate, PredicateSetOptions);
        var result = BindPredicate(apply, query, context, useRelationalBind, errors)
            ?? throw new InvalidOperationException("security predicate apply did not bind");
        var child = result.Children[1];
        if (blockPredicate)
        {
            child.Table.BlockPredicateTarget = true;
        }
        else if (child.ClassNo != ViewAnchorClass)
        {
            errors.Add(new TableBindError(PredicateShapeInvalid, 16, 2));
        }

        if (ShouldTag(session))
        {
            TagIgnoredForEstimates(child);
        }

        return new SecurityApplication(result, errors);
    }
}
