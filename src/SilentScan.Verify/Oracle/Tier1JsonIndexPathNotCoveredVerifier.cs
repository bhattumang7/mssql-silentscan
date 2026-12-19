using Microsoft.Data.SqlClient;
using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class Tier1JsonIndexPathNotCoveredVerifier : RuleVerifier<SargabilityFinding>
{
    public override string RuleId => FindingRuleIds.Tier1JsonIndexPathNotCoveredRuleId;

    protected override Perturbation Describe(SargabilityFinding finding)
    {
        if (TableAddress.TryParse(finding.TableQualifiedName) is not { } table || finding.Detail is not { } path)
        {
            return Perturbation.NotApplicable("The finding does not name a table and path the probe can address.");
        }

        const string StrictMode = "strict ";
        var served = path.StartsWith(StrictMode, StringComparison.OrdinalIgnoreCase) ? path[StrictMode.Length..] : path;
        served = VerifierRegex.Create(@"\[[^\]]*(?:last|,|to)[^\]]*\]", RegexOptions.IgnoreCase).Replace(served, "[0]").Replace(".*", string.Empty, StringComparison.Ordinal);
        var rewritten = !string.Equals(served, path, StringComparison.Ordinal);
        var tableLiteral = table.Table.Replace("'", "''", StringComparison.Ordinal);
        var listed = served.Split('[')[0].Replace("'", "''''", StringComparison.Ordinal);
        var columnLiteral = finding.ColumnName.Replace("'", "''", StringComparison.Ordinal);
        var rebuild = $"""
            DECLARE @statement NVARCHAR(MAX) = (
                SELECT N'DROP INDEX ' + QUOTENAME(i.name) + N' ON {tableLiteral}; CREATE JSON INDEX silentscan_probe_json ON {tableLiteral} (' + QUOTENAME(c.name) + N') FOR (''{listed}'');'
                FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.object_id = OBJECT_ID(N'{tableLiteral}') AND i.type_desc = N'JSON' AND c.name = N'{columnLiteral}');
            EXEC(@statement);
            """;

        return new Perturbation(
            [table.Touched],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            async (connection, transaction, cancellationToken) =>
            {
                var rebuilt = await TableAddress.ExecuteAsync(connection, transaction, rebuild, cancellationToken);
                if (rewritten && await IsModuleAsync(connection, transaction, finding.SourcePath, cancellationToken))
                {
                    await ModuleRecompiler.RecompileAsync(
                        connection, transaction, finding.SourcePath, string.Empty,
                        definition => definition.Replace(path.Replace("'", "''", StringComparison.Ordinal), served, StringComparison.Ordinal),
                        cancellationToken);
                }

                return rebuilt;
            },
            static _ => false,
            options: new PerturbationOptions(
                TouchesReadAfterCondition: true,
                AppliedStatement: rewritten ? statement => statement.Replace(path.Replace("'", "''", StringComparison.Ordinal), served, StringComparison.Ordinal) : null,
                Claim: PlanClaims.FullScanReplacedByTheProbeIndex(table.Touched.Name)));
    }

    private static async Task<bool> IsModuleAsync(SqlConnection connection, SqlTransaction transaction, string sourcePath, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(@name) IS NULL THEN 0 ELSE 1 END;", connection, transaction);
        command.Parameters.AddWithValue("@name", sourcePath);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }
}
