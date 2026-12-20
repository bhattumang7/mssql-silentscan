using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public enum ForcedSerialFindingKind
{
    TableVariableModification,

    FastForwardCursor,
    DynamicCursor,

    NonParallelizableIntrinsic,

    OutputReturnedToClient,

    UpdatingWritebackVariable,

    IdentityIntoSerialInsert,

    InsertBelowParallelInsertLevel,

    TablockInsertBlocked,
    RowCountLimitForcesSerialInsert,
    TooManyColumnsForExchange,
    MemoryOptimizedModification,
    SelfReferencingLobModification,

    JsonIndexUpdate,

    ClrTableFunctionDataAccess,

    MemoryOptimizedReadBelowParallelLevel,
}

public sealed record ForcedSerialFinding(
    ForcedSerialFindingKind Kind,
    string ModuleQualifiedName,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    string? DetailText = null,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null,
    string? ReadVariable = null) : IRelocatableFinding<ForcedSerialFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.ForcedSerialRuleId(Kind);

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    ForcedSerialFinding IRelocatableFinding<ForcedSerialFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}

