using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class IntegerDivisionConvertedToFraction
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.IntegerDivisionConvertedToFraction);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Dividing two integers gives an integer in SQL Server: `7 / 2` is `3`, `1 / 3` is `0`. Wrapping
            the quotient in a conversion to `DECIMAL(9, 2)`, `FLOAT` or `MONEY` afterwards cannot bring the
            fraction back, because the division has already been done. `CAST(Passed / Total * 100.0 AS
            DECIMAL(5, 2))` with 7 of 10 passed gives `0.00`, not `70.00`, and no error or warning is raised.

            The rule reports a `CAST` or `CONVERT` to `DECIMAL` or `NUMERIC` with a scale above zero,
            `FLOAT`, `REAL`, `MONEY` or `SMALLMONEY` whose operand reaches a division of two integer-typed
            operands through `+`, `-`, `*`, `/`, unary signs and parentheses only. A division with a decimal
            or float operand, a division of two literals, a division inside a function call and a
            conversion to an integer type or to a scale of zero are not reported.

            The same applies when the quotient is written to such a type without a `CAST`: a variable or
            parameter (`DECLARE ... =`, `SET`, `SELECT @v =`), a column (`UPDATE`, `INSERT ... VALUES`,
            `INSERT ... SELECT`, a `MERGE` insert) or a scalar function's `RETURN`.
            """,
        HowToFixIt: """
            Make one operand non-integer before the division: `CAST(Passed AS DECIMAL(18, 6)) / Total`
            or `Passed * 1.0 / Total`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Percentage computed with integer division",
                NoncompliantSql: """
                    CREATE TABLE dbo.Exams (Passed INT NOT NULL, Total INT NOT NULL);
                    SELECT CAST(Passed / Total * 100.0 AS DECIMAL(5, 2)) AS PassRate FROM dbo.Exams;
                    """,
                NoncompliantExplanation: "Passed / Total is an integer division, so 7 of 10 gives 0 and the rate is 0.00 instead of 70.00.",
                CompliantSql: """
                    SELECT CAST(Passed * 100.0 / Total AS DECIMAL(5, 2)) AS PassRate FROM dbo.Exams;
                    """,
                CompliantExplanation: "Multiplying by 100.0 first makes the dividend decimal, so the division keeps its fraction."),
        ]);
}
