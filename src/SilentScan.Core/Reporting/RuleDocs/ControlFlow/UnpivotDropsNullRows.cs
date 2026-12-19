using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class UnpivotDropsNullRows
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.UnpivotDropsNullRows);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `UNPIVOT` returns no row for a `NULL` value. When an unpivoted column is nullable, rows disappear
            from the result without any error.
            """,
        HowToFixIt: """
            If the `NULL` rows matter, use `CROSS APPLY (VALUES ...)`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Unpivoting a nullable column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Scores (Id INT NOT NULL, First INT NULL, Second INT NULL);
                    SELECT Id, Attempt, Score FROM dbo.Scores UNPIVOT (Score FOR Attempt IN (First, Second)) AS u;
                    """,
                NoncompliantExplanation: "A missing second score gives no row at all.",
                CompliantSql: """
                    SELECT Id, Attempt, Score
                    FROM dbo.Scores CROSS APPLY (VALUES ('First', First), ('Second', Second)) AS u(Attempt, Score);
                    """,
                CompliantExplanation: "The NULL score keeps its row."),
        ]);
}
