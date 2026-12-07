using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class PartitionEliminationLostVerifier : RuleVerifier<SargabilityFinding>
{
    private const string ColumnTypeQuery = """
        SELECT t.name + CASE
            WHEN t.name IN ('char', 'varchar', 'binary', 'varbinary') THEN '(' + IIF(c.max_length = -1, 'MAX', CAST(c.max_length AS varchar(10))) + ')'
            WHEN t.name IN ('nchar', 'nvarchar') THEN '(' + IIF(c.max_length = -1, 'MAX', CAST(c.max_length / 2 AS varchar(10))) + ')'
            WHEN t.name IN ('decimal', 'numeric') THEN '(' + CAST(c.precision AS varchar(3)) + ',' + CAST(c.scale AS varchar(3)) + ')'
            WHEN t.name IN ('datetime2', 'time', 'datetimeoffset') THEN '(' + CAST(c.scale AS varchar(3)) + ')'
            ELSE '' END
        FROM sys.columns c
        JOIN sys.types t ON t.user_type_id = c.user_type_id AND t.is_user_defined = 0
        WHERE c.object_id = OBJECT_ID(@table) AND c.name = @column;
        """;

    public override string RuleId => FindingRuleIds.Tier1PartitionEliminationLostRuleId;

    protected override Perturbation Describe(SargabilityFinding finding)
    {
        if (finding.PredicateFragmentText is not { Length: > 0 } fragment
            || TableAddress.TryParse(finding.TableQualifiedName) is not { } table)
        {
            return Perturbation.NotApplicable("The finding does not carry the predicate text and the table the probe has to rewrite.");
        }

        if (finding.Detail is { } detail && detail.StartsWith("implicit conversion", StringComparison.Ordinal))
        {
            return DescribeConversion(finding, fragment, table);
        }

        if (BareColumn(fragment, finding.ColumnName) is not { } bare)
        {
            return Perturbation.NotApplicable("The finding does not carry the wrapped predicate text the probe has to rewrite.");
        }

        return new Perturbation(
            [table.Touched, new TouchedExpression(fragment, EveryOccurrence: true)],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => statement.Replace(fragment, bare, StringComparison.OrdinalIgnoreCase),
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: PlanClaims.MorePartitionsRead(table.Touched.Name)));
    }

    private static Perturbation DescribeConversion(SargabilityFinding finding, string operand, TableAddress table)
    {
        string? columnType = null;
        return new Perturbation(
            [table.Touched, new TouchedExpression(operand)],
            Difference.PlanChanged,
            async (connection, transaction, cancellationToken) =>
            {
                columnType = await ReadColumnTypeAsync(connection, transaction, table, finding.ColumnName, cancellationToken);
                return 0;
            },
            static (_, _, _) => Task.FromResult(0),
            static _ => false,
            baselineStatement: statement => columnType is null || !ComparesColumnWith(statement, finding.ColumnName, operand)
                ? null
                : statement.Replace(operand, $"CAST({operand} AS {columnType})", StringComparison.Ordinal),
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: PlanClaims.MorePartitionsRead(table.Touched.Name)));
    }

    private static async Task<string?> ReadColumnTypeAsync(
        SqlConnection connection, SqlTransaction transaction, TableAddress table, string column, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(ColumnTypeQuery, connection, transaction);
        command.Parameters.AddWithValue("@table", table.Table);
        command.Parameters.AddWithValue("@column", column.Trim('[', ']'));
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static bool ComparesColumnWith(string statement, string columnName, string operand)
    {
        var column = Regex.Escape(columnName.Trim('[', ']'));
        var reference = $@"(?:(?:\[[^\]]+\]|[A-Za-z_]\w*)\s*\.\s*)*(?:\[{column}\]|\b{column}\b)";
        var other = Regex.Escape(operand);
        return VerifierRegex.IsMatch(statement, $@"(?<![\w\].]){reference}\s*(?:=|<>|<=|>=|<|>)\s*{other}|{other}\s*(?:=|<>|<=|>=|<|>)\s*{reference}(?![\w(])", RegexOptions.IgnoreCase);
    }

    private static string? BareColumn(string wrapper, string columnName)
    {
        var column = Regex.Escape(columnName);
        var reference = VerifierRegex.Create(
            $@"(?<![\w\].])(?:(?:\[[^\]]+\]|[A-Za-z_]\w*)\s*\.\s*)*(?:\[{column}\]|\b{column}\b)(?![\w(])",
            RegexOptions.IgnoreCase);
        return reference.Match(wrapper) is { Success: true } match ? match.Value : null;
    }
}
