using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class MstvfFixedEstimate
{
    public static string RuleId => SarifRuleCatalog.MstvfFixedEstimateRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            When interleaved execution is not active, SQL Server estimates a multi-statement table-valued function at 1 row under the legacy cardinality estimator and 100 rows under the new estimator. Moving between estimators or below level 140 changes join and memory-grant choices.
            """,
        HowToFixIt: """
            Move to compatibility level 140+ without blocking interleaved execution, or rewrite the multi-statement function as an inline table-valued function.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Multi-statement TVF joined below compatibility level 140",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;
                    GO
                    SELECT o.Id FROM dbo.Orders o JOIN dbo.GetItems() i ON i.Id = o.Id;
                    """,
                NoncompliantExplanation: "Uses the fixed 100-row estimate (new estimator) or 1-row estimate (legacy estimator).",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;
                    GO
                    SELECT o.Id FROM dbo.Orders o JOIN dbo.GetItems() i ON i.Id = o.Id;
                    """,
                CompliantExplanation: "Interleaved execution measures the actual row count before planning the outer join."),
        ]);
}
