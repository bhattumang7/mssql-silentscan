using System.Text.Json.Serialization;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record MultiReferencedCteFinding(
    string CteName,
    int ReferenceCount,
    IReadOnlyList<int> ReferenceLines,
    [property: JsonIgnore] string SourcePath,
    [property: JsonIgnore] int Line,
    FindingConfidence Confidence = FindingConfidence.High,
    string? NonDeterministicColumn = null) : IFinding
{
    public string RuleId { get; } = FindingRuleIds.MultiReferencedCteRuleId;

    public SourceSpan Location => new(SourcePath, Line, 1);
}

