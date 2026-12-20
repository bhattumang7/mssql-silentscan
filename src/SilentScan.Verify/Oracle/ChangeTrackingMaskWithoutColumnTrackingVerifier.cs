using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed partial class ChangeTrackingMaskWithoutColumnTrackingVerifier : RuleVerifier<ControlFlowRiskFinding>
{
    public override string RuleId => FindingRuleIds.ControlFlowRiskChangeTrackingMaskWithoutColumnTrackingRuleId;

    protected override Perturbation Describe(ControlFlowRiskFinding finding)
    {
        if (finding.RewritableFragmentText is not { Length: > 0 } call || AskedColumn().Match(call) is not { Success: true } asked)
        {
            return Perturbation.NotApplicable("The finding does not name the column its mask call asks about.");
        }

        var named = TrackedTable().Match(finding.DetailText);
        var table = named.Groups["table"].Value;
        var column = asked.Groups["column"].Value;
        return new Perturbation(
            [],
            Difference.ResultChanged,
            async (connection, _, cancellationToken) =>
            {
                await ExecuteAsync(connection, "CREATE TABLE #silentscan_tracking (change nvarchar(max) NOT NULL, enable_as_found nvarchar(max) NOT NULL);", cancellationToken);
                await ExecuteAsync(connection, """
                    DECLARE @other sysname = (SELECT TOP (1) c.name FROM sys.columns c
                        WHERE c.object_id = OBJECT_ID(@table) AND c.name <> @column AND c.is_computed = 0 AND c.is_identity = 0
                          AND NOT EXISTS (SELECT 1 FROM sys.index_columns k JOIN sys.indexes i ON i.object_id = k.object_id AND i.index_id = k.index_id
                                          WHERE i.is_primary_key = 1 AND k.object_id = c.object_id AND k.column_id = c.column_id)
                        ORDER BY c.column_id);
                    INSERT INTO #silentscan_tracking
                    SELECT N'UPDATE ' + @table + N' SET ' + QUOTENAME(@other) + N' = ' + QUOTENAME(@other) + N';',
                           N'ALTER TABLE ' + @table + N' ENABLE CHANGE_TRACKING WITH (TRACK_COLUMNS_UPDATED = '
                           + CASE WHEN t.is_track_columns_updated_on = 1 THEN N'ON' ELSE N'OFF' END + N');'
                    FROM sys.change_tracking_tables t
                    WHERE t.object_id = OBJECT_ID(@table) AND @other IS NOT NULL
                      AND CHARINDEX(@fragment, OBJECT_DEFINITION(OBJECT_ID(@module))) > 0;
                    """, cancellationToken,
                    ("@table", table), ("@column", column), ("@fragment", call), ("@module", finding.SourcePath));
                return 0;
            },
            async (connection, _, cancellationToken) =>
            {
                await ExecuteAsync(connection, Retrack(table, "(SELECT enable_as_found FROM #silentscan_tracking)") + " DROP TABLE #silentscan_tracking;", cancellationToken);
                return 0;
            },
            static _ => false,
            baselineStatement: statement => Changed(table, "N'ALTER TABLE " + table.Replace("'", "''", StringComparison.Ordinal) + " ENABLE CHANGE_TRACKING WITH (TRACK_COLUMNS_UPDATED = ON);'", statement),
            options: new PerturbationOptions(
                AppliedStatement: statement => Changed(table, "(SELECT enable_as_found FROM #silentscan_tracking)", statement),
                Autocommit: true));
    }

    private static string Retrack(string table, string enable) =>
        $"IF NOT EXISTS (SELECT 1 FROM #silentscan_tracking) THROW 50000, 'The module no longer holds the flagged call.', 1; ALTER TABLE {table} DISABLE CHANGE_TRACKING; DECLARE @enable nvarchar(max) = {enable}; EXEC sys.sp_executesql @enable;";

    private static string Changed(string table, string enable, string statement) =>
        Retrack(table, enable) + " DECLARE @change nvarchar(max) = (SELECT change FROM #silentscan_tracking); EXEC sys.sp_executesql @change; " + statement;

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, string Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [GeneratedRegex(@"COLUMNPROPERTY\s*\([^)]*\)\s*,\s*N?'(?<column>[^']+)'", RegexOptions.IgnoreCase)]
    private static partial Regex AskedColumn();

    [GeneratedRegex(@"every column of (?<table>\S+) because")]
    private static partial Regex TrackedTable();
}
