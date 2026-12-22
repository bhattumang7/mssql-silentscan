using SilentScan.Core.Diagnostics;
using System.Text.Json.Serialization;
using SilentScan.Core.Rules;


namespace SilentScan.Core.Predicates;

public sealed record TypedPredicateFinding(
    Verdict Verdict,
    PredicateOperand.Column Column,
    PredicateOperand OtherOperand,
    string Operator,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int ColumnPosition,
    SourceSpan? DynamicSqlCallSite = null,
    string? UnknownReason = null,
    string? PredicateFragmentText = null,
    string? Fingerprint = null,
    FindingConfidence Confidence = FindingConfidence.High,
    int? EngineErrorNumber = null) : IRelocatableFinding<TypedPredicateFinding>, IFinding
{
    public string? RuleId { get; } = Verdict is Verdict.Unknown or Verdict.OperandClash ? null : FindingRuleIds.VerdictRuleId(Verdict);

    public SourceSpan Location => new(SourcePath, Line, ColumnPosition);
    int IRelocatableFinding.PositionColumn => ColumnPosition;

    [JsonIgnore]
    public string TableQualifiedName => Column.TableQualifiedName;

    [JsonIgnore]
    public string ColumnName => Column.ColumnName;

    [JsonIgnore]
    public string? ColumnTypeText => Column.Type?.ToString();

    [JsonIgnore]
    public string ColumnTableText => Column.TableQualifiedName;

    [JsonIgnore]
    public string ColumnNameText => Column.ColumnName;

    [JsonIgnore]
    public string? OtherOperandText => OtherOperand is PredicateOperand.Value value ? value.LiteralText ?? value.VariableName : null;

    TypedPredicateFinding IRelocatableFinding<TypedPredicateFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, ColumnPosition = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}

public sealed record PredicateExtractionResult(
    IReadOnlyList<TypedPredicateFinding> TypedFindings,
    IReadOnlyList<ExpressionDerivedFinding> ExpressionDerivedFindings,
    IReadOnlyList<WriteLossFinding> WriteLossFindings,
    IReadOnlyList<SkippedConstruct> SkippedConstructs,
    IReadOnlyList<UnderLengthParameterFinding> UnderLengthParameterFindings,
    IReadOnlyList<AnsiPaddingMismatchFinding> AnsiPaddingMismatchFindings,
    IReadOnlyList<LocalVariablePredicateFinding> LocalVariablePredicateFindings,
    IReadOnlyList<FilteredIndexParameterMismatchFinding> FilteredIndexParameterMismatchFindings);
