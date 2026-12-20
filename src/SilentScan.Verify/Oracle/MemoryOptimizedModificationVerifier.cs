using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed partial class MemoryOptimizedModificationVerifier : RuleVerifier<ForcedSerialFinding>
{
    private const string Copy = "dbo.silentscan_disk_copy";

    private const string Probe = "dbo.silentscan_disk_probe";

    public override string RuleId => FindingRuleIds.ForcedSerialMemoryOptimizedModificationRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        if (finding.DetailText is not { Length: > 0 } table)
        {
            return Perturbation.NotApplicable("The finding does not name the table.");
        }

        var name = table[(table.LastIndexOf('.') + 1)..].Trim('[', ']');
        var written = VerifierRegex.Create(@"(?<![\w@$#.])(?:\[?dbo\]?\.)?\[?" + Regex.Escape(name) + @"\]?(?![\w@$#])", RegexOptions.IgnoreCase);
        var module = finding.SourcePath[(finding.SourcePath.LastIndexOf('.') + 1)..].Trim('[', ']');
        var executed = VerifierRegex.Create(@"(?<![\w@$#.])(?:\[?dbo\]?\.)?\[?" + Regex.Escape(module) + @"\]?(?![\w@$#])", RegexOptions.IgnoreCase);
        return new Perturbation(
            [],
            Difference.ResultChanged,
            async (connection, _, cancellationToken) =>
            {
                await ExecuteAsync(connection, "SELECT TOP (0) * INTO " + Copy + " FROM " + table + ";", cancellationToken);
                await using var read = new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@name));", connection);
                read.Parameters.AddWithValue("@name", finding.SourcePath);
                if (await read.ExecuteScalarAsync(cancellationToken) is string definition)
                {
                    await ExecuteAsync(connection, written.Replace(ModuleHeader().Replace(definition, "CREATE PROCEDURE " + Probe, 1), Copy), cancellationToken);
                }

                return 0;
            },
            async (connection, _, cancellationToken) =>
            {
                await ExecuteAsync(connection, "DROP PROCEDURE IF EXISTS " + Probe + "; DROP TABLE IF EXISTS " + Copy + ";", cancellationToken);
                return 0;
            },
            static _ => false,
            baselineStatement: statement => Observed(executed.IsMatch(statement) ? executed.Replace(statement, Probe) : "EXEC " + Probe + ";", Probe),
            options: new PerturbationOptions(
                AppliedStatement: statement => Observed(statement, finding.SourcePath),
                Autocommit: true));
    }

    private static string Observed(string statement, string module)
    {
        var statistics = "FROM sys.dm_exec_query_stats AS s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS t WHERE t.dbid = DB_ID() AND t.objectid = OBJECT_ID(N'"
            + module.Replace("'", "''", StringComparison.Ordinal) + "')";
        return "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE; " + statement
            + "; IF NOT EXISTS (SELECT 1 " + statistics + ") THROW 50000, 'The module did not run.', 1; "
            + "SELECT CASE WHEN MAX(s.last_dop) > 1 THEN 1 ELSE 0 END AS RanInParallel " + statistics + ";";
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [GeneratedRegex(@"\bCREATE\s+(?:OR\s+ALTER\s+)?PROC(?:EDURE)?\s+[\w\[\]]+(?:\.[\w\[\]]+)?", RegexOptions.IgnoreCase)]
    private static partial Regex ModuleHeader();
}
