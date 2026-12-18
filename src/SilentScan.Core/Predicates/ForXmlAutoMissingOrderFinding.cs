using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record ForXmlAutoMissingOrderFinding(
    string? TableQualifiedName,
    string? ColumnName,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<ForXmlAutoMissingOrderFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.ForXmlAutoMissingOrderRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);

    int IRelocatableFinding.PositionColumn => Column;

    ForXmlAutoMissingOrderFinding IRelocatableFinding<ForXmlAutoMissingOrderFinding>.Relocated(
        SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
