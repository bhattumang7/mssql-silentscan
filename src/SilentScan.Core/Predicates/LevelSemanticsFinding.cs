using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public enum LevelSemanticsKind
{
    ConvertNullStyle,
    DatetimeSubsecondPart,
    DatetimeIntegerNoon,
    DatetimeExactNumeric,
    TimeToDatetimeCarry,
    FloatToDecimalDigits,
    SmallmoneyProductSign,
    BigintRoundLength,
    StringBitSignOrSpace,
    XmlExistNullPolarity,
    DbcsSubstringEmptyVsNull,
    OpenXmlAliasDecimalScale,
    SoundexAlgorithmChange,
    DateToStringLanguage,
    MergeActionCollation,
    NumericToDatetimeFraction,
}

public sealed record LevelSemanticsFinding(
    LevelSemanticsKind Kind,
    string Expression,
    string Detail,
    int? DatabaseLevel,
    bool Advisory,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    [property: JsonIgnore] int Column,
    FindingConfidence Confidence = FindingConfidence.High,
    SourceSpan? DynamicSqlCallSite = null) : IRelocatableFinding<LevelSemanticsFinding>, IFinding
{
    public string RuleId { get; } = FindingRuleIds.LevelSemanticsRuleId(Kind);

    public SourceSpan Location => new(SourcePath, Line, Column);
    int IRelocatableFinding.PositionColumn => Column;

    LevelSemanticsFinding IRelocatableFinding<LevelSemanticsFinding>.Relocated(SourceSpan span, SourceSpan? callSite, FindingConfidence confidence) =>
        this with { SourcePath = span.SourcePath, Line = span.Line, Column = span.Column, DynamicSqlCallSite = callSite, Confidence = confidence };
}
