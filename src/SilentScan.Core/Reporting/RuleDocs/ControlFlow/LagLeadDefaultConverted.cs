using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class LagLeadDefaultConverted
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.LagLeadDefaultConverted);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The third argument of `LAG` and `LEAD` is converted to the type of the first argument, not
            the other way round. `LAG(Quantity, 1, 1.5)` over an `INT` column returns 1, a `DECIMAL(5, 1)`
            value with a default of `1.55` returns 1.6, and a `VARCHAR(2)` value with a long default
            returns only its first two characters. No error or warning is raised.
            """,
        HowToFixIt: """
            Cast the value argument to a type wide enough for the default
            (`LAG(CAST(Quantity AS DECIMAL(18, 2)), 1, 1.5)`), or choose a default that fits the type.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Fractional default over an integer column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderDate DATETIME NOT NULL, Quantity INT NOT NULL);
                    SELECT LAG(Quantity, 1, 0.5) OVER (ORDER BY OrderDate) FROM dbo.Orders;
                    """,
                NoncompliantExplanation: "Quantity is INT, so the default 0.5 is rounded to 1 for the first row.",
                CompliantSql: """
                    SELECT LAG(CAST(Quantity AS DECIMAL(18, 2)), 1, 0.5) OVER (ORDER BY OrderDate) FROM dbo.Orders;
                    """,
                CompliantExplanation: "The value is decimal, so the default keeps its fraction."),
        ]);
}
