using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class TableVariableInFunctionEstimateVerifier : RuleVerifier<QueryAntiPatternFinding>
{
    public override string RuleId => FindingRuleIds.QueryAntiPatternTableVariableInFunctionEstimateRuleId;

    protected override Perturbation Describe(QueryAntiPatternFinding finding)
    {
        var variable = finding.DetailText.Split(' ', 2)[0];
        var function = finding.SourcePath;
        static string Quoted(string text) => text.Replace("'", "''", StringComparison.Ordinal);

        var readsOneRow = "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.dm_exec_query_stats AS s "
            + "CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS t "
            + "CROSS APPLY sys.dm_exec_text_query_plan(s.plan_handle, s.statement_start_offset, s.statement_end_offset) AS p "
            + $"WHERE t.dbid = DB_ID() AND t.objectid = OBJECT_ID(N'{Quoted(function)}') "
            + $"AND p.query_plan LIKE N'%PhysicalOp=\"Table Scan\" LogicalOp=\"Table Scan\" EstimateRows=\"1\"%Table=\"[[]{Quoted(variable)}]\"%') THEN 1 ELSE 0 END;";
        return new Perturbation(
            [],
            Difference.ResultChanged,
            static (connection, transaction, cancellationToken) => TableAddress.ExecuteAsync(connection, transaction, "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;", cancellationToken),
            static (_, _, _) => Task.FromResult(1),
            static _ => false,
            baselineStatement: static _ => "SELECT 0;",
            options: new PerturbationOptions(
                AppliedStatement: statement => statement.TrimEnd().TrimEnd(';') + ";\n" + readsOneRow,
                Autocommit: true));
    }
}
