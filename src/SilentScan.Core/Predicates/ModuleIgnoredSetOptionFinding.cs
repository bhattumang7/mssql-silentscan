using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record ModuleIgnoredSetOptionFinding(
    string OptionName,
    string RequestedSetting,
    string ModuleName,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<ModuleIgnoredSetOptionFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.ModuleIgnoredSetOptionRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);

    int IRelocatableFinding.PositionColumn => Column;

    ModuleIgnoredSetOptionFinding IRelocatableFinding<ModuleIgnoredSetOptionFinding>.Relocated(
        SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
