using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public enum OrAcrossColumnsForm
{
    JoinOn,

    CrossApplySubquery,

    CorrelatedExistsSubquery,
}

public static class OrAcrossColumnsFormText
{
    public static string Label(this OrAcrossColumnsForm form) => form switch
    {
        OrAcrossColumnsForm.JoinOn => "JOIN condition",
        OrAcrossColumnsForm.CrossApplySubquery => "CROSS APPLY subquery",
        _ => "correlated EXISTS subquery",
    };
}

public sealed record OrAcrossColumnsFinding(
    OrAcrossColumnsForm Form,
    string TableQualifiedName,
    string TableAlias,
    string TableReferenceText,
    IReadOnlyList<string> ArmColumns,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<OrAcrossColumnsFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.OrAcrossColumnsWithOuterReferenceRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);

    int IRelocatableFinding.PositionColumn => Column;

    OrAcrossColumnsFinding IRelocatableFinding<OrAcrossColumnsFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
