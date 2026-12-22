using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Predicates;

public sealed record EncryptedSite(int FindingIndex, TSqlFragment Node, EncryptedOperands? Operands, bool OtherIsLiteral, bool NegatedLike);

internal static class EncryptedSiteResolver
{
    private const string NotModelled = "encrypted-column-statement-not-modelled";

    private const string NegatedLikeNotAttributed = "negated-like-is-not-a-seek-position";

    public static void Apply(List<TypedPredicateFinding> findings, IReadOnlyList<EncryptedSite> sites, StatementParameterization parameterization, BindSession session)
    {
        var batches = new Dictionary<int, List<(EncryptedSite Site, StatementPlacement Placement)>>();
        foreach (var site in sites)
        {
            if (!parameterization.TryGet(site.Node, out var placement))
            {
                ApplyAlone(findings, site, session);
                continue;
            }

            if (!batches.TryGetValue(placement.Batch, out var list))
            {
                batches[placement.Batch] = list = [];
            }

            list.Add((site, placement));
        }

        foreach (var members in batches.Values)
        {
            ApplyBatch(findings, members, session);
        }
    }

    private static void ApplyAlone(List<TypedPredicateFinding> findings, EncryptedSite site, BindSession session)
    {
        if (site.Operands is not { } operands || site.OtherIsLiteral)
        {
            Replace(findings, site, Verdict.Unknown, null, NotModelled);
            return;
        }

        var statement = new BatchStatement(false, [Comparison(operands, ComparedValueSource.Variable)]);
        var errors = EncryptedComparisonBatch.Evaluate([statement], session);
        if (errors.Count > 0)
        {
            Replace(findings, site, Verdict.OperandClash, errors[0].Number, null);
        }
        else if (site.NegatedLike)
        {
            Replace(findings, site, Verdict.Unknown, null, NegatedLikeNotAttributed);
        }
    }

    private static void ApplyBatch(List<TypedPredicateFinding> findings, List<(EncryptedSite Site, StatementPlacement Placement)> members, BindSession session)
    {
        if (members.Any(member => member.Site.Operands is null || member.Placement.Outcome == ParameterizationOutcome.NotModelled))
        {
            foreach (var (site, _) in members)
            {
                Replace(findings, site, Verdict.Unknown, null, NotModelled);
            }

            return;
        }

        var order = members.Select(member => member.Placement.Statement).Distinct().OrderBy(index => index).ToList();
        var statements = new List<BatchStatement>();
        var perStatement = new List<List<(EncryptedSite Site, StatementPlacement Placement)>>();
        foreach (var statementIndex in order)
        {
            var inStatement = members.Where(member => member.Placement.Statement == statementIndex).ToList();
            var decoded = inStatement[0].Placement.Outcome == ParameterizationOutcome.Decoded;
            statements.Add(new BatchStatement(decoded, [.. inStatement.Select(member => Comparison(member.Site.Operands!.Value, SourceOf(member.Site, decoded)))]));
            perStatement.Add(inStatement);
        }

        var errors = EncryptedComparisonBatch.Evaluate(statements, session);
        foreach (var error in errors)
        {
            var (site, _) = perStatement[error.Statement][error.Comparison];
            Replace(findings, site, Verdict.OperandClash, error.Number, null);
        }

        foreach (var (site, _) in members.Where(member => member.Site.NegatedLike && findings[member.Site.FindingIndex].Verdict != Verdict.OperandClash))
        {
            Replace(findings, site, Verdict.Unknown, null, NegatedLikeNotAttributed);
        }
    }

    private static ComparedValueSource SourceOf(EncryptedSite site, bool decoded) =>
        !site.OtherIsLiteral ? ComparedValueSource.Variable : decoded ? ComparedValueSource.ParameterizedLiteral : ComparedValueSource.PlainLiteral;

    private static EncryptedComparison Comparison(EncryptedOperands operands, ComparedValueSource source) =>
        new(operands.Column, operands.Other, operands.Kind, false, source);

    private static void Replace(List<TypedPredicateFinding> findings, EncryptedSite site, Verdict verdict, int? engineError, string? unknownReason)
    {
        var finding = findings[site.FindingIndex];
        findings[site.FindingIndex] = new TypedPredicateFinding(
            verdict, finding.Column, finding.OtherOperand, finding.Operator, finding.SourcePath, finding.Line, finding.ColumnPosition,
            finding.DynamicSqlCallSite, unknownReason, finding.PredicateFragmentText, finding.Fingerprint, finding.Confidence, engineError);
    }
}
