using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed partial class LaterKeyPredicatesResidualVerifier : RuleVerifier<LaterKeyPredicatesResidualFinding>
{
    private const string ProbeIndex = "silentscan_probe_index";

    public override string RuleId => FindingRuleIds.LaterKeyPredicatesResidualRuleId;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex PlainIdentifier();

    protected override Perturbation Describe(LaterKeyPredicatesResidualFinding finding)
    {
        var key = ProbeKey(finding);
        if (TableAddress.TryParse(finding.TableQualifiedName) is not { } table
            || key.Count == 0
            || finding.ResidualColumnNames.Count == 0
            || finding.IndexKeyColumns.Concat(finding.IndexIncludedColumns).Concat(finding.ResidualColumnNames).Append(finding.CauseColumnName).Any(name => !PlainIdentifier().IsMatch(name)))
        {
            return Perturbation.NotApplicable("The finding does not name a plain table and plain key columns the probe can address.");
        }

        var keys = string.Join(", ", key);
        return new Perturbation(
            [table.Touched],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => TableAddress.ExecuteAsync(connection, transaction, ProbeScript(table, keys, finding), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(Claim: PlanClaims.ResidualBecomesSeek(ProbeIndex, table.Touched.Name, finding.ResidualColumnNames[0])));
    }

    private static string ProbeScript(TableAddress table, string keys, LaterKeyPredicatesResidualFinding finding) =>
        finding.IndexIsClustered
            ? IncludeEverythingScript(table, keys, finding.IndexKeyColumns)
            : $"CREATE INDEX {ProbeIndex} ON {table.Table} ({keys}){IncludeClause(finding.IndexIncludedColumns)};";

    private static string IncludeClause(IReadOnlyList<string> included) =>
        included.Count == 0 ? string.Empty : $" INCLUDE ({string.Join(", ", included.Select(column => $"[{column}]"))})";

    private static string IncludeEverythingScript(TableAddress table, string keys, IReadOnlyList<string> keyColumns)
    {
        var excluded = string.Join(", ", keyColumns.Select(column => $"N'{column}'"));
        return $"""
            DECLARE @included NVARCHAR(MAX) = STUFF((
                SELECT N', ' + QUOTENAME(c.name)
                FROM sys.columns c
                JOIN sys.types t ON t.user_type_id = c.user_type_id
                WHERE c.object_id = OBJECT_ID(N'{table.Table}')
                  AND c.is_computed = 0
                  AND t.name NOT IN (N'text', N'ntext', N'image', N'xml', N'geography', N'geometry', N'hierarchyid', N'timestamp')
                  AND c.name NOT IN ({excluded})
                ORDER BY c.column_id
                FOR XML PATH(N''), TYPE).value(N'.', N'NVARCHAR(MAX)'), 1, 2, N'');
            DECLARE @create NVARCHAR(MAX) = N'CREATE INDEX {ProbeIndex} ON {table.Table} ({keys})'
                + CASE WHEN @included IS NULL THEN N'' ELSE N' INCLUDE (' + @included + N')' END;
            EXEC (@create);
            """;
    }

    private static List<string> ProbeKey(LaterKeyPredicatesResidualFinding finding)
    {
        var columns = finding.IndexKeyColumns.Select((name, ordinal) => (Name: name, Descending: ordinal < finding.IndexKeyColumnIsDescending.Count && finding.IndexKeyColumnIsDescending[ordinal])).ToList();
        if (finding.CutByOppositeDirection)
        {
            return [.. columns.Select(column => $"[{column.Name}]")];
        }

        var moved = columns.FindIndex(column => string.Equals(column.Name, finding.ResidualColumnNames[0], StringComparison.OrdinalIgnoreCase));
        var range = columns.FindIndex(column => string.Equals(column.Name, finding.CauseColumnName, StringComparison.OrdinalIgnoreCase));
        if (moved < 0 || range < 0)
        {
            return [];
        }

        var reordered = new List<(string Name, bool Descending)>(columns);
        var movedColumn = reordered[moved];
        reordered.RemoveAt(moved);
        reordered.Insert(range, movedColumn);
        return [.. reordered.Select(column => column.Descending ? $"[{column.Name}] DESC" : $"[{column.Name}]")];
    }
}
