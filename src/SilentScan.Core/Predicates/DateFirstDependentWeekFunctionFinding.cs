using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record DateFirstDependentWeekFunctionFinding(
    string FunctionName,
    string DatePart,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.Low,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<DateFirstDependentWeekFunctionFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.DateFirstDependentWeekFunctionRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    DateFirstDependentWeekFunctionFinding IRelocatableFinding<DateFirstDependentWeekFunctionFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
