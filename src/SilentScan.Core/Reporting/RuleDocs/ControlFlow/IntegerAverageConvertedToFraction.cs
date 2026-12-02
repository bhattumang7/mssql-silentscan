using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class IntegerAverageConvertedToFraction
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.IntegerAverageConvertedToFraction);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `AVG` of a `TINYINT`, `SMALLINT`, `INT` or `BIGINT` returns an integer type (`INT` for the
            three smaller types), and the average is truncated while it is computed: `AVG` of 1, 2 and 2
            is 1, not 1.666667. Converting that integer to `DECIMAL(10, 2)`, `FLOAT` or `MONEY`
            afterwards cannot bring the fraction back, so `CAST(AVG(Score) AS DECIMAL(10, 2))` returns
            `1.00`. No error or warning is raised.

            The rule reports a `CAST` or `CONVERT` of an `AVG` over an integer-typed expression to
            `DECIMAL` or `NUMERIC` with a scale above zero, `FLOAT`, `REAL`, `MONEY` or `SMALLMONEY`.
            An `AVG` over a decimal or floating-point value, a conversion to an integer type or to
            a scale of zero, and an `AVG` that is not directly converted are not reported.
            """,
        HowToFixIt: """
            Convert the values before averaging: `AVG(CAST(Score AS DECIMAL(18, 6)))`, or multiply by
            `1.0` inside the aggregate (`AVG(Score * 1.0)`).
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Fractional average of an integer column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Reviews (ReviewId INT NOT NULL, Score INT NOT NULL);
                    SELECT CAST(AVG(Score) AS DECIMAL(10, 2)) AS AverageScore FROM dbo.Reviews;
                    """,
                NoncompliantExplanation: "Scores of 4, 5 and 5 average to 4 before the cast, so the result is 4.00 instead of 4.67.",
                CompliantSql: """
                    SELECT AVG(CAST(Score AS DECIMAL(18, 6))) AS AverageScore FROM dbo.Reviews;
                    """,
                CompliantExplanation: "The values are decimal before AVG sees them, so the average keeps its fraction."),
        ]);
}
