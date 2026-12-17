using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record JsonPathCaseCollisionFinding(
    string FunctionName,
    string PathText,
    string FirstPathText,
    string CallText,
    string CallTextWithDistinctPath,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.Medium,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<JsonPathCaseCollisionFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.JsonPathCaseCollisionRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    JsonPathCaseCollisionFinding IRelocatableFinding<JsonPathCaseCollisionFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
