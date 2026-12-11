using Microsoft.Data.SqlClient;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Verify.Catalog;

namespace SilentScan.Live.Catalog;

public sealed class ExecResultSetsShapeChecker
{
    private readonly string _connectionString;

    public ExecResultSetsShapeChecker(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task<ExecResultSetsShapeReport> CheckAsync(
        IReadOnlyList<ExecResultSetsShapeCandidate> candidates, IScanStage? stage = null, CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0)
        {
            return ExecResultSetsShapeReport.Empty;
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var findings = new List<ExecResultSetsShapeFinding>();
        var unanalyzed = new List<UnanalyzedExecResultSetsSite>();

        foreach (var candidate in candidates)
        {
            stage?.Advance(currentItem: candidate.ExecutedProcQualifiedName);

            var described = await LiveDescribedColumnReader.DescribeProcedureByObjectAsync(
                connection, candidate.ExecutedProcQualifiedName, cancellationToken);
            if (described.IsError)
            {
                unanalyzed.Add(new UnanalyzedExecResultSetsSite(
                    candidate.ExecutedProcQualifiedName,
                    $"executed proc could not be described (Msg {described.ErrorNumber}: {described.ErrorMessage})",
                    candidate.SourcePath, candidate.Line, candidate.Column));
                continue;
            }

            Classify(candidate, described.Columns!, findings);
        }

        return new ExecResultSetsShapeReport(
            [.. findings.OrderBy(f => f.SourcePath, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.ColumnPosition)],
            [.. unanalyzed.OrderBy(u => u.SourcePath, StringComparer.Ordinal).ThenBy(u => u.Line)]);
    }

    internal static void Classify(
        ExecResultSetsShapeCandidate candidate,
        IReadOnlyList<DescribedResultColumn> describedColumns,
        List<ExecResultSetsShapeFinding> findings)
    {
        var targetColumns = candidate.DeclaredColumns.Select(c => (c.Name, (SilentScan.Core.TypeInference.SqlType?)c.Type)).ToList();
        DescribedShapeComparer.CompareColumns(
            targetColumns,
            describedColumns,
            isVariableTarget: true,
            (columnName, targetType, position, describedType, kind) => new ExecResultSetsShapeFinding(
                ExecResultSetsShapeFindingKind.ColumnTypeMismatch,
                candidate.ExecutedProcQualifiedName,
                candidate.DeclaredColumns.Count, describedColumns.Count,
                ColumnName: columnName, ColumnPosition: position,
                DeclaredColumnTypeDisplay: targetType?.ToString(), DescribedColumnTypeDisplay: describedType?.ToString(), WriteLoss: kind,
                candidate.CallerScopeQualifiedName, candidate.SourcePath, candidate.Line, candidate.Column),
            findings);
    }
}
