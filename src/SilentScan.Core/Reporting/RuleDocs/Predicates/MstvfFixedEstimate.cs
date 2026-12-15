using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class MstvfFixedEstimate
{
    public static string RuleId => SarifRuleCatalog.MstvfFixedEstimateRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            When interleaved execution does not run, SQL Server estimates a multi-statement table-valued function at 1 row under the legacy cardinality estimator and 100 rows under the new estimator. Interleaved execution runs the function while the plan is compiled and only accepts arguments it can evaluate then: literals, variables, parameters, and expressions of those. A subquery, a column of the outer query in CROSS APPLY, a scalar UDF that is not inlined, an @@ function such as @@ROWCOUNT, or a variable under OPTIMIZE FOR UNKNOWN or named by an OPTIMIZE FOR hint keeps the fixed estimate even at compatibility level 140 and above, as do trace flag 4136 and DISABLE_PARAMETER_SNIFFING, which also stop interleaved execution for literal arguments. Moving between estimators or below level 140 changes join and memory-grant choices.
            """,
        HowToFixIt: """
            Move to compatibility level 140+ without blocking interleaved execution, compute any argument that is not a literal, variable or parameter into a variable before the statement, or rewrite the multi-statement function as an inline table-valued function.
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
            new RuleDocExample(
                Title: "Multi-statement TVF argument that is a subquery",
                NoncompliantSql: """
                    SELECT o.Id FROM dbo.Orders o JOIN dbo.GetItems((SELECT MAX(Id) FROM dbo.Batches)) i ON i.Id = o.Id;
                    """,
                NoncompliantExplanation: "The subquery cannot be evaluated while the plan is compiled, so the function keeps the fixed row estimate at every compatibility level.",
                CompliantSql: """
                    DECLARE @batch INT = (SELECT MAX(Id) FROM dbo.Batches);
                    SELECT o.Id FROM dbo.Orders o JOIN dbo.GetItems(@batch) i ON i.Id = o.Id;
                    """,
                CompliantExplanation: "A variable is available to interleaved execution, which measures the actual row count before planning the outer join."),
        ]);
}
