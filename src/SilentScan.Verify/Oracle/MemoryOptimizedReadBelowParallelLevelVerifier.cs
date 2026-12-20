using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed partial class MemoryOptimizedReadBelowParallelLevelVerifier : RuleVerifier<ForcedSerialFinding>
{
    private const string Probe = "dbo.silentscan_level_probe";

    public override string RuleId => FindingRuleIds.ForcedSerialMemoryOptimizedReadBelowParallelLevelRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        if (finding.DetailText?.Split(' ')[0] is not { Length: > 0 } table)
        {
            return Perturbation.NotApplicable("The finding does not name the table.");
        }

        return new Perturbation(
            [],
            Difference.ResultChanged,
            async (connection, _, cancellationToken) =>
            {
                await using var read = new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@name));", connection);
                read.Parameters.AddWithValue("@name", finding.SourcePath);
                if (await read.ExecuteScalarAsync(cancellationToken) is string definition
                    && UseHint().IsMatch(definition))
                {
                    var hinted = UseHint().Replace(definition, "$1, 'QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130')");
                    await ExecuteAsync(connection, ModuleHeader().Replace(hinted, "CREATE PROCEDURE " + Probe, 1), cancellationToken);
                }

                return 0;
            },
            async (connection, _, cancellationToken) =>
            {
                await ExecuteAsync(connection, "DROP PROCEDURE IF EXISTS " + Probe + ";", cancellationToken);
                return 0;
            },
            static _ => false,
            baselineStatement: _ => Observed("EXEC " + Probe + ";", Probe, table),
            options: new PerturbationOptions(
                AppliedStatement: statement => Observed(statement, finding.SourcePath, table),
                Autocommit: true));
    }

    private static string Observed(string statement, string module, string table)
    {
        var read = "[[]" + table[(table.LastIndexOf('.') + 1)..].Trim('[', ']').Replace("'", "''", StringComparison.Ordinal) + "]";
        var statistics = "FROM sys.dm_exec_query_stats AS s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS t CROSS APPLY sys.dm_exec_query_plan(s.plan_handle) AS p WHERE t.dbid = DB_ID() AND t.objectid = OBJECT_ID(N'"
            + module.Replace("'", "''", StringComparison.Ordinal) + "')";
        return "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE; " + statement
            + "; IF NOT EXISTS (SELECT 1 " + statistics + ") THROW 50000, 'The module did not run.', 1; "
            + "SELECT CASE WHEN EXISTS (SELECT 1 " + statistics + " AND s.last_dop > 1 AND CAST(p.query_plan AS nvarchar(max)) LIKE '%Table=\"" + read + "\"%') THEN 1 ELSE 0 END;";
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [GeneratedRegex(@"(USE\s+HINT\s*\([^()]*)\)", RegexOptions.IgnoreCase)]
    private static partial Regex UseHint();

    [GeneratedRegex(@"\bCREATE\s+(?:OR\s+ALTER\s+)?PROC(?:EDURE)?\s+[\w\[\]]+(?:\.[\w\[\]]+)?", RegexOptions.IgnoreCase)]
    private static partial Regex ModuleHeader();
}
