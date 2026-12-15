using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public enum CompatibilityPerformanceKind
{
    MstvfFixedEstimate,
    SpatialSridFilterConversion,
    OrIndexUnionLimitBelow160,
    NcciWideDmlBelow140,
}

public sealed record CompatibilityPerformanceFinding(
    CompatibilityPerformanceKind Kind,
    string TargetName,
    string Detail,
    int? EffectiveLevel,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<CompatibilityPerformanceFinding>, IFinding
{
    public const string CauseSeparator = "; ";

    public string RuleId { get; } = FindingRuleIds.CompatibilityPerformanceRuleId(Kind);

    [JsonIgnore]
    public string Estimate => Detail.Split(CauseSeparator, 2)[0];

    [JsonIgnore]
    public string? Cause => Detail.Split(CauseSeparator, 2) is [_, var cause] ? cause : null;

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    CompatibilityPerformanceFinding IRelocatableFinding<CompatibilityPerformanceFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
