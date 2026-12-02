using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class UpdatingWritebackVariable
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialUpdatingWritebackVariableRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A SELECT that assigns a variable from an expression reading the same variable, the running
            total idiom `SELECT @total = @total + x.Amount FROM ...`, is compiled with a serial plan:
            a real plan carries NonParallelPlanReason = "UpdatingWritebackVariable". The same join
            with `SELECT @total = x.Amount` or `SELECT @total = SUM(x.Amount)` is planned in parallel,
            so the idiom gives up parallelism for the whole statement, including the join that finds
            its rows.
            """,
        HowToFixIt: """
            Aggregate into a separate variable and add it afterwards: `SELECT @part = SUM(x.Amount)
            FROM ...` followed by `SET @total = @total + @part`. Even `SELECT @total = @total +
            SUM(x.Amount)` stays serial, because the assignment still reads the variable.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Running accumulation over a join",
                NoncompliantSql: """
                    DECLARE @total BIGINT = 0;
                    SELECT @total = @total + l.Amount FROM dbo.Lines AS l JOIN dbo.Orders AS o ON o.OrderId = l.OrderId;
                    """,
                NoncompliantExplanation: "The assignment reads @total, so the whole statement is planned serial.",
                CompliantSql: """
                    DECLARE @total BIGINT = 0, @part BIGINT;
                    SELECT @part = SUM(l.Amount) FROM dbo.Lines AS l JOIN dbo.Orders AS o ON o.OrderId = l.OrderId;
                    SET @total = @total + @part;
                    """,
                CompliantExplanation: "The query does not read the variable it assigns, so the join can use a parallel plan."),
        ]);
}
