using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public enum ForcedParameterizationFindingKind
{
    LikePatternLiteral,

    JsonValuePathLiteral,

    TopOrPagingLiteral,

    SelectListLiteral,

    HavingLiteral,

    OrderByExpressionLiteral,

    TableSampleSizeLiteral,

    DmlOutputListLiteral,

    ConvertStyleCodeLiteral,

    GroupByExpressionLiteral,

    UnionHintLiteral,

    ArithmeticOperandLiteral,

    TsEqualArgumentLiteral,

    DoubleColonFunctionArgumentLiteral,

    OdbcEscapeLiteral,
}

public sealed record ForcedParameterizationFinding(
    ForcedParameterizationFindingKind Kind,
    string ModuleQualifiedName,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    string DetailText,
    FindingConfidence Confidence = FindingConfidence.High,
    string? LiteralSourceText = null) : IFinding
{
    public string RuleId { get; } = FindingRuleIds.ForcedParameterizationRuleId(Kind);

    public SourceSpan Location => new(SourcePath, Line, Column);
}
