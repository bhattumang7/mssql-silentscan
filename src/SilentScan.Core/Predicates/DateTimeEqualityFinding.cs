using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record DateTimeEqualityFinding(
    string DateTimeOperand,
    string FinerOperand,
    string FinerTypeDisplay,
    string Comparison,
    bool Advisory,
    int? DatabaseLevel,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<DateTimeEqualityFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.DateTimeEqualityRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    DateTimeEqualityFinding IRelocatableFinding<DateTimeEqualityFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
