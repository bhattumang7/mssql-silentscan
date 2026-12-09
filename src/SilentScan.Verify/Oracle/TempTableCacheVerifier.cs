using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class TempTableCacheVerifier : RuleVerifier<QueryAntiPatternFinding>
{
    private const string Seen = "dbo.__SilentScanTempIds";

    private const int Executions = 3;

    public override string RuleId => FindingRuleIds.QueryAntiPatternTempTableCacheDefeatedByDdlRuleId;

    protected override Perturbation Describe(QueryAntiPatternFinding finding)
    {
        if (finding.TableQualifiedName is not { } table)
        {
            return Perturbation.NotApplicable("The finding does not name the temporary table.");
        }

        string? original = null;
        return new Perturbation(
            [],
            Difference.ResultChanged,
            async (connection, transaction, cancellationToken) =>
            {
                await RunAsync(connection, transaction, $"DROP TABLE IF EXISTS {Seen}; CREATE TABLE {Seen} (Id INT NOT NULL);", cancellationToken);
                await using var read = new SqlCommand("SELECT OBJECT_DEFINITION(OBJECT_ID(@name));", connection, transaction);
                read.Parameters.AddWithValue("@name", finding.SourcePath);
                original = await read.ExecuteScalarAsync(cancellationToken) as string;
                if (original is null || original.LastIndexOf("END", StringComparison.OrdinalIgnoreCase) is var end && end < 0)
                {
                    return 0;
                }

                var record = $"INSERT {Seen} SELECT OBJECT_ID(N'tempdb..{table.Replace("'", "''", StringComparison.Ordinal)}');\n";
                await RunAsync(connection, transaction, Altering(original.Insert(end, record)), cancellationToken);
                return 1;
            },
            async (connection, transaction, cancellationToken) =>
            {
                if (original is not null)
                {
                    await RunAsync(connection, transaction, Altering(original), cancellationToken);
                }

                await RunAsync(connection, transaction, $"DROP TABLE IF EXISTS {Seen};", cancellationToken);
                return 1;
            },
            static _ => false,
            baselineStatement: static _ => "SELECT 0;",
            options: new PerturbationOptions(
                AppliedStatement: statement =>
                    string.Concat(Enumerable.Repeat(statement.TrimEnd().TrimEnd(';') + ";\n", Executions))
                    + $"SELECT CASE WHEN COUNT(DISTINCT Id) > 1 THEN 1 ELSE 0 END FROM {Seen};",
                Autocommit: true));
    }

    private static string Altering(string definition)
    {
        var create = definition.IndexOf("CREATE", StringComparison.OrdinalIgnoreCase);
        return create < 0 ? definition : definition.Remove(create, "CREATE".Length).Insert(create, "ALTER");
    }

    private static async Task RunAsync(SqlConnection connection, SqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
