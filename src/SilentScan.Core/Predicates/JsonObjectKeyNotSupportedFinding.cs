using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record JsonObjectKeyNotSupportedFinding(
    string KeyText,
    string KeyType,
    string CallText,
    string CallTextWithoutReturning,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<JsonObjectKeyNotSupportedFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.JsonObjectKeyNotSupportedRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    JsonObjectKeyNotSupportedFinding IRelocatableFinding<JsonObjectKeyNotSupportedFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
