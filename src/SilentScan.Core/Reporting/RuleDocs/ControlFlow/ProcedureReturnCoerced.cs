using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class ProcedureReturnCoerced
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.ProcedureReturnCoerced);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A stored procedure's `RETURN` status is always an `INT`. `RETURN NULL` raises only a
            severity-10 warning (never entering `CATCH`) and silently coerces `NULL` to `0`, while
            returning a fractional or non-integer numeric value (`DECIMAL`, `FLOAT`, `REAL`, `MONEY`)
            silently truncates the fractional part to `INT`.
            """,
        HowToFixIt: """
            Use an `OUTPUT` parameter (or a result set / scalar function) to return `NULL` or
            fractional values, and reserve `RETURN` for integer status codes.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Returning NULL or a fractional value from a stored procedure",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.ComputeRatio
                    AS
                    BEGIN
                        RETURN 1.9;
                    END;
                    """,
                NoncompliantExplanation: "SQL Server silently truncates 1.9 to 1.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.ComputeRatio
                        @Ratio DECIMAL(10, 2) OUTPUT
                    AS
                    BEGIN
                        SET @Ratio = 1.9;
                        RETURN 0;
                    END;
                    """,
                CompliantExplanation: "The OUTPUT parameter preserves 1.90 while RETURN carries the integer status code."),
        ]);
}
