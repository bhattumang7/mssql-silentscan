using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Diagnostics;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Verify.Catalog;

namespace SilentScan.Live.Catalog;

public sealed class TempTableExecShapeChecker
{
    private readonly string _connectionString;

    public TempTableExecShapeChecker(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task<TempTableExecShapeReport> CheckAsync(
        IReadOnlyList<TempTableExecShapeCandidate> candidates, IScanStage? stage = null, CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0)
        {
            return TempTableExecShapeReport.Empty;
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var findings = new List<TempTableExecShapeFinding>();
        var unanalyzed = new List<UnanalyzedTempTableExecSite>();

        foreach (var candidate in candidates)
        {
            stage?.Advance(currentItem: candidate.TempTableQualifiedName);

            if (candidate.TempTableColumns is not { } tempColumns)
            {
                unanalyzed.Add(new UnanalyzedTempTableExecSite(
                    candidate.TempTableQualifiedName, candidate.ExecutedProcQualifiedName,
                    "the temp table's own declared shape could not be resolved in the catalog",
                    candidate.SourcePath, candidate.Line, candidate.Column));
                continue;
            }

            var described = await LiveDescribedColumnReader.DescribeProcedureByObjectAsync(
                connection, candidate.ExecutedProcQualifiedName, cancellationToken);
            if (described.IsError)
            {
                unanalyzed.Add(new UnanalyzedTempTableExecSite(
                    candidate.TempTableQualifiedName, candidate.ExecutedProcQualifiedName,
                    $"executed proc could not be described (Msg {described.ErrorNumber}: {described.ErrorMessage})",
                    candidate.SourcePath, candidate.Line, candidate.Column));
                continue;
            }

            Classify(candidate, tempColumns, described.Columns!, findings);
        }

        return new TempTableExecShapeReport(
            [.. findings.OrderBy(f => f.SourcePath, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.ColumnPosition)],
            [.. unanalyzed.OrderBy(u => u.SourcePath, StringComparer.Ordinal).ThenBy(u => u.Line)]);
    }

    internal static void Classify(
        TempTableExecShapeCandidate candidate,
        IReadOnlyList<CatalogColumn> tempColumns,
        IReadOnlyList<DescribedResultColumn> describedColumns,
        List<TempTableExecShapeFinding> findings)
    {
        List<CatalogColumn> effectiveColumns;
        if (candidate.ExplicitColumnNames is { } explicitColumnNames)
        {
            var resolved = new List<CatalogColumn>(explicitColumnNames.Count);
            foreach (var explicitColumnName in explicitColumnNames)
            {
                var match = tempColumns.FirstOrDefault(c => string.Equals(c.Name, explicitColumnName, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    return;
                }

                resolved.Add(match);
            }

            effectiveColumns = resolved;
        }
        else
        {
            effectiveColumns = tempColumns.Where(c => !c.IsIdentity && !c.IsComputed && !c.IsGeneratedAlwaysPeriod).ToList();
        }

        var targetColumns = effectiveColumns.Select(c => (c.Name, c.Type)).ToList();
        DescribedShapeComparer.CompareColumns(
            targetColumns,
            describedColumns,
            isVariableTarget: candidate.AnsiWarningsOff,
            (columnName, targetType, position, describedType, kind) => new TempTableExecShapeFinding(
                TempTableExecShapeFindingKind.ColumnTypeMismatch,
                candidate.TempTableQualifiedName, candidate.ExecutedProcQualifiedName,
                effectiveColumns.Count, describedColumns.Count,
                ColumnName: columnName, ColumnPosition: position,
                TempColumnTypeDisplay: targetType?.ToString(), DescribedColumnTypeDisplay: describedType?.ToString(), WriteLoss: kind,
                candidate.CallerScopeQualifiedName, candidate.SourcePath, candidate.Line, candidate.Column),
            findings);
    }
}
