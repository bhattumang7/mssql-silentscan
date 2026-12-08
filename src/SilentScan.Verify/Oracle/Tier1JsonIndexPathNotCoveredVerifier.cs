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

        var tableLiteral = table.Table.Replace("'", "''", StringComparison.Ordinal);
        var listed = path.Split('[')[0].Replace("'", "''''", StringComparison.Ordinal);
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
            (connection, transaction, cancellationToken) => TableAddress.ExecuteAsync(connection, transaction, rebuild, cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                TouchesReadAfterCondition: true,
                Claim: PlanClaims.FullScanReplacedByTheProbeIndex(table.Touched.Name)));
    }
}
