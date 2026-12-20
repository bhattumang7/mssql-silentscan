using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class SelfReferencingLobModificationVerifier : RuleVerifier<ForcedSerialFinding>
{
    private const string Narrow =
        "DECLARE @widen NVARCHAR(MAX) = N''; "
        + "SELECT @widen += N'ALTER TABLE ' + @table + N' ALTER COLUMN ' + QUOTENAME(c.name) + CASE WHEN t.name = N'ntext' THEN N' NVARCHAR(MAX) NULL; ' ELSE N' VARCHAR(MAX) NULL; ' END "
        + "FROM sys.columns AS c JOIN sys.types AS t ON t.user_type_id = c.user_type_id "
        + "WHERE c.object_id = OBJECT_ID(@table) AND t.name IN (N'text', N'ntext') AND OBJECT_DEFINITION(OBJECT_ID(@module)) LIKE N'%' + OBJECT_NAME(c.object_id) + N'%'; EXEC (@widen); "
        + "DECLARE @sql NVARCHAR(MAX) = N''; "
        + "SELECT @sql += N'ALTER TABLE ' + @table + N' ALTER COLUMN ' + QUOTENAME(c.name) + N' ' "
        + "+ CASE WHEN t.name = N'xml' THEN N'NVARCHAR(4000)' WHEN t.name LIKE N'n%' THEN t.name + N'(4000)' ELSE t.name + N'(8000)' END "
        + "+ CASE WHEN c.is_nullable = 1 THEN N' NULL; ' ELSE N' NOT NULL; ' END "
        + "FROM sys.columns AS c JOIN sys.types AS t ON t.user_type_id = c.user_type_id "
        + "WHERE c.object_id = OBJECT_ID(@table) AND (c.max_length = -1 OR t.name = N'xml') "
        + "AND OBJECT_DEFINITION(OBJECT_ID(@module)) LIKE N'%' + OBJECT_NAME(c.object_id) + N'%'; EXEC (@sql);";

    public override string RuleId => FindingRuleIds.ForcedSerialSelfReferencingLobModificationRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        if (finding.DetailText is not { Length: > 0 } table)
        {
            return Perturbation.NotApplicable("The finding does not name the table.");
        }

        return new Perturbation(
            [],
            Difference.ParallelismChanged,
            static (_, _, _) => Task.FromResult(0),
            async (connection, transaction, cancellationToken) =>
            {
                await using var command = new SqlCommand(Narrow, connection, transaction);
                command.Parameters.AddWithValue("@table", table);
                command.Parameters.AddWithValue("@module", finding.SourcePath);
                return await command.ExecuteNonQueryAsync(cancellationToken);
            },
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                JudgedStatement: text => VerifierRegex.Create(@"^\s*(?:UPDATE|DELETE|MERGE)\b", RegexOptions.IgnoreCase).IsMatch(text)));
    }
}
