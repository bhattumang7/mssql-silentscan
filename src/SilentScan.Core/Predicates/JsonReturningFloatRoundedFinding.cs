using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record JsonReturningFloatRoundedFinding(
    string FunctionName,
    string ArgumentText,
    string ArgumentType,
    string CallText,
    string CallTextWithoutReturning,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.Medium,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<JsonReturningFloatRoundedFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.JsonReturningFloatRoundedRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    JsonReturningFloatRoundedFinding IRelocatableFinding<JsonReturningFloatRoundedFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
