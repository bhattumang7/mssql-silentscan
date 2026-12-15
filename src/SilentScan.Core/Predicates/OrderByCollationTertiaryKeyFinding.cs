using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record OrderByCollationTertiaryKeyFinding(
    string TableQualifiedName,
    string ColumnName,
    string CollationName,
    string IndexName,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<OrderByCollationTertiaryKeyFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.OrderByCollationTertiaryKeyRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    OrderByCollationTertiaryKeyFinding IRelocatableFinding<OrderByCollationTertiaryKeyFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
