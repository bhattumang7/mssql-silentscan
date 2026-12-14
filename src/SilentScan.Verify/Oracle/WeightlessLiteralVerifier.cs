using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WeightlessLiteralVerifier : RuleVerifier<WeightlessLiteralFinding>
{
    private const string WeighingCollation = "Latin1_General_100_CI_AS";

    public override string RuleId => FindingRuleIds.WeightlessLiteralRuleId;

    protected override Perturbation Describe(WeightlessLiteralFinding finding)
    {
        if (ColumnAddress.TryParse(finding.TableQualifiedName, finding.ColumnName) is not { } column)
        {
            return Perturbation.NotApplicable("The finding does not name a plain table and column the probe can address.");
        }

        return new Perturbation(
            [column.Touched],
            Difference.ResultChanged,
            static (_, _, _) => Task.FromResult(0),
            async (connection, transaction, cancellationToken) =>
            {
                await using var describe = new SqlCommand(
                    "SELECT system_type_name + CASE is_nullable WHEN 1 THEN N' NULL' ELSE N' NOT NULL' END FROM sys.dm_exec_describe_first_result_set(@query, NULL, 0)",
                    connection,
                    transaction);
                describe.Parameters.AddWithValue("@query", $"SELECT {column.Column} FROM {column.Table}");
                if (await describe.ExecuteScalarAsync(cancellationToken) is not string type)
                {
                    return 0;
                }

                var nullability = type.EndsWith(" NOT NULL", StringComparison.Ordinal) ? " NOT NULL" : " NULL";
                var baseType = type[..^nullability.Length];
                return await ColumnAddress.ExecuteAsync(
                    connection, transaction, $"ALTER TABLE {column.Table} ALTER COLUMN {column.Column} {baseType} COLLATE {WeighingCollation}{nullability};", cancellationToken);
            },
            static _ => false);
    }
}
