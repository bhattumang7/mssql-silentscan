using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record WindowPartitionVariableFinding(
    string TableQualifiedName,
    string PartitionColumn,
    string IndexName,
    string VariableName,
    int CompatibilityLevel,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<WindowPartitionVariableFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.WindowPartitionVariableBelowCompat160RuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);

    int IRelocatableFinding.PositionColumn => Column;

    WindowPartitionVariableFinding IRelocatableFinding<WindowPartitionVariableFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
