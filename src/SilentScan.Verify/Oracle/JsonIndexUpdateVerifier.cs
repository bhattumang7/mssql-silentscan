using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class JsonIndexUpdateVerifier : RuleVerifier<ForcedSerialFinding>
{
    public override string RuleId => FindingRuleIds.ForcedSerialJsonIndexUpdateRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        if (finding.DetailText?.Split(':') is not [var table, var index])
        {
            return Perturbation.NotApplicable("The finding does not name the table and its JSON index.");
        }

        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => DisableAsync(connection, transaction, table, index, cancellationToken),
            static _ => false,
            options: new PerturbationOptions(Claim: PlanClaims.NonParallelReasonGone("NoParallelForJsonIndexUpdate")));
    }

    private static async Task<int> DisableAsync(
        SqlConnection connection, SqlTransaction transaction, string table, string index, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @sql nvarchar(max) = N'ALTER INDEX ' + QUOTENAME(@index) + N' ON ' + @table + N' DISABLE;';
            EXEC sys.sp_executesql @sql;
            """, connection, transaction);
        command.Parameters.AddWithValue("@table", table);
        command.Parameters.AddWithValue("@index", index);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return 1;
    }
}
