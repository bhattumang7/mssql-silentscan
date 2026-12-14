using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record EditDistanceCappedComparisonFinding(
    long MaxDistance,
    string Operator,
    long Comparand,
    string CallText,
    string UncappedCallText,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<EditDistanceCappedComparisonFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.EditDistanceCappedComparisonRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);

    int IRelocatableFinding.PositionColumn => Column;

    EditDistanceCappedComparisonFinding IRelocatableFinding<EditDistanceCappedComparisonFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
