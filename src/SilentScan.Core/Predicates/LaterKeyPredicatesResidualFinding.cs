using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public enum LaterKeyPredicatesResidualCause
{
    OppositeDirectionAfterPointList,
    PredicateAfterRangeColumn,
}

public sealed record LaterKeyPredicatesResidualFinding(
    LaterKeyPredicatesResidualCause Cause,
    string TableQualifiedName,
    string? IndexName,
    IReadOnlyList<string> IndexKeyColumns,
    IReadOnlyList<bool> IndexKeyColumnIsDescending,
    IReadOnlyList<string> IndexIncludedColumns,
    bool IndexIsClustered,
    string CauseColumnName,
    IReadOnlyList<string> ResidualColumnNames,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<LaterKeyPredicatesResidualFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.LaterKeyPredicatesResidualRuleId;

    [JsonIgnore]
    public string KeyColumnsWithDirection =>
        string.Join(", ", IndexKeyColumns.Select((column, ordinal) => ordinal < IndexKeyColumnIsDescending.Count && IndexKeyColumnIsDescending[ordinal] ? $"{column} DESC" : column));

    [JsonIgnore]
    public bool CutByOppositeDirection => Cause == LaterKeyPredicatesResidualCause.OppositeDirectionAfterPointList;

    [JsonIgnore]
    public string Consequence =>
        CutByOppositeDirection
            ? $"{CauseColumnName} has a list of several values and the next key column is stored in the opposite sort direction, so the seek stops after {CauseColumnName}"
            : $"the range on {CauseColumnName} ends the seek";

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    LaterKeyPredicatesResidualFinding IRelocatableFinding<LaterKeyPredicatesResidualFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
