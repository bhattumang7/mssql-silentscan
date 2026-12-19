using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WindowFrame;

internal static class ExplicitRangeFrame
{
    public static string RuleId => SarifRuleCatalog.WindowFrameRuleId(WindowFrameFindingKind.ExplicitRangeFrame);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A `RANGE` frame makes the Window Spool write its rows to a tempdb worktable.
            """,
        HowToFixIt: """
            Use `ROWS` when per-row running values are wanted.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Running total with RANGE",
                NoncompliantSql: """
                    SELECT SUM(Amount) OVER (ORDER BY Id RANGE UNBOUNDED PRECEDING) FROM dbo.Sales;
                    """,
                NoncompliantExplanation: "The spool uses tempdb.",
                CompliantSql: """
                    SELECT SUM(Amount) OVER (ORDER BY Id ROWS UNBOUNDED PRECEDING) FROM dbo.Sales;
                    """,
                CompliantExplanation: "The running total needs no worktable."),
        ]);
}
