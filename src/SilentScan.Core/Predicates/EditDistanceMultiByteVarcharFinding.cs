using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record EditDistanceMultiByteVarcharFinding(
    string FunctionName,
    string ColumnName,
    string CollationName,
    string CallText,
    string UnicodeCallText,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<EditDistanceMultiByteVarcharFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.EditDistanceMultiByteVarcharRuleId;

    public SourceSpan Location => new(SourcePath, Line, Column);

    int IRelocatableFinding.PositionColumn => Column;

    EditDistanceMultiByteVarcharFinding IRelocatableFinding<EditDistanceMultiByteVarcharFinding>.Relocated(
        SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
